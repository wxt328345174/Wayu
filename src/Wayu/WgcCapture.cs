using System.Runtime.InteropServices;
using SkiaSharp;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Security.Authorization.AppCapabilityAccess;
using WinRT;

namespace Wayu;

// The frame pool lives on a free-threaded WinRT dispatcher. The scan loop owns all reads
// and resource disposal; the Closed notification only changes a bit.
internal sealed class WgcCapture : ICaptureFeed
{
    private static readonly Guid ItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid ItemInteropIid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid DxgiAccessIid = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid TextureIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
    private readonly Region box;
    private readonly SizeInt32 size;
    private readonly CaptureScreen? screen;
    private readonly nint target;
    private GraphicsCaptureItem? item;
    private Direct3D11CaptureFramePool? pool;
    private GraphicsCaptureSession? session;
    private WgcGpu? gpu;
    private IDirect3DDevice? device;
    private int closed;
    private bool disposed;

    internal static async Task<AppCapabilityAccessStatus> RequestBorderlessAsync() =>
        await GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);

    internal WgcCapture(CaptureScreen screen, Region box, bool borderless)
        : this(FindMonitor(screen), screen, box, borderless) { }

    // Synthetic-window integration only: production never selects a window or the default monitor.
    internal static WgcCapture ForSyntheticWindow(nint hwnd, Region box, bool borderless = false) =>
        new(hwnd, null, box, borderless);
    internal bool CursorCaptureDisabled => session is { IsCursorCaptureEnabled: false };
    internal bool BorderlessRequested { get; }

    private WgcCapture(nint target, CaptureScreen? screen, Region box, bool borderless)
    {
        this.target = target;
        this.screen = screen;
        this.box = box;
        try
        {
            if (!GraphicsCaptureSession.IsSupported()) throw new CaptureUnavailableException("unsupported");
            item = CreateItem(target, screen != null);
            size = item.Size;
            if (!box.Within(size.Width, size.Height) ||
                (screen != null && (size.Width != screen.Width || size.Height != screen.Height)))
                throw new CaptureUnavailableException("size_changed");
            item.Closed += OnClosed;
            gpu = WgcGpu.Create();
            using (var dxgi = gpu.DxgiDevice())
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint abi));
                try { device = MarshalInterface<IDirect3DDevice>.FromAbi(abi); }
                finally { Marshal.Release(abi); }
            }
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
                DirectXPixelFormat.R16G16B16A16Float, 2, size);
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            if (!CursorCaptureDisabled) throw new CaptureUnavailableException("cursor_disable_failed");
            if (borderless)
            {
                // Windows retains final control, including borders required by other sessions.
                try
                {
                    session.IsBorderRequired = false;
                    BorderlessRequested = !session.IsBorderRequired;
                }
                catch (Exception) { /* Optional. Keep the system border and continue OCR. */ }
            }
            session.StartCapture();
        }
        catch (Exception ex)
        {
            Dispose();
            if (ex is CaptureUnavailableException) throw;
            throw new CaptureUnavailableException("initialize_failed", ex);
        }
    }

    private void OnClosed(GraphicsCaptureItem _, object __) => Interlocked.Exchange(ref closed, 1);

    public SKBitmap? Read()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref closed) != 0 || (screen == null && !IsWindow(target)))
            throw new CaptureUnavailableException("target_closed");
        if (screen != null && !MatchesMonitor(target, screen))
            throw new CaptureUnavailableException("size_changed");
        Direct3D11CaptureFrame? frame = null;
        try
        {
            // Work is bounded at two dequeue attempts even if new frames arrive concurrently.
            for (int i = 0; i < 2; i++)
            {
                var next = pool!.TryGetNextFrame();
                if (next == null) break;
                frame?.Dispose();
                frame = next;
            }
            if (frame == null)
            {
                if (gpu!.IsDeviceRemoved) throw new CaptureUnavailableException("device_lost");
                return null;
            }

            if (Volatile.Read(ref closed) != 0 || (screen == null && !IsWindow(target)))
                throw new CaptureUnavailableException("target_closed");
            var actual = frame.ContentSize;
            if (actual.Width != size.Width || actual.Height != size.Height)
                throw new CaptureUnavailableException("size_changed");

            using var surface = frame.Surface;
            var texture = GetTexture(surface);
            var result = gpu!.Read(texture, box); // ownership of the queried COM reference transfers
            return result;
        }
        catch (Exception ex) when (ex is not CaptureUnavailableException)
        {
            throw new CaptureUnavailableException("frame_failed", ex);
        }
        finally { frame?.Dispose(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { if (item != null) item.Closed -= OnClosed; }
        finally
        {
            try { session?.Dispose(); }
            finally
            {
                try { pool?.Dispose(); }
                finally
                {
                    try { device?.Dispose(); }
                    finally
                    {
                        gpu?.Dispose();
                        item = null;
                    }
                }
            }
        }
    }

    private static GraphicsCaptureItem CreateItem(nint handle, bool monitor)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out nint className));
        try
        {
            var interop = ItemInteropIid;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref interop, out nint factory));
            try
            {
                var iid = ItemIid;
                Marshal.ThrowExceptionForHR(AtSlot<GetInterfaceForTarget>(factory, monitor ? 4 : 3)(
                    factory, handle, ref iid, out nint abi));
                try { return GraphicsCaptureItem.FromAbi(abi); }
                finally { Marshal.Release(abi); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(className); }
    }

    private static nint GetTexture(IDirect3DSurface surface)
    {
        nint abi = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var iid = DxgiAccessIid;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(abi, in iid, out nint access));
            try
            {
                iid = TextureIid;
                Marshal.ThrowExceptionForHR(AtSlot<GetNativeInterface>(access, 3)(
                    access, ref iid, out nint texture));
                return texture;
            }
            finally { Marshal.Release(access); }
        }
        finally { Marshal.Release(abi); }
    }

    private static T AtSlot<T>(nint obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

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

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInterfaceForTarget(nint self, nint target, ref Guid iid, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetNativeInterface(nint self, ref Guid iid, out nint result);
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string value, int length, out nint result);
    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint name, ref Guid iid, out nint result);
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint graphics);
}
