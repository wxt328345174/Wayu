using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wayu;

// The executable pins its author's public key. Only data is carried by an update.
// A session owns one snapshot even when Wayu.lang changes underneath it.
internal sealed record LanguageData(int Schema, int Revision, int Feishu, string[] Contexts,
    string[] Prompts, string[][] Rows, Dictionary<string, int>[]? Vocabularies = null);

internal readonly record struct LanguageSnapshot(LanguagePack Pack, string State)
{
    internal int Revision => Pack.Data.Revision;
    internal bool External => State == "updated";
}

internal sealed class LanguagePack
{
    internal const int MaxSpeechWords = 2000;
    internal LanguageData Data { get; }
    // Two packs can share a revision yet differ in prompts or terminology.
    string? contentId;
    internal string ContentId => contentId ??= Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Data)));
    internal TermBook HongKong { get; }
    internal TermBook Japan { get; }
    internal string[] Chinese { get; }
    internal string[] HongKongVoice { get; }
    internal string[] JapanVoice { get; }

    internal LanguagePack(LanguageData data)
    {
        if (data is not { Schema: 1, Revision: > 0, Feishu: > 0, Contexts.Length: 3, Prompts.Length: 4, Rows.Length: > 0 } ||
            data.Contexts.Concat(data.Prompts).Any(s => string.IsNullOrWhiteSpace(s) || s.Any(char.IsControl)) ||
            data.Contexts.Any(s => s.EnumerateRunes().Count() > 400) ||
            data.Prompts.Any(s => !s.All(char.IsAscii)) ||
            data.Rows.Any(row => row is not { Length: 7 } || row.Any(s => s == null || s.Any(char.IsControl))
                || string.IsNullOrWhiteSpace(row[0]) || string.IsNullOrWhiteSpace(row[1])))
            throw new InvalidDataException();

        Data = data;
        // Signed lists follow the same order as Contexts. Legacy packs and source
        // builds derive neutral hints from the glossary without per-term overrides.
        if (data.Vocabularies is { } lists && (lists.Length != 3 || lists.Any(list =>
            list == null || list.Values.Any(weight => weight <= 0)))) throw new InvalidDataException();
        HongKongVoice = Words(0, 3, 1);
        JapanVoice = Words(1, 5, 3);
        Chinese = Words(2, 1);
        HongKong = new(data.Rows, false);
        Japan = new(data.Rows, true);

        string[] Words(int index, params int[] columns)
        {
            var words = data.Vocabularies?[index].Keys.ToArray() ??
                columns.SelectMany(c => data.Rows.SelectMany(row => TermBook.Names(row, c)))
                    .DistinctBy(TermBook.Normalize).ToArray();
            // These limits belong to the Qwen Audio vocabulary API, not the source dictionary.
            if (words.Length is 0 or > MaxSpeechWords ||
                words.Any(w => string.IsNullOrWhiteSpace(w) || w.Any(char.IsControl) ||
                    (w.All(char.IsAscii) ? w.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 7
                                         : w.EnumerateRunes().Count() > 15)) ||
                words.DistinctBy(TermBook.Normalize).Count() != words.Length)
                throw new InvalidDataException();
            return words;
        }
    }

    // P-256 SPKI followed by the fixed-width signature and the signed gzip payload.
    const int KeyBytes = 91, Header = KeyBytes + 64;
    // A checkout builds with the published vocabulary and basic task instructions.
    // Release builds supply the signed snapshot instead. Both trust the same update key.
    internal static LanguagePack ReadSourceDefaults(Stream vocabulary)
    {
        using var reader = new StreamReader(vocabulary);
        if (reader.ReadLine() != "分类\t中文标准名\t中文别名\t英文标准名\t英文别名\t日文标准名\t日文别名")
            throw new InvalidDataException();
        var rows = new List<string[]>();
        while (reader.ReadLine() is { } line) rows.Add(line.Split('\t'));
        static string Incoming(string from) =>
            $"Translate the full VALORANT {from} message into concise, natural Simplified Chinese. Always use matching suggested terms verbatim. Keep subjects, numbers, negation, and damage vs HP. Output only the translation.";
        static string Outgoing(string to) =>
            $"Translate Chinese VALORANT comms into brief, {to} (use short callout phrases when natural, without dropping who/whom or changing meaning). Always use matching suggested terms verbatim. Keep numbers, negation, and damage vs HP. Output only the translation.";
        return new(new LanguageData(1, LanguageBaseline.Revision, LanguageBaseline.Feishu,
            ["Transcribe Chinese and English team chat.", "Transcribe Japanese and English team chat.", "Transcribe the Chinese player."],
            [Incoming("EN/ZH"), Incoming("JP/EN"), Outgoing("natural in-game English"), Outgoing("casual in-game Japanese")],
            rows.ToArray()));
    }

    static readonly Lazy<(byte[] Key, LanguagePack Pack)> BuiltIn = new(() =>
    {
        var assembly = typeof(LanguagePack).Assembly;
        var key = Convert.FromBase64String(
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqiW+hJ+Fb597dHMO4ZVOReKgq2DFO4v4x5pZjH20Bhvwgct68+7XImBVqzZFXj47k//no4oAu1iaIiKIxIRpSg==");
        using var stream = assembly.GetManifestResourceStream("Wayu.Language");
        if (stream == null)
        {
            using var vocabulary = assembly.GetManifestResourceStream("Wayu.Glossary") ?? throw new InvalidDataException();
            return (key, ReadSourceDefaults(vocabulary));
        }
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return (key, Decode(bytes.ToArray(), key));
    });
    internal static LanguagePack Default => BuiltIn.Value.Pack;
    internal const int MaxUpdateBytes = 16 * 1024 * 1024;
    internal static string LocalPath => Path.Combine(AppContext.BaseDirectory, "Wayu.lang");
    internal static LanguageSnapshot ReadLocal(string? path = null)
    {
        var (pack, state) = Load(path ?? LocalPath);
        return new(pack, state);
    }
    internal static LanguagePack VerifyUpdate(byte[] raw) => Decode(raw, BuiltIn.Value.Key);
    internal static LanguagePack Decode(byte[] raw, byte[] trustedKey)
    {
        if (raw.Length <= Header || !raw.AsSpan(0, KeyBytes).SequenceEqual(trustedKey))
            throw new InvalidDataException();
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(trustedKey, out _);
        if (!key.VerifyData(raw.AsSpan(Header), raw.AsSpan(KeyBytes, 64), HashAlgorithmName.SHA256))
            throw new CryptographicException();
        using var gzip = new GZipStream(new MemoryStream(raw, Header, raw.Length - Header), CompressionMode.Decompress);
        return new(JsonSerializer.Deserialize<LanguageData>(gzip) ?? throw new InvalidDataException());
    }

    internal static (LanguagePack Pack, string State) Load(string path)
        => Load(path, Default, BuiltIn.Value.Key);

    internal static (LanguagePack Pack, string State) Load(string path, LanguagePack baseline, byte[] trustedKey)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // Bound untrusted input before allocating. This is a transport guard, not a term limit.
            if (file.Length > MaxUpdateBytes) return (baseline, "oversize");
            byte[] raw = new byte[file.Length];
            file.ReadExactly(raw);
            var pack = Decode(raw, trustedKey);
            return pack.Data.Revision > baseline.Data.Revision ? (pack, "updated") : (baseline, "older");
        }
        catch (FileNotFoundException) { return (baseline, "builtin"); }
        catch (DirectoryNotFoundException) { return (baseline, "builtin"); }
        catch (CryptographicException) { return (baseline, "signature"); }
        catch (Exception e) when (e is InvalidDataException or JsonException or ArgumentException)
        { return (baseline, "invalid"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return (baseline, "unreadable"); }
    }
}
