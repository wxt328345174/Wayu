using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Wayu;

// Register only the chosen system shortcut. The window handle survives Hide() and minimization.
internal sealed class PauseShortcut(Func<int, int, int, bool> register, Action<int> unregister, Action toggle, int idBase = 0) : IDisposable
{
    const int HotkeyMessage = 0x312, NoRepeat = 0x4000, ControlShift = 6;
    const int Chord = 0x100, SlotSpan = 0x4000;
    internal const int AreaIdBase = SlotSpan;
    public static readonly TalkKey[] Choices = [
        new(0, "不绑定"),
        .. Enumerable.Range(1, 11).Select(n => new TalkKey(0x6F + n, $"F{n}")),
        .. Enumerable.Range('A', 26).Select(k => new TalkKey(Chord | k, $"Ctrl+Shift+{(char)k}"))
    ];
    [DllImport("user32")] static extern bool RegisterHotKey(nint window, int id, int flags, int key);
    [DllImport("user32")] static extern bool UnregisterHotKey(nint window, int id);

    HwndSource? source;
    readonly int slotBase = idBase;
    int id = idBase, current;
    public static PauseShortcut Attach(HwndSource window, Action toggle, int idBase = 0)
    {
        var result = new PauseShortcut((id, flags, key) => RegisterHotKey(window.Handle, id, flags, key),
            id => UnregisterHotKey(window.Handle, id), toggle, idBase) { source = window };
        window.AddHook(result.Receive);
        return result;
    }

    static string ConflictFor(int key, Options options, bool isArea)
    {
        if (key == 0) return "";
        bool Matches(int other) => other == (key & 255) || (key & Chord) != 0 && other is 0xA2 or 0xA3;
        if (Matches(options.DictationKey)) return $"与{options.DictationLabel}键冲突";
        if (options.CanDirectSend && Matches(options.DirectSendKey)) return "与直接发送键冲突";
        if (options.HistoryEnabled && Matches(options.HistoryKey)) return "与回看键冲突";
        if (Matches(options.LockKey)) return "与锁定键冲突";
        if (isArea ? options.PauseKey != 0 && options.PauseKey == key : !options.JapanMode && options.AreaKey != 0 && options.AreaKey == key)
            return isArea ? "与启停键冲突" : "与框选键冲突";
        return "";
    }

    public static string Conflict(Options options) => ConflictFor(options.PauseKey, options, isArea: false);

    public static string AreaConflict(Options options) => ConflictFor(options.AreaKey, options, isArea: true);

    public bool Bind(int code)
    {
        if (current == code) return true;
        if (current != 0) unregister(id);
        current = 0;
        if (code == 0) return true;
        if (!Choices.Any(k => k.Code == code)) return false;
        id = slotBase + (id - slotBase) % SlotSpan + 1;
        int flags = NoRepeat | ((code & Chord) == 0 ? 0 : ControlShift);
        if (!register(id, flags, code & 255)) return false;
        current = code;
        return true;
    }

    // Ignore queued messages from a previous binding. MOD_NOREPEAT suppresses keyboard auto-repeat.
    internal nint Receive(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == HotkeyMessage && current != 0 && wParam == id)
        {
            handled = true;
            toggle();
        }
        return 0;
    }

    public void Dispose()
    {
        if (source is not { IsDisposed: true })
        {
            Bind(0);
            source?.RemoveHook(Receive);
        }
        source = null;
    }
}
