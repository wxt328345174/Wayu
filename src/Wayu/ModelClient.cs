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

// A session owns this immutable pair. The speech client is absent in text-only sessions.
public sealed class ModelServices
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

internal sealed class ModelClient(ModelEndpoint endpoint, string key, HttpClient? client = null)
{
    static readonly HttpClient Shared = CreateHttp(useProxy: true);
    static readonly HttpClient Loopback = CreateHttp(useProxy: false);

    static HttpClient CreateHttp(bool useProxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = useProxy,
        PooledConnectionLifetime = TimeSpan.FromMinutes(8), ConnectTimeout = TimeSpan.FromSeconds(4)
    }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    ModelProfile Profile => endpoint.Profile;
    public bool Voice => endpoint.Voice;
    public bool Configured => Profile.LocalWithoutKey || key.Length != 0;

    async Task<JsonDocument> SendAsync(Uri uri, HttpContent? payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, uri)
        { Content = payload };
        ct.ThrowIfCancellationRequested();
        if (!Profile.LocalWithoutKey)
        {
            endpoint.ValidateCredential(key);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        if (Profile.Protocol == "claude")
        {
            request.Headers.Add("anthropic-version", "2026-10-21");
            if (Profile.Workspace != "") request.Headers.Add("anthropic-workspace-id", Profile.Workspace);
        }
        var transport = client ?? (Profile.LocalWithoutKey ? Loopback : Shared);
        using var response = await transport.SendAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        int code = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
            throw new HubException(code switch
            {
                >= 300 and < 400 => "服务要求重定向，已停止请求。请核对 API 地址。",
                401 or 403 => "请检查密钥、地域和模型权限。",
                404 => "找不到接口或模型，请核对 API 地址和模型名称。",
                429 => "请求限流或额度不足。",
                _ => $"服务请求未成功（{code}）。"
            }, code);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (payload != null && bytes.Length > 256 * 1024) throw new HubException("服务返回的数据过大。");
        var data = JsonDocument.Parse(bytes);
        if (data.RootElement.ValueKind != JsonValueKind.Object ||
            data.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            data.Dispose();
            throw new HubException("请求未完成，请检查接口与模型权限。");
        }
        return data;
    }

    // A proxy may echo credentials even on a successful response. Keep them out of the UI,
    // the saved model name and the text forwarded from recognition to another service.
    static readonly string[] ExcludedModelTerms =
        ["embedding", "image", "tts", "realtime", "moderation", "video", "rerank"];

    bool EchoesKey(string? text) => !Profile.LocalWithoutKey && Providers.ContainsKey(text, key);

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
            throw new HubException("模型未返回完整的文本。");
        return Field(message, "content");
    }

    static string? ClaudeText(JsonElement root)
    {
        if (Field(root, "stop_reason") != "end_turn") throw new HubException("模型未返回完整的译文。");
        var blocks = root.GetProperty("content").EnumerateArray().ToArray();
        if (blocks.Any(b => Field(b, "type") is not ("text" or "thinking" or "redacted_thinking")))
            throw new HubException("模型返回了不支持的内容。");
        return string.Concat(blocks.Where(b => Field(b, "type") == "text").Select(b => Field(b, "text")));
    }

    public async Task<string> TranslateAsync(string text, CancellationToken ct, bool toEnglish = false,
        string? englishPrompt = null)
    {
        if (Voice) throw new InvalidOperationException();
        var prompt = toEnglish ? Lexicon.EnglishPrompt(text, englishPrompt) : Lexicon.Prompt(text);
        var body = new Dictionary<string, object>
        {
            ["model"] = Profile.Model, ["messages"] = new[] { new { role = "user", content = prompt } }
        };
        if (Profile.Protocol == "claude") body["max_tokens"] = 1024;
        if (Profile.Provider == "deepseek") body["thinking"] = new { type = "disabled" };
        if (Profile is { Provider: "bailian", Model: "qwen-flash" } or { Provider: "silicon", Model: Providers.SiliconChat })
            body["enable_thinking"] = false;
        using var data = await SendAsync(endpoint.Request, JsonContent.Create(body), ct).ConfigureAwait(false);
        string? content = Profile.Protocol == "claude" ? ClaudeText(data.RootElement) : ChatText(data.RootElement);
        if (EchoesKey(content)) throw new HubException("服务返回了敏感信息，已忽略。");
        if (string.IsNullOrWhiteSpace(content) || content.Length > 500) throw new HubException("翻译结果为空或过长。");
        string result = Regex.Replace(content.Trim(), @"\s+", " ");
        if (toEnglish && (result.StartsWith('/') || result.Any(char.IsControl) ||
            Language.Classify(result, Source.Voice) != ActionKind.Translate))
            throw new HubException("没有得到完整的英文译文，未复制。");
        return result;
    }

    HttpContent AudioPayload(byte[] wav)
    {
        if (Profile.Protocol == "hy")
            return JsonContent.Create(new
            {
                model = Profile.Model, source_type = 1, voice_encode_format = "wav", data_len = wav.Length, data = wav
            });
        if (Profile.Protocol == "qwen")
        {
            var audio = new { type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(wav) } };
            return JsonContent.Create(new { model = Profile.Model, messages = new[] { new { role = "user", content = new[] { audio } } } });
        }
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        return new MultipartFormDataContent { { new StringContent(Profile.Model), "model" }, { file, "file", "voice.wav" } };
    }

    public async Task<string> RecognizeAsync(byte[] wav, CancellationToken ct)
    {
        if (!Voice) throw new InvalidOperationException();
        using var data = await SendAsync(endpoint.Request, AudioPayload(wav), ct).ConfigureAwait(false);
        var root = data.RootElement;
        string? text;
        if (Profile.Protocol == "hy")
        {
            static bool Completed(JsonElement obj) =>
                !obj.TryGetProperty("status", out var status) || status.ValueEquals("completed");
            if (!root.TryGetProperty("output", out var output) || !Completed(root) || !Completed(output))
                throw new HubException("语音转写未完成，请检查模型权限。");
            text = Field(output, "text");
        }
        else text = Profile.Protocol == "qwen" ? ChatText(root) : Field(root, "text");
        if (EchoesKey(text)) throw new HubException("服务返回了敏感信息，已忽略。");
        return text?.Trim() ?? throw new HubException("未收到转写文本，请检查接口协议。");
    }

    public async Task<string[]> ModelsAsync(CancellationToken ct)
    {
        var list = endpoint.Directory ?? throw new HubException("未设置模型列表路径，可手动填写模型名称。");
        bool ali = Profile.Provider == "bailian";
        bool claude = Profile.Protocol == "claude";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int page = 1; page <= 20; page++)
        {
            string query = Profile.Provider switch
            {
                "bailian" => $"?capabilities={(Voice ? "ASR" : "TG")}&page_size=50&page_no={page}",
                "silicon" => Voice ? "?sub_type=speech-to-text" : "?sub_type=chat",
                _ when claude && cursor != null => "?after_id=" + Uri.EscapeDataString(cursor),
                _ => ""
            };
            using var document = await SendAsync(new Uri(list.AbsoluteUri + query), null, ct).ConfigureAwait(false);
            var root = document.RootElement;
            var items = ali ? root.GetProperty("output").GetProperty("models") : root.GetProperty("data");
            foreach (var item in items.EnumerateArray())
            {
                string? id = Field(item, ali ? "model" : "id");
                if (id == null || EchoesKey(id) || !Providers.ValidModel(id) || Field(item, "status") is "offline" or "retired" or "disabled") continue;
                if (Matches(id)) ids.Add(id);
                if (ids.Count >= 2000) break;
            }
            if (ids.Count >= 2000 || items.GetArrayLength() == 0) break;
            if (ali && root.GetProperty("output").TryGetProperty("total", out var total) && page * 50 < total.GetInt32()) continue;
            if (!claude || !root.TryGetProperty("has_more", out var more) || !more.GetBoolean()) break;
            string? next = Field(root, "last_id");
            if (next is not { Length: > 0 and <= 240 } || next == cursor) break;
            cursor = next;
        }
        return ids.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    bool Matches(string id)
    {
        if (Voice && Profile.Provider == "tencent") return id == Providers.HyAsr;
        if (Voice && Profile.Provider == "bailian") return ModelEndpoint.QwenSync(id);
        var lower = id.ToLowerInvariant();
        foreach (var term in ExcludedModelTerms)
            if (lower.Contains(term, StringComparison.Ordinal)) return false;
        bool asr = lower.Contains("transcribe") || lower.Contains("whisper") || lower.Contains("asr") || lower.Contains("sensevoice");
        if (!Voice) return !asr;
        if (lower.Contains("live") || lower.Contains("filetrans")) return false;
        // Compatible servers can expose arbitrary aliases. Only the official OpenAI catalog
        // needs a strict ASR filter since it also returns unrelated general-purpose models.
        return asr || Profile.Provider != "openai" && !lower.StartsWith("gpt-") && !lower.Contains("chat");
    }

    public static string Explain(Exception ex) => ex switch
    {
        HubException => ex.Message,
        OperationCanceledException => "请求超时。",
        HttpRequestException => "无法连接服务，请检查网络和 API 地址。",
        _ => "返回数据异常，请检查接口协议和模型配置。"
    };
}
