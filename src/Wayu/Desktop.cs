using System.ComponentModel;
using Screen = System.Windows.Forms.Screen;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Wayu;

internal sealed record CaptureScreen(string Device, int X, int Y, int Width, int Height)
{
    internal static CaptureScreen? Find(string device)
    {
        var screen = string.IsNullOrEmpty(device) ? Screen.PrimaryScreen :
            Screen.AllScreens.FirstOrDefault(s => string.Equals(s.DeviceName, device, StringComparison.OrdinalIgnoreCase));
        if (screen == null) return null;
        var b = screen.Bounds;
        return new(screen.DeviceName, b.X, b.Y, b.Width, b.Height);
    }

    internal Region? Resolve(Options options)
    {
        if (!string.IsNullOrEmpty(options.ChatDisplay) &&
            !string.Equals(options.ChatDisplay, Device, StringComparison.OrdinalIgnoreCase)) return null;
        if (!options.SizeMatches(Width, Height)) return null;
        var box = options.ChatArea(Width, Height);
        return box.Within(Width, Height) ? box : null;
    }

    [DllImport("user32")] static extern nint GetDC(nint hwnd);
    [DllImport("user32")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int left, int top, uint operation);
    [DllImport("gdi32")] static extern int GetDIBits(nint dc, nint bmp, int start, int lines, nint buffer, ref BitmapInfo info, uint usage);
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int Size, Width, Height;
        public ushort Planes, Depth;
        public int Compression, Length, X, Y, Used, Important;
    }

    public SKBitmap Copy(Region box)
    {
        if (!box.Within(Width, Height)) throw new InvalidOperationException();
        var dc = GetDC(0);
        nint target = CreateCompatibleDC(dc), bmp = CreateCompatibleBitmap(dc, box.Width, box.Height);
        try
        {
            if (dc == 0 || target == 0 || bmp == 0) throw new Win32Exception();
            var original = SelectObject(target, bmp);
            bool ok = BitBlt(target, 0, 0, box.Width, box.Height, dc, X + box.X, Y + box.Y, 0x00CC0020);
            SelectObject(target, original);
            if (!ok) throw new Win32Exception();
            var frame = new SKBitmap(box.Width, box.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var info = new BitmapInfo { Size = 40, Width = box.Width, Height = -box.Height, Planes = 1, Depth = 32 };
            if (GetDIBits(target, bmp, 0, box.Height, frame.GetPixels(), ref info, 0) == box.Height) return frame;
            frame.Dispose();
            throw new Win32Exception();
        }
        finally { DeleteObject(bmp); DeleteDC(target); ReleaseDC(0, dc); }
    }
}
