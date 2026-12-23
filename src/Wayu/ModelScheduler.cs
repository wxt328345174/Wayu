using System.Diagnostics;

namespace Wayu;

// One scheduler per window. Canceling a session removes its waiters immediately.
// A running call owns its slot until it exits, even if cancellation was requested.
internal sealed class ModelScheduler
{
    internal const int MaxParallel = 4;

    // Only the scheduler writes these counters, under sync. They contain no
    // session callbacks or audio. A window retains them only while in use.
    internal sealed class Usage
    {
        internal volatile int Active, Peak, TotalPeak, OtherPeak, OverlapPeak;
        long overlapStart, overlapTicks;
        internal long OverlapMs => (long)Stopwatch.GetElapsedTime(0, Volatile.Read(ref overlapTicks)).TotalMilliseconds;

        internal void Observe(int total) => OtherPeak = Math.Max(OtherPeak, total - Active);

        // Count wall time once, even with multiple simultaneous calls.
        internal void Update(int total, long now)
        {
            if (Active > 0)
            {
                TotalPeak = Math.Max(TotalPeak, total);
                Observe(total);
                if (Active < total)
                {
                    OverlapPeak = Math.Max(OverlapPeak, total);
                    if (overlapStart == 0) overlapStart = now;
                    return;
                }
            }
            if (overlapStart == 0) return;
            overlapTicks += now - overlapStart;
            overlapStart = 0;
        }
    }

    readonly record struct Waiter(ModelScheduler Owner, Usage? Usage, CancellationToken Token, int TimeoutMs)
    {
        readonly long queued = TimeoutMs < 0 ? 0 : Stopwatch.GetTimestamp();
        internal bool Expired => TimeoutMs >= 0 && Stopwatch.GetElapsedTime(queued).TotalMilliseconds >= TimeoutMs;
        internal TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly object sync = new();
    readonly LinkedList<Waiter> chat = new(), team = new(), reply = new();
    readonly Usage?[] slots = new Usage?[MaxParallel];
    int active, audioAhead;
    internal int Active { get { lock (sync) return active; } }

    void Grant(Usage? usage)
    {
        slots[active++] = usage;
        if (usage == null) return;
        usage.Active++;
        usage.Peak = Math.Max(usage.Peak, usage.Active);
        if (usage.Active == active) usage.TotalPeak = Math.Max(usage.TotalPeak, active);
        else UpdateOverlap();
    }

    void UpdateOverlap(Usage? released = null)
    {
        long now = Stopwatch.GetTimestamp();
        if (released is { Active: 0 }) released.Update(active, now);
        for (int i = 0; i < active; i++) slots[i]?.Update(active, now);
    }

    bool TryEnterLocked(CancellationToken token, Usage? usage)
    {
        token.ThrowIfCancellationRequested();
        if (active == MaxParallel)
        {
            usage?.Observe(active);
            return false;
        }
        Grant(usage);
        return true;
    }

    internal bool TryEnter(CancellationToken token, Usage? usage = null)
    {
        lock (sync) return TryEnterLocked(token, usage);
    }

    internal ValueTask<bool> WaitAsync(Source source, CancellationToken token,
        int timeoutMs = Timeout.Infinite, Usage? usage = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, Timeout.Infinite);
        LinkedListNode<Waiter> node;
        lock (sync)
        {
            if (TryEnterLocked(token, usage)) return new(true);
            if (timeoutMs == 0) return new(false);
            // Each session has one current press. A canceled predecessor may
            // still be unwinding on the thread pool, but is no longer queued.
            if (source == Source.Dictation && usage != null)
                foreach (var prior in reply)
                    if (prior.Usage == usage && !prior.Token.IsCancellationRequested) return new(false);
            var queue = source == Source.Dictation ? reply : source == Source.Voice ? team : chat;
            node = queue.AddLast(new Waiter(this, usage, token, timeoutMs));
        }
        return WaitQueuedAsync(node);
    }

    static async ValueTask<bool> WaitQueuedAsync(LinkedListNode<Waiter> node)
    {
        var waiter = node.Value;
        using var cancellation = waiter.Token.UnsafeRegister(Withdraw, node);
        using var timeout = waiter.TimeoutMs < 0 ? null : new Timer(Withdraw, node, waiter.TimeoutMs, Timeout.Infinite);
        return await waiter.Ready.Task.ConfigureAwait(false);
    }

    // Both a timeout and cancellation can race a grant. Only the side which
    // removes the node can complete it. A successful grant belongs to the caller.
    static void Withdraw(object? state)
    {
        var node = (LinkedListNode<Waiter>)state!;
        var owner = node.Value.Owner;
        lock (owner.sync)
            if (node.List != null) owner.Skip(node);
    }

    void Skip(LinkedListNode<Waiter> node)
    {
        node.List!.Remove(node);
        if (chat.Count == 0) audioAhead = 0;
        var waiter = node.Value;
        if (waiter.Token.IsCancellationRequested) waiter.Ready.SetCanceled(waiter.Token);
        else waiter.Ready.SetResult(false);
    }

    internal void Release(Usage? usage = null)
    {
        lock (sync)
        {
            int index = Array.IndexOf(slots, usage, 0, active);
            if (index < 0) throw new InvalidOperationException();
            slots[index] = slots[--active];
            slots[active] = null;
            if (usage != null && --usage.Active < active) UpdateOverlap(usage);
            while (true)
            {
                // A new arrival cannot steal a handoff. Give waiting text a
                // turn after two audio grants, retaining FIFO within each lane.
                var next = chat.Count > 0 && audioAhead >= 2 ? chat :
                    reply.Count > 0 ? reply : team.Count > 0 ? team : chat;
                if (next.First is not { } node) return;
                var waiter = node.Value;
                if (waiter.Token.IsCancellationRequested || waiter.Expired)
                {
                    Skip(node);
                    continue;
                }
                next.RemoveFirst();
                audioAhead = next != chat && chat.Count > 0 ? audioAhead + 1 : 0;
                Grant(waiter.Usage);
                waiter.Ready.SetResult(true);
                return;
            }
        }
    }
}
