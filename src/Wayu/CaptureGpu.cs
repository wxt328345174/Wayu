using SkiaSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Wayu;

// Owns one device/context and one CPU-readable texture exactly the size of the selected
// rectangle. The captured desktop frame stays on the GPU until only the ROI is copied out.
internal sealed class CaptureGpu : IDisposable
{
    static readonly FeatureLevel[] Levels =
        [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
    readonly ID3D11Device device;
    readonly ID3D11DeviceContext context;
    ID3D11Texture2D? staging;
    bool disposed;
    internal int LastReadPitch { get; private set; }

    internal ID3D11Device D3DDevice
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return device;
        }
    }

    CaptureGpu(ID3D11Device device, ID3D11DeviceContext context) => (this.device, this.context) = (device, context);

    internal static CaptureGpu Create(bool useWarp = false)
    {
        D3D11.D3D11CreateDevice(nint.Zero, useWarp ? DriverType.Warp : DriverType.Hardware,
            DeviceCreationFlags.BgraSupport, Levels, out var device, out var context).CheckError();
        return Wrap(device, context);
    }

    internal static CaptureGpu Create(IDXGIAdapter adapter)
    {
        // Passing an explicit adapter requires DriverType.Unknown; otherwise D3D11CreateDevice returns E_INVALIDARG.
        D3D11.D3D11CreateDevice(adapter.NativePointer, DriverType.Unknown,
            DeviceCreationFlags.BgraSupport, Levels, out var device, out var context).CheckError();
        return Wrap(device, context);
    }

    static CaptureGpu Wrap(ID3D11Device device, ID3D11DeviceContext context)
    {
        try
        {
            using var multi = context.QueryInterfaceOrNull<ID3D11Multithread>();
            multi?.SetMultithreadProtected(true);
            return new(device, context);
        }
        catch
        {
            context.Dispose();
            device.Dispose();
            throw;
        }
    }

    internal bool IsDeviceRemoved => device.DeviceRemovedReason.Failure;

    internal IDXGIDevice DxgiDevice()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return device.QueryInterface<IDXGIDevice>();
    }

    internal unsafe SKBitmap Read(ID3D11Texture2D source, Region box)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var description = source.Description;
        if (!box.Within(checked((int)description.Width), checked((int)description.Height)) ||
            description.SampleDescription.Count != 1)
            throw new ArgumentOutOfRangeException(nameof(box), "The region must lie wholly inside a non-MSAA frame.");

        var format = description.Format;
        bool scRgb = format == Format.R16G16B16A16_Float;
        if (!scRgb && format is not (Format.B8G8R8A8_UNorm or Format.B8G8R8A8_UNorm_SRgb))
            throw new NotSupportedException("Unsupported capture color format.");

        if (staging == null || staging.Description is var d &&
            (d.Width != box.Width || d.Height != box.Height || d.Format != format))
        {
            var target = device.CreateTexture2D(new Texture2DDescription(format, (uint)box.Width, (uint)box.Height,
                arraySize: 1, mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read));
            staging?.Dispose();
            staging = target;
        }
        int rowBytes = checked(box.Width * (scRgb ? 8 : 4));
        var region = new Box(box.X, box.Y, 0, box.Right, box.Bottom, 1);
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, source, 0, region);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int stride = LastReadPitch = checked((int)mapped.RowPitch);
            if (stride < rowBytes || mapped.DataPointer == 0)
                throw new InvalidOperationException("Invalid staging texture pitch.");
            var image = new SKBitmap(box.Width, box.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            try
            {
                nint output = image.GetPixels();
                if (output == 0) throw new OutOfMemoryException();
                int destinationStride = image.RowBytes;
                for (int y = 0; y < box.Height; y++)
                {
                    var input = new ReadOnlySpan<byte>((byte*)mapped.DataPointer + y * stride, rowBytes);
                    var destination = new Span<byte>((byte*)output + y * destinationStride, box.Width * 4);
                    if (scRgb) ConvertScRgb(input, destination);
                    else
                    {
                        input.CopyTo(destination);
                        // Display capture alpha is not meaningful to OCR.
                        for (int i = 3; i < destination.Length; i += 4) destination[i] = 255;
                    }
                }
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    static void ConvertScRgb(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(input);
        for (int i = 0; i < output.Length; i += 4)
        {
            float r = ValidLinear(texels[i]), g = ValidLinear(texels[i + 1]), b = ValidLinear(texels[i + 2]);
            // Keep hue ratios when highlights exceed the SDR range. For in-range colors
            // this is purely the linear scRGB → sRGB transfer, not a second gamma pass.
            float peak = MathF.Max(1f, MathF.Max(r, MathF.Max(g, b)));
            output[i] = EncodeSrgb(b / peak);
            output[i + 1] = EncodeSrgb(g / peak);
            output[i + 2] = EncodeSrgb(r / peak);
            output[i + 3] = 255;
        }
    }

    static float ValidLinear(Half value)
    {
        float x = (float)value;
        return float.IsFinite(x) ? MathF.Max(0, x) : 0;
    }

    static byte EncodeSrgb(float linear) => (byte)Math.Clamp(MathF.Round(255f *
        (linear <= .0031308f ? 12.92f * linear : 1.055f * MathF.Pow(linear, 1f / 2.4f) - .055f)), 0, 255);

    // Test fixtures use this same device without desktop capture.
    internal ID3D11Texture2D CreateTestTexture<T>(T[] data, Format format, int width, int height) where T : unmanaged =>
        device.CreateTexture2D(data, format, (uint)width, (uint)height, 1, 1, BindFlags.None,
            ResourceOptionFlags.None, ResourceUsage.Default, CpuAccessFlags.None);

    internal (uint Width, uint Height)? StagingSize =>
        staging == null ? null : (staging.Description.Width, staging.Description.Height);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        staging?.Dispose();
        context.Dispose();
        device.Dispose();
    }
}
