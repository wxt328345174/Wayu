using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wayu;

internal sealed class ProfileStore(string home, string backups)
{
    static readonly string LocalRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    internal static readonly ProfileStore Local = new(Path.Combine(LocalRoot, "Wayu"),
        Path.Combine(LocalRoot, "WayuBackups", "Profiles"));
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    const string Settings = "settings.json", Prompts = "prompts.json", Glossary = "glossary.json";
    const string Schema = "SettingsSchema";
    string PathOf(string file) => Path.Combine(home, file);
    string Pending => PathOf("profile.pending");
    string? persisted;
    bool readOnly;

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

    static string? Revision(string? raw) => raw == null ? null : JsonNode.Parse(raw)?["ProfileRevision"]?.GetValue<string>();
    static bool IsSnapshotId(string id) => Guid.TryParseExact(id, "N", out _) ||
        id.Length == 48 && id[15] == '-' && id[..8].All(char.IsAsciiDigit) && id[8] == '-' &&
        id[9..15].All(char.IsAsciiDigit) && Guid.TryParseExact(id[16..], "N", out _);

    // Finish a pre-upgrade transaction before reading the old mode. New saves only replace settings.json.
    void RecoverLegacyTransaction()
    {
        if (Read(Pending) is not { } id) return;
        if (!IsSnapshotId(id)) throw new InvalidDataException();
        var folder = Path.Combine(backups, id);
        var aborted = Path.Combine(folder, "uncommitted.json");
        if (Revision(Read(PathOf(Settings))) != id &&
            !File.Exists(aborted) && !File.Exists(Path.Combine(folder, "proposed.json")))
        {
            var proposed = Path.Combine(folder, "personal.json");
            if (!File.Exists(proposed)) throw new InvalidDataException();
            // Validate both originals before restoring either. A retry can safely repeat the restoration.
            string? Prior(string file)
            {
                string path = Path.Combine(folder, file);
                var original = Read(path);
                if (original == null && !File.Exists(path + ".absent")) throw new InvalidDataException();
                return original;
            }
            void Restore(string file, string? original)
            {
                if (original == null) File.Delete(PathOf(file));
                else Write(PathOf(file), original);
            }
            string? prompts = Prior(Prompts), glossary = Prior(Glossary);
            Restore(Prompts, prompts);
            Restore(Glossary, glossary);
            File.Move(proposed, aborted);
        }
        File.Delete(Pending);
    }

    // Only the server selection used to live with prompts. Leave every other personal field for rollback.
    bool? LegacyMode()
    {
        try
        {
            if (Read(PathOf(Prompts)) is not { } raw) return null;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("Schema", out var schema) && schema.ValueKind == JsonValueKind.Number &&
                schema.TryGetInt32(out int version) && version == 1 &&
                root.TryGetProperty(nameof(Options.JapanMode), out var mode) &&
                mode.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return mode.GetBoolean();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    internal Options Open()
    {
        Options options = new() { Services = ModelAccounts.Defaults() };
        readOnly = false;
        try
        {
            RecoverLegacyTransaction();
            persisted = Read(PathOf(Settings));
            if (persisted != null)
            {
                using var doc = JsonDocument.Parse(persisted);
                var root = doc.RootElement;
                if (root.TryGetProperty(Schema, out var schema))
                {
                    if (!schema.TryGetInt32(out int version) || version != 1) throw new NotSupportedException();
                    return Options.Decode(root);
                }
                options = Options.Decode(root);
            }
            else if (!File.Exists(PathOf(Prompts)) && !File.Exists(PathOf(Glossary)) &&
                !File.Exists(PathOf("settings.previous.json")) && !Directory.Exists(backups))
            {
                return Options.Load(PathOf(Settings));
            }

            // Missing or damaged general settings must never restore microphone consent or old credentials.
            options.JapanMode = LegacyMode() ?? options.JapanMode;
            Save(options, migrating: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            readOnly = true;
            options.ProfileNotice = "配置文件损坏、版本较新或目录无法写入，已暂停保存以保护原文件。请检查配置和备份。";
        }
        return options;
    }

    internal void Save(Options options) => Save(options, migrating: false);

    void Save(Options options, bool migrating)
    {
        if (readOnly || File.Exists(Pending) || Read(PathOf(Settings)) != persisted) throw new IOException();
        var root = JsonSerializer.SerializeToNode(options, Json)!.AsObject();
        root[Schema] = 1;
        string settings = root.ToJsonString(Json);
        if (settings == persisted) return;
        Directory.CreateDirectory(home);
        if (persisted != null)
        {
            // Preserve the original settings beyond the first normal save, alongside legacy snapshots.
            string backup = PathOf("settings.previous.json");
            if (migrating)
            {
                string id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
                var folder = Directory.CreateDirectory(Path.Combine(backups, id));
                backup = Path.Combine(folder.FullName, Settings);
            }
            Write(backup, persisted);
        }
        Write(PathOf(Settings), settings);
        persisted = settings;
    }
}
