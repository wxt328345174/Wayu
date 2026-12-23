namespace Wayu;

// One instance per logged session. No PCM, message bodies or per-message history.
internal sealed class SessionDiagnostics
{
    readonly SourceStats[] sources = [new(), new(), new()];
    internal SourceStats this[Source source] => sources[(int)source];

    // Capture owns the initial reference. Take a reference *before* queueing work,
    // including dispatcher work, so a pause never has to wait for the network or UI.
    int outstanding = 1;
    Action? completed;
    internal readonly struct Work(SessionDiagnostics owner) : IDisposable
    {
        public void Dispose() => owner.End();
    }

    internal Work Track()
    {
        Interlocked.Increment(ref outstanding);
        return new(this);
    }

    void End()
    {
        if (Interlocked.Decrement(ref outstanding) == 0)
            Interlocked.Exchange(ref completed, null)?.Invoke();
    }

    internal void Finish(LogScope log, Action final)
    {
        completed = () =>
        {
            for (int i = 0; i < sources.Length; i++) sources[i].Report(log, (Source)i);
            final();
        };
        End();
    }

    internal void TranslationStarted(Source source) => Interlocked.Increment(ref this[source].Mt);
    internal void TranslationFinished(Source source, long ms) => this[source].MtTime.Add(ms);

    internal sealed class SourceStats
    {
        internal int Messages, Revisions, Asr, Mt, Cached, Joined, Ready, Ignored, Failed, Canceled, BeforeQueue, Overflow;
        internal int AsrFailed, MtFailed, Copied, Rendered, Outside, Skipped, Corrected, Deferred;
        internal int CrossSession, CrossSource, JoinOk, JoinFailed, JoinCanceled;
        internal readonly Timing Preparation = new(), Queue = new(), AsrTime = new(), MtTime = new(),
            WorkerQueue = new(), AsrQueue = new(), TranslationQueue = new(), CancelExit = new(),
            CacheQueue = new(), CloudQueue = new(), JoinQueue = new(), JoinTime = new(),
            Language = new(), Clipboard = new(), Dispatch = new(), Latency = new();

        internal void Report(LogScope log, Source source)
        {
            long lookups = (long)Mt + Cached + Joined;
            log.Info("session.source", $"source={source} messages={Messages} revisions={Revisions} asr={Asr} mt={Mt}" +
                $" cached={Cached} joined={Joined} ready={Ready} ignored={Ignored} failed={Failed} canceled={Canceled}" +
                $" overflow={Overflow} asrFailed={AsrFailed} mtFailed={MtFailed} copied={Copied} rendered={Rendered}" +
                $" outside={Outside} skipped={Skipped} corrected={Corrected} deferred={Deferred} beforeQueue={BeforeQueue}" +
                $" crossSession={CrossSession} crossSource={CrossSource} joinOk={JoinOk} joinFailed={JoinFailed} joinCanceled={JoinCanceled}" +
                (lookups == 0 ? "" : $" hitPermille={(1000L * Cached + lookups / 2) / lookups}"));
            Preparation.Report(log, source, "prepare");
            Queue.Report(log, source, "queue");
            WorkerQueue.Report(log, source, "queue_worker");
            AsrQueue.Report(log, source, "queue_asr");
            TranslationQueue.Report(log, source, "queue_translation");
            CancelExit.Report(log, source, "cancel_exit");
            CacheQueue.Report(log, source, "queue_cache");
            CloudQueue.Report(log, source, "queue_cloud");
            JoinQueue.Report(log, source, "queue_join");
            JoinTime.Report(log, source, "join");
            AsrTime.Report(log, source, "asr");
            Language.Report(log, source, "language");
            MtTime.Report(log, source, "translation");
            Clipboard.Report(log, source, "clipboard");
            Dispatch.Report(log, source, "dispatch");
            Latency.Report(log, source, "end_to_end");
        }
    }

    // Grow on demand. Keep only the latest 2048 samples for percentiles, all
    // observations for average/max. Sort once after the last worker finishes.
    internal sealed class Timing
    {
        internal const int Limit = 2048;
        int[] values = [];
        long sum;
        int count, max;
        internal void Add(long elapsed)
        {
            int ms = (int)Math.Clamp(elapsed, 0, int.MaxValue);
            lock (this)
            {
                if (count == values.Length && count < Limit) Array.Resize(ref values, Math.Max(16, count * 2));
                values[count++ % Limit] = ms;
                sum += ms;
                max = Math.Max(ms, max);
            }
        }

        internal void Report(LogScope log, Source source, string stage)
        {
            if (count == 0) return;
            int n = Math.Min(count, Limit);
            Array.Sort(values, 0, n);
            log.Info("session.timing", $"source={source} stage={stage} count={count} samples={n} avgMs={sum / count}" +
                $" p50Ms={values[(n - 1) / 2]} p95Ms={values[(n * 95 - 1) / 100]} maxMs={max}");
        }
    }
}
