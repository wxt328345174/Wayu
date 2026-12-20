using SkiaSharp;
using Vortice.DXGI;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class CaptureGpuTests(ITestOutputHelper output)
{
    static uint Sample(int x, int y) => ((uint)((13 * x + 7 * y) % 251) << 16) |
        ((uint)((x + 19 * y) % 251) << 8) | (uint)((31 * x + y) % 251);

    [Theory]
    [InlineData(2560, 1440, 54, 1063, 556, 310, 0, 0)]
    [InlineData(1920, 1080, 1911, 1071, 9, 9, -1920, -110)]
    [InlineData(41, 43, 3, 7, 31, 33, -191, 0)]
    public void RealD3D11CopiesOnlyTheRegionAndPreservesBgraStride(int width, int height,
        int x, int y, int w, int h, int originX, int originY)
    {
        var screen = new CaptureScreen("synthetic", originX, originY, width, height);
        var options = new Options();
        if (originX != 0 || originY != 0) options.Apply(new(x, y, w, h), width, height, screen.Device);
        var area = Assert.IsType<Region>(screen.Resolve(options));
        Assert.Equal(new Region(x, y, w, h), area);

        bool warp = false;
        CaptureGpu open;
        try { open = CaptureGpu.Create(); }
        catch (SharpGen.Runtime.SharpGenException) { warp = true; open = CaptureGpu.Create(useWarp: true); }
        using var gpu = open;
        using var dxgi = gpu.DxgiDevice();
        Assert.NotEqual(nint.Zero, dxgi.NativePointer);
        var data = new uint[width * height];
        for (int row = 0; row < height; row++)
            for (int col = 0; col < width; col++)
                data[row * width + col] = row >= y && row < y + h && col >= x && col < x + w ?
                    Sample(col, row) : 0x00ff_ffff; // explicit sentinel outside the CPU-readable region
        using var source = gpu.CreateTestTexture(data, Format.B8G8R8A8_UNorm, width, height);

        var time = System.Diagnostics.Stopwatch.StartNew();
        using var pixels = gpu.Read(source, area);
        output.WriteLine($"source={width}x{height}; roi={w}x{h}; driver={(warp ? "WARP" : "hardware")}; " +
            $"pitch={gpu.LastReadPitch}; rgbaBytes={pixels.ByteCount}; elapsedMs={time.Elapsed.TotalMilliseconds:F2}");
        Assert.Equal((w, h, SKColorType.Bgra8888, SKAlphaType.Opaque),
            (pixels.Width, pixels.Height, pixels.ColorType, pixels.AlphaType));
        Assert.Equal(((uint)w, (uint)h), gpu.StagingSize!.Value);
        Assert.True(gpu.LastReadPitch >= w * 4);
        Assert.Equal(checked(w * h * 4), pixels.ByteCount);
        var actual = pixels.Pixels;
        for (int py = 0; py < h; py++)
            for (int px = 0; px < w; px++)
                Assert.Equal(0xff00_0000u | Sample(x + px, y + py), (uint)actual[py * w + px]);

        using var again = gpu.Read(source, area);
        Assert.Equal(actual, again.Pixels);
        using var smaller = gpu.Read(source, new Region(x, y, 1, 1));
        Assert.Equal((1u, 1u), gpu.StagingSize!.Value);
        Assert.Equal(0xff00_0000u | Sample(x, y), (uint)smaller.GetPixel(0, 0));
    }

    [Theory]
    [InlineData(-1, 0, 1, 1)]
    [InlineData(0, -1, 1, 1)]
    [InlineData(0, 0, 0, 1)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(5, 6, 2, 1)]
    [InlineData(0, 6, 1, 2)]
    public void InvalidRectanglesNeverAllocateReadback(int x, int y, int w, int h)
    {
        using var gpu = CaptureGpu.Create(useWarp: true);
        using var source = gpu.CreateTestTexture(new uint[6 * 7], Format.B8G8R8A8_UNorm, 6, 7);
        Assert.Throws<ArgumentOutOfRangeException>(() => gpu.Read(source, new(x, y, w, h)));
        Assert.Null(gpu.StagingSize);
    }

    [Fact]
    public void RealD3D11ConvertsOnlySelectedScRgbPixelsToOpaqueSrgb()
    {
        using var gpu = CaptureGpu.Create(useWarp: true);
        Half[] rgba =
        [
            (Half)0, (Half)0, (Half)1, (Half)1, // outside requested ROI
            (Half)1, (Half).214f, (Half)0, (Half)0,
            (Half)2, (Half)1, (Half)0, (Half).25f,
            (Half)0, (Half)0, (Half)1, (Half)1,
            (Half)(-1f), (Half).5f, Half.NaN, (Half)1,
            (Half)0, (Half)0, (Half)0, (Half)0
        ];
        using var source = gpu.CreateTestTexture(rgba, Format.R16G16B16A16_Float, 3, 2);
        using var bitmap = gpu.Read(source, new(1, 0, 2, 2));
        Assert.Equal(new SKColor(255, 127, 0), bitmap.GetPixel(0, 0));
        Assert.Equal(new SKColor(255, 188, 0), bitmap.GetPixel(1, 0));
        Assert.Equal(new SKColor(0, 188, 0), bitmap.GetPixel(0, 1));
        Assert.Equal(SKColors.Black, bitmap.GetPixel(1, 1));
        Assert.Equal((2u, 2u), gpu.StagingSize!.Value);
    }
}
