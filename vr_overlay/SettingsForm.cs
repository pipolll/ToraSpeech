using System.Drawing;
using System.Windows.Forms;

namespace ToraSpeechOverlay;

public sealed class SettingsForm : Form
{
    private readonly OverlaySettings _settings;
    private readonly Action _onSettingsChanged;
    private readonly Action<bool> _onCalibrationBeamChanged;
    private bool _syncing;

    // Pointer controls
    private readonly ComboBox _pointerPresetCombo;
    private readonly TrackBar _pitchSlider;
    private readonly Label _pitchValueLabel;
    private readonly CheckBox _calibrationBeamCheck;

    // Panel & controller shortcut controls
    private readonly ComboBox _shortcutCombo;
    private readonly TrackBar _panelWidthSlider;
    private readonly Label _panelWidthLabel;
    private readonly TrackBar _panelDistSlider;
    private readonly Label _panelDistLabel;

    // Wrist controls
    private readonly CheckBox _wristEnabledCheck;
    private readonly ComboBox _wristHandCombo;
    private readonly CheckBox _wristLookAtCheck;
    private readonly ComboBox _wristPresetCombo;
    private readonly TrackBar _wristXSlider;
    private readonly Label _wristXLabel;
    private readonly TrackBar _wristYSlider;
    private readonly Label _wristYLabel;
    private readonly TrackBar _wristZSlider;
    private readonly Label _wristZLabel;
    private readonly TrackBar _wristPitchSlider;
    private readonly Label _wristPitchLabel;
    private readonly TrackBar _wristYawSlider;
    private readonly Label _wristYawLabel;
    private readonly TrackBar _wristRollSlider;
    private readonly Label _wristRollLabel;
    private readonly TrackBar _wristWidthSlider;
    private readonly Label _wristWidthLabel;

    public SettingsForm(OverlaySettings settings, Action onSettingsChanged, Action<bool> onCalibrationBeamChanged)
    {
        _settings = settings;
        _onSettingsChanged = onSettingsChanged;
        _onCalibrationBeamChanged = onCalibrationBeamChanged;

        Text = "ToraSpeech VR 設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 800);
        BackColor = Color.FromArgb(18, 25, 38);
        ForeColor = Color.FromArgb(241, 245, 249);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 1,
            RowCount = 4,
            AutoScroll = true,
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Pointer calibration group
        var pointerGroup = CreateGroup("ポインタ角度補正");
        var pointerGrid = CreateFormGrid();
        _pointerPresetCombo = CreateCombo();
        foreach (var p in OverlaySettings.PointerPresets)
        {
            _pointerPresetCombo.Items.Add(p);
        }
        _pointerPresetCombo.DisplayMember = nameof(PointerAnglePreset.Label);
        _pointerPresetCombo.SelectedIndexChanged += OnPointerPresetChanged;

        (_pitchSlider, _pitchValueLabel) = CreateSliderRow(
            (int)OverlaySettings.MinPitchDegrees,
            (int)OverlaySettings.MaxPitchDegrees,
            5,
            OnPitchChanged);

        _calibrationBeamCheck = new CheckBox
        {
            Text = "角度調整用にビームを常時表示（この画面を閉じると自動 OFF）",
            Checked = false,
            AutoSize = true,
            ForeColor = Color.FromArgb(226, 232, 240),
            Margin = new Padding(0, 4, 0, 2),
        };
        _calibrationBeamCheck.CheckedChanged += (_, _) => _onCalibrationBeamChanged(_calibrationBeamCheck.Checked);

        AddRow(pointerGrid, 0, "機種プリセット:", _pointerPresetCombo);
        AddSliderRow(pointerGrid, 1, "上下角度微調整:", _pitchSlider, _pitchValueLabel);
        pointerGrid.Controls.Add(_calibrationBeamCheck, 0, 2);
        pointerGrid.SetColumnSpan(_calibrationBeamCheck, 3);
        pointerGroup.Controls.Add(pointerGrid);

        // 2. Panel & controller shortcut group
        var panelGroup = CreateGroup("VR パネル表示・コントローラー開閉");
        var panelGrid = CreateFormGrid();
        _shortcutCombo = CreateCombo();
        foreach (var s in OverlaySettings.ShortcutPresets)
        {
            _shortcutCombo.Items.Add(s);
        }
        _shortcutCombo.DisplayMember = nameof(ShortcutPreset.Label);
        _shortcutCombo.SelectedIndexChanged += OnShortcutChanged;

        (_panelWidthSlider, _panelWidthLabel) = CreateSliderRow(60, 120, 5, OnPanelSizeChanged);
        (_panelDistSlider, _panelDistLabel) = CreateSliderRow(70, 160, 10, OnPanelSizeChanged);

        AddRow(panelGrid, 0, "ボタン開閉操作:", _shortcutCombo);
        AddSliderRow(panelGrid, 1, "パネル幅 (cm):", _panelWidthSlider, _panelWidthLabel);
        AddSliderRow(panelGrid, 2, "呼び出し距離 (cm):", _panelDistSlider, _panelDistLabel);
        panelGroup.Controls.Add(panelGrid);

        // 3. Wrist mini toggle button group
        var wristGroup = CreateGroup("手首ミニ開閉ボタン");
        var wristGrid = CreateFormGrid();

        var wristCheckPanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        _wristEnabledCheck = new CheckBox
        {
            Text = "手首ボタンを有効化",
            AutoSize = true,
            ForeColor = Color.FromArgb(241, 245, 249),
            Margin = new Padding(0, 4, 18, 4),
        };
        _wristEnabledCheck.CheckedChanged += OnWristToggleChanged;

        _wristLookAtCheck = new CheckBox
        {
            Text = "顔に向けた時だけ表示",
            AutoSize = true,
            ForeColor = Color.FromArgb(241, 245, 249),
            Margin = new Padding(0, 4, 0, 4),
        };
        _wristLookAtCheck.CheckedChanged += OnWristToggleChanged;

        wristCheckPanel.Controls.Add(_wristEnabledCheck);
        wristCheckPanel.Controls.Add(_wristLookAtCheck);

        _wristHandCombo = CreateCombo();
        _wristHandCombo.Items.Add("左手");
        _wristHandCombo.Items.Add("右手");
        _wristHandCombo.SelectedIndexChanged += OnWristHandChanged;

        _wristPresetCombo = CreateCombo();
        foreach (var w in OverlaySettings.WristPresets)
        {
            _wristPresetCombo.Items.Add(w);
        }
        _wristPresetCombo.DisplayMember = nameof(WristPlacementPreset.Label);
        _wristPresetCombo.SelectedIndexChanged += OnWristPresetChanged;

        // Sliders in 0.5 cm units (-30..30 => -15.0..+15.0 cm)
        (_wristXSlider, _wristXLabel) = CreateSliderRow(-30, 30, 5, OnWristOffsetOrAngleChanged);
        (_wristYSlider, _wristYLabel) = CreateSliderRow(-30, 30, 5, OnWristOffsetOrAngleChanged);
        (_wristZSlider, _wristZLabel) = CreateSliderRow(-30, 30, 5, OnWristOffsetOrAngleChanged);
        (_wristPitchSlider, _wristPitchLabel) = CreateSliderRow(-180, 180, 15, OnWristOffsetOrAngleChanged);
        (_wristYawSlider, _wristYawLabel) = CreateSliderRow(-180, 180, 15, OnWristOffsetOrAngleChanged);
        (_wristRollSlider, _wristRollLabel) = CreateSliderRow(-180, 180, 15, OnWristOffsetOrAngleChanged);
        (_wristWidthSlider, _wristWidthLabel) = CreateSliderRow(6, 14, 1, OnWristSizeChanged);

        wristGrid.Controls.Add(wristCheckPanel, 0, 0);
        wristGrid.SetColumnSpan(wristCheckPanel, 3);
        AddRow(wristGrid, 1, "装着する手:", _wristHandCombo);
        AddRow(wristGrid, 2, "配置プリセット:", _wristPresetCombo);
        AddSliderRow(wristGrid, 3, "左右オフセット:", _wristXSlider, _wristXLabel);
        AddSliderRow(wristGrid, 4, "上下オフセット:", _wristYSlider, _wristYLabel);
        AddSliderRow(wristGrid, 5, "前後オフセット:", _wristZSlider, _wristZLabel);
        AddSliderRow(wristGrid, 6, "上下向き (Pitch):", _wristPitchSlider, _wristPitchLabel);
        AddSliderRow(wristGrid, 7, "左右向き (Yaw):", _wristYawSlider, _wristYawLabel);
        AddSliderRow(wristGrid, 8, "傾き (Roll):", _wristRollSlider, _wristRollLabel);
        AddSliderRow(wristGrid, 9, "ボタンサイズ:", _wristWidthSlider, _wristWidthLabel);

        wristGroup.Controls.Add(wristGrid);

        // Bottom buttons
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(0, 8, 0, 0),
        };

        var closeBtn = CreateActionButton("閉じる", 104);
        closeBtn.Click += (_, _) => Close();

        var resetWristBtn = CreateActionButton("手首位置を初期値に戻す", 180);
        resetWristBtn.Click += (_, _) =>
        {
            _settings.ResetWristDefaults();
            SyncFromSettings();
            NotifyChanged();
        };

        var noteLabel = new Label
        {
            Text = "※ 変更は即座に VR へ反映・自動保存されます",
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184),
            Margin = new Padding(0, 8, 14, 0),
        };

        footer.Controls.Add(closeBtn);
        footer.Controls.Add(resetWristBtn);
        footer.Controls.Add(noteLabel);

        root.Controls.Add(pointerGroup, 0, 0);
        root.Controls.Add(panelGroup, 0, 1);
        root.Controls.Add(wristGroup, 0, 2);
        root.Controls.Add(footer, 0, 3);

        Controls.Add(root);
        SyncFromSettings();
    }

    private GroupBox CreateGroup(string title)
    {
        return new GroupBox
        {
            Text = title,
            Dock = DockStyle.Fill,
            AutoSize = true,
            ForeColor = Color.FromArgb(147, 197, 253),
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 0, 0, 10),
        };
    }

    private static TableLayoutPanel CreateFormGrid()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 3,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 138));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));
        return grid;
    }

    private static ComboBox CreateCombo()
    {
        return new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(30, 41, 59),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Margin = new Padding(0, 4, 0, 4),
        };
    }

    private static (TrackBar slider, Label valueLabel) CreateSliderRow(int min, int max, int tickFreq, EventHandler onChange)
    {
        var slider = new TrackBar
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = tickFreq,
            SmallChange = 1,
            LargeChange = Math.Max(1, tickFreq),
            Dock = DockStyle.Fill,
            Height = 28,
            AutoSize = false,
            Margin = new Padding(0, 2, 6, 2),
        };
        slider.ValueChanged += onChange;

        var label = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Color.FromArgb(56, 189, 248),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        };

        return (slider, label);
    }

    private static void AddRow(TableLayoutPanel grid, int row, string caption, Control control)
    {
        var lbl = new Label
        {
            Text = caption,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(226, 232, 240),
        };
        grid.Controls.Add(lbl, 0, row);
        grid.Controls.Add(control, 1, row);
        grid.SetColumnSpan(control, 2);
    }

    private static void AddSliderRow(TableLayoutPanel grid, int row, string caption, TrackBar slider, Label valueLabel)
    {
        var lbl = new Label
        {
            Text = caption,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(226, 232, 240),
        };
        grid.Controls.Add(lbl, 0, row);
        grid.Controls.Add(slider, 1, row);
        grid.Controls.Add(valueLabel, 2, row);
    }

    private static Button CreateActionButton(string text, int width)
    {
        return new Button
        {
            Text = text,
            Width = width,
            Height = 32,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(51, 65, 85),
            ForeColor = Color.White,
            Margin = new Padding(8, 0, 0, 0),
        };
    }

    public void SyncFromSettings()
    {
        _syncing = true;
        try
        {
            SelectComboById(_pointerPresetCombo, OverlaySettings.PointerPresets, p => p.Id, _settings.PointerPresetId);
            int pitch = (int)Math.Clamp(MathF.Round(_settings.PointerPitchDegrees), OverlaySettings.MinPitchDegrees, OverlaySettings.MaxPitchDegrees);
            _pitchSlider.Value = pitch;
            _pitchValueLabel.Text = $"{pitch:+#;-#;0}°";

            SelectComboById(_shortcutCombo, OverlaySettings.ShortcutPresets, s => s.Id, _settings.ControllerToggleShortcut);

            int widthCm = (int)Math.Clamp(MathF.Round(_settings.PanelWidthMeters * 100f), 60, 120);
            _panelWidthSlider.Value = widthCm;
            _panelWidthLabel.Text = $"{widthCm} cm";

            int distCm = (int)Math.Clamp(MathF.Round(_settings.PanelDistanceMeters * 100f), 70, 160);
            _panelDistSlider.Value = distCm;
            _panelDistLabel.Text = $"{distCm} cm";

            _wristEnabledCheck.Checked = _settings.WristButtonEnabled;
            _wristLookAtCheck.Checked = _settings.WristLookAtOnly;
            _wristHandCombo.SelectedIndex = string.Equals(_settings.WristHand, "right", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SelectComboById(_wristPresetCombo, OverlaySettings.WristPresets, w => w.Id, _settings.WristPlacementPresetId);

            SetHalfCmSlider(_wristXSlider, _wristXLabel, _settings.WristOffsetXCm);
            SetHalfCmSlider(_wristYSlider, _wristYLabel, _settings.WristOffsetYCm);
            SetHalfCmSlider(_wristZSlider, _wristZLabel, _settings.WristOffsetZCm);
            SetAngleSlider(_wristPitchSlider, _wristPitchLabel, _settings.WristPitchDeg);
            SetAngleSlider(_wristYawSlider, _wristYawLabel, _settings.WristYawDeg);
            SetAngleSlider(_wristRollSlider, _wristRollLabel, _settings.WristRollDeg);

            int wSize = (int)Math.Clamp(MathF.Round(_settings.WristWidthCm), 6, 14);
            _wristWidthSlider.Value = wSize;
            _wristWidthLabel.Text = $"{wSize} cm";

            UpdateWristControlEnabled();
        }
        finally
        {
            _syncing = false;
        }
    }

    private static void SetHalfCmSlider(TrackBar slider, Label label, float cm)
    {
        int halfSteps = (int)Math.Clamp(MathF.Round(cm * 2f), slider.Minimum, slider.Maximum);
        slider.Value = halfSteps;
        label.Text = $"{halfSteps / 2f:+0.0;-0.0;0.0} cm";
    }

    private static void SetAngleSlider(TrackBar slider, Label label, float deg)
    {
        int val = (int)Math.Clamp(MathF.Round(deg), slider.Minimum, slider.Maximum);
        slider.Value = val;
        label.Text = $"{val:+#;-#;0}°";
    }

    private static void SelectComboById<T>(ComboBox combo, IReadOnlyList<T> list, Func<T, string> idSelector, string targetId)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(idSelector(list[i]), targetId, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void UpdateWristControlEnabled()
    {
        bool enabled = _wristEnabledCheck.Checked;
        _wristLookAtCheck.Enabled = enabled;
        _wristHandCombo.Enabled = enabled;
        _wristPresetCombo.Enabled = enabled;
        _wristXSlider.Enabled = enabled;
        _wristYSlider.Enabled = enabled;
        _wristZSlider.Enabled = enabled;
        _wristPitchSlider.Enabled = enabled;
        _wristYawSlider.Enabled = enabled;
        _wristRollSlider.Enabled = enabled;
        _wristWidthSlider.Enabled = enabled;
    }

    private void OnPointerPresetChanged(object? sender, EventArgs e)
    {
        if (_syncing || _pointerPresetCombo.SelectedItem is not PointerAnglePreset preset)
        {
            return;
        }
        _syncing = true;
        try
        {
            _settings.PointerPresetId = preset.Id;
            if (!string.Equals(preset.Id, "custom", StringComparison.OrdinalIgnoreCase))
            {
                int deg = (int)MathF.Round(preset.PitchDegrees);
                _settings.PointerPitchDegrees = deg;
                _pitchSlider.Value = deg;
                _pitchValueLabel.Text = $"{deg:+#;-#;0}°";
            }
        }
        finally
        {
            _syncing = false;
        }
        NotifyChanged();
    }

    private void OnPitchChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        _syncing = true;
        try
        {
            int deg = _pitchSlider.Value;
            _settings.PointerPitchDegrees = deg;
            _pitchValueLabel.Text = $"{deg:+#;-#;0}°";
            var matching = OverlaySettings.PointerPresets.FirstOrDefault(
                p => !string.Equals(p.Id, "custom", StringComparison.OrdinalIgnoreCase) &&
                     Math.Abs(p.PitchDegrees - deg) < 0.01f);
            _settings.PointerPresetId = matching?.Id ?? "custom";
            SelectComboById(_pointerPresetCombo, OverlaySettings.PointerPresets, p => p.Id, _settings.PointerPresetId);
        }
        finally
        {
            _syncing = false;
        }
        NotifyChanged();
    }

    private void OnShortcutChanged(object? sender, EventArgs e)
    {
        if (_syncing || _shortcutCombo.SelectedItem is not ShortcutPreset preset)
        {
            return;
        }
        _settings.ControllerToggleShortcut = preset.Id;
        NotifyChanged();
    }

    private void OnPanelSizeChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        _settings.PanelWidthMeters = _panelWidthSlider.Value / 100f;
        _settings.PanelDistanceMeters = _panelDistSlider.Value / 100f;
        _panelWidthLabel.Text = $"{_panelWidthSlider.Value} cm";
        _panelDistLabel.Text = $"{_panelDistSlider.Value} cm";
        NotifyChanged();
    }

    private void OnWristToggleChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        _settings.WristButtonEnabled = _wristEnabledCheck.Checked;
        _settings.WristLookAtOnly = _wristLookAtCheck.Checked;
        UpdateWristControlEnabled();
        NotifyChanged();
    }

    private void OnWristHandChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        _settings.WristHand = _wristHandCombo.SelectedIndex == 1 ? "right" : "left";
        NotifyChanged();
    }

    private void OnWristPresetChanged(object? sender, EventArgs e)
    {
        if (_syncing || _wristPresetCombo.SelectedItem is not WristPlacementPreset preset)
        {
            return;
        }
        _syncing = true;
        try
        {
            _settings.ApplyWristPreset(preset.Id);
            SetHalfCmSlider(_wristXSlider, _wristXLabel, _settings.WristOffsetXCm);
            SetHalfCmSlider(_wristYSlider, _wristYLabel, _settings.WristOffsetYCm);
            SetHalfCmSlider(_wristZSlider, _wristZLabel, _settings.WristOffsetZCm);
            SetAngleSlider(_wristPitchSlider, _wristPitchLabel, _settings.WristPitchDeg);
            SetAngleSlider(_wristYawSlider, _wristYawLabel, _settings.WristYawDeg);
            SetAngleSlider(_wristRollSlider, _wristRollLabel, _settings.WristRollDeg);
        }
        finally
        {
            _syncing = false;
        }
        NotifyChanged();
    }

    private void OnWristOffsetOrAngleChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        _syncing = true;
        try
        {
            _settings.WristOffsetXCm = _wristXSlider.Value / 2f;
            _settings.WristOffsetYCm = _wristYSlider.Value / 2f;
            _settings.WristOffsetZCm = _wristZSlider.Value / 2f;
            _settings.WristPitchDeg = _wristPitchSlider.Value;
            _settings.WristYawDeg = _wristYawSlider.Value;
            _settings.WristRollDeg = _wristRollSlider.Value;
            _wristXLabel.Text = $"{_settings.WristOffsetXCm:+0.0;-0.0;0.0} cm";
            _wristYLabel.Text = $"{_settings.WristOffsetYCm:+0.0;-0.0;0.0} cm";
            _wristZLabel.Text = $"{_settings.WristOffsetZCm:+0.0;-0.0;0.0} cm";
            _wristPitchLabel.Text = $"{_wristPitchSlider.Value:+#;-#;0}°";
            _wristYawLabel.Text = $"{_wristYawSlider.Value:+#;-#;0}°";
            _wristRollLabel.Text = $"{_wristRollSlider.Value:+#;-#;0}°";
            _settings.WristPlacementPresetId = "custom";
            SelectComboById(_wristPresetCombo, OverlaySettings.WristPresets, w => w.Id, "custom");
        }
        finally
        {
            _syncing = false;
        }
        NotifyChanged();
    }

    private void OnWristSizeChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        _settings.WristWidthCm = _wristWidthSlider.Value;
        _wristWidthLabel.Text = $"{_wristWidthSlider.Value} cm";
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        _settings.Save();
        _onSettingsChanged();
    }
}
