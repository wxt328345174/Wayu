using Screen = System.Windows.Forms.Screen;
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
}

internal interface ICaptureFeed : IDisposable
{
    SKBitmap? Read();
}

internal sealed class CaptureUnavailableException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    // Diagnostic reasons are selected from fixed tokens, not exception text.
    internal string DiagnosticReason { get; } = reason switch
    {
        "unsupported" or "initialize_failed" or "target_missing" or "target_closed" or
        "size_changed" or "frame_failed" or "cursor_disable_failed" or "no_first_frame" => reason,
        _ => "error"
    };
}
