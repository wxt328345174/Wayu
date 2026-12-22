using System.Runtime.InteropServices;

namespace Wayu;

// Batches are fixed. Only the explicit direct-send shortcut can request them.
internal sealed class DirectSender(Func<DirectSender.KeyInput[], uint> insert, Func<int, CancellationToken, Task> delay)
{
    const ushort Enter = 0x0D, Ctrl = 0x11, V = 'V';
    const uint Keyboard = 1, KeyUp = 2;

    // x64 INPUT contains an 8-byte aligned union. Its largest member is MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal readonly struct KeyInput(ushort key, bool up = false)
    {
        [FieldOffset(0)] internal readonly uint Type = Keyboard;
        [FieldOffset(8)] internal readonly ushort Key = key;
        [FieldOffset(12)] internal readonly uint Flags = up ? KeyUp : 0;
    }

    [DllImport("user32.dll")]
    static extern uint SendInput(uint count, [In] KeyInput[] inputs, int size);

    internal static DirectSender Windows { get; } = new(
        keys => SendInput((uint)keys.Length, keys, Marshal.SizeOf<KeyInput>()), Task.Delay);

    static readonly KeyInput[] Return = [new(Enter), new(Enter, true)];
    static readonly KeyInput[] Paste = [new(Ctrl), new(V), new(V, true), new(Ctrl, true)];

    bool Press(KeyInput[] batch)
    {
        uint count = insert(batch);
        if (count == batch.Length) return true;
        // Partial insertion must not leave a key down. Only release what was
        // pressed, never retry the command or submit after an incomplete paste.
        if (count == 1) insert([new(batch[0].Key, true)]);
        else if (count is 2 or 3 && batch == Paste) insert(Paste[(int)count..]);
        return false;
    }

    internal async Task<bool> SendAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Press(Return)) return false;
        await delay(30, token);
        token.ThrowIfCancellationRequested();
        if (!Press(Paste)) return false;
        await delay(20, token);
        token.ThrowIfCancellationRequested();
        return Press(Return);
    }
}
