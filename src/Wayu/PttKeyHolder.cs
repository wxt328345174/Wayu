using System.Runtime.InteropServices;

namespace Wayu;

internal interface IAbortPttLease : IAsyncDisposable
{
    bool Forced { get; }
    void ReleaseNow();
}

internal interface IPttKeyHolder
{
    Task<IAsyncDisposable> AcquireAsync(int virtualKey, int preDelayMs, int postDelayMs, CancellationToken ct, Action? watchdog = null);
}

internal sealed class PttKeyHolder(Func<PttKeyHolder.Input[], uint> insert, Func<int, uint> map,
    Func<int, CancellationToken, Task>? delay = null, int watchdogMs = 15000,Func<int,bool>? allowDown=null) : IPttKeyHolder
{
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal readonly struct Input(int key, uint scan, bool up)
    {
        [FieldOffset(0)] public readonly uint Type = 1;
        [FieldOffset(8)] public readonly ushort Key = (ushort)key;
        [FieldOffset(10)] public readonly ushort Scan = (ushort)scan;
        [FieldOffset(12)] public readonly uint Flags = (up ? 2u : 0u) | (key is 0xA3 or 0xA5 ? 1u : 0u);
    }

    [DllImport("user32.dll")] static extern uint SendInput(uint count, [In] Input[] inputs, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint key, uint mode);

    internal static PttKeyHolder Windows { get; } = new(
        keys => SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>()), key => MapVirtualKeyW((uint)key, 0),
        allowDown:key=>!TalkKey.Held(key));

    public async Task<IAsyncDisposable> AcquireAsync(int virtualKey, int preDelayMs, int postDelayMs, CancellationToken ct, Action? watchdog = null)
    {
        if (!TalkKey.ValidPtt(virtualKey)) throw new ArgumentOutOfRangeException(nameof(virtualKey));
        uint scan = map(virtualKey);
        var lease = new Lease(() => insert([new(virtualKey, scan, true)]), postDelayMs, delay ?? Task.Delay, ct);
        ct.ThrowIfCancellationRequested();
        // Check again as close to key injection as possible; key-up must
        // remain unconditional even if the key state has subsequently changed.
        if(allowDown!=null&&!allowDown(virtualKey))throw new InvalidOperationException("Game PTT not authorized.");
        if (insert([new(virtualKey, scan, false)]) != 1) throw new InvalidOperationException();
        try
        {
            lease.Arm(watchdogMs, watchdog);
            await (delay ?? Task.Delay)(preDelayMs, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            lease.ReleaseNow();
            await lease.DisposeAsync();
            throw;
        }
    }

    internal sealed class Lease(Func<uint> up, int tail, Func<int, CancellationToken, Task> delay,
        CancellationToken ct) : IAbortPttLease
    {
        readonly object releaseSync=new();
        int pressed = 1;
        System.Threading.Timer? timer;
        CancellationTokenRegistration registration;
        public bool Forced { get; private set; }
        internal bool Failed { get; private set; }

        internal void Arm(int timeout, Action? watchdog)
        {
            timer = new(_ => { if (Release(true)) { try { watchdog?.Invoke(); } catch { } } }, null, timeout, Timeout.Infinite);
            registration = ct.Register(ReleaseNow);
        }

        public void ReleaseNow() => Release(true);
        bool Release(bool forced)
        {
            // A competing cancellation/dispose must not finish before the
            // winning key-up actually returns. Never allow a later lease to
            // race an older, still-pending release.
            lock(releaseSync)
            {
                if(pressed==0)return false;
                Volatile.Write(ref pressed,0);
                Forced=forced;
                try{Failed=up()!=1;}catch{Failed=true;}
                return true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Volatile.Read(ref pressed) == 1) await delay(tail, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                Release(ct.IsCancellationRequested);
                await registration.DisposeAsync();
                if (timer != null) await timer.DisposeAsync();
            }
            if (Failed) throw new InvalidOperationException();
        }
    }
}
