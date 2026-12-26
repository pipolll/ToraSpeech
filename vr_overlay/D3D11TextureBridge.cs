using System.Drawing;
using System.Drawing.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ToraSpeechOverlay;

public sealed class D3D11TextureBridge : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Texture2D _texture;

    public int Width { get; }
    public int Height { get; }
    public IntPtr TexturePointer => _texture.NativePointer;

    public D3D11TextureBridge(int width, int height)
    {
        Width = width;
        Height = height;

        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        var result = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out _device!,
            out _,
            out _context!);

        result.CheckError();

        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };

        _texture = _device.CreateTexture2D(desc);
    }

    public void UploadBitmap(Bitmap bitmap)
    {
        if (bitmap.Width != Width || bitmap.Height != Height)
        {
            throw new ArgumentException($"Bitmap size ({bitmap.Width}x{bitmap.Height}) does not match texture size ({Width}x{Height}).");
        }

        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            _context.UpdateSubresource(_texture, 0, null, data.Scan0, (uint)data.Stride, 0);
            _context.Flush();
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        _texture.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
