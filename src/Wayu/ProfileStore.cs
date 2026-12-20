using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wayu;

// Only language customizations travel with an export. Never include accounts, device IDs or nicknames.
internal sealed record PromptFile(int Schema, bool JapanMode, string? EnglishPrompt, string? JapanesePrompt,
    PromptRules HongKongRules, PromptRules JapanRules, Dictionary<string,string> Defaults)
{
    internal static PromptFile From(Options o) => new(1, o.JapanMode, o.EnglishPrompt, o.JapanesePrompt,
        o.HongKongRules ?? new(), o.JapanRules ?? new(), o.PromptDefaults ?? new());

    internal void Apply(Options o)
    {
        o.JapanMode = JapanMode;
        o.EnglishPrompt = EnglishPrompt;
        o.JapanesePrompt = JapanesePrompt;
        o.HongKongRules = HongKongRules;
        o.JapanRules = JapanRules;
        o.PromptDefaults = new(Defaults);
    }

    internal void Validate()
    {
        ProfileStore.CheckSchema(Schema);
        if (Defaults == null || Defaults.Count > 200 || Defaults.Any(p => p.Value == null || p.Value.Length > 4000) ||
            EnglishPrompt?.Length > 1200 || JapanesePrompt?.Length > 1200) throw new InvalidDataException();
        foreach (var r in new[] { HongKongRules, JapanRules })
        {
            if (r == null || r.ChatPrompt?.Length > 1200 || r.VoicePrompt?.Length > 1200 ||
                r.VoiceContext?.Length > 900 || r.DictationContext?.Length > 900 ||
                r.HistoryTemplate?.Length > 1200 || r.TermTemplate?.Length > 1200 || r.SpeechHistoryTemplate?.Length > 900 ||
                r.VoiceWords?.Length > 4000 || r.DictationWords?.Length > 4000 ||
                r.TermTemplate != null && !TranslationPlan.ValidTemplate("format", r.TermTemplate) ||
                r.HistoryTemplate != null && !TranslationPlan.ValidTemplate("history", r.HistoryTemplate) ||
                r.SpeechHistoryTemplate != null && !TranslationPlan.ValidTemplate("speechHistory", r.SpeechHistoryTemplate))
                throw new InvalidDataException();
        }
    }
}

internal sealed record GlossaryFile(int Schema, GameTerm[] Terms)
{
    internal void Validate()
    {
        ProfileStore.CheckSchema(Schema);
        if (Terms == null || Terms.Length > 2000 || Terms.Any(t => t?.Valid() != true) ||
            Terms.DistinctBy(t => t.Id).Count() != Terms.Length) throw new InvalidDataException();
    }
}

internal sealed record PersonalProfile(PromptFile Prompts, GlossaryFile Glossary)
{
    internal static PersonalProfile From(Options o) => new(PromptFile.From(o), new(1, o.PersonalTerms));
    internal void Apply(Options o)
    {
        Prompts.Apply(o);
        o.PersonalTerms = Glossary.Terms;
    }

    internal static PersonalProfile Parse(string json)
    {
        var profile = JsonSerializer.Deserialize<PersonalProfile>(json);
        if (profile?.Prompts == null || profile.Glossary == null) throw new InvalidDataException();
        profile.Prompts.Validate();
        profile.Glossary.Validate();
        return profile;
    }

    internal string Export() => JsonSerializer.Serialize(this, ProfileStore.Json);
}

internal sealed class ProfileStore(string home, string backups)
{
    static readonly string LocalRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    internal static readonly ProfileStore Local = new(Path.Combine(LocalRoot, "Wayu"),
        Path.Combine(LocalRoot, "WayuBackups", "Profiles"));
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    const string Settings = "settings.json", Prompts = "prompts.json", Glossary = "glossary.json";
    const string Marker = "ProfileRevision";
    internal bool Reserved(string file)
    {
        var path = Path.GetFullPath(file);
        return new[] { home, backups }.Any(dir => path.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
    }
    string PathOf(string file) => Path.Combine(home, file);
    string Pending => PathOf("profile.pending");
    string? revision;
    bool readOnly;
    internal static void CheckSchema(int value)
    {
        if (value > 1) throw new NotSupportedException();
        if (value != 1) throw new InvalidDataException();
    }

    static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // Same-volume atomic replacement, including when the destination is still absent.
    static void Write(string path, string content)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(content);
                writer.Flush();
                stream.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }

    static string? Revision(string? raw) => raw == null ? null : JsonNode.Parse(raw)?[Marker]?.GetValue<string>();
    static bool IsSnapshotId(string id) => Guid.TryParseExact(id, "N", out _) ||
        id.Length == 48 && id[15] == '-' && id[..8].All(char.IsAsciiDigit) && id[8] == '-' &&
        id[9..15].All(char.IsAsciiDigit) && Guid.TryParseExact(id[16..], "N", out _);

    static bool Broken(Exception ex) => ex is InvalidDataException or JsonException or InvalidOperationException;

    // settings.json is the commit point. Until it is replaced, interrupted writes are rolled back.
    void Recover()
    {
        if (Read(Pending) is not { } id) return;
        if (!IsSnapshotId(id)) throw new InvalidDataException();
        var folder = Path.Combine(backups, id);
        if (Revision(Read(PathOf(Settings))) != id)
        {
            if (File.Exists(Path.Combine(folder, "uncommitted.json")) || File.Exists(Path.Combine(folder, "proposed.json"))) { File.Delete(Pending); return; }
            if (!File.Exists(Path.Combine(folder, "personal.json"))) throw new InvalidDataException();
            foreach (var file in new[] { Prompts, Glossary })
            {
                string prior = Path.Combine(folder, file);
                if (Read(prior) is { } original) Write(PathOf(file), original);
                else if (File.Exists(prior + ".absent")) File.Delete(PathOf(file));
                else throw new InvalidDataException();
            }
            File.Move(Path.Combine(folder, "personal.json"), Path.Combine(folder, "uncommitted.json"));
        }
        File.Delete(Pending);
    }

    PersonalProfile? Snapshot()
    {
        if (!Directory.Exists(backups)) return null;
        foreach (var file in new DirectoryInfo(backups).EnumerateDirectories()
            .Where(d => IsSnapshotId(d.Name))
            .Select(d => new FileInfo(Path.Combine(d.FullName, "personal.json")))
            .Where(f => f.Exists).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try { return PersonalProfile.Parse(File.ReadAllText(file.FullName)); }
            catch (Exception ex) when (Broken(ex)) { }
        }
        return null;
    }

    internal Options Open()
    {
        Options options = new() { Services = ModelAccounts.Defaults() };
        try
        {
            Recover();
            string? raw = Read(PathOf(Settings));
            string? prompts = Read(PathOf(Prompts)), terms = Read(PathOf(Glossary));
            bool existing = prompts != null || terms != null || Directory.Exists(backups);
            Options original;
            try
            {
                revision = Revision(raw);
                original = raw != null ? Options.Decode(raw) : existing ? options : Options.Load(PathOf(Settings));
            }
            catch (Exception ex) when (Broken(ex))
            {
                // Don't roll credentials or audio consent back to an older snapshot.
                readOnly = true;
                original = options;
            }
            options = original with { };
            bool repair = false;
            if (existing || revision != null)
            {
                PersonalProfile? backup = null;
                T? ReadPart<T>(string? data, Action<T> validate, Func<PersonalProfile,T> select) where T : class
                {
                    try
                    {
                        var part = data == null ? null : JsonSerializer.Deserialize<T>(data);
                        if (part == null) throw new InvalidDataException();
                        validate(part);
                        return part;
                    }
                    catch (Exception ex) when (Broken(ex))
                    {
                        repair = true;
                        backup ??= Snapshot();
                        if (backup != null) return select(backup);
                        if (data != null && revision == null) throw;
                        return null;
                    }
                }
                var p = ReadPart<PromptFile>(prompts, x => x.Validate(), x => x.Prompts);
                var g = ReadPart<GlossaryFile>(terms, x => x.Validate(), x => x.Glossary);
                p?.Apply(options);
                if (g != null) options.PersonalTerms = g.Terms;
                // Older executables drop the revision and fields they do not know about.
                // Keep the two independent files authoritative. Capture old edits before merging.
                if (revision == null && raw != null && (p != null || g != null))
                    MergeLegacy(options, original);
            }
            if (readOnly)
            {
                options.ProfileNotice = "通用设置无法读取，已暂停保存以保护原文件。请检查 settings.json。";
                return options;
            }
            if (raw != null || prompts != null || terms != null || repair)
            {
                PromptCatalog.TrackExisting(options);
                Save(options);
                if (repair) options.ProfileNotice = "已从备份或兼容设置恢复个人配置，请核对提示词和词库。";
            }
        }
        catch (Exception ex) when (Broken(ex) || ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            readOnly = true;
            options.ProfileNotice = "配置文件损坏、版本较新或目录无法写入，已暂停保存以保护原文件。请检查配置和备份。";
        }
        return options;
    }

    static void MergeLegacy(Options current, Options old)
    {
        // A reset to defaults in an older build must not erase a more recent customization.
        if (old.EnglishPrompt != null) current.EnglishPrompt = old.EnglishPrompt;
        if (old.JapanesePrompt != null) current.JapanesePrompt = old.JapanesePrompt;
        if (old.PersonalTerms.Length > 0)
            current.PersonalTerms = [.. old.PersonalTerms.Concat(current.PersonalTerms).DistinctBy(t => t.Id)];
        current.HongKongRules = MergeRules(current.HongKongRules, old.HongKongRules);
        current.JapanRules = MergeRules(current.JapanRules, old.JapanRules);
    }

    static PromptRules MergeRules(PromptRules current, PromptRules? old)
    {
        if (old == null || old == new PromptRules()) return current;
        return old with
        {
            VoicePrompt = old.VoicePrompt ?? current.VoicePrompt, ChatPrompt = old.ChatPrompt ?? current.ChatPrompt,
            TermTemplate = old.TermTemplate ?? current.TermTemplate, HistoryTemplate = old.HistoryTemplate ?? current.HistoryTemplate,
            SpeechHistoryTemplate = old.SpeechHistoryTemplate ?? current.SpeechHistoryTemplate,
            VoiceWords = old.VoiceWords ?? current.VoiceWords, DictationWords = old.DictationWords ?? current.DictationWords,
            DictationContext = old.DictationContext ?? current.DictationContext, VoiceContext = old.VoiceContext ?? current.VoiceContext
        };
    }

    internal void Save(Options options)
    {
        if (readOnly) throw new IOException();
        Directory.CreateDirectory(home);
        Recover();
        var profile = PersonalProfile.From(options);
        profile.Prompts.Validate();
        profile.Glossary.Validate();
        string prompts = JsonSerializer.Serialize(profile.Prompts, Json);
        string glossary = JsonSerializer.Serialize(profile.Glossary, Json);
        string? oldSettings = Read(PathOf(Settings)), oldPrompts = Read(PathOf(Prompts)), oldGlossary = Read(PathOf(Glossary));
        if (Revision(oldSettings) != revision) throw new IOException();
        bool changed = revision == null || oldPrompts != prompts || oldGlossary != glossary;
        string id = changed ? $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}" : revision!;
        // Preserve the legacy projection for rollback. All current builds read the sidecars first.
        var mirror = JsonSerializer.SerializeToNode(options, Json)!.AsObject();
        mirror[Marker] = id;
        string settings = mirror.ToJsonString(Json);
        if (!changed)
        {
            if (oldSettings != settings)
            {
                if (oldSettings != null) Write(PathOf("settings.previous.json"), oldSettings);
                Write(PathOf(Settings), settings);
            }
            return;
        }

        var folder = Directory.CreateDirectory(Path.Combine(backups, id)).FullName;
        if (oldSettings != null) Write(Path.Combine(folder, Settings), oldSettings);
        foreach (var (name, previous) in new[] { (Prompts, oldPrompts), (Glossary, oldGlossary) })
            Write(Path.Combine(folder, previous == null ? name + ".absent" : name), previous ?? "");
        Write(Path.Combine(folder, "proposed.json"), profile.Export());
        Write(Pending, id);
        try
        {
            File.Move(Path.Combine(folder, "proposed.json"), Path.Combine(folder, "personal.json"));
            if (prompts != oldPrompts) Write(PathOf(Prompts), prompts);
            if (glossary != oldGlossary) Write(PathOf(Glossary), glossary);
            Write(PathOf(Settings), settings);
            revision = id;
        }
        catch
        {
            Recover();
            throw;
        }
        // Never report a committed credential update as failed because journal cleanup failed.
        try { File.Delete(Pending); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
