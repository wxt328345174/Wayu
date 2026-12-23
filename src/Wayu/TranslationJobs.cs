using System.Diagnostics;
using Entry = Wayu.TranslationMemory.Entry;

namespace Wayu;

// Per-session registry. The cache lock makes lookup, admission and ownership
// changes atomic with completion and with a handoff to the next session.
internal sealed class TranslationJobs(TranslationMemory.Lru cache, CancellationToken session,
    ModelTraffic traffic, Func<string, Source, ModelRequest, long, string, Task<string>> fetch)
{
    const int MaxJobs = 16, MaxWaiters = 16, ChatsPerCorrection = 50;
    internal readonly ModelScheduler.Usage Usage = new();
    ModelScheduler? scheduler;
    internal ModelScheduler Scheduler => LazyInitializer.EnsureInitialized(ref scheduler);
    internal void Attach(ModelScheduler shared)
    {
        if (Interlocked.CompareExchange(ref scheduler, shared, null) != null)
            throw new InvalidOperationException("The session scheduler is already in use.");
    }

    // A queued job has no request ID and consumes no correction budget. Its
    // followers can change their own readings independently of its owner.
    internal sealed record PendingText(long Request, Lazy<Task<string>> Response);
    readonly Dictionary<string, PendingText> active = new(StringComparer.OrdinalIgnoreCase);
    sealed class Group
    {
        internal readonly TaskCompletionSource<PendingText?> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Followers;
    }
    readonly Dictionary<string, Group> queued = new(StringComparer.OrdinalIgnoreCase);
    int recognizing, waiters, jobsPeak, waitersPeak, jobsDropped, waitersDropped;
    int chatCloudCalls, correctionCloudCalls, joined, cached;
    int Jobs => recognizing + queued.Count + active.Count;
    int CorrectionLimit => Math.Max(1, chatCloudCalls / ChatsPerCorrection);
    string BudgetFields => $"chatCloud={chatCloudCalls} correctionCloud={correctionCloudCalls} correctionLimit={CorrectionLimit}";

    internal string Summary
    {
        get { lock (cache) return $"{BudgetFields} joined={joined} cached={cached}"; }
    }

    internal string SchedulerSummary
    {
        get
        {
            lock (cache)
                return $"jobs={Jobs} waiters={waiters} jobsPeak={jobsPeak} waitersPeak={waitersPeak}" +
                    $" modelPeak={Usage.Peak} allModelPeak={Usage.TotalPeak} otherModelPeak={Usage.OtherPeak}" +
                    $" overlapPeak={Usage.OverlapPeak} overlapMs={Usage.OverlapMs}" +
                    $" jobsDropped={jobsDropped} waitersDropped={waitersDropped}";
        }
    }

    internal bool TryReserveSpeech()
    {
        lock (cache)
        {
            if (Jobs >= MaxJobs) { jobsDropped++; return false; }
            recognizing++;
            jobsPeak = Math.Max(jobsPeak, Jobs);
            return true;
        }
    }

    internal void ReleaseSpeech() { lock (cache) recognizing--; }
    internal void ReleaseWaiter() { lock (cache) waiters--; }

    // Under the cache lock. A queued owner changing its reading leaves its
    // reservation to the original readers. Even at capacity, one of them can
    // take over the same key without competing with the owner's new text.
    void LeaveGroup(string body, Group group, bool joinedJob)
    {
        if (!joinedJob) waiters--;
        if (--group.Followers == 0 && group.Ready.Task.IsCompleted &&
            queued.TryGetValue(body, out var current) && current == group)
            queued.Remove(body);
    }

    internal readonly record struct Choice(Entry? Hit = null, PendingText? Job = null, bool Owner = false,
        ChatLine? Replacement = null, long Wait = 0, string? Limit = null)
    {
        internal string Route => Hit != null || (Job != null && !Owner) ? "cache" : "cloud";
        internal long Request => Hit?.Request ?? Job?.Request ?? 0;
    }

    internal static ChatLine? StartReading(ChatAuthor? author)
    {
        if (author == null) return null;
        lock (author)
        {
            author.Started = true;
            return author.Improved;
        }
    }

    internal async ValueTask<Choice> SelectAsync(string body, Source source, string trace, long wait,
        bool correction, ChatAuthor? author, bool fromSpeech, LogScope log)
    {
        Group? retry = null;
        while (true)
        {
            Group? gate = null, follow = null;
            lock (cache)
            {
                // Transfer an ASR reservation without allowing another caller
                // to take it between transcription and a new translation.
                if (fromSpeech) { recognizing--; fromSpeech = false; }
                if (retry != null) { LeaveGroup(body, retry, false); retry = null; }
                session.ThrowIfCancellationRequested();
                if (cache.Get(body) is { } hit)
                {
                    if (StartReading(author) is { } better) return new(Replacement: better, Wait: wait);
                    cached++;
                    return new(Hit: hit, Wait: wait);
                }
                active.TryGetValue(body, out var job);
                Group? group = null;
                if (job == null && queued.TryGetValue(body, out group) && group.Ready.Task.IsCompleted)
                {
                    if (correction) return new(Wait: wait, Limit: "models");
                    queued.Remove(body);
                    group = null;
                }
                if (job != null || group != null)
                {
                    if (waiters >= MaxWaiters)
                    {
                        waitersDropped++;
                        return new(Wait: wait, Limit: "waiters");
                    }
                    if (job != null && StartReading(author) is { } better) return new(Replacement: better, Wait: wait);
                    waitersPeak = Math.Max(waitersPeak, ++waiters);
                    if (job != null)
                    {
                        joined++;
                        return new(Job: job, Wait: wait);
                    }
                    follow = group!;
                    follow.Followers++;
                }
                else
                {
                    if (Jobs >= MaxJobs)
                    {
                        jobsDropped++;
                        return new(Wait: wait, Limit: "jobs");
                    }
                    if (correction && queued.Count != 0) return new(Wait: wait, Limit: "models");
                    if (Scheduler.TryEnter(session, Usage))
                    {
                        var immediate = Admit(body, source, trace, wait, correction, author, log);
                        jobsPeak = Math.Max(jobsPeak, Jobs);
                        return immediate;
                    }
                    // A speculative repair may reuse work but never create a backlog.
                    if (correction) return new(Wait: wait, Limit: "models");
                    queued.Add(body, gate = new());
                    jobsPeak = Math.Max(jobsPeak, Jobs);
                }
            }

            long started = Stopwatch.GetTimestamp();
            Choice choice = default;
            try
            {
                var token = session;
                if (author != null)
                {
                    lock (author)
                    {
                        if (author.Improved != null)
                        {
                            author.Started = true;
                            return new(Replacement: author.Improved, Wait: wait);
                        }
                        author.QueueWait = CancellationTokenSource.CreateLinkedTokenSource(session);
                        token = author.QueueWait.Token;
                    }
                }
                if (follow != null)
                {
                    var job = await follow.Ready.Task.WaitAsync(token).ConfigureAwait(false);
                    wait += (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (job == null) { retry = follow; continue; }
                    if (StartReading(author) is { } better) return new(Replacement: better, Wait: wait);
                    lock (cache) joined++;
                    choice = new(Job: job, Wait: wait);
                    return choice;
                }
                await Scheduler.WaitAsync(source, token, usage: Usage).ConfigureAwait(false);
                wait += (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                lock (cache)
                {
                    choice = Admit(body, source, trace, wait, correction, author, log);
                    if (choice.Job != null) queued.Remove(body);
                }
                return choice;
            }
            catch (OperationCanceledException) when (author != null && !session.IsCancellationRequested)
            {
                wait += (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                return new(Replacement: StartReading(author), Wait: wait);
            }
            finally
            {
                if (author != null)
                {
                    lock (author)
                    {
                        author.QueueWait?.Dispose();
                        author.QueueWait = null;
                    }
                }
                if (follow != null && retry == null)
                {
                    lock (cache) LeaveGroup(body, follow, choice.Job != null);
                }
                if (gate != null)
                {
                    lock (cache)
                    {
                        if (choice.Job == null && gate.Followers == 0) queued.Remove(body);
                        gate.Ready.TrySetResult(choice.Job);
                    }
                }
            }
        }
    }

    // Only the owner transfers a model slot to the shared response.
    Choice Admit(string body, Source source, string trace, long elapsed, bool correction, ChatAuthor? author, LogScope log)
    {
        bool transferred = false;
        try
        {
            session.ThrowIfCancellationRequested();
            if (StartReading(author) is { } better) return new(Replacement: better, Wait: elapsed);
            string budget = "";
            if (correction)
            {
                if (correctionCloudCalls >= CorrectionLimit)
                {
                    log.Info("correction.deferred", $"{trace} reason=budget {BudgetFields}");
                    return new(Wait: elapsed);
                }
                correctionCloudCalls++;
                budget = $" {BudgetFields}";
            }
            else if (source == Source.Chat) chatCloudCalls++;
            var request = traffic.Next(log, trace);
            var job = new PendingText(request.Id, new(() => fetch(body, source, request, elapsed, budget)));
            active.Add(body, job);
            transferred = true;
            return new(Job: job, Owner: true, Wait: elapsed);
        }
        finally { if (!transferred) Scheduler.Release(Usage); }
    }

    internal void Complete(string body)
    {
        lock (cache) active.Remove(body);
        Scheduler.Release(Usage);
    }
}
