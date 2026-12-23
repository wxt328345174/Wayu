using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Wayu;

// Separate state per bound button. Each down has its own lifetime, so a second
// press cannot keep the first recording alive between two audio polls.
internal sealed class SideButtonState(int key)
{
    internal const int MaxLagMs = 250;
    readonly ushort down = key switch
    {
        TalkKey.Mouse4 => 0x0040, // RI_MOUSE_BUTTON_4_DOWN
        TalkKey.Mouse5 => 0x0100, // RI_MOUSE_BUTTON_5_DOWN
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    internal sealed class Press
    {
        internal volatile Permit State = Permit.Capture;
        internal volatile int LastPump;
        internal volatile bool RawDown;
        // A polling check can detect an expired pump before the window wakes up.
        internal string InvalidReason = "expired";

        // A stalled window can have an unread button-up. Fail closed instead
        // of continuing to capture until the normal 15-second utterance limit.
        internal Permit Check(int now) => State == Permit.Capture && RawDown && unchecked(now - LastPump) > MaxLagMs
            ? Permit.Invalid : State;
    }

    // Reserve the next press before its raw down arrives. Even a polling-first
    // recording then sees the original up or cancellation between two polls.
    // Only the window thread writes. Raw down starts the pump timeout.
    volatile Press currentOrNext = new();
    internal Press CurrentOrNext => currentOrNext;
    public Press? Current => currentOrNext is { RawDown: true } press ? press : null;
    public bool Matches(ushort flags) => (flags & (down | down << 1)) != 0;

    public void Update(ushort flags, int now)
    {
        if ((flags & (down << 1)) != 0)
            End(currentOrNext.Check(now) == Permit.Invalid ? Permit.Invalid : Permit.Released);
        else if ((flags & down) != 0 && !currentOrNext.RawDown)
        {
            currentOrNext.LastPump = now;
            currentOrNext.RawDown = true;
        }
    }

    public void Pump(int now)
    {
        if (Current is not { } press) return;
        if (press.Check(now) == Permit.Invalid) Cancel("expired");
        else press.LastPump = now;
    }

    public void Cancel(string reason = "canceled")
    {
        currentOrNext.InvalidReason = reason;
        End(Permit.Invalid);
    }
    void End(Permit reason)
    {
        currentOrNext.State = reason;
        currentOrNext = new();
    }
}

// Register on Wayu's own HWND for one translation session. No keyboard
// registration, global hooks, input suppression or changes to other processes.
internal sealed class SideButtonListener : IDisposable
{
    const uint InputSink = 0x100, DeviceNotify = 0x2000, Remove = 1;
    const int Input = 0xff, DeviceChange = 0xfe, Removed = 2;
    const uint ReadInput = 0x10000003;
    [StructLayout(LayoutKind.Sequential)]
    struct Device
    {
        public ushort Page, Usage;
        public uint Flags;
        public nint Target;
    }

    // Native RAWINPUTHEADER followed by RAWMOUSE. Ignore motion and wheel data.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct Mouse
    {
        [FieldOffset(4)] public ushort ButtonFlags;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Header { public uint Type, Size; public nint Device, Param; }
    [StructLayout(LayoutKind.Sequential)]
    struct Packet { public Header Header; public Mouse Mouse; }
    static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();
    static readonly uint PacketSize = (uint)Marshal.SizeOf<Packet>();

    [DllImport("user32", SetLastError = true)]
    static extern bool RegisterRawInputDevices(in Device device, uint count, uint size);
    [DllImport("user32")]
    static extern uint GetRawInputData(nint handle, uint command, out Packet packet, ref uint size, uint headerSize);
    [DllImport("user32")] static extern int GetMessageTime();

    readonly HwndSource window;
    readonly LogScope log;
    readonly DispatcherTimer pump = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
    readonly int started = Environment.TickCount;
    public SideButtonState? Button { get; }
    public SideButtonState? DirectButton { get; }
    bool Holding => Button?.Current != null || DirectButton?.Current != null;

    SideButtonListener(HwndSource window, Options config, LogScope log)
    {
        this.window = window;
        this.log = log;
        if (TalkKey.IsSideButton(config.DictationKey)) Button = new(config.DictationKey);
        if (config.SupportsDirectSend && config.DirectSendKey != config.DictationKey &&
            TalkKey.IsSideButton(config.DirectSendKey)) DirectButton = new(config.DirectSendKey);
        pump.Tick += CheckInput;
        window.AddHook(OnMessage);
    }

    void CheckInput(object? sender, EventArgs args)
    {
        int now = Environment.TickCount;
        Button?.Pump(now);
        DirectButton?.Pump(now);
        if (!Holding) pump.Stop();
    }

    void Cancel(string reason)
    {
        Button?.Cancel(reason);
        DirectButton?.Cancel(reason);
        pump.Stop();
    }

    static bool Register(nint target, uint flags) => RegisterRawInputDevices(
        new Device { Page = 1, Usage = 2, Flags = flags, Target = target }, 1, (uint)Marshal.SizeOf<Device>());

    public static SideButtonListener? Listen(HwndSource window, Options config, LogScope log)
    {
        if (window.IsDisposed) return null;
        if (Register(window.Handle, InputSink | DeviceNotify)) return new(window, config, log);
        log.Warn("hotkey.register_failed", $"source=Dictation native={Marshal.GetLastWin32Error()}");
        return null; // Keep the original polling path available.
    }

    nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == DeviceChange && wParam == Removed) Cancel("removed");
        if (message != Input) return 0;
        uint size = PacketSize;
        if (GetRawInputData(lParam, ReadInput, out var packet, ref size, HeaderSize) != PacketSize ||
            packet.Header.Type != 0)
        {
            Cancel("read_failed");
            return 0;
        }
        ushort flags = packet.Mouse.ButtonFlags;
        bool copy = Button?.Matches(flags) == true;
        bool direct = DirectButton?.Matches(flags) == true;
        if (!copy && !direct) return 0;
        int time = GetMessageTime();
        int now = Environment.TickCount;
        if (unchecked(time - started) < 0 || unchecked(now - time) > SideButtonState.MaxLagMs)
        {
            if (copy) Button!.Cancel("stale");
            if (direct) DirectButton!.Cancel("stale");
            log.Debug("hotkey.rejected", "source=Dictation via=stale");
        }
        else
        {
            Button?.Update(flags, now);
            DirectButton?.Update(flags, now);
        }
        pump.IsEnabled = Holding;
        return 0; // Leave handled false for normal window processing.
    }

    public void Dispose()
    {
        window.Dispatcher.Invoke(() =>
        {
            Cancel("canceled");
            if (!window.IsDisposed) window.RemoveHook(OnMessage);
            if (!Register(0, Remove))
                log.Warn("hotkey.unregister_failed", $"source=Dictation native={Marshal.GetLastWin32Error()}");
        });
    }
}
