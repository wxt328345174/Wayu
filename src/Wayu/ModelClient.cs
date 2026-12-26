using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wayu;

public sealed class HubException(string message, int? status = null, string? reason = null, string? providerCode = null) : Exception(message)
{
    public int? Status { get; } = status;
    internal string? Reason { get; } = reason;
    internal string? ProviderCode { get; } = providerCode;
}

// Optional language and context hints passed only on protocols that support them.
internal sealed record SpeechHints(string? Language = null, string? Context = null,
    IReadOnlyList<string>? Vocabulary = null, string[]? Languages = null,
    IReadOnlyDictionary<string, int>? Weights = null);

// A session owns this immutable pair. The speech client is absent in text-only sessions.
public sealed partial class ModelServices
{
    internal ModelClient Translation { get; }
    internal ModelClient? Speech { get; }

    internal ModelServices(ModelClient translation, ModelClient? speech)
    {
        Translation = translation;
        Speech = speech;
    }

    // The original single-key TokenHub setup, also used by the offline regression fixtures.
    internal ModelServices(string key, string model = "hy-mt3-lite", HttpClient? client = null)
        : this(new(ModelEndpoint.Resolve(Providers.Tencent.Preset(false) with { Model = model }, false), key, client),
            new(ModelEndpoint.Resolve(Providers.Tencent.Preset(true), true), key, client)) { }
}

internal sealed partial class ModelClient
{
    readonly ModelEndpoint? endpoint;
    readonly string key;
    readonly HttpClient? client;
    readonly bool voice;

    public ModelClient(ModelEndpoint endpoint, string key, HttpClient? client = null)
    {
        this.endpoint = endpoint;
        this.key = key;
        this.client = client;
        voice = endpoint.Voice;
    }

    ModelClient(bool voice)
    {
        this.voice = voice;
        key = "";
    }

    internal static ModelClient Unconfigured(bool voice) => new(voice);

    static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(8), ConnectTimeout = TimeSpan.FromSeconds(4)
    }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    ModelEndpoint Target => endpoint ?? throw new HubException($"请在「模型配置」中设置{(voice ? "语音识别" : "翻译")}服务。");
    internal bool UsesSpeechHints => endpoint?.Profile.Protocol == "qwen";
    internal bool UsesWeightedHotwords => endpoint?.IsBailianAudioAsr == true;
    ModelProfile Profile => Target.Profile;
    public bool Voice => voice;
    public bool Configured => endpoint != null && key.Length != 0;
    internal void ValidateCredential() => Target.ValidateCredential(key);
    // The vault value can change without a new credential slot. This stamp is
    // only for in-memory equality, never for diagnostics or persistence.
    internal (ModelProfile Profile, string Stamp) ConnectionIdentity =>
        (Target.Profile, Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(key.AsSpan()))));
    internal ModelEndpoint? TranslationEndpoint => !Voice && Configured ? endpoint : null;
    internal string DiagnosticModel => SafeModel(endpoint?.Profile, voice);

    async Task<JsonDocument> SendAsync(Uri uri, HttpContent? payload, CancellationToken ct,
        ModelRequest? diagnostics, bool disableDashScopeSse = false)
    {
        var active = Target;
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, uri)
        { Content = payload };
        if (disableDashScopeSse)
            request.Headers.TryAddWithoutValidation("X-DashScope-SSE", "disable");
        ct.ThrowIfCancellationRequested();
        active.ValidateCredential(key);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var transport = client ?? Shared;
        HttpResponseMessage response;
        diagnostics?.Start(voice);
        try { response = await transport.SendAsync(request, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            diagnostics?.Failed(ex, ct);
            throw;
        }
        using var received = response;
        long elapsed = diagnostics?.ElapsedMs ?? 0;
        ModelUsage usage = default;
        try
        {
            var data = await ReadResponseAsync(received, payload != null, key, ct).ConfigureAwait(false);
            if (diagnostics != null) usage = ModelUsage.Read(data.RootElement);
            return data;
        }
        finally { diagnostics?.Received((int)received.StatusCode, elapsed, usage); }
    }

    static readonly System.Buffers.SearchValues<char> ProviderCodeChars =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    static string? ErrorCodeField(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.TryGetInt64(out long number)
                ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null,
            _ => null
        };
    }

    static string? SanitizeProviderCode(string? raw, string key)
    {
        string? trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 64 ||
            trimmed.AsSpan().ContainsAnyExcept(ProviderCodeChars) ||
            Providers.LooksLikeSecret(trimmed) || Providers.ContainsKey(trimmed, key))
            return null;
        return trimmed;
    }

    static async Task<(string Reason, string? ProviderCode)> ReadErrorReasonAsync(HttpResponseMessage response, string key, CancellationToken ct)
    {
        if (response.Content == null) return ("http_error", null);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            const int limit = 32 * 1024;
            var buffer = new byte[limit + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            if (total == 0 || total > limit) return ("http_error", null);
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, total));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return ("http_error", null);
            string? raw = ErrorCodeField(doc.RootElement, "code");
            if (string.IsNullOrWhiteSpace(raw) &&
                doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                raw = ErrorCodeField(err, "code") ?? ErrorCodeField(err, "type");
            if (string.IsNullOrWhiteSpace(raw)) return ("http_error", null);
            string trimmed = raw.Trim();
            return (MapErrorCode(trimmed), SanitizeProviderCode(trimmed, key));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return ("http_error", null); }
    }

    static string MapErrorCode(string code)
    {
        string lower = code.ToLowerInvariant();
        if (lower.StartsWith("throttling.", StringComparison.Ordinal)) return "rate_limited";
        if (lower.StartsWith("invalidfile.", StringComparison.Ordinal) ||
            lower.StartsWith("invalidaudio.", StringComparison.Ordinal) ||
            lower.StartsWith("audio.", StringComparison.Ordinal)) return "invalid_audio";
        if (lower.StartsWith("invalidparameter.", StringComparison.Ordinal) ||
            lower.StartsWith("invalidrequest.", StringComparison.Ordinal)) return "invalid_parameter";
        if (lower.EndsWith(".datainspectionfailed", StringComparison.Ordinal) ||
            lower.EndsWith(".data_inspection_failed", StringComparison.Ordinal) ||
            lower.EndsWith(".content_filter", StringComparison.Ordinal)) return "data_inspection";
        return lower switch
        {
            "datainspectionfailed" or "data_inspection_failed" or "content_filter" => "data_inspection",
            "invalidfile" or "audiodecodingfailed" or "invalidaudio" or "nospeech" or "no_speech" or "emptyaudio" or "empty_audio" => "invalid_audio",
            "invalidparameter" or "invalid_parameter" or "invalid_request_error" => "invalid_parameter",
            "throttling" or "rate_limit_exceeded" => "rate_limited",
            "arrearage" or "quotaexhausted" or "insufficient_quota" => "quota_exceeded",
            "modelnotfound" or "model_not_found" => "model_not_found",
            _ => "http_error"
        };
    }

    static async Task<JsonDocument> ReadResponseAsync(HttpResponseMessage response, bool hasPayload, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int code = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            var (reason, providerCode) = await ReadErrorReasonAsync(response, key, ct).ConfigureAwait(false);
            string message = code == 400 && reason == "data_inspection"
                ? "服务审核未通过，已跳过本次内容（400）。"
                : code switch
                {
                    >= 300 and < 400 => "服务要求重定向，已停止请求。请核对 API 地址。",
                    401 or 403 => "请检查密钥、地域和模型权限。",
                    404 => "找不到接口或模型，请核对 API 地址和模型名称。",
                    429 => "请求限流或额度不足。",
                    _ => $"服务请求未成功（{code}）。"
                };
            throw new HubException(message, code, reason, providerCode);
        }
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (hasPayload && bytes.Length > 256 * 1024)
            throw new HubException("服务返回的数据过大。", reason: "response_too_large");
        JsonDocument data;
        try { data = JsonDocument.Parse(bytes); }
        catch (JsonException) { throw new HubException("返回数据异常，请检查接口协议和模型配置。", reason: "invalid_json"); }
        bool invalidRoot = data.RootElement.ValueKind != JsonValueKind.Object;
        if (invalidRoot ||
            data.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            data.Dispose();
            throw new HubException("请求未完成，请检查接口与模型权限。", reason: invalidRoot ? "invalid_response" : "provider_error");
        }
        return data;
    }

    // A proxy may echo credentials even on a successful response. Keep them out of the UI
    // and the text forwarded from recognition to another service.
    bool EchoesKey(string? text) => Providers.ContainsKey(text, key);

    // Detect a repeated instruction even when the service reformats it or drops punctuation.
    static bool EchoesInstruction(string text, string? instruction)
    {
        if (string.IsNullOrEmpty(instruction)) return false;
        if (text.Contains(instruction, StringComparison.OrdinalIgnoreCase)) return true;
        string first = instruction.Split('。', '.')[0];
        var start = CaptionText.MatchKey(first.Length >= 24 ? first : instruction);
        return text.Length >= start.Length && CaptionText.MatchKey(text).Contains(start, StringComparison.OrdinalIgnoreCase);
    }

    static string? Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static string? ChatText(JsonElement root)
    {
        var choice = root.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        if ((choice.TryGetProperty("finish_reason", out var reason) && !reason.ValueEquals("stop")) ||
            message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind != JsonValueKind.Null &&
                (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() > 0) ||
            message.TryGetProperty("function_call", out var function) && function.ValueKind != JsonValueKind.Null ||
            !string.IsNullOrEmpty(Field(message, "refusal")))
            throw new HubException("模型未返回完整的文本。", reason: "incomplete");
        return Field(message, "content");
    }

    // Keep single-message MT templates and unknown endpoints on their existing wire format.
    TranslationFormat TranslationRequestFormat() => (Profile.Provider, Profile.Model) switch
    {
        ("bailian", var model) when model.StartsWith("qwen-mt", StringComparison.OrdinalIgnoreCase) => TranslationFormat.QwenMt,
        ("deepseek", "deepseek-flash" or "deepseek-v4-pro") when Target.OfficialDeepSeek => TranslationFormat.System,
        ("tencent", "hy4-flash") when Target.OfficialTencent => TranslationFormat.System,
        ("bailian", "qwen-flash" or "qwen3.7-flash" or "qwen3.8-flash") or
        (Providers.SiliconId, Providers.SiliconDeepSeek) => TranslationFormat.System,
        _ => TranslationFormat.Inline
    };

    public async Task<string> TranslateAsync(string text, CancellationToken ct, bool toEnglish = false,
        TranslationPlan? plan = null, Source source = Source.Voice, Action<int, int, bool>? prepared = null,
        ModelRequest? diagnostics = null)
    {
        if (Voice) throw new InvalidOperationException();
        var format = TranslationRequestFormat();
        plan ??= new();
        if (toEnglish) source = Source.Dictation;
        bool outgoing = source == Source.Dictation;
        var (prompt, hits) = plan.Compose(text, source, format);
        bool separate = format == TranslationFormat.System;
        bool qwenMt = format == TranslationFormat.QwenMt;
        prepared?.Invoke(hits.Count, prompt.Length + (separate ? text.Length : 0), qwenMt);
        Dictionary<string, object> body;
        if (qwenMt)
        {
            var options = new Dictionary<string, object>
            {
                ["source_lang"] = outgoing ? "Chinese" : plan.Japan || text.Any(c => c is >= '\u3400' and <= '\u9fff') ? "auto" : "English",
                ["target_lang"] = !outgoing ? "Chinese" : plan.Japan ? "Japanese" : "English",
                ["domains"] = prompt
            };
            if (hits.Count > 0)
                options["terms"] = hits.Select(h => new { source = h.Source, target = h.Target }).ToArray();
            body = new Dictionary<string, object>
            {
                ["model"] = Profile.Model,
                ["messages"] = new[] { new { role = "user", content = text } },
                ["translation_options"] = options
            };
        }
        else
        {
            body = new Dictionary<string, object>
            {
                ["model"] = Profile.Model,
                ["messages"] = separate
                    ? new[] { new { role = "system", content = prompt }, new { role = "user", content = text } }
                    : new[] { new { role = "user", content = prompt } }
            };
            if (Profile.Provider == "deepseek" ||
                Profile.Provider == "tencent" && Profile.Model.StartsWith("hy4", StringComparison.OrdinalIgnoreCase))
                body["thinking"] = new { type = "disabled" };
            if (Profile.Provider == "bailian" && Profile.Model.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                Profile.Provider == Providers.SiliconId && Profile.Model == Providers.SiliconDeepSeek)
                body["enable_thinking"] = false;
        }
        using var data = await SendAsync(Target.Request, JsonContent.Create(body), ct, diagnostics).ConfigureAwait(false);
        string? content = ResponseText(data.RootElement);
        if (EchoesKey(content)) throw new HubException("服务返回了敏感信息，已忽略。", reason: "sensitive_echo");
        if (content != null && (EchoesInstruction(content, plan.Instruction(source)) ||
            content.TrimStart().StartsWith("Suggested terms", StringComparison.OrdinalIgnoreCase)))
            throw new HubException("翻译模型回显了提示词，未使用该结果。", reason: "instruction_echo");
        if (string.IsNullOrWhiteSpace(content) || content.Length > 500)
            throw new HubException("翻译结果为空或过长。", reason: content == null ? "missing_text" :
                string.IsNullOrWhiteSpace(content) ? "empty" : "too_long");
        if (outgoing && (!TranslationPlan.ValidDictation(content, text, plan.Japan, hits) ||
                         !TranslationPlan.ValidDictation(CaptionText.Format(content), text, plan.Japan, hits)))
            throw new HubException(plan.Japan ? "没有得到完整的日文译文，未复制。" : "没有得到完整的英文译文，未复制。",
                reason: "invalid_translation");
        return Regex.Replace(content.Trim(), @"\s+", " ");
    }

    static string? BailianAudioText(JsonElement root)
    {
        if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object)
        {
            var direct = Field(output, "text");
            if (direct != null) return direct;
            if (output.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var content = choices[0].GetProperty("message").GetProperty("content");
                if (content.ValueKind == JsonValueKind.String) return content.GetString();
                if (content.ValueKind == JsonValueKind.Array)
                    return string.Concat(content.EnumerateArray().Select(item => Field(item, "text") ?? ""));
            }
            if (output.TryGetProperty("sentence", out var sentence))
                return Field(sentence, "text");
        }
        return Field(root, "text");
    }

    HttpContent AudioPayload(byte[] wav, SpeechHints? hints)
    {
        if (Profile.Protocol is "deepseek-asr" or Providers.SiliconAsrProtocol)
        {
            var file = new ByteArrayContent(wav);
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            var form = new MultipartFormDataContent { { file, "file", "voice.wav" } };
            if (Profile.Protocol == Providers.SiliconAsrProtocol)
                form.Add(new StringContent(Profile.Model), "model");
            return form;
        }
        if (Profile.Protocol == "hy")
            return JsonContent.Create(new
            {
                model = Profile.Model, source_type = 1, voice_encode_format = "wav", data_len = wav.Length, data = wav
            });
        if (Target.IsBailianAudioAsr)
        {
            var audio = new { type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(wav) } };
            var parameters = new Dictionary<string, object> { ["format"] = "wav", ["sample_rate"] = "16000" };
            var input = new List<object>(2);
            if (hints != null)
            {
                // Static domain reference only. No preceding utterances or synthetic assistant turns.
                if (!string.IsNullOrWhiteSpace(hints.Context))
                    input.Add(new { role = "user", content = new[] {
                        new { type = "input_text", text = hints.Context } } });
                if (hints.Languages is { Length: > 0 })
                    parameters["language_hints"] = hints.Languages;
                else if (!string.IsNullOrWhiteSpace(hints.Language))
                    parameters["language_hints"] = new[] { hints.Language };
                if (hints.Vocabulary is { Count: > 0 })
                    parameters["vocabulary"] = hints.Weights ?? hints.Vocabulary.ToDictionary(word => word, _ => 4);
            }
            input.Add(new { role = "user", content = new[] { audio } });
            return JsonContent.Create(new { model = Profile.Model, input = new { messages = input }, parameters });
        }
        var qwenAudio = new { type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(wav) } };
        if (hints == null)
            return JsonContent.Create(new { model = Profile.Model, messages = new[] { new { role = "user", content = new[] { qwenAudio } } } });
        var messages = new List<object>(2);
        // Qwen3 accepts a single text reference, not weighted vocabulary.
        string reference = hints.Context ?? "";
        if (hints.Vocabulary is { Count: > 0 })
            reference = (reference + "\n" + string.Join("、", hints.Vocabulary)).Trim();
        if (reference.Length > 0)
            messages.Add(new { role = "system", content = new[] { new { type = "text", text = reference } } });
        messages.Add(new { role = "user", content = new[] { qwenAudio } });
        var asrOptions = new Dictionary<string, object> { ["enable_itn"] = true };
        if (!string.IsNullOrWhiteSpace(hints.Language))
            asrOptions["language"] = hints.Language;
        return JsonContent.Create(new { model = Profile.Model, messages, asr_options = asrOptions });
    }

    // Strip only known SenseVoice metadata; arbitrary angle-bracket text is not metadata.
    static readonly Regex SenseVoiceTags = new(
        @"<\|(?:zh|yue|en|ja|ko|nospeech|NEUTRAL|HAPPY|SAD|ANGRY|FEARFUL|DISGUSTED|SURPRISED|EMO_UNKNOWN|Speech|BGM|Applause|Laughter|Cry|Sneeze|Breath|Cough|Sing|Speech_Noise|GBG|Event_UNK|withitn|woitn)\|>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    string? ResponseText(JsonElement root)
    {
        try
        {
            if (!Voice) return ChatText(root);
            if (Profile.Protocol == "hy")
            {
                static bool Completed(JsonElement obj) =>
                    !obj.TryGetProperty("status", out var status) || status.ValueEquals("completed");
                if (!root.TryGetProperty("output", out var output) || !Completed(root) || !Completed(output))
                    throw new HubException("语音转写未完成，请检查模型权限。", reason: "incomplete");
                return Field(output, "text");
            }
            if (Profile.Protocol is "deepseek-asr" or Providers.SiliconAsrProtocol) return Field(root, "text");
            return Target.IsBailianAudioAsr ? BailianAudioText(root) : ChatText(root);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            throw new HubException("返回数据异常，请检查接口协议和模型配置。", reason: "invalid_response");
        }
    }

    public async Task<string> RecognizeAsync(byte[] wav, CancellationToken ct, SpeechHints? hints = null,
        ModelRequest? diagnostics = null)
    {
        if (!Voice) throw new InvalidOperationException();
        using var data = await SendAsync(Target.EffectiveRequest, AudioPayload(wav, hints), ct, diagnostics,
            disableDashScopeSse: Target.IsBailianAudioAsr).ConfigureAwait(false);
        string? text = ResponseText(data.RootElement);
        if (EchoesKey(text)) throw new HubException("服务返回了敏感信息，已忽略。", reason: "sensitive_echo");
        if (text == null) throw new HubException("未收到转写文本，请检查接口协议。", reason: "missing_text");
        if (Profile.Provider == Providers.SiliconId && Profile.Model == Providers.SiliconSenseVoice)
        {
            text = SenseVoiceTags.Replace(text, "");
            if (EchoesKey(text)) throw new HubException("服务返回了敏感信息，已忽略。", reason: "sensitive_echo");
        }
        if (UsesSpeechHints && (EchoesInstruction(text, hints?.Context) ||
            hints?.Vocabulary is { Count: >= 8 } words && text.Length >= 16 &&
            CaptionText.MatchKey(text).Contains(string.Join(" ", words.Take(8).Select(CaptionText.MatchKey)), StringComparison.OrdinalIgnoreCase)))
            throw new HubException("识别服务回显了提示词或热词，已忽略。", reason: "instruction_echo");
        return text.Trim();
    }

    public static string Explain(Exception ex) => ex switch
    {
        HubException => ex.Message,
        OperationCanceledException => "请求超时。",
        HttpRequestException => "无法连接服务，请检查网络和 API 地址。",
        _ => "返回数据异常，请检查接口协议和模型配置。"
    };
}
