using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace ToraSpeechOverlay;

public sealed class WristButtonRenderer : IDisposable
{
    public const int Width = 280;
    public const int Height = 136;

    public Bitmap Canvas { get; }

    private readonly Font _titleFont;
    private readonly Font _actionFont;

    private bool _lastPanelVisible;
    private bool _lastHovered;
    private bool _lastPressed;
    private bool _renderedOnce;

    public WristButtonRenderer()
    {
        Canvas = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        string fontFamily = ResolveFontFamily();
        _titleFont = new Font(fontFamily, 22f, FontStyle.Bold, GraphicsUnit.Pixel);
        _actionFont = new Font(fontFamily, 28f, FontStyle.Bold, GraphicsUnit.Pixel);
    }

    private static string ResolveFontFamily()
    {
        string[] candidates = ["Yu Gothic UI", "Meiryo UI", "Meiryo", "Segoe UI"];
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

    public bool RenderIfChanged(bool panelVisible, bool hovered, bool pressed)
    {
        if (_renderedOnce &&
            _lastPanelVisible == panelVisible &&
            _lastHovered == hovered &&
            _lastPressed == pressed)
        {
            return false;
        }

        _lastPanelVisible = panelVisible;
        _lastHovered = hovered;
        _lastPressed = pressed;
        _renderedOnce = true;

        Render(panelVisible, hovered, pressed);
        return true;
    }

    public void Render(bool panelVisible, bool hovered, bool pressed)
    {
        using var g = Graphics.FromImage(Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        Color baseFill = panelVisible
            ? Color.FromArgb(242, 30, 58, 95)
            : Color.FromArgb(242, 22, 101, 52);

        if (pressed)
        {
            baseFill = AdjustBrightness(baseFill, 0.78f);
        }
        else if (hovered)
        {
            baseFill = AdjustBrightness(baseFill, 1.24f);
        }

        Color borderColor = pressed
            ? Color.White
            : hovered
                ? Color.FromArgb(255, 226, 232, 240)
                : panelVisible
                    ? Color.FromArgb(255, 96, 165, 250)
                    : Color.FromArgb(255, 74, 222, 128);

        var rect = new RectangleF(6f, 6f, Width - 12f, Height - 12f);
        using var path = CreateRoundedRect(rect, 24f);
        using var fillBrush = new SolidBrush(baseFill);
        using var borderPen = new Pen(borderColor, hovered || pressed ? 5f : 3.5f);
        g.FillPath(fillBrush, path);
        g.DrawPath(borderPen, path);

        var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };

        using var subBrush = new SolidBrush(Color.FromArgb(230, 226, 232, 240));
        using var mainBrush = new SolidBrush(Color.White);

        g.DrawString("ToraSpeech", _titleFont, subBrush, new RectangleF(rect.X, rect.Y + 14f, rect.Width, 34f), sf);
        g.DrawString(
            panelVisible ? "キーボード 閉じる" : "キーボード 開く",
            _actionFont,
            mainBrush,
            new RectangleF(rect.X, rect.Y + 52f, rect.Width, 54f),
            sf);
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color AdjustBrightness(Color color, float factor)
    {
        return Color.FromArgb(
            color.A,
            Math.Clamp((int)(color.R * factor), 0, 255),
            Math.Clamp((int)(color.G * factor), 0, 255),
            Math.Clamp((int)(color.B * factor), 0, 255));
    }

    public void Dispose()
    {
        _titleFont.Dispose();
        _actionFont.Dispose();
        Canvas.Dispose();
    }
}
