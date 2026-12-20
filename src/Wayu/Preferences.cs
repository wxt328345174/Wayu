using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wayu;

public sealed record Region(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Within(int w, int h) => Width > 0 && Height > 0 && X >= 0 && Y >= 0 && Width <= w - X && Height <= h - Y;
}

public sealed record Options
{
    public const string DefaultBackground = "#808080";
    public const int DefaultBackgroundOpacity = 15;
    public const int DefaultHistoryKey = 0x70; // F1
    public const int DefaultLockKey = 0x71; // F2
    public const int DefaultTalkKey = 'V';
    public bool AutoCheckUpdates { get; set; } = true;
    public bool SupportCollapsed { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public const int DefaultPauseKey = 0x72; // F3
    public int PauseKey { get; set; } = DefaultPauseKey;
    public const int DefaultAreaKey = 0x73; // F4
    public int AreaKey { get; set; } = DefaultAreaKey;
    public string ChatDisplay { get; set; } = "";
    public int ScreenW { get; set; }
    public int ScreenH { get; set; }
    public Region? Chat { get; set; }
    // The old field is only a rollback preference for the official Tencent address.
    public string Model { get; set => field = value == "hy-mt3-plus" ? value : "hy-mt3-lite"; } = "hy-mt3-lite";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelAccounts? Services { get; set; }
    // Remember non-secret per-provider drafts and Credential GUIDs so switching vendors does not lose saved keys.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ModelProfile>? SavedModels { get; set; }
    // An absent override follows the built-in prompt, including on older installations.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EnglishPrompt
    {
        get;
        set
        {
            var text = value?.Trim().ReplaceLineEndings("\n");
            field = text is { Length: > 0 and <= Lexicon.MaxEnglishPromptLength } && text != Lexicon.DefaultEnglishPrompt
                ? text : null;
        }
    }
    // Only the public allocation identifier may be persisted here. Never accept a pasted API secret.
    public string BillingKeyId { get; set => field = Providers.IsAllocationKeyId(value) ? value : ""; } = "";
    public string TeamInput { get; set; } = "";
    public string Microphone { get; set; } = "";
    public int PushToTalk { get; set; } = DefaultTalkKey;
    public bool DictationEnabled { get; set; }
    public int DictationKey { get; set; } = TalkKey.Mouse4;
    public bool TextEnabled { get; set; } = true;
    public string ChatNickname { get; set; } = "";
    // Keep the existing cable preference. A saved talk key never opts in to mic capture.
    [JsonPropertyName("CableVoiceEnabled")]
    public bool TeamVoiceEnabled { get; set; }
    public string TeamVoiceLanguage { get; set => field = Lexicon.NormalizeTeamLanguage(value); } = Lexicon.LanguageAuto;
    public string TermStyle { get; set => field = Lexicon.NormalizeTermStyle(value); } = Lexicon.TermStyleOfficial;
    public bool SelfVoiceEnabled { get; set; }
    internal bool NeedsMicrophone => SelfVoiceEnabled || DictationEnabled;
    internal bool AnyVoiceEnabled => TeamVoiceEnabled || SelfVoiceEnabled;
    public bool Locked { get; set; } = true;
    public int LockKey { get; set; } = DefaultLockKey;
    public bool HistoryEnabled { get; set; } = true;
    public int HistoryKey { get; set; } = DefaultHistoryKey;
    public double Font { get; set; } = 18;
    public string CaptionBackground
    {
        get;
        set => field = value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit)
            ? value.ToUpperInvariant() : DefaultBackground;
    } = DefaultBackground;
    // The legacy CaptionOpacity faded the text as well. Start the new background independently.
    public int BackgroundOpacity { get; set => field = Math.Clamp(value, 0, 100); } = DefaultBackgroundOpacity;
    public double? Left { get; set; }
    public double? Top { get; set; }
    internal void CopyCaptionAppearance(Options source)
    {
        Left = source.Left;
        Top = source.Top;
        Locked = source.Locked;
        Font = source.Font;
        CaptionBackground = source.CaptionBackground;
        BackgroundOpacity = source.BackgroundOpacity;
    }
    public bool SizeMatches(int w, int h) => Chat == null || (ScreenW == w && ScreenH == h);
    public Region ChatArea(int w, int h) => Chat ?? ChatPreset(w, h);
    internal static Region ChatPreset(int w, int h)
    {
        int top = (int)Math.Round(1104 * h / 1440d);
        return new(0, top, (int)Math.Round(556 * w / 2560d), Math.Max(1, h - top));
    }
    public void ResetAreas()
    {
        ChatDisplay = "";
        ScreenW = ScreenH = 0;
        Chat = null;
    }
    public void Apply(Region box, int w, int h, string display = "")
    {
        if (!box.Within(w, h)) throw new ArgumentException();
        ChatDisplay = display;
        ScreenW = w; ScreenH = h;
        Chat = box;
    }
    static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    static readonly string FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Wayu", "settings.json");
    public static Options Load() => Load(FileName);
    internal static Options Load(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var options = root.Deserialize<Options>() ?? throw new JsonException();
            // Only a real pre-upgrade file may consult the shared legacy credential.
            if (options.Services == null && (root.TryGetProperty(nameof(Services), out _) ||
                !root.TryGetProperty(nameof(Model), out var old) || old.GetString() is not ("hy-mt3-lite" or "hy-mt3-plus")))
                options.Services = ModelAccounts.Defaults();
            return options;
        }
        // Only a fresh install preselects audio. Missing fields in older files must stay off.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new() { Services = ModelAccounts.Defaults(), TeamVoiceEnabled = true, SelfVoiceEnabled = true, DictationEnabled = true };
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new() { Services = ModelAccounts.Defaults() };
        }
    }
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this, IndentedJson));
        File.Move(FileName + ".tmp", FileName, true);
    }
}

internal interface IModelVault
{
    string? Read(string target);
    bool Write(string target, string key);
}

internal sealed class Vault : IModelVault
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags, Type;
        public string Target;
        public nint Comment;
        public long Written;
        public int Size;
        public nint Blob;
        public uint Persist, Count;
        public nint Attributes, Alias;
        public string User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, uint type, uint flags, out nint data);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(nint ptr);

    public string? Read(string target)
    {
        if (!CredRead(target, 1, 0, out var data)) return Marshal.GetLastWin32Error() == 1168 ? "" : null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(data);
            return Marshal.PtrToStringUni(credential.Blob, credential.Size / 2) ?? "";
        }
        finally { CredFree(data); }
    }
    public bool Write(string target, string key)
    {
        if (key.Length == 0) return CredDelete(target, 1, 0) || Marshal.GetLastWin32Error() == 1168;
        var c = new Credential
        {
            Type = 1,
            Target = target,
            User = "Wayu",
            Persist = 2,
            Size = key.Length * 2,
            Blob = Marshal.StringToCoTaskMemUni(key)
        };
        try { return CredWrite(ref c, 0); }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(c.Blob); }
    }
}
