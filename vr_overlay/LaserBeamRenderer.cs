using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ToraSpeechOverlay;

public sealed class LaserBeamRenderer : IDisposable
{
    // Square 1:1 texture so SetOverlayWidthInMeters(length) sets exact beam length
    // without any non-uniform matrix scaling in OpenVR.
    public const int Width = 256;
    public const int Height = 256;

    public Bitmap Canvas { get; }

    public LaserBeamRenderer(Color coreGlowColor)
    {
        Canvas = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        RenderBeam(coreGlowColor);
    }

    private void RenderBeam(Color glowColor)
    {
        using var g = Graphics.FromImage(Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Draw a slim centered vertical beam strip (~6px wide inside 256px square => ~0.6%..2.3% width)
        const int stripHalfWidth = 5;
        int stripX = (Width / 2) - stripHalfWidth;
        int stripW = stripHalfWidth * 2;
        var stripRect = new Rectangle(stripX, 0, stripW, Height);

        using (var glowBrush = new LinearGradientBrush(
            new Point(stripX, 0),
            new Point(stripX + stripW, 0),
            Color.Transparent,
            Color.Transparent))
        {
            glowBrush.InterpolationColors = new ColorBlend
            {
                Positions = [0.0f, 0.25f, 0.45f, 0.50f, 0.55f, 0.75f, 1.0f],
                Colors =
                [
                    Color.FromArgb(0, glowColor),
                    Color.FromArgb(110, glowColor),
                    Color.FromArgb(235, glowColor),
                    Color.FromArgb(255, 255, 255, 255),
                    Color.FromArgb(235, glowColor),
                    Color.FromArgb(110, glowColor),
                    Color.FromArgb(0, glowColor),
                ],
            };
            g.FillRectangle(glowBrush, stripRect);
        }

        // Gentle fade near the controller origin (bottom edge of texture)
        for (int y = Height - 28; y < Height; y++)
        {
            float t = (float)(Height - y) / 28f;
            for (int x = stripX; x < stripX + stripW; x++)
            {
                Color c = Canvas.GetPixel(x, y);
                int a = (int)(c.A * t);
                Canvas.SetPixel(x, y, Color.FromArgb(a, c.R, c.G, c.B));
            }
        }
    }

    public void Dispose()
    {
        Canvas.Dispose();
    }
}
