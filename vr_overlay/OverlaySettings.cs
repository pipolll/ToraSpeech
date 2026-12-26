using System.Text.Json;

namespace ToraSpeechOverlay;

public sealed record PointerAnglePreset(string Id, string Label, float PitchDegrees);
public sealed record ShortcutPreset(string Id, string Label);
public sealed record WristPlacementPreset(
    string Id,
    string Label,
    float OffsetXCm,
    float OffsetYCm,
    float OffsetZCm,
    float PitchDeg,
    float YawDeg,
    float RollDeg);

public sealed class OverlaySettings
{
    public const float MinPitchDegrees = -60f;
    public const float MaxPitchDegrees = 20f;
    public const float MinPanelWidthMeters = 0.60f;
    public const float MaxPanelWidthMeters = 1.20f;
    public const float MinPanelDistanceMeters = 0.70f;
    public const float MaxPanelDistanceMeters = 1.60f;
    public const float MinWristOffsetCm = -15f;
    public const float MaxWristOffsetCm = 15f;
    public const float MinWristAngleDeg = -180f;
    public const float MaxWristAngleDeg = 180f;
    public const float MinWristWidthCm = 6f;
    public const float MaxWristWidthCm = 14f;

    public static IReadOnlyList<PointerAnglePreset> PointerPresets { get; } =
    [
        new("quest_touch", "Quest Touch / Rift S (-35°)", -35f),
        new("pico4", "Pico 4 / Neo 3 (-35°)", -35f),
        new("valve_index", "Valve Index (-20°)", -20f),
        new("vive_wand", "HTC Vive Wand (-10°)", -10f),
        new("none", "補正なし / Raw (0°)", 0f),
        new("custom", "カスタム（スライダー調整）", -25f),
    ];

    public static IReadOnlyList<ShortcutPreset> ShortcutPresets { get; } =
    [
        new("left_x_double", "左 X (Quest) 2回押し"),
        new("right_a_double", "右 A (Quest) 2回押し"),
        new("left_y_double", "左 Y (Quest) / B (Index) / Menu 2回押し"),
        new("right_b_double", "右 B (Quest/Index) / Menu 2回押し"),
        new("left_grip_x", "左グリップ + 左 X (Quest) 同時押し"),
        new("left_grip_y", "左グリップ + 左 Y (Quest) / B (Index) 同時押し"),
        new("left_x_hold", "左 X (Quest) 長押し (0.5秒)"),
        new("none", "無効"),
    ];

    public static IReadOnlyList<WristPlacementPreset> WristPresets { get; } =
    [
        new("inner_wrist", "手首の内側（手のひら側）", 4.5f, -1.5f, 7.5f, -15f, 75f, 0f),
        new("back_wrist", "手の甲側（腕時計の位置）", 0.0f, 4.5f, 7.5f, -75f, 0f, 0f),
        new("above_controller", "コントローラーの上側", 0.0f, 7.5f, 1.0f, -30f, 0f, 0f),
        new("custom", "カスタム（スライダー調整）", 4.5f, -1.5f, 7.5f, -15f, 75f, 0f),
    ];

    // Pointer calibration
    public string PointerPresetId { get; set; } = "valve_index";
    public float PointerPitchDegrees { get; set; } = -20f;

    // Panel visibility & placement
    public bool WorldOverlayVisible { get; set; } = true;
    public float PanelWidthMeters { get; set; } = 0.88f;
    public float PanelDistanceMeters { get; set; } = 1.10f;

    // Controller shortcut (Method A)
    public string ControllerToggleShortcut { get; set; } = "left_x_double";

    // Wrist mini toggle button
    public bool WristButtonEnabled { get; set; } = true;
    public string WristHand { get; set; } = "left"; // "left" or "right"
    public bool WristLookAtOnly { get; set; } = true;
    public string WristPlacementPresetId { get; set; } = "inner_wrist";
    public float WristOffsetXCm { get; set; } = 4.5f;
    public float WristOffsetYCm { get; set; } = -1.5f;
    public float WristOffsetZCm { get; set; } = 7.5f;
    public float WristPitchDeg { get; set; } = -15f;
    public float WristYawDeg { get; set; } = 75f;
    public float WristRollDeg { get; set; } = 0f;
    public float WristWidthCm { get; set; } = 9.0f;

    public static string DefaultFilePath =>
        Path.Combine(AppContext.BaseDirectory, "overlay_settings.json");

    public static OverlaySettings Load(string? path = null)
    {
        string target = path ?? DefaultFilePath;
        try
        {
            if (File.Exists(target))
            {
                string json = File.ReadAllText(target);
                var loaded = JsonSerializer.Deserialize<OverlaySettings>(json);
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to defaults when settings file is unreadable
        }

        var defaults = new OverlaySettings();
        defaults.Normalize();
        return defaults;
    }

    public void Normalize()
    {
        PointerPitchDegrees = Math.Clamp(PointerPitchDegrees, MinPitchDegrees, MaxPitchDegrees);
        if (PointerPresets.All(p => p.Id != PointerPresetId))
        {
            PointerPresetId = "custom";
        }

        PanelWidthMeters = Math.Clamp(PanelWidthMeters, MinPanelWidthMeters, MaxPanelWidthMeters);
        PanelDistanceMeters = Math.Clamp(PanelDistanceMeters, MinPanelDistanceMeters, MaxPanelDistanceMeters);

        // Migrate legacy shortcut IDs if present
        ControllerToggleShortcut = ControllerToggleShortcut switch
        {
            "left_b_double" => "left_y_double",
            "left_grip_b" => "left_grip_y",
            "left_b_hold" => "left_x_hold",
            _ => ControllerToggleShortcut,
        };
        if (ShortcutPresets.All(s => s.Id != ControllerToggleShortcut))
        {
            ControllerToggleShortcut = "left_x_double";
        }

        if (!string.Equals(WristHand, "left", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(WristHand, "right", StringComparison.OrdinalIgnoreCase))
        {
            WristHand = "left";
        }
        else
        {
            WristHand = WristHand.ToLowerInvariant();
        }

        if (WristPresets.All(w => w.Id != WristPlacementPresetId))
        {
            WristPlacementPresetId = "custom";
        }

        WristOffsetXCm = Math.Clamp(WristOffsetXCm, MinWristOffsetCm, MaxWristOffsetCm);
        WristOffsetYCm = Math.Clamp(WristOffsetYCm, MinWristOffsetCm, MaxWristOffsetCm);
        WristOffsetZCm = Math.Clamp(WristOffsetZCm, MinWristOffsetCm, MaxWristOffsetCm);
        WristPitchDeg = Math.Clamp(WristPitchDeg, MinWristAngleDeg, MaxWristAngleDeg);
        WristYawDeg = Math.Clamp(WristYawDeg, MinWristAngleDeg, MaxWristAngleDeg);
        WristRollDeg = Math.Clamp(WristRollDeg, MinWristAngleDeg, MaxWristAngleDeg);
        WristWidthCm = Math.Clamp(WristWidthCm, MinWristWidthCm, MaxWristWidthCm);
    }

    public void ApplyWristPreset(string presetId)
    {
        var preset = WristPresets.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset == null)
        {
            return;
        }
        WristPlacementPresetId = preset.Id;
        if (!string.Equals(preset.Id, "custom", StringComparison.OrdinalIgnoreCase))
        {
            WristOffsetXCm = preset.OffsetXCm;
            WristOffsetYCm = preset.OffsetYCm;
            WristOffsetZCm = preset.OffsetZCm;
            WristPitchDeg = preset.PitchDeg;
            WristYawDeg = preset.YawDeg;
            WristRollDeg = preset.RollDeg;
        }
    }

    public void ResetWristDefaults()
    {
        WristButtonEnabled = true;
        WristHand = "left";
        WristLookAtOnly = true;
        WristWidthCm = 9.0f;
        ApplyWristPreset("inner_wrist");
    }

    public void Save(string? path = null)
    {
        string target = path ?? DefaultFilePath;
        try
        {
            Normalize();
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(target, json);
        }
        catch
        {
            // Ignore persistence errors in read-only environments
        }
    }
}
