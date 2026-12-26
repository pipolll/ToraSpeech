using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ToraSpeechOverlay;

public sealed record ToraSpeechRemoteState(
    bool SpeakAudio,
    bool VoiceInput,
    bool VoiceInputLoading,
    bool SendOsc,
    string PlaybackStatus,
    int QueueSize,
    string AsrPartial,
    int TextLimit,
    IReadOnlyList<string> Presets);

public sealed class ToraSpeechBridgeClient : IDisposable
{
    public const string DefaultWsUrl = "ws://127.0.0.1:18765";

    private readonly Uri _serverUri;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _loopTask;
    private volatile bool _connected;

    public bool IsConnected => _connected;
    public string ServerUrl => _serverUri.ToString();

    public event Action<bool>? ConnectionChanged;
    public event Action<ToraSpeechRemoteState>? StateReceived;

    public ToraSpeechBridgeClient(string? wsUrl = null)
    {
        string raw = string.IsNullOrWhiteSpace(wsUrl) ? DefaultWsUrl : wsUrl.Trim();
        _serverUri = new Uri(raw);
    }

    public void Start()
    {
        if (_loopTask != null)
        {
            return;
        }
        _loopTask = Task.Run(RunLoopAsync);
    }

    public void SendText(string text, bool partial) =>
        EnqueueSend(new { type = "send_text", text, partial });

    public void SendPreset(int index, string text) =>
        EnqueueSend(new { type = "send_preset", index, text });

    public void SendStop() =>
        EnqueueSend(new { type = "stop" });

    public void SetSpeakAudio(bool enabled) =>
        EnqueueSend(new { type = "set_speak_audio", enabled });

    public void SetVoiceInput(bool enabled) =>
        EnqueueSend(new { type = "set_voice_input", enabled });

    public void SetSendOsc(bool enabled) =>
        EnqueueSend(new { type = "set_send_osc", enabled });

    public void SetTyping(bool active) =>
        EnqueueSend(new { type = "typing", active });

    public Task SendRawAsync(object payload, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(payload);
        return SendJsonAsync(json, ct);
    }

    private void EnqueueSend(object payload)
    {
        if (!_connected || _cts.IsCancellationRequested)
        {
            return;
        }
        string json = JsonSerializer.Serialize(payload);
        _ = Task.Run(() => SendJsonAsync(json, _cts.Token));
    }

    private async Task SendJsonAsync(string json, CancellationToken ct)
    {
        var sock = _socket;
        if (sock == null || sock.State != WebSocketState.Open)
        {
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sock.State == WebSocketState.Open)
            {
                await sock.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Disconnection will be handled by the receive loop
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task RunLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                await ws.ConnectAsync(_serverUri, connectCts.Token).ConfigureAwait(false);

                _socket = ws;
                SetConnected(true);

                await ReceiveLoopAsync(ws, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Server not listening yet or disconnected; retry quietly
            }
            finally
            {
                if (ReferenceEquals(_socket, ws))
                {
                    _socket = null;
                }
                SetConnected(false);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore close errors
                    }
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
            {
                continue;
            }

            string text = Encoding.UTF8.GetString(ms.ToArray());
            HandleIncomingJson(text);
        }
    }

    private void HandleIncomingJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            if (typeProp.GetString() == "state")
            {
                var presets = new List<string>();
                if (root.TryGetProperty("presets", out var presetsElem) && presetsElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in presetsElem.EnumerateArray())
                    {
                        string? s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            presets.Add(s);
                        }
                    }
                }

                var state = new ToraSpeechRemoteState(
                    SpeakAudio: ReadBool(root, "speak_audio", true),
                    VoiceInput: ReadBool(root, "voice_input", false),
                    VoiceInputLoading: ReadBool(root, "voice_input_loading", false),
                    SendOsc: ReadBool(root, "send_osc", true),
                    PlaybackStatus: ReadString(root, "playback_status", "待機中"),
                    QueueSize: ReadInt(root, "queue_size", 0),
                    AsrPartial: ReadString(root, "asr_partial", string.Empty),
                    TextLimit: ReadInt(root, "text_limit", JapaneseInputEngine.DefaultMaxLength),
                    Presets: presets);

                StateReceived?.Invoke(state);
            }
        }
        catch
        {
            // Ignore malformed JSON messages
        }
    }

    private static bool ReadBool(JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out var prop) && (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False)
            ? prop.GetBoolean()
            : fallback;

    private static int ReadInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var prop) && prop.TryGetInt32(out int val) ? val : fallback;

    private static string ReadString(JsonElement root, string name, string fallback) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? fallback)
            : fallback;

    private void SetConnected(bool value)
    {
        if (_connected == value)
        {
            return;
        }
        _connected = value;
        try
        {
            ConnectionChanged?.Invoke(value);
        }
        catch
        {
            // Keep WebSocket loop alive even if UI listener throws
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _socket?.Abort();
        }
        catch
        {
            // Ignore abort errors
        }
        try
        {
            _loopTask?.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Ignore shutdown wait errors
        }
        _cts.Dispose();
        _sendLock.Dispose();
    }
}
