using System.Diagnostics;

namespace Wayu;

public sealed partial class Translator
{
    readonly ModelTraffic traffic = new();
    ModelRequest NextRequest(string trace) => traffic.Next(Log, trace);
    internal string ModelSummary => traffic.Summary;

    // All three decisions (reuse, join, pay) share the cache lock. The request
    // starts outside it and is registered even if the transport finishes inline.
    sealed record CachedText(string Text, long Request);
    sealed record PendingText(long Request, Lazy<Task<string>> Response);
    readonly Dictionary<string, CachedText> cache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, CachedText> outgoingCache = new(StringComparer.Ordinal);
    readonly Dictionary<string, PendingText> incoming = new(StringComparer.OrdinalIgnoreCase);
    const int ChatsPerCorrection = 50;
    int chatCloudCalls, correctionCloudCalls, joined, cached;

    // Capture the allowance and counters under the same lock as the decision.
    int CorrectionLimit => Math.Max(1, chatCloudCalls / ChatsPerCorrection);
    string BudgetFields => $"chatCloud={chatCloudCalls} correctionCloud={correctionCloudCalls} correctionLimit={CorrectionLimit}";
    string IncomingSummary
    {
        get { lock (cache) return $"{BudgetFields} joined={joined} cached={cached}"; }
    }

    void Reused(Source source, string trace, long request, bool joined)
    {
        Diagnostics?.Cache(source, joined);
        if (joined) Log.Info("translation.join", $"{trace} request={request}");
        else if (Log.Detailed) Log.Debug("translation.cache", $"{trace} request={request}");
    }

    internal async Task<(string? Text, string Route)> IncomingAsync(string body, Source source,
        string trace, long wait, bool correction, Action<long>? assigned = null)
    {
        session.ThrowIfCancellationRequested();
        PendingText? request = null;
        CachedText? hit;
        string budget = "";
        bool join = false;
        lock (cache)
        {
            if (cache.TryGetValue(body, out hit)) cached++;
            else if (incoming.TryGetValue(body, out request))
            {
                join = true;
                joined++;
            }
            else
            {
                if (!services.Translation.Configured) throw new HubException("请在「模型配置」中设置翻译服务。", reason: "missing_key");
                // The first block can borrow its one attempt up front. From 50
                // ordinary chat requests onward the ratio cannot exceed 2%.
                bool allowed = !correction || correctionCloudCalls < CorrectionLimit;
                if (correction)
                {
                    if (allowed) correctionCloudCalls++;
                    budget = $" {BudgetFields}";
                }
                else if (source == Source.Chat) chatCloudCalls++;
                if (allowed)
                {
                    var owner = NextRequest(trace);
                    request = new(owner.Id, new(() => FetchIncomingAsync(body, source, owner, wait, budget)));
                    incoming.Add(body, request);
                }
            }
        }
        if (hit != null)
        {
            assigned?.Invoke(hit.Request);
            Reused(source, trace, hit.Request, joined: false);
            return (hit.Text, "cache");
        }
        if (request == null)
        {
            Log.Info("correction.deferred", $"{trace} reason=budget{budget}");
            return (null, "cloud");
        }
        // Record a join even if the shared request later fails or is canceled.
        assigned?.Invoke(request.Request);
        if (join) Reused(source, trace, request.Request, joined: true);
        return (await request.Response.Value, join ? "cache" : "cloud");
    }

    async Task<string> FetchIncomingAsync(string body, Source source, ModelRequest request, long wait, string budget)
    {
        try
        {
            string text = await TranslateCloudAsync(body, source, request, wait, session, budget);
            session.ThrowIfCancellationRequested();
            lock (cache)
            {
                if (cache.Count >= 200) cache.Clear();
                cache[body] = new(text, request.Id);
            }
            return text;
        }
        finally
        {
            lock (cache) incoming.Remove(body);
        }
    }

    // Dictation uses its own case-sensitive cache. A new key press cancels the
    // previous request, so these translations must never join an in-flight task.
    async Task<(string Text, string Route)> OutgoingAsync(string body, string trace, long wait,
        DictationRequest dictation, Action<long> assigned)
    {
        CachedText? hit;
        lock (outgoingCache) outgoingCache.TryGetValue(body, out hit);
        if (hit != null)
        {
            assigned(hit.Request);
            Reused(Source.Dictation, trace, hit.Request, joined: false);
            return (hit.Text, "cache");
        }
        if (!services.Translation.Configured) throw new HubException("请在「模型配置」中设置翻译服务。", reason: "missing_key");
        var request = NextRequest(trace);
        assigned(request.Id);
        string text = await TranslateCloudAsync(body, Source.Dictation, request, wait, dictation.Token);
        dictation.CheckCurrent();
        lock (outgoingCache)
        {
            if (outgoingCache.Count >= 200) outgoingCache.Clear();
            outgoingCache[body] = new(text, request.Id);
        }
        return (text, "cloud");
    }

    async Task<string> TranslateCloudAsync(string body, Source source, ModelRequest request, long wait, CancellationToken ct,
        string budget = "")
    {
        string trace = request.Fields;
        Log.Info("translation.start", $"{trace} queueMs={wait}{budget}");
        var timer = Stopwatch.StartNew();
        Interlocked.Increment(ref mtCalls);
        Diagnostics?.TranslationStarted(source);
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
