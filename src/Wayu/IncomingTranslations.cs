using System.Diagnostics;
using Choice = Wayu.TranslationJobs.Choice;
using Entry = Wayu.TranslationMemory.Entry;

namespace Wayu;

public sealed partial class Translator
{
    readonly ModelTraffic traffic = new();
    ModelRequest NextRequest(string trace) => traffic.Next(Log, trace);
    internal string ModelSummary => traffic.Summary;

    readonly TranslationJobs jobs;
    int inPeak, outPeak, inEvicted, outEvicted;
    internal string SchedulerSummary => $"{jobs.SchedulerSummary} replyDropped={Volatile.Read(ref replyDropped)}";

    string IncomingSummary
    {
        get
        {
            string summary;
            lock (Memory.Incoming)
                summary = $"{jobs.Summary} inPeak={inPeak} inEvicted={inEvicted}";
            lock (Memory.Outgoing) return $"{summary} outPeak={outPeak} outEvicted={outEvicted}";
        }
    }

    string Cached(Entry hit, Source source, string trace, long wait)
    {
        bool previous = hit.Session != Log.Session;
        if (Diagnostics?[source] is { } stats)
        {
            Interlocked.Increment(ref stats.Cached);
            if (previous) Interlocked.Increment(ref stats.CrossSession);
            if (hit.Source != source) Interlocked.Increment(ref stats.CrossSource);
            stats.CacheQueue.Add(wait);
        }
        if (Log.Detailed) Log.Debug("translation.cache", $"{trace} request={hit.Request}" +
            (previous ? $" requestSession={hit.Session}" : ""));
        return hit.Text;
    }

    async ValueTask<string?> ResolveIncomingAsync(Choice choice, Source source, string trace)
    {
        if (choice.Hit != null) return Cached(choice.Hit, source, trace, choice.Wait);
        if (choice.Job is not { } job) return null;
        if (choice.Owner) return await job.Response.Value;
        var stats = Diagnostics?[source];
        if (stats != null)
        {
            Interlocked.Increment(ref stats.Joined);
            stats.JoinQueue.Add(choice.Wait);
        }
        Log.Info("translation.join", $"{trace} request={job.Request}");
        long start = Stopwatch.GetTimestamp();
        try
        {
            // A canceled follower must not keep its place while a transport
            // that ignores cancellation is still holding the owner's slot.
            string text = await job.Response.Value.WaitAsync(session).ConfigureAwait(false);
            if (stats != null) Interlocked.Increment(ref stats.JoinOk);
            return text;
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            if (stats != null) Interlocked.Increment(ref stats.JoinCanceled);
            throw;
        }
        catch
        {
            if (stats != null) Interlocked.Increment(ref stats.JoinFailed);
            throw;
        }
        finally
        {
            jobs.ReleaseWaiter();
            stats?.JoinTime.Add((long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal async Task<(string? Text, string Route)> IncomingAsync(string body, Source source,
        string trace, long wait, bool correction)
    {
        if (!services.Translation.Configured)
            throw new HubException("请在「模型配置」中设置翻译服务。", reason: "missing_key");
        var choice = await jobs.SelectAsync(body, source, trace, wait, correction, null, false, Log);
        return (await ResolveIncomingAsync(choice, source, trace), choice.Route);
    }

    async Task<string> FetchIncomingAsync(string body, Source source, ModelRequest request, long wait, string budget)
    {
        var lane = Memory.Incoming;
        using var exit = TrackCancellation(source, session);
        try
        {
            session.ThrowIfCancellationRequested();
            string text = await TranslateCloudAsync(body, source, request, wait, session, budget);
            lock (lane)
            {
                session.ThrowIfCancellationRequested();
                if (lane.Put(body, new(text, request.Id, Log.Session, source))) inEvicted++;
                inPeak = Math.Max(inPeak, lane.Count);
            }
            return text;
        }
        finally
        {
            jobs.Complete(body);
        }
    }

    // A new press can supersede the old one. Never join an outgoing task.
    async Task<string> TranslateReplyAsync(string body, ModelRequest request, long wait, DictationRequest dictation)
    {
        dictation.CheckCurrent();
        string text = await TranslateCloudAsync(body, Source.Dictation, request, wait, dictation.Token);
        var lane = Memory.Outgoing;
        lock (lane)
        {
            dictation.CheckCurrent();
            if (lane.Put(body, new(text, request.Id, Log.Session, Source.Dictation))) outEvicted++;
            outPeak = Math.Max(outPeak, lane.Count);
        }
        return text;
    }

    async Task<string> TranslateCloudAsync(string body, Source source, ModelRequest request, long wait, CancellationToken ct,
        string budget = "")
    {
        string trace = request.Fields;
        Log.Info("translation.start", $"{trace} queueMs={wait}{budget}");
        var timer = Stopwatch.StartNew();
        Interlocked.Increment(ref mtCalls);
        Diagnostics?.TranslationStarted(source);
        Diagnostics?[source].CloudQueue.Add(wait);
        string translation = await services.Translation.TranslateAsync(body, ct, plan: Plan, source: source,
            prepared: (hits, size, structured) => Log.Info("translation.request",
                $"{trace} model={services.Translation.DiagnosticModel} hits={hits} promptChars={size} structured={structured} ms={timer.ElapsedMilliseconds}"),
            diagnostics: request);
        long elapsed = timer.ElapsedMilliseconds;
        Interlocked.Exchange(ref mtMs, elapsed);
        Diagnostics?.TranslationFinished(source, elapsed);
        Log.Info("translation.ok", $"{trace} ms={elapsed}", LogEntry.FormatContent(translation: translation));
        return translation;
    }
}
