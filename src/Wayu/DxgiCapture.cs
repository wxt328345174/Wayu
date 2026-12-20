using System.Runtime.InteropServices;
using SharpGen.Runtime;
using SkiaSharp;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ResultCode = Vortice.DXGI.ResultCode;

namespace Wayu;

// Unified Windows 10/11 capture via DXGI Desktop Duplication: no system border
// and the hardware pointer is reported separately instead of baked into frames.
internal sealed class DxgiCapture : ICaptureFeed
{
    internal static readonly Format[] PreferredFormats = [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm];
    private readonly CaptureScreen screen;
    private readonly Region box;
    private readonly nint monitor;
    private CaptureGpu? gpu;
    private IDXGIOutputDuplication? duplication;
    private bool hasFrame;
    private bool disposed;

    internal static T CreateDuplicationWithFallback<T>(Func<T?> createExtended, Func<T> createLegacy) where T : class
    {
        try
        {
            var extended = createExtended();
            if (extended != null) return extended;
        }
        catch (Exception) { /* Fall back to IDXGIOutput1.DuplicateOutput. */ }
        return createLegacy();
    }

    internal static bool HasDesktopImageUpdate(OutduplFrameInfo info) =>
        info.LastPresentTime != 0 || info.AccumulatedFrames > 0;

    internal static string? ClassifyAcquireResult(Result result)
    {
        if (result.Success) return null;
        if (result == ResultCode.WaitTimeout) return "timeout";
        if (result == ResultCode.AccessLost || result == ResultCode.SessionDisconnected) return "access_lost";
        if (result == ResultCode.DeviceRemoved || result == ResultCode.DeviceReset || result == ResultCode.DeviceHung)
            return "device_lost";
        return "frame_failed";
    }

    internal DxgiCapture(CaptureScreen screen, Region box)
    {
        this.screen = screen;
        this.box = box;
        try
        {
            monitor = FindMonitor(screen);
            if (!box.Within(screen.Width, screen.Height))
                throw new CaptureUnavailableException("size_changed");

            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            var (adapter, output, rotation) = FindOutput(factory, screen);
            using (adapter)
            using (output)
            {
                if (rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                    throw new CaptureUnavailableException("unsupported");

                gpu = CaptureGpu.Create(adapter);
                var device = gpu.D3DDevice;
                duplication = CreateDuplicationWithFallback(
                    () =>
                    {
                        using var output5 = output.QueryInterfaceOrNull<IDXGIOutput5>();
                        return output5?.DuplicateOutput1(device, PreferredFormats);
                    },
                    () =>
                    {
                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        return output1.DuplicateOutput(device);
                    });

                var mode = duplication.Description.ModeDescription;
                if (mode.Width != screen.Width || mode.Height != screen.Height)
                    throw new CaptureUnavailableException("size_changed");
            }
        }
        catch (Exception ex)
        {
            Dispose();
            if (ex is CaptureUnavailableException) throw;
            if (ex is SharpGenException sg)
            {
                var result = sg.ResultCode;
                if (result == ResultCode.Unsupported) throw new CaptureUnavailableException("unsupported", ex);
                if (result == ResultCode.AccessLost || result == ResultCode.SessionDisconnected)
                    throw new CaptureUnavailableException("access_lost", ex);
            }
            throw new CaptureUnavailableException("initialize_failed", ex);
        }
    }

    public SKBitmap? Read()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!MatchesMonitor(monitor, screen))
            throw new CaptureUnavailableException("size_changed");

        uint timeout = hasFrame ? 0u : 50u;
        IDXGIResource? resource = null;
        bool acquired = false;
        try
        {
            var hr = duplication!.AcquireNextFrame(timeout, out var info, out resource);
            var reason = ClassifyAcquireResult(hr);
            if (reason != null)
            {
                if (reason == "timeout")
                {
                    if (gpu!.IsDeviceRemoved) throw new CaptureUnavailableException("device_lost");
                    return null;
                }
                throw new CaptureUnavailableException(reason);
            }
            acquired = true;

            if (!HasDesktopImageUpdate(info))
                return null; // Pointer-only update; hardware cursor is intentionally excluded.

            using var texture = resource!.QueryInterface<ID3D11Texture2D>();
            var desc = texture.Description;
            if (desc.Width != screen.Width || desc.Height != screen.Height)
                throw new CaptureUnavailableException("size_changed");

            var result = gpu!.Read(texture, box);
            hasFrame = true;
            return result;
        }
        catch (Exception ex) when (ex is not CaptureUnavailableException)
        {
            throw new CaptureUnavailableException("frame_failed", ex);
        }
        finally
        {
            resource?.Dispose();
            if (acquired)
            {
                try { duplication?.ReleaseFrame(); }
                catch (Exception) { /* Next acquire or disposal will tear down the session. */ }
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { duplication?.Dispose(); }
        finally { gpu?.Dispose(); }
    }

    private static (IDXGIAdapter1 Adapter, IDXGIOutput Output, ModeRotation Rotation) FindOutput(
        IDXGIFactory1 factory, CaptureScreen screen)
    {
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            bool keepAdapter = false;
            try
            {
                for (uint j = 0; adapter.EnumOutputs(j, out var output).Success; j++)
                {
                    bool keepOutput = false;
                    try
                    {
                        var desc = output.Description;
                        var coords = desc.DesktopCoordinates;
                        if (desc.AttachedToDesktop &&
                            string.Equals(desc.DeviceName.TrimEnd('\0'), screen.Device, StringComparison.OrdinalIgnoreCase) &&
                            coords.Left == screen.X && coords.Top == screen.Y &&
                            coords.Right - coords.Left == screen.Width &&
                            coords.Bottom - coords.Top == screen.Height)
                        {
                            keepAdapter = true;
                            keepOutput = true;
                            return (adapter, output, desc.Rotation);
                        }
                    }
                    finally
                    {
                        if (!keepOutput) output.Dispose();
                    }
                }
            }
            finally
            {
                if (!keepAdapter) adapter.Dispose();
            }
        }
        throw new CaptureUnavailableException("target_missing");
    }

    private static nint FindMonitor(CaptureScreen screen)
    {
        var monitor = MonitorFromPoint(new(screen.X, screen.Y), 0); // MONITOR_DEFAULTTONULL
        return MatchesMonitor(monitor, screen) ? monitor : throw new CaptureUnavailableException("target_missing");
    }

    private static bool MatchesMonitor(nint monitor, CaptureScreen screen)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        return monitor != 0 && GetMonitorInfo(monitor, ref info) &&
            string.Equals(info.Device, screen.Device, StringComparison.OrdinalIgnoreCase) &&
            info.Bounds.Left == screen.X && info.Bounds.Top == screen.Y &&
            info.Bounds.Right - info.Bounds.Left == screen.Width &&
            info.Bounds.Bottom - info.Bounds.Top == screen.Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Bounds, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Device;
    }
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}
