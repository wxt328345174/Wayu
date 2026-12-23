using System.Runtime.InteropServices;
using System.Text;

namespace Wayu;

internal enum ReplyPhase { Idle, Preparing, Recording, Translating }
internal enum CopyResult { Copied, Changed, Busy, Failed, Command }

internal interface IReplyClipboard
{
    uint Sequence { get; }
    CopyResult TryWrite(string text, uint expected, Action checkCurrent);
}

internal sealed class DictationPresses(IReplyClipboard clipboard, CancellationToken session) : IDisposable
{
    CancellationTokenSource? pending;
    DictationRequest? current;
    int number;

    public DictationRequest Begin(int press = 0, bool directSend = false, CancellationToken sendToken = default)
    {
        if (current is { Current: true }) current.Supersede();
        CancelPending();
        pending = CancellationTokenSource.CreateLinkedTokenSource(session);
        number = press > 0 ? press : number + 1;
        return current = new(clipboard, pending.Token, number, directSend, sendToken);
    }

    void CancelPending()
    {
        pending?.Cancel();
        pending?.Dispose();
        pending = null;
        current = null;
    }

    public void Dispose() => CancelPending();
}

// A new key-down or pausing the session cancels even a request already in flight.
internal sealed class DictationRequest(IReplyClipboard clipboard, CancellationToken token, int press = 0,
    bool directSend = false, CancellationToken sendToken = default)
{
    readonly uint sequence = clipboard.Sequence;
    volatile bool superseded;
    internal int Press => press;
    internal bool DirectSend => directSend;
    internal CancellationToken SendToken => sendToken;
    internal string CancelReason => superseded ? "new_press" : "pause";
    internal void Supersede() => superseded = true;
    internal int CopyAttempts { get; private set; }
    public CancellationToken Token => token;
    public bool Current => !token.IsCancellationRequested;
    public void CheckCurrent()
    {
        if (!Current) throw new OperationCanceledException(token);
    }

    public async Task<CopyResult> CopyAsync(string text)
    {
        for (int attempt = 0; ; attempt++)
        {
            CheckCurrent();
            CopyAttempts++;
            var result = clipboard.TryWrite(text, sequence, CheckCurrent);
            if (result != CopyResult.Busy || attempt == 4) return result;
            await Task.Delay(40, token);
        }
    }
}

// Use a single OpenClipboard interval for the sequence check and the write.
// No clipboard contents are read, even when a write has to be retried.
internal sealed class WindowsReplyClipboard(nint owner) : IReplyClipboard
{
    const uint UnicodeText = 13, Moveable = 2;
    [DllImport("user32")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32")] static extern int CountClipboardFormats();
    [DllImport("user32")] static extern bool OpenClipboard(nint window);
    [DllImport("user32")] static extern bool CloseClipboard();
    [DllImport("user32")] static extern bool EmptyClipboard();
    [DllImport("user32")] static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32")] static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] static extern nint GlobalLock(nint memory);
    [DllImport("kernel32")] static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32")] static extern nint GlobalFree(nint memory);

    public uint Sequence => GetClipboardSequenceNumber();

    static nint Allocate(byte[] bytes)
    {
        nint memory = GlobalAlloc(Moveable, (nuint)bytes.Length);
        if (memory == 0) return 0;
        nint address = GlobalLock(memory);
        if (address == 0) { GlobalFree(memory); return 0; }
        Marshal.Copy(bytes, 0, address, bytes.Length);
        GlobalUnlock(memory);
        return memory;
    }

    public CopyResult TryWrite(string text, uint expected, Action checkCurrent)
    {
        if (owner == 0) return CopyResult.Failed;
        if (!OpenClipboard(owner)) return CopyResult.Busy;
        nint data = 0, privacy = 0;
        try
        {
            // Zero can also be a pristine clipboard. Only accept it when it really is empty.
            if (Sequence != expected || expected == 0 && CountClipboardFormats() != 0) return CopyResult.Changed;
            uint exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            data = Allocate(Encoding.Unicode.GetBytes(text + '\0'));
            privacy = Allocate([1, 0, 0, 0]);
            if (data == 0 || privacy == 0 || exclude == 0) return CopyResult.Failed;
            checkCurrent();
            if (!EmptyClipboard() || SetClipboardData(exclude, privacy) == 0) return CopyResult.Failed;
            privacy = 0; // Windows owns handles after a successful SetClipboardData.
            if (SetClipboardData(UnicodeText, data) == 0) return CopyResult.Failed;
            data = 0;
            return CopyResult.Copied;
        }
        finally
        {
            if (privacy != 0) GlobalFree(privacy);
            if (data != 0) GlobalFree(data);
            CloseClipboard();
        }
    }
}
