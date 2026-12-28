using System.Drawing;

namespace ToraSpeechOverlay;

public enum PointerSource
{
    Mouse,
    LeftLaser,
    RightLaser,
    DashboardLaser,
}

public enum KeyboardTab
{
    Gojuon,
    Romaji,
    Alnum,
    Presets,
}

public enum ButtonVisualKind
{
    SystemToggle,
    SystemDanger,
    DragHandle,
    PrimaryAction,
    SecondaryAction,
    DangerAction,
    Tab,
    KeyChar,
    KeyModifier,
    Preset,
}

public sealed class OverlayButton
{
    public required string Id { get; init; }
    public required RectangleF Bounds { get; init; }
    public required string Label { get; set; }
    public string? SubLabel { get; set; }
    public required ButtonVisualKind Kind { get; init; }
    public bool IsActive { get; set; }
    public bool IsEnabled { get; set; } = true;
    public Color ActiveColor { get; init; } = Color.FromArgb(22, 163, 74);
    public string? Payload { get; init; }
}

public sealed class PointerState
{
    public bool Visible { get; set; }
    public PointF Position { get; set; }
    public bool IsDown { get; set; }
    public string? HoveredButtonId { get; set; }
    public string? PressedButtonId { get; set; }
}

public sealed class OverlayPanelModel
{
    public const int PanelWidth = 1280;
    public const int PanelHeight = 780;

    // 50-on table (left-to-right: left column is あ-row, right column is わ-row)
    private static readonly string[,] HiraganaGrid =
    {
        { "あ", "か", "さ", "た", "な", "は", "ま", "や", "ら", "わ" },
        { "い", "き", "し", "ち", "に", "ひ", "み", "",   "り", "を" },
        { "う", "く", "す", "つ", "ぬ", "ふ", "む", "ゆ", "る", "ん" },
        { "え", "け", "せ", "て", "ね", "へ", "め", "",   "れ", "～" },
        { "お", "こ", "そ", "と", "の", "ほ", "も", "よ", "ろ", "・" },
    };

    private static readonly string[] DefaultPresets =
    [
        "こんにちは！",
        "ありがとうございます！",
        "なるほど！",
        "ちょっとまってください",
        "おつかれさまでした！",
        "またね！",
        "はい！",
        "だいじょうぶです",
    ];

    private readonly Dictionary<PointerSource, PointerState> _pointers = new()
    {
        [PointerSource.Mouse] = new PointerState(),
        [PointerSource.LeftLaser] = new PointerState(),
        [PointerSource.RightLaser] = new PointerState(),
        [PointerSource.DashboardLaser] = new PointerState(),
    };

    private readonly List<OverlayButton> _buttons = new();
    private readonly List<string> _presets = new();

    public JapaneseInputEngine Input { get; } = new();
    public IReadOnlyList<OverlayButton> Buttons => _buttons;
    public IReadOnlyDictionary<PointerSource, PointerState> Pointers => _pointers;
    public KeyboardTab ActiveTab { get; private set; } = KeyboardTab.Gojuon;

    public bool GojuonKatakanaMode { get; private set; }
    public bool SpeakAudioEnabled { get; private set; } = true;
    public bool VoiceInputEnabled { get; private set; }
    public bool VoiceInputLoading { get; private set; }
    public bool SendOscEnabled { get; private set; } = true;
    public bool AlnumShiftEnabled { get; private set; }

    public int SentCount { get; private set; }
    public string LastSentText { get; private set; } = string.Empty;
    public bool LastSendWasPartial { get; private set; }
    public int StopCount { get; private set; }

    public bool SteamVrConnected { get; private set; }
    public string SteamVrStatusText { get; private set; } = "SteamVR: 未接続";
    public bool ToraSpeechConnected { get; private set; }
    public string PlaybackStatusText { get; private set; } = "待機中";
    public int QueueSize { get; private set; }
    public string AsrPartialText { get; private set; } = string.Empty;
    public bool WorldOverlayVisible { get; private set; } = true;
    public bool IsDraggingPanel { get; private set; }
    public string LatestLog { get; private set; } = string.Empty;

    private bool _lastTypingActive;

    public bool IsDirty { get; private set; } = true;

    public event Action<string, bool>? TextSubmitted;
    public event Action<int, string>? PresetSubmitted;
    public event Action? StopRequested;
    public event Action? RecenterRequested;
    public event Action<bool>? SpeakAudioToggled;
    public event Action<bool>? VoiceInputToggled;
    public event Action<bool>? SendOscToggled;
    public event Action<bool>? TypingStateChanged;
    public event Action<string, PointerSource>? ButtonActivated;

    public OverlayPanelModel()
    {
        LoadPresets();
        RebuildLayout();
        SetLog("準備完了");
    }

    public void MarkClean() => IsDirty = false;
    public void MarkDirty() => IsDirty = true;

    public void SetSteamVrStatus(bool connected, string statusText, bool worldVisible)
    {
        if (SteamVrConnected == connected &&
            SteamVrStatusText == statusText &&
            WorldOverlayVisible == worldVisible)
        {
            return;
        }

        SteamVrConnected = connected;
        SteamVrStatusText = statusText;
        WorldOverlayVisible = worldVisible;
        IsDirty = true;
    }

    public void SetToraSpeechConnected(bool connected)
    {
        if (ToraSpeechConnected == connected)
        {
            return;
        }
        ToraSpeechConnected = connected;
        if (!connected)
        {
            VoiceInputLoading = false;
            AsrPartialText = string.Empty;
            PlaybackStatusText = "待機中";
            QueueSize = 0;
        }
        SetLog(connected ? "ToraSpeech 本体と接続しました。" : "ToraSpeech 本体と未接続です。");
        SyncSystemButtonVisuals();
        IsDirty = true;
    }

    public void ApplyRemoteState(ToraSpeechRemoteState state)
    {
        SpeakAudioEnabled = state.SpeakAudio;
        VoiceInputEnabled = state.VoiceInput;
        VoiceInputLoading = state.VoiceInputLoading;
        SendOscEnabled = state.SendOsc;
        PlaybackStatusText = state.PlaybackStatus;
        QueueSize = state.QueueSize;
        AsrPartialText = state.AsrPartial;
        if (state.TextLimit > 0)
        {
            Input.MaxLength = state.TextLimit;
        }

        if (state.Presets.Count > 0 || !_presets.SequenceEqual(state.Presets))
        {
            _presets.Clear();
            if (state.Presets.Count > 0)
            {
                _presets.AddRange(state.Presets.Take(8));
            }
            if (ActiveTab == KeyboardTab.Presets)
            {
                RebuildLayout();
            }
        }

        SyncSystemButtonVisuals();
        IsDirty = true;
    }

    private void SyncSystemButtonVisuals()
    {
        var speakBtn = _buttons.FirstOrDefault(b => b.Id == "sys_speak_audio");
        if (speakBtn != null)
        {
            speakBtn.IsActive = SpeakAudioEnabled;
            speakBtn.Label = SpeakAudioEnabled ? "音声出力: ON" : "音声出力: OFF";
        }

        var voiceBtn = _buttons.FirstOrDefault(b => b.Id == "sys_voice_input");
        if (voiceBtn != null)
        {
            voiceBtn.IsActive = VoiceInputEnabled || VoiceInputLoading;
            voiceBtn.Label = VoiceInputLoading
                ? "音声入力: 読込中"
                : (VoiceInputEnabled ? "音声入力: ON" : "音声入力: OFF");
        }

        var oscBtn = _buttons.FirstOrDefault(b => b.Id == "sys_send_osc");
        if (oscBtn != null)
        {
            oscBtn.IsActive = SendOscEnabled;
            oscBtn.Label = SendOscEnabled ? "OSC送信: ON" : "OSC送信: OFF";
        }
    }

    private void NotifyTypingStateIfChanged()
    {
        bool typingNow = Input.HasContent;
        if (typingNow != _lastTypingActive)
        {
            _lastTypingActive = typingNow;
            TypingStateChanged?.Invoke(typingNow);
        }
    }

    public void SetLog(string message)
    {
        LatestLog = $"[{DateTime.Now:HH:mm:ss}] {message}";
        IsDirty = true;
    }

    public void SetActiveTab(KeyboardTab tab)
    {
        if (ActiveTab == tab)
        {
            return;
        }
        Input.FlushPendingRomaji();
        ActiveTab = tab;
        RebuildLayout();
        IsDirty = true;
    }

    public void SetDraggingPanel(bool dragging)
    {
        if (IsDraggingPanel == dragging)
        {
            return;
        }
        IsDraggingPanel = dragging;
        var dragBtn = _buttons.FirstOrDefault(b => b.Id == "sys_drag_move");
        if (dragBtn != null)
        {
            dragBtn.IsActive = dragging;
            dragBtn.Label = dragging ? "移動中 (スティック遠近)" : "≡ Grab で移動";
        }
        IsDirty = true;
    }

    public void ClearPointer(PointerSource source)
    {
        var state = _pointers[source];
        if (state.Visible || state.IsDown || state.HoveredButtonId != null || state.PressedButtonId != null)
        {
            bool affectsPanelTexture =
                source == PointerSource.DashboardLaser ||
                state.HoveredButtonId != null ||
                state.PressedButtonId != null ||
                state.IsDown;

            state.Visible = false;
            state.IsDown = false;
            state.HoveredButtonId = null;
            state.PressedButtonId = null;
            if (affectsPanelTexture)
            {
                IsDirty = true;
            }
        }
    }

    public bool UpdatePointer(PointerSource source, bool visible, float x, float y, bool isDown)
    {
        var state = _pointers[source];
        bool activated = false;

        if (!visible)
        {
            ClearPointer(source);
            return false;
        }

        // Clear PC mouse hover/focus whenever VR pointer interacts with the overlay
        if (source != PointerSource.Mouse)
        {
            ClearPointer(PointerSource.Mouse);
        }

        float clampedX = Math.Clamp(x, 0f, PanelWidth);
        float clampedY = Math.Clamp(y, 0f, PanelHeight);
        string? hitId = HitTest(clampedX, clampedY)?.Id;

        bool tracksDotInTexture = source == PointerSource.DashboardLaser;
        bool movedEnough = tracksDotInTexture && (
            !state.Visible ||
            MathF.Abs(state.Position.X - clampedX) >= 1.5f ||
            MathF.Abs(state.Position.Y - clampedY) >= 1.5f);

        if (movedEnough || state.HoveredButtonId != hitId || state.IsDown != isDown)
        {
            IsDirty = true;
        }

        bool wasDown = state.IsDown;
        state.Visible = true;
        state.Position = new PointF(clampedX, clampedY);
        state.HoveredButtonId = hitId;
        state.IsDown = isDown;

        if (!wasDown && isDown)
        {
            state.PressedButtonId = hitId;
            IsDirty = true;
        }
        else if (wasDown && !isDown)
        {
            if (state.PressedButtonId != null && state.PressedButtonId == hitId)
            {
                ActivateButton(hitId, source);
                activated = true;
            }
            state.PressedButtonId = null;
            IsDirty = true;
        }

        return activated;
    }

    public OverlayButton? HitTest(float x, float y)
    {
        foreach (var button in _buttons)
        {
            if (button.IsEnabled && button.Bounds.Contains(x, y))
            {
                return button;
            }
        }
        return null;
    }

    public bool IsButtonHovered(string buttonId)
    {
        foreach (var state in _pointers.Values)
        {
            if (state.Visible && state.HoveredButtonId == buttonId)
            {
                return true;
            }
        }
        return false;
    }

    public bool IsButtonPressed(string buttonId)
    {
        foreach (var state in _pointers.Values)
        {
            if (state.Visible && state.IsDown && state.PressedButtonId == buttonId && state.HoveredButtonId == buttonId)
            {
                return true;
            }
        }
        return false;
    }

    private void LoadPresets()
    {
        _presets.Clear();
        string? csvPath = FindPresetCsvPath();
        if (csvPath != null)
        {
            try
            {
                foreach (string rawLine in File.ReadAllLines(csvPath))
                {
                    foreach (string cell in ParseCsvRow(rawLine))
                    {
                        string trimmed = cell.Trim();
                        if (!string.IsNullOrEmpty(trimmed))
                        {
                            _presets.Add(trimmed);
                            if (_presets.Count >= 8)
                            {
                                return;
                            }
                        }
                    }
                }
            }
            catch
            {
                _presets.Clear();
            }
        }

        if (_presets.Count == 0)
        {
            _presets.AddRange(DefaultPresets);
        }
    }

    private static string? FindPresetCsvPath()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "config", "preset_messages.csv");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    private static IEnumerable<string> ParseCsvRow(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            yield break;
        }

        bool inQuotes = false;
        var current = new System.Text.StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                yield return current.ToString();
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        yield return current.ToString();
    }

    private void RebuildLayout()
    {
        _buttons.Clear();
        BuildSystemTopBar();
        BuildTextActionButtons();
        BuildTabBar();

        switch (ActiveTab)
        {
            case KeyboardTab.Gojuon:
                BuildGojuonKeys(katakana: GojuonKatakanaMode);
                break;
            case KeyboardTab.Romaji:
                BuildRomajiKeys();
                break;
            case KeyboardTab.Alnum:
                BuildAlnumKeys();
                break;
            case KeyboardTab.Presets:
                BuildPresetKeys();
                break;
        }
    }

    private void BuildSystemTopBar()
    {
        // Isolated top system bar (physically separated from keyboard by the 140px text input box)
        const float y = 26f;
        const float h = 52f;
        const float w = 204f;
        const float gap = 12f;

        _buttons.Add(new OverlayButton
        {
            Id = "sys_speak_audio",
            Bounds = new RectangleF(26f, y, w, h),
            Label = SpeakAudioEnabled ? "音声出力: ON" : "音声出力: OFF",
            Kind = ButtonVisualKind.SystemToggle,
            IsActive = SpeakAudioEnabled,
            ActiveColor = Color.FromArgb(22, 163, 74),
        });

        _buttons.Add(new OverlayButton
        {
            Id = "sys_voice_input",
            Bounds = new RectangleF(26f + (w + gap), y, w, h),
            Label = VoiceInputLoading ? "音声入力: 読込中" : (VoiceInputEnabled ? "音声入力: ON" : "音声入力: OFF"),
            Kind = ButtonVisualKind.SystemToggle,
            IsActive = VoiceInputEnabled || VoiceInputLoading,
            ActiveColor = Color.FromArgb(37, 99, 235),
        });

        _buttons.Add(new OverlayButton
        {
            Id = "sys_send_osc",
            Bounds = new RectangleF(26f + (w + gap) * 2f, y, w, h),
            Label = SendOscEnabled ? "OSC送信: ON" : "OSC送信: OFF",
            Kind = ButtonVisualKind.SystemToggle,
            IsActive = SendOscEnabled,
            ActiveColor = Color.FromArgb(14, 116, 144),
        });

        _buttons.Add(new OverlayButton
        {
            Id = "sys_stop",
            Bounds = new RectangleF(678f, y, 156f, h),
            Label = "再生停止",
            Kind = ButtonVisualKind.SystemDanger,
        });

        _buttons.Add(new OverlayButton
        {
            Id = "sys_drag_move",
            Bounds = new RectangleF(848f, y, 244f, h),
            Label = IsDraggingPanel ? "移動中 (スティック遠近)" : "≡ Grab で移動",
            Kind = ButtonVisualKind.DragHandle,
            IsActive = IsDraggingPanel,
        });

        _buttons.Add(new OverlayButton
        {
            Id = "sys_recenter",
            Bounds = new RectangleF(1104f, y, 150f, h),
            Label = "位置リセット",
            Kind = ButtonVisualKind.SecondaryAction,
        });
    }

    private void BuildTextActionButtons()
    {
        const float x0 = 918f;
        const float w = 162f;
        const float h = 61f;
        const float gapX = 12f;
        const float gapY = 12f;
        const float y0 = 107f;

        _buttons.Add(new OverlayButton
        {
            Id = "act_bs",
            Bounds = new RectangleF(x0, y0, w, h),
            Label = "BS (1文字消)",
            Kind = ButtonVisualKind.SecondaryAction,
        });

        _buttons.Add(new OverlayButton
        {
            Id = "act_clear",
            Bounds = new RectangleF(x0 + w + gapX, y0, w, h),
            Label = "クリア",
            Kind = ButtonVisualKind.DangerAction,
        });

        _buttons.Add(new OverlayButton
        {
            Id = "act_partial_send",
            Bounds = new RectangleF(x0, y0 + h + gapY, w, h),
            Label = "途中送信",
            Kind = ButtonVisualKind.SecondaryAction,
        });

        _buttons.Add(new OverlayButton
        {
            Id = "act_send",
            Bounds = new RectangleF(x0 + w + gapX, y0 + h + gapY, w, h),
            Label = "送 信",
            Kind = ButtonVisualKind.PrimaryAction,
        });
    }

    private void BuildTabBar()
    {
        const float y = 260f;
        const float h = 46f;
        const float w = 236f;
        const float gap = 14f;

        (string id, string label, KeyboardTab tab)[] tabs =
        [
            ("tab_gojuon", "50音", KeyboardTab.Gojuon),
            ("tab_romaji", "ローマ字", KeyboardTab.Romaji),
            ("tab_alnum", "英数記号", KeyboardTab.Alnum),
            ("tab_presets", "定型文", KeyboardTab.Presets),
        ];

        for (int i = 0; i < tabs.Length; i++)
        {
            _buttons.Add(new OverlayButton
            {
                Id = tabs[i].id,
                Bounds = new RectangleF(26f + i * (w + gap), y, w, h),
                Label = tabs[i].label,
                Kind = ButtonVisualKind.Tab,
                IsActive = ActiveTab == tabs[i].tab,
            });
        }

        if (ActiveTab == KeyboardTab.Gojuon)
        {
            _buttons.Add(new OverlayButton
            {
                Id = "mode_gojuon_kana",
                Bounds = new RectangleF(1038f, y, 216f, h),
                Label = GojuonKatakanaMode ? "文字: カタカナ" : "文字: ひらがな",
                Kind = ButtonVisualKind.KeyModifier,
                IsActive = GojuonKatakanaMode,
            });
        }
        else if (ActiveTab == KeyboardTab.Romaji)
        {
            _buttons.Add(new OverlayButton
            {
                Id = "mode_romaji_kana",
                Bounds = new RectangleF(1038f, y, 216f, h),
                Label = Input.RomajiKatakanaMode ? "変換: カタカナ" : "変換: ひらがな",
                Kind = ButtonVisualKind.KeyModifier,
                IsActive = Input.RomajiKatakanaMode,
            });
        }
    }

    private void BuildGojuonKeys(bool katakana)
    {
        const float startX = 26f;
        const float startY = 324f;
        const float keyW = 91f;
        const float keyH = 70f;
        const float gapX = 8f;
        const float gapY = 10f;

        for (int row = 0; row < 5; row++)
        {
            for (int col = 0; col < 10; col++)
            {
                string raw = HiraganaGrid[row, col];
                if (string.IsNullOrEmpty(raw))
                {
                    continue;
                }

                string ch = katakana ? JapaneseInputEngine.ToKatakana(raw) : raw;
                float x = startX + col * (keyW + gapX);
                float y = startY + row * (keyH + gapY);

                _buttons.Add(new OverlayButton
                {
                    Id = $"k_{(katakana ? "kata" : "hira")}_{row}_{col}",
                    Bounds = new RectangleF(x, y, keyW, keyH),
                    Label = ch,
                    Kind = ButtonVisualKind.KeyChar,
                    Payload = ch,
                });
            }
        }

        // Right-side modifier & punctuation cluster (adjacent to あ-row for fast access)
        const float modX = 1028f;
        const float modW = 108f;
        const float modGapX = 10f;

        (string id, string label, ButtonVisualKind kind, string? payload)[,] mods =
        {
            {
                ("mod_dakuten", "゛", ButtonVisualKind.KeyModifier, null),
                ("mod_handakuten", "゜", ButtonVisualKind.KeyModifier, null),
            },
            {
                ("mod_small", "小", ButtonVisualKind.KeyModifier, null),
                ("lit_chouon", "ー", ButtonVisualKind.KeyChar, "ー"),
            },
            {
                ("lit_touten", "、", ButtonVisualKind.KeyChar, "、"),
                ("lit_kuten", "。", ButtonVisualKind.KeyChar, "。"),
            },
            {
                ("lit_question", "？", ButtonVisualKind.KeyChar, "？"),
                ("lit_exclam", "！", ButtonVisualKind.KeyChar, "！"),
            },
        };

        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 2; c++)
            {
                var item = mods[r, c];
                _buttons.Add(new OverlayButton
                {
                    Id = item.id,
                    Bounds = new RectangleF(modX + c * (modW + modGapX), startY + r * (keyH + gapY), modW, keyH),
                    Label = item.label,
                    Kind = item.kind,
                    Payload = item.payload,
                });
            }
        }

        // Row 4: full-width Space key under modifier cluster
        _buttons.Add(new OverlayButton
        {
            Id = "lit_space",
            Bounds = new RectangleF(modX, startY + 4f * (keyH + gapY), modW * 2f + modGapX, keyH),
            Label = "空白",
            Kind = ButtonVisualKind.KeyModifier,
            Payload = " ",
        });
    }

    private void BuildRomajiKeys()
    {
        const float startX = 26f;
        const float startY = 324f;
        const float keyW = 100f;
        const float keyH = 70f;
        const float gapX = 8f;
        const float gapY = 10f;

        // Staggered QWERTY row offsets matching physical keyboard geometry
        (float offsetX, string[] keys)[] rows =
        [
            (0f,   ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "ー"]),
            (48f,  ["Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P"]),
            (78f,  ["A", "S", "D", "F", "G", "H", "J", "K", "L", "、"]),
            (124f, ["Z", "X", "C", "V", "B", "N", "M", "。", "？", "！"]),
        ];

        for (int r = 0; r < rows.Length; r++)
        {
            var (offsetX, keys) = rows[r];
            float y = startY + r * (keyH + gapY);

            for (int c = 0; c < keys.Length; c++)
            {
                string key = keys[c];
                bool isAlpha = key.Length == 1 && key[0] is >= 'A' and <= 'Z';
                _buttons.Add(new OverlayButton
                {
                    Id = isAlpha ? $"rom_{key}" : $"rlit_{r}_{c}",
                    Bounds = new RectangleF(startX + offsetX + c * (keyW + gapX), y, keyW, keyH),
                    Label = key,
                    Kind = ButtonVisualKind.KeyChar,
                    Payload = key,
                });
            }
        }

        // Bottom utility row (wide space bar + modifiers; no dedicated 'ん 確定' key)
        float y4 = startY + 4f * (keyH + gapY);
        _buttons.Add(new OverlayButton
        {
            Id = "lit_space",
            Bounds = new RectangleF(startX, y4, 668f, keyH),
            Label = "空白（スペース）",
            Kind = ButtonVisualKind.KeyModifier,
            Payload = " ",
        });
        _buttons.Add(new OverlayButton
        {
            Id = "mod_dakuten",
            Bounds = new RectangleF(startX + 678f, y4, 176f, keyH),
            Label = "゛ 濁点",
            Kind = ButtonVisualKind.KeyModifier,
        });
        _buttons.Add(new OverlayButton
        {
            Id = "mod_handakuten",
            Bounds = new RectangleF(startX + 864f, y4, 176f, keyH),
            Label = "゜ 半濁点",
            Kind = ButtonVisualKind.KeyModifier,
        });
        _buttons.Add(new OverlayButton
        {
            Id = "mod_small",
            Bounds = new RectangleF(startX + 1050f, y4, 178f, keyH),
            Label = "小文字",
            Kind = ButtonVisualKind.KeyModifier,
        });
    }

    private void BuildAlnumKeys()
    {
        const float startX = 26f;
        const float startY = 324f;
        const float totalW = 1228f;
        const float keyW = 100f;
        const float keyH = 70f;
        const float gapX = 8f;
        const float gapY = 10f;

        // Staggered QWERTY row offsets matching physical keyboard geometry
        (float offsetX, string[] keys)[] rows =
        [
            (0f,   ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "-"]),
            (48f,  ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"]),
            (78f,  ["a", "s", "d", "f", "g", "h", "j", "k", "l", ":"]),
            (124f, ["z", "x", "c", "v", "b", "n", "m", ".", ",", "/"]),
        ];

        for (int r = 0; r < rows.Length; r++)
        {
            var (offsetX, keys) = rows[r];
            float y = startY + r * (keyH + gapY);

            for (int c = 0; c < keys.Length; c++)
            {
                string ch = keys[c];
                if (AlnumShiftEnabled && ch.Length == 1 && char.IsLetter(ch[0]))
                {
                    ch = ch.ToUpperInvariant();
                }

                _buttons.Add(new OverlayButton
                {
                    Id = $"alnum_{r}_{c}",
                    Bounds = new RectangleF(startX + offsetX + c * (keyW + gapX), y, keyW, keyH),
                    Label = ch,
                    Kind = ButtonVisualKind.KeyChar,
                    Payload = ch,
                });
            }
        }

        // Left Shift key directly to the left of 'z' on row 3
        float y3 = startY + 3f * (keyH + gapY);
        _buttons.Add(new OverlayButton
        {
            Id = "mode_alnum_shift",
            Bounds = new RectangleF(startX, y3, 116f, keyH),
            Label = "Shift",
            Kind = ButtonVisualKind.KeyModifier,
            IsActive = AlnumShiftEnabled,
        });

        // Row 4: symbols + space
        string[] symbols = ["!", "?", "_", "@", "~", "(", ")", "#"];
        float y4 = startY + 4f * (keyH + gapY);
        float symW = 96f;
        for (int i = 0; i < symbols.Length; i++)
        {
            _buttons.Add(new OverlayButton
            {
                Id = $"asym_{i}",
                Bounds = new RectangleF(startX + i * (symW + gapX), y4, symW, keyH),
                Label = symbols[i],
                Kind = ButtonVisualKind.KeyChar,
                Payload = symbols[i],
            });
        }

        float spaceX = startX + symbols.Length * (symW + gapX);
        _buttons.Add(new OverlayButton
        {
            Id = "lit_space",
            Bounds = new RectangleF(spaceX, y4, startX + totalW - spaceX, keyH),
            Label = "空白（スペース）",
            Kind = ButtonVisualKind.KeyModifier,
            Payload = " ",
        });
    }

    private void BuildPresetKeys()
    {
        const float startX = 26f;
        const float startY = 324f;
        const float gapX = 16f;
        const float gapY = 14f;
        const float btnW = (1228f - gapX) / 2f;
        const float btnH = 87f;

        for (int i = 0; i < 8; i++)
        {
            int row = i / 2;
            int col = i % 2;
            bool hasPhrase = i < _presets.Count && !string.IsNullOrWhiteSpace(_presets[i]);
            string phrase = hasPhrase ? _presets[i] : "(未設定)";

            _buttons.Add(new OverlayButton
            {
                Id = $"preset_{i}",
                Bounds = new RectangleF(startX + col * (btnW + gapX), startY + row * (btnH + gapY), btnW, btnH),
                Label = TruncateLabel(phrase, 24),
                SubLabel = null,
                Kind = ButtonVisualKind.Preset,
                IsEnabled = hasPhrase,
                Payload = hasPhrase ? phrase : null,
            });
        }
    }

    private static string TruncateLabel(string text, int maxChars)
    {
        string singleLine = text.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
        return singleLine.Length <= maxChars ? singleLine : singleLine[..maxChars] + "...";
    }

    private void ActivateButton(string buttonId, PointerSource source)
    {
        string sourceLabel = source switch
        {
            PointerSource.LeftLaser => "左レーザー",
            PointerSource.RightLaser => "右レーザー",
            PointerSource.DashboardLaser => "ダッシュボード",
            _ => "マウス",
        };

        var button = _buttons.FirstOrDefault(b => b.Id == buttonId);
        if (button == null || !button.IsEnabled)
        {
            return;
        }

        switch (buttonId)
        {
            case "sys_speak_audio":
                SpeakAudioEnabled = !SpeakAudioEnabled;
                SyncSystemButtonVisuals();
                SetLog($"{sourceLabel} → 音声出力を {(SpeakAudioEnabled ? "ON" : "OFF")} にしました");
                SpeakAudioToggled?.Invoke(SpeakAudioEnabled);
                break;

            case "sys_voice_input":
                VoiceInputEnabled = !VoiceInputEnabled;
                SyncSystemButtonVisuals();
                SetLog($"{sourceLabel} → 音声入力を {(VoiceInputEnabled ? "ON" : "OFF")} にしました");
                VoiceInputToggled?.Invoke(VoiceInputEnabled);
                break;

            case "sys_send_osc":
                SendOscEnabled = !SendOscEnabled;
                SyncSystemButtonVisuals();
                SetLog($"{sourceLabel} → OSC送信を {(SendOscEnabled ? "ON" : "OFF")} にしました");
                SendOscToggled?.Invoke(SendOscEnabled);
                break;

            case "sys_stop":
                StopCount++;
                SetLog($"{sourceLabel} → 再生停止 / キュークリア要求 #{StopCount}");
                StopRequested?.Invoke();
                break;

            case "sys_recenter":
                SetLog($"{sourceLabel} → パネル位置をリセットしました");
                RecenterRequested?.Invoke();
                break;

            case "sys_drag_move":
                // Handled by OpenVrOverlayHost while trigger is held
                break;

            case "act_bs":
                Input.Backspace();
                break;

            case "act_clear":
                if (Input.Clear())
                {
                    SetLog($"{sourceLabel} → 入力欄をクリアしました");
                }
                break;

            case "act_send":
                SubmitCurrentInput(clearAfter: true, sourceLabel);
                break;

            case "act_partial_send":
                SubmitCurrentInput(clearAfter: false, sourceLabel);
                break;

            case "tab_gojuon":
                SetActiveTab(KeyboardTab.Gojuon);
                break;

            case "tab_romaji":
                SetActiveTab(KeyboardTab.Romaji);
                break;

            case "tab_alnum":
                SetActiveTab(KeyboardTab.Alnum);
                break;

            case "tab_presets":
                SetActiveTab(KeyboardTab.Presets);
                break;

            case "mode_gojuon_kana":
                GojuonKatakanaMode = !GojuonKatakanaMode;
                RebuildLayout();
                SetLog($"50音キーボードを {(GojuonKatakanaMode ? "カタカナ" : "ひらがな")} に切替ました");
                break;

            case "mode_romaji_kana":
                Input.FlushPendingRomaji();
                Input.RomajiKatakanaMode = !Input.RomajiKatakanaMode;
                RebuildLayout();
                SetLog($"ローマ字変換先を {(Input.RomajiKatakanaMode ? "カタカナ" : "ひらがな")} に切替ました");
                break;

            case "mode_alnum_shift":
                AlnumShiftEnabled = !AlnumShiftEnabled;
                RebuildLayout();
                break;

            case "mod_dakuten":
                Input.ToggleDakuten();
                break;

            case "mod_handakuten":
                Input.ToggleHandakuten();
                break;

            case "mod_small":
                Input.ToggleSmallKana();
                break;

            default:
                if (buttonId.StartsWith("rom_", StringComparison.Ordinal) && !string.IsNullOrEmpty(button.Payload))
                {
                    Input.InputRomajiChar(button.Payload[0]);
                }
                else if (buttonId.StartsWith("preset_", StringComparison.Ordinal) && !string.IsNullOrEmpty(button.Payload))
                {
                    int idx = int.TryParse(buttonId["preset_".Length..], out int parsedIdx) ? parsedIdx : -1;
                    SubmitExplicitText(button.Payload, isPartial: false, sourceLabel, isPreset: true, presetIndex: idx);
                }
                else if (!string.IsNullOrEmpty(button.Payload))
                {
                    Input.AppendLiteral(button.Payload);
                }
                break;
        }

        NotifyTypingStateIfChanged();
        IsDirty = true;
        ButtonActivated?.Invoke(buttonId, source);
    }

    private void SubmitCurrentInput(bool clearAfter, string sourceLabel)
    {
        string text = Input.FlushAndGetText().Trim();
        if (string.IsNullOrEmpty(text))
        {
            SetLog("送信するテキストがありません。");
            return;
        }

        SubmitExplicitText(text, isPartial: !clearAfter, sourceLabel, isPreset: false, presetIndex: -1);
        if (clearAfter)
        {
            Input.Clear();
        }
    }

    private void SubmitExplicitText(string text, bool isPartial, string sourceLabel, bool isPreset, int presetIndex)
    {
        SentCount++;
        LastSentText = text;
        LastSendWasPartial = isPartial;

        string modeTag = isPreset ? "定型文送信" : (isPartial ? "途中送信" : "送信");
        string flags = $"音声:{(SpeakAudioEnabled ? "ON" : "OFF")} OSC:{(SendOscEnabled ? "ON" : "OFF")}";
        SetLog($"{sourceLabel} → {modeTag} #{SentCount} [{flags}] 「{TruncateLabel(text, 28)}」");
        if (isPreset)
        {
            PresetSubmitted?.Invoke(presetIndex, text);
        }
        else
        {
            TextSubmitted?.Invoke(text, isPartial);
        }
    }
}
