using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

// No secrets in these records. Keys live in Windows Credential Manager.
public sealed record ModelProfile
{
    public string Provider { get; init; } = "";
    public string Address { get; init; } = "";
    public string Model { get; init; } = "";
    public string Protocol { get; init; } = "";
    public string ModelsPath { get; init; } = "";
    public string Workspace { get; init; } = "";
    public bool LocalWithoutKey { get; init; }
    public Guid Credential { get; init; }
}

public sealed record ModelAccounts(ModelProfile Translation, ModelProfile Speech)
{
    internal ModelProfile For(bool voice) => voice ? Speech : Translation;
    internal ModelAccounts Change(bool voice, ModelProfile item) =>
        voice ? this with { Speech = item } : this with { Translation = item };

    internal static ModelAccounts Defaults(string? legacy = null) =>
        new(Providers.Tencent.Preset(false) with { Model = legacy == "hy-mt3-plus" ? legacy : "hy-mt3-lite" },
            Providers.Tencent.Preset(true));
}

internal sealed record Provider(string Id, string Name, string Address, string[] Text, string[]? Audio = null,
    string TextProtocol = "chat", string AudioProtocol = "wav")
{
    public string[] Models(bool voice) => voice ? Audio ?? [] : Text;
    public ModelProfile Preset(bool voice) => new()
    {
        Provider = Id, Address = Address, Model = Models(voice).FirstOrDefault() ?? "",
        Protocol = voice ? AudioProtocol : TextProtocol
    };
}

internal static partial class Providers
{
    public const string HyAsr = "hy-asr-3.0";
    public const string QwenAsr = "qwen3-asr-flash";
    public const string SiliconChat = "deepseek-ai/DeepSeek-V4-Flash";
    public static readonly Provider Tencent = new("tencent", "腾讯云 TokenHub（广州）", "https://tokenhub.tencentmaas.com/v1",
        ["hy-mt3-lite", "hy-mt3-plus", "hy-mt3-pro"], [HyAsr], AudioProtocol: "hy");
    public static readonly Provider[] All =
    [
        Tencent,
        new("deepseek", "DeepSeek", "https://api.deepseek.com", ["deepseek-flash", "deepseek-v4-pro"]),
        new("silicon", "硅基流动", "https://api.siliconflow.cn/v1", [SiliconChat],
            ["FunAudioLLM/SenseVoiceSmall", "TeleAI/TeleSpeechASR"]),
        new("bailian", "阿里云百炼（北京）", "", ["qwen-flash"], [QwenAsr], AudioProtocol: "qwen"),
        new("openai", "OpenAI", "https://api.openai.com/v1", ["gpt-5.4-mini"], ["gpt-transcribe"]),
        new("anthropic", "Anthropic", "https://api.anthropic.com/v1", ["claude-haiku-5-5", "claude-sonnet-5-5"], TextProtocol: "claude"),
        new("compatible", "OpenAI 兼容", "", [], []),
        new("custom", "自定义接口", "", [], [])
    ];

    public static Provider? Find(string id, bool voice) => All.FirstOrDefault(p => p.Id == id && (!voice || p.Audio != null));
    public static readonly Dictionary<string, string> Protocols = new()
    {
        ["chat"] = "Chat Completions", ["claude"] = "Claude Messages", ["wav"] = "Audio Transcriptions",
        ["hy"] = "TokenHub 同步识别", ["qwen"] = "千问 ASR"
    };
    public static bool VoiceProtocol(string protocol) => protocol is "wav" or "hy" or "qwen";
    public static string BailianBase(string workspace) => workspace.Length == 0 ? "" :
        $"https://{workspace}.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";

    [GeneratedRegex(@"\Aak-[0-9]{8}-[0-9a-fA-F]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AllocationKeyIdPattern();

    internal static bool IsAllocationKeyId(string? value) =>
        value is { Length: 44 } && AllocationKeyIdPattern().IsMatch(value);

    internal static bool ContainsKey(string? text, string key) =>
        !string.IsNullOrEmpty(text) && key.Length > 0 &&
        (text == key || key.Length >= 8 && text.Contains(key, StringComparison.Ordinal));

    public static bool LooksLikeSecret(string value) =>
        value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("AKID", StringComparison.Ordinal) ||
        value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
        IsAllocationKeyId(value);

    public static bool ValidModel(string? name) => name is { Length: > 0 and <= 200 } &&
        !LooksLikeSecret(name) && !name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '?' or '#' or '\\' or '@');

    public static void ValidateKey(string key)
    {
        if (key.Length == 0) throw new HubException("请填写此服务的 API 密钥。");
        if (key.Length > 1200 || key.Any(c => c is < '!' or > '~') ||
            key.StartsWith("AKID", StringComparison.Ordinal) || IsAllocationKeyId(key))
            throw new HubException("请填写完整 API 密钥，不能使用 Key ID 或云账号凭据。");
    }
}

internal sealed partial record ModelEndpoint(bool Voice, ModelProfile Profile, Uri Request, Uri? Directory)
{
    // Bind credentials to the effective targets, including the model catalog, tenant and protocol.
    // Do not use a caller-supplied credential name, or a case-insensitive URL path comparison.
    public string Scope => string.Join('\n', Voice ? "speech" : "translation", Profile.Provider,
        Profile.Protocol, Profile.Workspace, Request.AbsoluteUri, Directory?.AbsoluteUri ?? "", Profile.LocalWithoutKey.ToString());

    public string Target(Guid credential) =>
        $"Wayu/Models/{(Voice ? "Speech" : "Translation")}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Scope)))}/{credential:N}";

    public bool OfficialTencent => Profile.Provider == "tencent" && Profile.Address == Providers.Tencent.Address;

    public void ValidateCredential(string key)
    {
        Providers.ValidateKey(key);
        if (Providers.ContainsKey(Profile.Model, key) || Providers.ContainsKey(Profile.Workspace, key) ||
            key.Length >= 8 && (Request.AbsolutePath.Contains(key, StringComparison.Ordinal) ||
                Directory?.AbsolutePath.Contains(key, StringComparison.Ordinal) == true))
            throw new HubException("请只在密钥栏中填写 API 密钥。");
    }

    static readonly Dictionary<string, string> Routes = new()
    {
        ["chat"] = "/chat/completions", ["claude"] = "/messages", ["wav"] = "/audio/transcriptions",
        ["hy"] = "/tenlai/asrproxy/hy/sentence_recognition", ["qwen"] = "/chat/completions"
    };

    [GeneratedRegex(@"\Ahttp://(127\.0\.0\.1|\[::1\])(:[0-9]{1,5})?(/|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex LocalAddressPattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,61}\z")]
    private static partial Regex BailianWorkspacePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]*\z")]
    private static partial Regex AnthropicWorkspacePattern();

    [GeneratedRegex(@"\Aqwen3-asr-flash(-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z")]
    private static partial Regex QwenSyncPattern();

    public static bool IsLocal(string? address) => address != null && LocalAddressPattern().IsMatch(address);

    static bool SafePath(string path) => path.Length <= 1024 && path.StartsWith('/') &&
        !path.Contains("//") && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.' or '~' or ':') &&
        path.Split('/').All(s => s is not ("." or "..") && !Providers.LooksLikeSecret(s));

    public static ModelEndpoint Resolve(ModelProfile profile, bool voice, bool requireModel = true)
    {
        var provider = Providers.Find(profile.Provider, voice) ?? throw new HubException("请选择支持此功能的服务厂商。");
        bool custom = provider.Id == "custom";
        if (profile.Protocol == null || !Routes.TryGetValue(profile.Protocol, out var route) ||
            Providers.VoiceProtocol(profile.Protocol) != voice ||
            !custom && profile.Protocol != (voice ? provider.AudioProtocol : provider.TextProtocol))
            throw new HubException("接口协议与所选服务不匹配。");

        var workspace = profile.Workspace;
        if (workspace == null || workspace.Length > 80 || Providers.LooksLikeSecret(workspace) ||
            (provider.Id switch
            {
                "bailian" => !BailianWorkspacePattern().IsMatch(workspace) ||
                    profile.Address != Providers.BailianBase(workspace),
                "anthropic" => !AnthropicWorkspacePattern().IsMatch(workspace),
                _ => workspace.Length > 0
            })) throw new HubException("请检查业务空间或工作区 ID。");

        string address = profile.Address ?? "";
        if (address.Length == 0) throw new HubException("请填写 API 地址。");
        bool local = IsLocal(address);
        if (local != profile.LocalWithoutKey || local && provider.Id is not ("compatible" or "custom"))
            throw new HubException("仅可显式启用本机免密接口，远程服务请使用 HTTPS。");
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        int slash = scheme < 0 ? -1 : address.IndexOf('/', scheme + 3);
        if (address.Length > 1024 || address.Any(c => c <= 32 || c >= 127 || c is '\\' or '@' or '#' or '?' or '%') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (!local && !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.UserInfo.Length > 0 || uri.Port == 0 || Providers.LooksLikeSecret(uri.Host) ||
            slash >= 0 && !SafePath(address[slash..]))
            throw new HubException("请使用完整的 HTTPS 地址，不含账号、密钥、查询参数或片段。");

        if (profile.ModelsPath == null || profile.ModelsPath.Length > 0 && (!custom || !SafePath(profile.ModelsPath)))
            throw new HubException("模型列表路径须从 / 开始，且与请求地址同源。");
        string model = profile.Model?.Trim() ?? "";
        if (requireModel)
        {
            if (!Providers.ValidModel(model)) throw new HubException("请选择或填写正确的模型名称。");
            if (provider.Id == "tencent" && voice && model != Providers.HyAsr)
                throw new HubException("腾讯云同步识别目前仅支持 hy-asr-3.0。");
            if (provider.Id == "bailian" && voice && !QwenSync(model))
                throw new HubException("请选择同步识别模型 qwen3-asr-flash。");
        }
        string root = uri.AbsoluteUri.TrimEnd('/');
        if (!custom)
        {
            if (root.EndsWith(route, StringComparison.Ordinal)) root = root[..^route.Length];
            else if (Routes.Values.Any(r => root.EndsWith(r, StringComparison.OrdinalIgnoreCase)))
                throw new HubException("API 地址与当前协议不匹配，请填写基址。");
            if (root.EndsWith("/v1/v1", StringComparison.OrdinalIgnoreCase))
                throw new HubException("API 地址中重复填写了 /v1。");
        }
        var request = new Uri(custom ? uri.AbsoluteUri : root + route);
        Uri? list = provider.Id switch
        {
            "custom" => profile.ModelsPath == "" ? null : new Uri(uri, profile.ModelsPath),
            "bailian" => new Uri(uri, "/api/v1/models"),
            _ => new Uri(root + "/models")
        };
        if (list != null && list.GetLeftPart(UriPartial.Authority) != request.GetLeftPart(UriPartial.Authority))
            throw new HubException("模型列表必须使用相同的服务地址。");
        return new(voice, profile with { Address = custom ? uri.AbsoluteUri : root, Model = model }, request, list);
    }

    public static bool QwenSync(string id) => QwenSyncPattern().IsMatch(id);
}
