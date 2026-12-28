using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace ToraSpeechOverlay;

public sealed class OverlayPanelRenderer : IDisposable
{
    public Bitmap Canvas { get; }

    private readonly Font _sysLabelFont;
    private readonly Font _brandFont;
    private readonly Font _inputFont;
    private readonly Font _inputHintFont;
    private readonly Font _actionFont;
    private readonly Font _tabFont;
    private readonly Font _keyFont;
    private readonly Font _keyModFont;
    private readonly Font _presetFont;
    private readonly Font _presetSubFont;
    private readonly Font _footerFont;

    public OverlayPanelRenderer()
    {
        Canvas = new Bitmap(
            OverlayPanelModel.PanelWidth,
            OverlayPanelModel.PanelHeight,
            PixelFormat.Format32bppPArgb);

        string fontFamily = ResolveJapaneseFontFamily();
        _sysLabelFont = new Font(fontFamily, 21f, FontStyle.Bold, GraphicsUnit.Pixel);
        _brandFont = new Font(fontFamily, 17f, FontStyle.Bold, GraphicsUnit.Pixel);
        _inputFont = new Font(fontFamily, 29f, FontStyle.Regular, GraphicsUnit.Pixel);
        _inputHintFont = new Font(fontFamily, 15f, FontStyle.Regular, GraphicsUnit.Pixel);
        _actionFont = new Font(fontFamily, 21f, FontStyle.Bold, GraphicsUnit.Pixel);
        _tabFont = new Font(fontFamily, 20f, FontStyle.Bold, GraphicsUnit.Pixel);
        _keyFont = new Font(fontFamily, 28f, FontStyle.Bold, GraphicsUnit.Pixel);
        _keyModFont = new Font(fontFamily, 21f, FontStyle.Bold, GraphicsUnit.Pixel);
        _presetFont = new Font(fontFamily, 22f, FontStyle.Bold, GraphicsUnit.Pixel);
        _presetSubFont = new Font(fontFamily, 14f, FontStyle.Regular, GraphicsUnit.Pixel);
        _footerFont = new Font(fontFamily, 16f, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    private static string ResolveJapaneseFontFamily()
    {
        string[] candidates = ["Yu Gothic UI", "Meiryo UI", "Meiryo", "MS UI Gothic", "Segoe UI"];
        using var installed = new InstalledFontCollection();
        var names = new HashSet<string>(installed.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (names.Contains(candidate))
            {
                return candidate;
            }
        }
        return FontFamily.GenericSansSerif.Name;
    }

    public bool RenderIfDirty(OverlayPanelModel model)
    {
        if (!model.IsDirty)
        {
            return false;
        }

        Render(model);
        model.MarkClean();
        return true;
    }

    public void Render(OverlayPanelModel model)
    {
        using var g = Graphics.FromImage(Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.Low;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        g.Clear(Color.FromArgb(255, 13, 18, 28));

        // Main outer border
        using (var framePath = CreateRoundedRect(new RectangleF(6, 6, Canvas.Width - 12, Canvas.Height - 12), 18f))
        using (var bgBrush = new SolidBrush(Color.FromArgb(255, 18, 25, 38)))
        using (var borderPen = new Pen(Color.FromArgb(255, 51, 65, 85), 2f))
        {
            g.FillPath(bgBrush, framePath);
            g.DrawPath(borderPen, framePath);
        }

        DrawSystemZoneBackground(g);
        DrawInputBox(g, model);
        DrawKeyboardZoneBackground(g);
        DrawButtons(g, model);
        DrawFooter(g, model);
        DrawLaserPointers(g, model);
    }

    private void DrawSystemZoneBackground(Graphics g)
    {
        // Distinct darker top bar visually separating system toggles from the typing zone
        var zoneRect = new RectangleF(16, 16, Canvas.Width - 32, 72);
        using var path = CreateRoundedRect(zoneRect, 14f);
        using var brush = new SolidBrush(Color.FromArgb(255, 11, 16, 26));
        using var pen = new Pen(Color.FromArgb(255, 45, 58, 78), 1.5f);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
    }

    private void DrawInputBox(Graphics g, OverlayPanelModel model)
    {
        var boxRect = new RectangleF(26f, 107f, 874f, 134f);
        using (var path = CreateRoundedRect(boxRect, 14f))
        using (var bgBrush = new SolidBrush(Color.FromArgb(255, 10, 15, 24)))
        using (var borderPen = new Pen(Color.FromArgb(255, 71, 85, 105), 2f))
        {
            g.FillPath(bgBrush, path);
            g.DrawPath(borderPen, path);
        }

        string committed = model.Input.CommittedText;
        string pending = model.Input.PendingRomaji;
        var textRect = new RectangleF(boxRect.X + 18f, boxRect.Y + 14f, boxRect.Width - 36f, boxRect.Height - 40f);

        if (string.IsNullOrEmpty(committed) && string.IsNullOrEmpty(pending))
        {
            using var placeholderBrush = new SolidBrush(Color.FromArgb(255, 100, 116, 139));
            g.DrawString("ここにテキストを入力...", _inputFont, placeholderBrush, textRect);
        }
        else
        {
            string display = committed + pending + "▏";
            using var textBrush = new SolidBrush(Color.FromArgb(255, 248, 250, 252));
            g.DrawString(display, _inputFont, textBrush, textRect);
        }

        string countText = $"{model.Input.TotalLength} / {model.Input.MaxLength}";
        using var countBrush = new SolidBrush(Color.FromArgb(255, 148, 163, 184));
        var countSf = new StringFormat { Alignment = StringAlignment.Far };
        g.DrawString(countText, _inputHintFont, countBrush, new RectangleF(boxRect.Right - 140f, boxRect.Bottom - 26f, 124f, 22f), countSf);
    }

    private void DrawKeyboardZoneBackground(Graphics g)
    {
        var kbRect = new RectangleF(16f, 314f, Canvas.Width - 32f, 408f);
        using var path = CreateRoundedRect(kbRect, 14f);
        using var brush = new SolidBrush(Color.FromArgb(255, 15, 21, 33));
        using var pen = new Pen(Color.FromArgb(255, 38, 49, 68), 1.5f);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
    }

    private void DrawButtons(Graphics g, OverlayPanelModel model)
    {
        var centerSf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };

        foreach (var button in model.Buttons)
        {
            bool hovered = button.IsEnabled && model.IsButtonHovered(button.Id);
            bool pressed = button.IsEnabled && model.IsButtonPressed(button.Id);

            Color baseColor = ResolveBaseColor(button);
            Color fillColor = !button.IsEnabled
                ? Color.FromArgb(140, 30, 41, 59)
                : pressed
                    ? AdjustBrightness(baseColor, 0.78f)
                    : hovered
                        ? AdjustBrightness(baseColor, 1.22f)
                        : baseColor;

            Color borderColor = !button.IsEnabled
                ? Color.FromArgb(80, 71, 85, 105)
                : pressed
                    ? Color.White
                    : hovered
                        ? Color.FromArgb(255, 226, 232, 240)
                        : ResolveIdleBorderColor(button);

            var rect = button.Bounds;
            if (pressed)
            {
                rect = new RectangleF(rect.X + 1.5f, rect.Y + 2f, rect.Width - 3f, rect.Height - 3f);
            }

            float radius = button.Kind switch
            {
                ButtonVisualKind.KeyChar => 10f,
                ButtonVisualKind.KeyModifier => 10f,
                ButtonVisualKind.Tab => 10f,
                _ => 12f,
            };

            using var path = CreateRoundedRect(rect, radius);
            using var fillBrush = new SolidBrush(fillColor);
            using var borderPen = new Pen(borderColor, hovered || pressed ? 3f : 1.5f);
            g.FillPath(fillBrush, path);
            g.DrawPath(borderPen, path);

            Color textColor = button.IsEnabled ? Color.White : Color.FromArgb(255, 100, 116, 139);
            using var textBrush = new SolidBrush(textColor);

            if (button.Kind == ButtonVisualKind.SystemToggle)
            {
                var dotColor = button.IsActive
                    ? Color.FromArgb(255, 187, 247, 208)
                    : Color.FromArgb(255, 148, 163, 184);
                using var dotBrush = new SolidBrush(dotColor);
                g.FillEllipse(dotBrush, rect.X + 18f, rect.Y + (rect.Height - 14f) / 2f, 14f, 14f);
                g.DrawString(
                    button.Label,
                    _sysLabelFont,
                    textBrush,
                    new RectangleF(rect.X + 36f, rect.Y, rect.Width - 44f, rect.Height),
                    centerSf);
            }
            else if (button.Kind == ButtonVisualKind.Preset)
            {
                if (string.IsNullOrEmpty(button.SubLabel))
                {
                    using var presetSf = new StringFormat
                    {
                        Alignment = StringAlignment.Near,
                        LineAlignment = StringAlignment.Center,
                        Trimming = StringTrimming.EllipsisCharacter,
                        FormatFlags = StringFormatFlags.NoWrap,
                    };
                    var titleRect = new RectangleF(rect.X + 20f, rect.Y + 6f, rect.Width - 40f, rect.Height - 12f);
                    g.DrawString(button.Label, _presetFont, textBrush, titleRect, presetSf);
                }
                else
                {
                    var titleRect = new RectangleF(rect.X + 18f, rect.Y + 12f, rect.Width - 36f, 38f);
                    g.DrawString(button.Label, _presetFont, textBrush, titleRect);
                    using var subBrush = new SolidBrush(Color.FromArgb(255, 148, 163, 184));
                    g.DrawString(button.SubLabel, _presetSubFont, subBrush, new PointF(rect.X + 18f, rect.Y + 54f));
                }
            }
            else
            {
                Font font = button.Kind switch
                {
                    ButtonVisualKind.SystemDanger => _sysLabelFont,
                    ButtonVisualKind.DragHandle => _brandFont,
                    ButtonVisualKind.PrimaryAction => _actionFont,
                    ButtonVisualKind.SecondaryAction => _actionFont,
                    ButtonVisualKind.DangerAction => _actionFont,
                    ButtonVisualKind.Tab => _tabFont,
                    ButtonVisualKind.KeyModifier => button.Label.Length <= 2 ? _keyFont : _keyModFont,
                    _ => button.Label.Length <= 2 ? _keyFont : _keyModFont,
                };
                g.DrawString(button.Label, font, textBrush, rect, centerSf);
            }
        }
    }

    private void DrawFooter(Graphics g, OverlayPanelModel model)
    {
        var vrDotColor = model.SteamVrConnected
            ? Color.FromArgb(255, 34, 197, 94)
            : Color.FromArgb(255, 148, 163, 184);

        var appDotColor = model.ToraSpeechConnected
            ? Color.FromArgb(255, 56, 189, 248)
            : Color.FromArgb(255, 148, 163, 184);

        using var vrDotBrush = new SolidBrush(vrDotColor);
        using var appDotBrush = new SolidBrush(appDotColor);
        using var statusBrush = new SolidBrush(Color.FromArgb(255, 148, 163, 184));
        using var logBrush = new SolidBrush(string.IsNullOrWhiteSpace(model.AsrPartialText)
            ? Color.FromArgb(255, 203, 213, 225)
            : Color.FromArgb(255, 125, 211, 252));

        g.FillEllipse(vrDotBrush, 28f, 741f, 12f, 12f);
        g.DrawString(model.SteamVrStatusText, _footerFont, statusBrush, new PointF(46f, 736f));

        string appStatus = model.ToraSpeechConnected
            ? (model.QueueSize > 0
                ? $"ToraSpeech: 接続済み ({model.PlaybackStatusText} / Q:{model.QueueSize})"
                : $"ToraSpeech: 接続済み ({model.PlaybackStatusText})")
            : "ToraSpeech: 未接続";
        g.FillEllipse(appDotBrush, 314f, 741f, 12f, 12f);
        g.DrawString(appStatus, _footerFont, statusBrush, new PointF(332f, 736f));

        string rightText = !string.IsNullOrWhiteSpace(model.AsrPartialText)
            ? $"認識中: {model.AsrPartialText}"
            : model.LatestLog;

        var logSf = new StringFormat { Alignment = StringAlignment.Far };
        g.DrawString(
            rightText,
            _footerFont,
            logBrush,
            new RectangleF(640f, 736f, Canvas.Width - 668f, 28f),
            logSf);
    }

    private static void DrawLaserPointers(Graphics g, OverlayPanelModel model)
    {
        // LeftLaser / RightLaser are rendered as dedicated zero-lag 3D pointer dot overlays.
        // Only DashboardLaser is drawn inside the 2D panel texture.
        if (!model.Pointers.TryGetValue(PointerSource.DashboardLaser, out var state) || !state.Visible)
        {
            return;
        }

        Color color = Color.FromArgb(245, 248, 250, 252);
        float radius = state.IsDown ? 11f : 8f;
        float ringRadius = state.IsDown ? 20f : 14f;

        using var outerPen = new Pen(Color.White, 2f);
        using var ringPen = new Pen(color, 2.5f);
        using var fillBrush = new SolidBrush(color);

        g.DrawEllipse(ringPen, state.Position.X - ringRadius, state.Position.Y - ringRadius, ringRadius * 2f, ringRadius * 2f);
        g.FillEllipse(fillBrush, state.Position.X - radius, state.Position.Y - radius, radius * 2f, radius * 2f);
        g.DrawEllipse(outerPen, state.Position.X - radius, state.Position.Y - radius, radius * 2f, radius * 2f);
    }

    private static Color ResolveBaseColor(OverlayButton button) => button.Kind switch
    {
        ButtonVisualKind.SystemToggle => button.IsActive ? button.ActiveColor : Color.FromArgb(235, 51, 65, 85),
        ButtonVisualKind.SystemDanger => Color.FromArgb(240, 185, 28, 28),
        ButtonVisualKind.DragHandle => button.IsActive ? Color.FromArgb(245, 2, 132, 199) : Color.FromArgb(235, 30, 41, 59),
        ButtonVisualKind.PrimaryAction => Color.FromArgb(245, 22, 163, 74),
        ButtonVisualKind.SecondaryAction => Color.FromArgb(235, 51, 65, 85),
        ButtonVisualKind.DangerAction => Color.FromArgb(235, 153, 27, 27),
        ButtonVisualKind.Tab => button.IsActive ? Color.FromArgb(245, 37, 99, 235) : Color.FromArgb(235, 30, 41, 59),
        ButtonVisualKind.KeyModifier => button.IsActive ? Color.FromArgb(240, 29, 78, 216) : Color.FromArgb(235, 45, 58, 82),
        ButtonVisualKind.Preset => Color.FromArgb(235, 30, 48, 72),
        _ => Color.FromArgb(235, 34, 45, 66),
    };

    private static Color ResolveIdleBorderColor(OverlayButton button) => button.Kind switch
    {
        ButtonVisualKind.Tab when button.IsActive => Color.FromArgb(255, 147, 197, 253),
        ButtonVisualKind.DragHandle when button.IsActive => Color.FromArgb(255, 125, 211, 252),
        ButtonVisualKind.DragHandle => Color.FromArgb(180, 100, 116, 139),
        ButtonVisualKind.PrimaryAction => Color.FromArgb(255, 134, 239, 172),
        ButtonVisualKind.SystemDanger or ButtonVisualKind.DangerAction => Color.FromArgb(255, 252, 165, 165),
        _ => Color.FromArgb(145, 148, 163, 184),
    };

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float diameter = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color AdjustBrightness(Color color, float factor)
    {
        int r = Math.Clamp((int)(color.R * factor), 0, 255);
        int g = Math.Clamp((int)(color.G * factor), 0, 255);
        int b = Math.Clamp((int)(color.B * factor), 0, 255);
        return Color.FromArgb(color.A, r, g, b);
    }

    public void Dispose()
    {
        _sysLabelFont.Dispose();
        _brandFont.Dispose();
        _inputFont.Dispose();
        _inputHintFont.Dispose();
        _actionFont.Dispose();
        _tabFont.Dispose();
        _keyFont.Dispose();
        _keyModFont.Dispose();
        _presetFont.Dispose();
        _presetSubFont.Dispose();
        _footerFont.Dispose();
        Canvas.Dispose();
    }
}
