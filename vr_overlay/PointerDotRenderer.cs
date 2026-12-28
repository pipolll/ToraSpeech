using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ToraSpeechOverlay;

public sealed class PointerDotRenderer : IDisposable
{
    public const int Size = 64;

    public Bitmap Canvas { get; }

    public PointerDotRenderer(Color coreColor)
    {
        Canvas = new Bitmap(Size, Size, PixelFormat.Format32bppPArgb);
        Render(coreColor);
    }

    private void Render(Color coreColor)
    {
        using var g = Graphics.FromImage(Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        float center = Size * 0.5f;

        // Soft outer halo
        using (var haloPath = new GraphicsPath())
        {
            haloPath.AddEllipse(2f, 2f, Size - 4f, Size - 4f);
            using var haloBrush = new PathGradientBrush(haloPath)
            {
                CenterPoint = new PointF(center, center),
                CenterColor = Color.FromArgb(150, coreColor),
                SurroundColors = [Color.FromArgb(0, coreColor)],
            };
            g.FillPath(haloBrush, haloPath);
        }

        // Crisp colored disc
        const float coreR = 14f;
        using (var fill = new SolidBrush(Color.FromArgb(245, coreColor)))
        {
            g.FillEllipse(fill, center - coreR, center - coreR, coreR * 2f, coreR * 2f);
        }

        // Bright inner highlight + white rim for clear visibility over both dark and light keys
        using (var rim = new Pen(Color.FromArgb(250, 255, 255, 255), 3f))
        {
            g.DrawEllipse(rim, center - coreR, center - coreR, coreR * 2f, coreR * 2f);
        }

        const float innerR = 5.5f;
        using (var inner = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
        {
            g.FillEllipse(inner, center - innerR, center - innerR, innerR * 2f, innerR * 2f);
        }
    }

    public void Dispose()
    {
        Canvas.Dispose();
    }
}
