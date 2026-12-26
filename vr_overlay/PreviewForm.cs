using System.Collections.Concurrent;
using System.Drawing;
using System.Windows.Forms;

namespace ToraSpeechOverlay;

public sealed class PreviewForm : Form
{
    private readonly OverlaySettings _settings;
    private readonly OverlayPanelModel _model;
    private readonly OverlayPanelRenderer _renderer;
    private readonly OpenVrOverlayHost _vrHost;
    private readonly ToraSpeechBridgeClient _bridgeClient;
    private readonly ConcurrentQueue<Action> _uiActions = new();
    private readonly System.Windows.Forms.Timer _frameTimer;

    private readonly Label _statusLabel;
    private readonly Label _bridgeStatusLabel;
    private readonly CheckBox _worldVisibleCheck;
    private readonly Button _recenterButton;
    private readonly Button _reconnectButton;
    private readonly Button _settingsButton;
    private readonly PreviewCanvasControl _canvasControl;

    private SettingsForm? _settingsForm;
    private bool _syncingUi;
    private int _autoReconnectCooldownTicks;

    public PreviewForm(string? wsUrl = null)
    {
        Text = "ToraSpeech VR Overlay";
        ClientSize = new Size(1200, 790);
        MinimumSize = new Size(860, 600);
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

        // Compact single-row top toolbar
        var topBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 46,
            Padding = new Padding(12, 8, 12, 6),
            BackColor = Color.FromArgb(30, 41, 59),
            WrapContents = false,
        };

        _reconnectButton = CreateToolbarButton("SteamVR 再接続", 132);
        _reconnectButton.Click += (_, _) => TryConnectSteamVr(manual: true);

        _worldVisibleCheck = new CheckBox
        {
            Text = "VR 空間に表示",
            Checked = _settings.WorldOverlayVisible,
            AutoSize = true,
            ForeColor = Color.FromArgb(241, 245, 249),
            Margin = new Padding(12, 6, 10, 0),
        };
        _worldVisibleCheck.CheckedChanged += (_, _) =>
        {
            if (_syncingUi)
            {
                return;
            }
            _vrHost.SetWorldOverlayVisible(_worldVisibleCheck.Checked, recenterWhenShown: false, notifyListener: false);
            _settings.Save();
            UpdateToolbarState();
        };

        _recenterButton = CreateToolbarButton("目の前に再配置", 130);
        _recenterButton.Click += (_, _) =>
        {
            _vrHost.RecenterInFrontOfHmd();
            _model.SetLog("VR パネルを正面へ再配置しました。");
        };

        _settingsButton = CreateToolbarButton("設定...", 96);
        _settingsButton.BackColor = Color.FromArgb(37, 99, 235);
        _settingsButton.Click += (_, _) => OpenSettingsDialog();

        _statusLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184),
            Margin = new Padding(14, 7, 12, 0),
            Text = "SteamVR: 接続確認中...",
        };

        _bridgeStatusLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184),
            Margin = new Padding(6, 7, 8, 0),
            Text = "ToraSpeech: 未接続",
        };

        topBar.Controls.Add(_reconnectButton);
        topBar.Controls.Add(_worldVisibleCheck);
        topBar.Controls.Add(_recenterButton);
        topBar.Controls.Add(_settingsButton);
        topBar.Controls.Add(_statusLabel);
        topBar.Controls.Add(_bridgeStatusLabel);

        _canvasControl = new PreviewCanvasControl(_renderer.Canvas, _model)
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(10, 14, 23),
        };

        Controls.Add(_canvasControl);
        Controls.Add(topBar);

        _vrHost.WorldVisibilityChanged += visible =>
        {
            _uiActions.Enqueue(() =>
            {
                _syncingUi = true;
                try
                {
                    _worldVisibleCheck.Checked = visible;
                    _settings.Save();
                    UpdateToolbarState();
                }
                finally
                {
                    _syncingUi = false;
                }
            });
        };
        _vrHost.QuitRequested += () => _uiActions.Enqueue(Close);

        _bridgeClient.ConnectionChanged += connected =>
        {
            _uiActions.Enqueue(() =>
            {
                _model.SetToraSpeechConnected(connected);
                UpdateToolbarState();
            });
        };
        _bridgeClient.StateReceived += state =>
        {
            _uiActions.Enqueue(() => _model.ApplyRemoteState(state));
        };

        TryConnectSteamVr(manual: false);
        _renderer.RenderIfDirty(_model);
        _vrHost.SubmitTextureIfNeeded(_renderer.Canvas, bitmapUpdated: true);
        UpdateToolbarState();

        _frameTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _frameTimer.Tick += OnFrameTick;
        _frameTimer.Start();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _bridgeClient.Start();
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
            () =>
            {
                _vrHost.ApplySettings();
                UpdateToolbarState();
            },
            showBeams => _vrHost.ForceShowCalibrationBeams = showBeams);
        _vrHost.ForceShowCalibrationBeams = false;
        _settingsForm.FormClosed += (_, _) =>
        {
            _vrHost.ForceShowCalibrationBeams = false;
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

    private void TryConnectSteamVr(bool manual)
    {
        bool ok = _vrHost.TryConnect();
        if (!ok && manual)
        {
            _model.SetLog($"SteamVR に接続できませんでした ({_vrHost.LastError})。");
        }
        UpdateToolbarState();
    }

    private void UpdateToolbarState()
    {
        _recenterButton.Enabled = _vrHost.IsConnected && _worldVisibleCheck.Checked;
        _statusLabel.Text = _model.SteamVrStatusText;
        _statusLabel.ForeColor = _vrHost.IsConnected
            ? Color.FromArgb(74, 222, 128)
            : Color.FromArgb(148, 163, 184);

        _bridgeStatusLabel.Text = _model.ToraSpeechConnected ? "ToraSpeech: 接続済み" : "ToraSpeech: 未接続";
        _bridgeStatusLabel.ForeColor = _model.ToraSpeechConnected
            ? Color.FromArgb(56, 189, 248)
            : Color.FromArgb(148, 163, 184);
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        while (_uiActions.TryDequeue(out var action))
        {
            if (IsDisposed)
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
            _autoReconnectCooldownTicks++;
            if (_autoReconnectCooldownTicks >= 180)
            {
                _autoReconnectCooldownTicks = 0;
                if (_vrHost.TryConnect())
                {
                    UpdateToolbarState();
                }
            }
        }

        bool updated = _renderer.RenderIfDirty(_model);
        if (updated)
        {
            _canvasControl.Invalidate();
            UpdateToolbarState();
        }

        if (_vrHost.IsConnected)
        {
            _vrHost.SubmitTextureIfNeeded(_renderer.Canvas, bitmapUpdated: updated);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            _settingsForm.Close();
        }
        _frameTimer.Stop();
        _frameTimer.Dispose();
        _bridgeClient.Dispose();
        _vrHost.Dispose();
        _renderer.Dispose();
        base.OnFormClosing(e);
    }

    private sealed class PreviewCanvasControl : Control
    {
        private readonly Bitmap _bitmap;
        private readonly OverlayPanelModel _model;
        private bool _mouseDown;

        public PreviewCanvasControl(Bitmap bitmap, OverlayPanelModel model)
        {
            _bitmap = bitmap;
            _model = model;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);
        }

        private RectangleF ComputeDrawRect()
        {
            const float padding = 14f;
            float availW = Math.Max(1f, ClientSize.Width - padding * 2f);
            float availH = Math.Max(1f, ClientSize.Height - padding * 2f);
            float aspect = (float)_bitmap.Width / _bitmap.Height;

            float drawW = availW;
            float drawH = drawW / aspect;
            if (drawH > availH)
            {
                drawH = availH;
                drawW = drawH * aspect;
            }

            float x = (ClientSize.Width - drawW) / 2f;
            float y = (ClientSize.Height - drawH) / 2f;
            return new RectangleF(x, y, drawW, drawH);
        }

        private bool TryClientToPanel(Point clientPoint, out float panelX, out float panelY)
        {
            var rect = ComputeDrawRect();
            if (!rect.Contains(clientPoint.X, clientPoint.Y))
            {
                panelX = 0;
                panelY = 0;
                return false;
            }

            panelX = (clientPoint.X - rect.X) / rect.Width * _bitmap.Width;
            panelY = (clientPoint.Y - rect.Y) / rect.Height * _bitmap.Height;
            return true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(_bitmap, ComputeDrawRect());
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (TryClientToPanel(e.Location, out float px, out float py))
            {
                _model.UpdatePointer(PointerSource.Mouse, true, px, py, _mouseDown);
            }
            else if (!_mouseDown)
            {
                _model.UpdatePointer(PointerSource.Mouse, false, 0, 0, false);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }
            _mouseDown = true;
            if (TryClientToPanel(e.Location, out float px, out float py))
            {
                _model.UpdatePointer(PointerSource.Mouse, true, px, py, true);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }
            _mouseDown = false;
            if (TryClientToPanel(e.Location, out float px, out float py))
            {
                _model.UpdatePointer(PointerSource.Mouse, true, px, py, false);
            }
            else
            {
                _model.UpdatePointer(PointerSource.Mouse, false, 0, 0, false);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_mouseDown)
            {
                _model.UpdatePointer(PointerSource.Mouse, false, 0, 0, false);
            }
        }
    }
}
