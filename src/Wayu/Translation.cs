using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wayu;

public sealed class HubException(string message, int? status = null) : Exception(message)
{
    public int? Status { get; } = status;
}

public sealed class TokenHub(string key, string model = "hy-mt3-lite", HttpClient? client = null)
{
    public const string AsrModel = "hy-asr-3.0";

    static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(8),
        ConnectTimeout = TimeSpan.FromSeconds(4)
    })
    { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 256 * 1024 };

    public bool Configured => !string.IsNullOrWhiteSpace(key);
    internal Action<UsageEstimate>? Usage { get; init; }

    async Task<JsonDocument> PostAsync(string route, object payload, CancellationToken ct, int? wavBytes = null)
    {
        if (!Configured) throw new HubException("请先保存 TokenHub 密钥");
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://tokenhub.tencentmaas.com/v1/" + route);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = JsonContent.Create(payload);
        ct.ThrowIfCancellationRequested();
        JsonDocument? receipt = null;
        try
        {
            using var response = await (client ?? Shared).SendAsync(req, ct);
            if (!response.IsSuccessStatusCode)
                throw new HubException((int)response.StatusCode switch
                {
                    401 or 403 => "请检查密钥和模型权限",
                    429 => "请求限流或额度不足",
                    var code => $"TokenHub 请求未成功（{code}）"
                }, (int)response.StatusCode);
            receipt = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            return receipt;
        }
        finally
        {
            Usage?.Invoke(UsageEstimate.FromResponse(receipt?.RootElement ?? default, model, wavBytes));
        }
    }

    public async Task<string> TranslateAsync(string text, CancellationToken ct, bool toEnglish = false,
        string? englishPrompt = null)
    {
        using var data = await PostAsync("chat/completions", new
        {
            model,
            messages = new[] { new { role = "user", content = toEnglish ? Lexicon.EnglishPrompt(text, englishPrompt) : Lexicon.Prompt(text) } }
        }, ct);
        var choice = data.RootElement.GetProperty("choices")[0];
        string? content = choice.GetProperty("message").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(content) || content.Length > 500) throw new HubException("翻译结果为空或过长");
        string result = Regex.Replace(content.Trim(), @"\s+", " ");
        if (!toEnglish) return result;
        if ((choice.TryGetProperty("finish_reason", out var finish) && finish.GetString() != "stop") ||
            result.StartsWith('/') || result.Any(char.IsControl) ||
            Language.Classify(result, Source.Voice) != ActionKind.Translate)
            throw new HubException("没有得到完整的英文译文，未复制。");
        return result;
    }

    public async Task<string> RecognizeAsync(byte[] wav, CancellationToken ct)
    {
        using var data = await PostAsync("tenlai/asrproxy/hy/sentence_recognition", new
        {
            model = AsrModel,
            source_type = 1,
            voice_encode_format = "wav",
            data_len = wav.Length,
            data = wav
        }, ct, wav.Length);
        var root = data.RootElement;
        if (!root.TryGetProperty("output", out var output) ||
            (root.TryGetProperty("status", out var status) && status.GetString() != "completed") ||
            (output.TryGetProperty("status", out status) && status.GetString() != "completed") ||
            !output.TryGetProperty("text", out var text)) throw new HubException("语音转写未完成，请检查模型权限");
        return text.GetString()?.Trim() ?? "";
    }

    public static string Explain(Exception ex) => ex switch
    {
        HubException => ex.Message,
        OperationCanceledException => "请求超时",
        HttpRequestException => "无法连接 TokenHub，请检查网络",
        _ => "返回数据异常，请检查服务和模型配置"
    };
}

public record Metrics(int Calls, int AudioMs, int Dropped, long LastAsrMs, long LastMtMs, long LastQueueMs);

public sealed class Translator(TokenHub hub, Action<Message> display, Action<string> error, CancellationToken session)
{
    internal LogScope Log { get; set; }
    internal string? EnglishPrompt { get; init; }
    readonly SemaphoreSlim parallel = new(4);
    readonly Dictionary<string, string> cache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> englishCache = new(StringComparer.Ordinal);
    long id, asrMs, mtMs, queueMs;
    int asrCalls, mtCalls, audioMs, failed, overflow, pending, ignored, canceled, ready;
    public Metrics Stats => new(asrCalls + mtCalls, audioMs, failed + overflow, asrMs, mtMs, queueMs);
    internal string Summary => $"asr={asrCalls} mt={mtCalls} ready={ready} ignored={ignored} failed={failed} overflow={overflow} canceled={canceled} pending={Volatile.Read(ref pending)}";
    public Task ChatAsync(ChatLine line, long at, int scan = 0) => !line.Eligible ? Task.CompletedTask :
        RunAsync(Source.Chat, line.Speaker, line.Body, null, at, scan);
    public Task VoiceAsync(Clip clip, bool own = false) =>
        RunAsync(Source.Voice, own ? "我" : "队友", "", clip, clip.Start, own: own);
    internal Task DictateAsync(Clip clip, DictationRequest request) =>
        RunAsync(Source.Dictation, "我", "", clip, clip.Start, own: true, dictation: request);

    async Task RunAsync(Source source, string speaker, string body, Clip? clip, long at, int scan = 0, bool own = false,
        DictationRequest? dictation = null)
    {
        if (session.IsCancellationRequested || dictation is { Current: false }) return;
        var ct = dictation?.Token ?? session;
        long serial = Interlocked.Increment(ref id);
        string trace = $"msg={serial} source={source}";
        trace += source == Source.Chat ? $" scan={scan}" : $" input={(own ? "microphone" : "cable")}";
        int depth = Interlocked.Increment(ref pending);
        if (depth > 16)
        {
            Log.Warn("message.dropped", $"{trace} reason=queue_full pending={depth - 1}");
            Interlocked.Decrement(ref pending);
            Interlocked.Increment(ref overflow);
            error("请求积压，已跳过一条消息");
            return;
        }
        bool held = false;
        var queued = Stopwatch.StartNew();
        string stage = "queue";
        try
        {
            if (Log.Detailed)
                Log.Debug("message.queued", $"{trace} pending={depth} ageMs={Environment.TickCount64 - (clip?.LastSound ?? at)}");
            await parallel.WaitAsync(ct);
            held = true;
            dictation?.CheckCurrent();
            long wait = queued.ElapsedMilliseconds;
            Interlocked.Exchange(ref queueMs, wait);
            if (clip != null)
            {
                stage = "asr";
                Log.Info("asr.start", $"{trace} audioMs={clip.DurationMs} queueMs={wait}");
                var timer = Stopwatch.StartNew();
                Interlocked.Increment(ref asrCalls);
                Interlocked.Add(ref audioMs, clip.DurationMs);
                body = await hub.RecognizeAsync(clip.Wav, ct);
                Interlocked.Exchange(ref asrMs, timer.ElapsedMilliseconds);
                Log.Info("asr.ok", $"{trace} ms={timer.ElapsedMilliseconds}");
                dictation?.CheckCurrent();
            }
            stage = "language";
            if (body.Length is 0 or > 400)
            {
                Interlocked.Increment(ref ignored);
                Log.Info("message.ignored", $"{trace} reason={(body.Length == 0 ? "empty" : "too_long")}");
                if (dictation != null) error("未识别到有效短句，未复制。");
                return;
            }
            var action = Language.Classify(body, source, out var reason);
            if (action == ActionKind.Ignore)
            {
                Interlocked.Increment(ref ignored);
                Log.Info("message.ignored", $"{trace} reason={reason}");
                if (dictation != null) error("未识别到中文，未复制。");
                return;
            }
            string? translation;
            string route;
            if (dictation == null && Lexicon.Phrases.TryGetValue(Lexicon.Key(body), out translation))
            {
                route = "lexicon";
            }
            else if (source == Source.Voice && VoiceCallouts.Restore(body) is { } clauses)
            {
                route = "callout";
                if (!clauses[0].Tentative)
                {
                    string english = string.Join(", ", clauses.Select(c => c.English));
                    body = char.ToUpperInvariant(english[0]) + english[1..];
                }
                translation = string.Join("，", clauses.Select(Lexicon.Translate));
            }
            else
            {
                route = "cache";
                var translations = dictation != null ? englishCache : cache;
                lock (translations) translations.TryGetValue(body, out translation);
                if (translation == null)
                {
                    stage = "missing_key";
                    if (!hub.Configured) throw new HubException("请先在「翻译设置」中保存 TokenHub API 密钥。");
                    stage = "translation";
                    route = "cloud";
                    Log.Info("translation.start", $"{trace} queueMs={wait}");
                    var timer = Stopwatch.StartNew();
                    Interlocked.Increment(ref mtCalls);
                    translation = await hub.TranslateAsync(body, ct, toEnglish: dictation != null, englishPrompt: EnglishPrompt);
                    Interlocked.Exchange(ref mtMs, timer.ElapsedMilliseconds);
                    Log.Info("translation.ok", $"{trace} ms={timer.ElapsedMilliseconds}");
                    dictation?.CheckCurrent();
                    lock (translations) { if (translations.Count >= 200) translations.Clear(); translations[body] = translation; }
                }
            }
            session.ThrowIfCancellationRequested();
            CopyResult? copy = null;
            if (dictation != null)
            {
                stage = "clipboard";
                copy = await dictation.CopyAsync(translation);
                dictation.CheckCurrent();
                // Time the outgoing entry at delivery, so it is the latest bilingual row even
                // when incoming messages arrived while we were dictating.
                at = Environment.TickCount64;
                if (copy == CopyResult.Copied) Log.Info("clipboard.copied", trace);
                else Log.Warn("clipboard.skipped", $"{trace} copy={copy}");
            }
            stage = "dispatch";
            Interlocked.Increment(ref ready);
            Log.Info("message.ready", $"{trace} route={route} queueMs={wait} totalMs={queued.ElapsedMilliseconds}");
            display(new(serial, at, source, speaker, body, translation, clip?.LastSound) { Copy = copy });
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested || dictation is { Current: false })
        {
            Interlocked.Increment(ref canceled);
            Log.Info("message.canceled", $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            Log.Error("message.failed", ex, $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds}");
            Interlocked.Increment(ref failed);
            if (!session.IsCancellationRequested && dictation is not { Current: false }) error(TokenHub.Explain(ex));
        }
        finally
        {
            if (held) parallel.Release();
            Interlocked.Decrement(ref pending);
        }
    }
}
