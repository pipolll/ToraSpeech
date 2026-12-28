using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ToraSpeechOverlay;

public sealed class PreviewForm : Form
{
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint uMilliseconds);

    private readonly OverlaySettings _settings;
    private readonly OverlayPanelModel _model;
    private readonly OverlayPanelRenderer _renderer;
    private readonly OpenVrOverlayHost _vrHost;
    private readonly ToraSpeechBridgeClient _bridgeClient;
    private readonly ConcurrentQueue<Action> _vrActions = new();
    private readonly ManualResetEventSlim _stopEvent = new(false);

    private readonly Label _statusLabel;
    private readonly Label _bridgeStatusLabel;
    private readonly CheckBox _worldVisibleCheck;
    private readonly Button _recenterButton;
    private readonly Button _reconnectButton;
    private readonly Button _settingsButton;

    private SettingsForm? _settingsForm;
    private Thread? _vrThread;
    private bool _syncingUi;
    private bool _timerPeriodActive;
    private volatile bool _isMinimized;
    private volatile bool _closing;
    private int _toolbarPending;
    private ToolbarSnapshot _latestToolbar;

    private readonly record struct ToolbarSnapshot(
        bool SteamVrConnected,
        bool WorldVisible,
        string SteamVrStatusText,
        bool ToraSpeechConnected);

    public PreviewForm(string? wsUrl = null)
    {
        Text = "ToraSpeech VR Overlay";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        ClientSize = new Size(560, 96);
        BackColor = Color.FromArgb(15, 23, 42);
        ForeColor = Color.FromArgb(241, 245, 249);
        StartPosition = FormStartPosition.CenterScreen;

        _settings = OverlaySettings.Load();
        _settings.WorldOverlayVisible = true;
        _model = new OverlayPanelModel();
        _renderer = new OverlayPanelRenderer();
        _vrHost = new OpenVrOverlayHost(_model, _settings);
        _bridgeClient = new ToraSpeechBridgeClient(wsUrl);

        _model.TextSubmitted += (text, partial) => _bridgeClient.SendText(text, partial);
        _model.PresetSubmitted += (idx, text) => _bridgeClient.SendPreset(idx, text);
        _model.StopRequested += () => _bridgeClient.SendStop();
        _model.SpeakAudioToggled += enabled => _bridgeClient.SetSpeakAudio(enabled);
        _model.VoiceInputToggled += enabled => _bridgeClient.SetVoiceInput(enabled);
        _model.SendOscToggled += enabled => _bridgeClient.SetSendOsc(enabled);
        _model.TypingStateChanged += active => _bridgeClient.SetTyping(active);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(12, 10, 12, 8),
            BackColor = Color.FromArgb(15, 23, 42),
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        // Row 1: Action controls
        var buttonRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0, 2, 0, 0),
        };

        _reconnectButton = CreateToolbarButton("SteamVR 再接続", 132);
        _reconnectButton.Click += (_, _) => _vrActions.Enqueue(() => TryConnectSteamVrOnVrThread(manual: true));

        _worldVisibleCheck = new CheckBox
        {
            Text = "VR 空間に表示",
            Checked = _settings.WorldOverlayVisible,
            AutoSize = true,
            ForeColor = Color.FromArgb(241, 245, 249),
            Margin = new Padding(8, 6, 12, 0),
        };
        _worldVisibleCheck.CheckedChanged += (_, _) =>
        {
            if (_syncingUi)
            {
                return;
            }
            bool wantVisible = _worldVisibleCheck.Checked;
            _vrActions.Enqueue(() =>
            {
                _vrHost.SetWorldOverlayVisible(wantVisible, recenterWhenShown: false, notifyListener: false);
                _settings.Save();
                RequestToolbarUpdate();
            });
        };

        _recenterButton = CreateToolbarButton("目の前に再配置", 130);
        _recenterButton.Click += (_, _) => _vrActions.Enqueue(() =>
        {
            _vrHost.RecenterInFrontOfHmd();
            _model.SetLog("VR パネルを正面へ再配置しました。");
        });

        _settingsButton = CreateToolbarButton("設定...", 96);
        _settingsButton.BackColor = Color.FromArgb(37, 99, 235);
        _settingsButton.Margin = new Padding(0, 1, 0, 0);
        _settingsButton.Click += (_, _) => OpenSettingsDialog();

        buttonRow.Controls.Add(_reconnectButton);
        buttonRow.Controls.Add(_worldVisibleCheck);
        buttonRow.Controls.Add(_recenterButton);
        buttonRow.Controls.Add(_settingsButton);

        // Row 2: Connection statuses
        var statusRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(2, 8, 0, 0),
        };

        _statusLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184),
            Margin = new Padding(0, 0, 18, 0),
            Text = "SteamVR: 接続確認中...",
        };

        _bridgeStatusLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184),
            Margin = new Padding(0),
            Text = "ToraSpeech: 未接続",
        };

        statusRow.Controls.Add(_statusLabel);
        statusRow.Controls.Add(_bridgeStatusLabel);

        root.Controls.Add(buttonRow, 0, 0);
        root.Controls.Add(statusRow, 0, 1);
        Controls.Add(root);

        _vrHost.WorldVisibilityChanged += _ =>
        {
            _settings.Save();
            RequestToolbarUpdate();
        };
        _vrHost.QuitRequested += () => PostUiAction(Close);

        _bridgeClient.ConnectionChanged += connected =>
        {
            _vrActions.Enqueue(() =>
            {
                _model.SetToraSpeechConnected(connected);
                RequestToolbarUpdate();
            });
        };
        _bridgeClient.StateReceived += state =>
        {
            _vrActions.Enqueue(() => _model.ApplyRemoteState(state));
        };

        _latestToolbar = CaptureToolbarSnapshot();
        ApplyToolbarSnapshot(_latestToolbar);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _isMinimized = WindowState == FormWindowState.Minimized;
        if (!_timerPeriodActive && timeBeginPeriod(1) == 0)
        {
            _timerPeriodActive = true;
        }
        _bridgeClient.Start();

        _vrThread = new Thread(VrLoopMain)
        {
            Name = "VR-Overlay-Loop",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _vrThread.Start();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        bool wasMinimized = _isMinimized;
        _isMinimized = WindowState == FormWindowState.Minimized;
        if (wasMinimized && !_isMinimized && !IsDisposed)
        {
            ApplyToolbarSnapshot(_latestToolbar);
        }
    }

    private void VrLoopMain()
    {
        TryConnectSteamVrOnVrThread(manual: false);
        _renderer.RenderIfDirty(_model);
        if (_vrHost.IsConnected)
        {
            _vrHost.SubmitTextureIfNeeded(_renderer.Canvas, bitmapUpdated: true);
        }
        RequestToolbarUpdate();

        int autoReconnectCooldownTicks = 0;
        var frameClock = Stopwatch.StartNew();

        while (!_stopEvent.IsSet)
        {
            long tickStartMs = frameClock.ElapsedMilliseconds;

            try
            {
                while (_vrActions.TryDequeue(out var action))
                {
                    if (_stopEvent.IsSet)
                    {
                        return;
                    }
                    action();
                }

                if (_vrHost.IsConnected)
                {
                    _vrHost.PollInput();
                }
                else
                {
                    autoReconnectCooldownTicks++;
                    if (autoReconnectCooldownTicks >= 180)
                    {
                        autoReconnectCooldownTicks = 0;
                        if (_vrHost.TryConnect())
                        {
                            RequestToolbarUpdate();
                        }
                    }
                }

                bool updated = _renderer.RenderIfDirty(_model);
                if (_vrHost.IsConnected)
                {
                    _vrHost.SubmitTextureIfNeeded(_renderer.Canvas, bitmapUpdated: updated);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VR-Overlay-Loop] {ex}");
            }

            long elapsedMs = frameClock.ElapsedMilliseconds - tickStartMs;
            int targetIntervalMs = _vrHost.RecommendedFrameIntervalMs;
            int waitMs = Math.Max(1, targetIntervalMs - (int)elapsedMs);
            _stopEvent.Wait(waitMs);
        }
    }

    private void TryConnectSteamVrOnVrThread(bool manual)
    {
        bool ok = _vrHost.TryConnect();
        if (!ok && manual)
        {
            _model.SetLog($"SteamVR に接続できませんでした ({_vrHost.LastError})。");
        }
        RequestToolbarUpdate();
    }

    private ToolbarSnapshot CaptureToolbarSnapshot()
    {
        return new ToolbarSnapshot(
            _vrHost.IsConnected,
            _vrHost.WorldOverlayVisible,
            _model.SteamVrStatusText,
            _model.ToraSpeechConnected);
    }

    private void RequestToolbarUpdate()
    {
        _latestToolbar = CaptureToolbarSnapshot();
        if (_isMinimized || _closing)
        {
            return;
        }
        if (Interlocked.Exchange(ref _toolbarPending, 1) != 0)
        {
            return;
        }
        PostUiAction(() =>
        {
            Interlocked.Exchange(ref _toolbarPending, 0);
            if (!IsDisposed && !_closing)
            {
                ApplyToolbarSnapshot(_latestToolbar);
            }
        });
    }

    private void PostUiAction(Action action)
    {
        if (_closing || IsDisposed || !IsHandleCreated)
        {
            return;
        }
        try
        {
            BeginInvoke(action);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ApplyToolbarSnapshot(ToolbarSnapshot snap)
    {
        _syncingUi = true;
        try
        {
            if (_worldVisibleCheck.Checked != snap.WorldVisible)
            {
                _worldVisibleCheck.Checked = snap.WorldVisible;
            }
            _recenterButton.Enabled = snap.SteamVrConnected && snap.WorldVisible;
            _statusLabel.Text = snap.SteamVrStatusText;
            _statusLabel.ForeColor = snap.SteamVrConnected
                ? Color.FromArgb(74, 222, 128)
                : Color.FromArgb(148, 163, 184);

            _bridgeStatusLabel.Text = snap.ToraSpeechConnected ? "ToraSpeech: 接続済み" : "ToraSpeech: 未接続";
            _bridgeStatusLabel.ForeColor = snap.ToraSpeechConnected
                ? Color.FromArgb(56, 189, 248)
                : Color.FromArgb(148, 163, 184);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OpenSettingsDialog()
    {
        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            _settingsForm.BringToFront();
            _settingsForm.Focus();
            return;
        }

        _settingsForm = new SettingsForm(
            _settings,
            () => _vrActions.Enqueue(() =>
            {
                _vrHost.ApplySettings();
                RequestToolbarUpdate();
            }),
            showBeams => _vrActions.Enqueue(() => _vrHost.ForceShowCalibrationBeams = showBeams));

        _vrActions.Enqueue(() => _vrHost.ForceShowCalibrationBeams = false);
        _settingsForm.FormClosed += (_, _) =>
        {
            _vrActions.Enqueue(() => _vrHost.ForceShowCalibrationBeams = false);
            _settingsForm = null;
        };
        _settingsForm.Show(this);
    }

    private static Button CreateToolbarButton(string text, int width)
    {
        return new Button
        {
            Text = text,
            Width = width,
            Height = 28,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(51, 65, 85),
            ForeColor = Color.White,
            Margin = new Padding(0, 1, 8, 0),
        };
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            _settingsForm.Close();
        }
        _stopEvent.Set();
        if (_vrThread != null && _vrThread.IsAlive)
        {
            _vrThread.Join(3000);
        }
        if (_timerPeriodActive)
        {
            timeEndPeriod(1);
            _timerPeriodActive = false;
        }
        _bridgeClient.Dispose();
        _vrHost.Dispose();
        _renderer.Dispose();
        _stopEvent.Dispose();
        base.OnFormClosing(e);
    }
}
