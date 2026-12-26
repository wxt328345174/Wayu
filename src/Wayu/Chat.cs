using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

public enum Source { Chat, Voice, Dictation }
public enum ActionKind { Ignore, Translate, ShowOriginal }
// Increasing precedence for a reread of the same occurrence.
internal enum SpeakerEvidence { Unknown, Color, Nickname, Label, ConflictingTag }

// One handle per dispatched occurrence. Translation may finish before or after a correction.
internal sealed class ChatAuthor(string name)
{
    internal volatile string Name = name;
    internal SpeakerEvidence InitialIdentity { get; init; }
    internal bool? ExplicitChannel { get; init; }
    internal sealed record Route(string Channel, bool TeamColor);
    internal volatile Route? CurrentRoute;

    // One optional correction for this occurrence. Publish the original and translation
    // together so preview, overlay and history always read the same pair.
    internal volatile Message? Revision;
    internal long Id, At;
    internal bool Started, Delivered;
    internal ChatLine? Improved;
    internal CancellationTokenSource? QueueWait;
}

internal readonly record struct ChatMatchKey(string Channel, string Speaker, string Body, SpeakerEvidence Evidence,
    string Shape, ChatLine? Reading, ChatAuthor? Author = null, string? Alternate = null)
{
    internal bool FromSelf => Evidence is SpeakerEvidence.Color or SpeakerEvidence.Nickname or SpeakerEvidence.Label;
    internal bool Confirmed => Evidence is SpeakerEvidence.Nickname or SpeakerEvidence.Label;
    internal string? RereadChannel { get; init; }
}
public record ChatLine(string Channel, string Speaker, string Body)
{
    internal bool Eligible => !ChatParser.IsExcluded(Channel) && !string.IsNullOrWhiteSpace(Channel) &&
        !string.IsNullOrWhiteSpace(Speaker) && !string.IsNullOrWhiteSpace(Body) && Body.Length <= 220;
    internal static string NormalizeChannel(string channel) => Language.Fingerprint(channel) switch
    {
        "隊伍" => "队伍",
        "群組" => "群组",
        "全體" or "所有玩家" or "全体玩家" or "全體玩家" => "全体",
        "系統" => "系统",
        "密語" => "密语",
        "廣播" => "广播",
        var other => other
    };

    internal static bool IsKnownChannel(string channel) => NormalizeChannel(channel) is
        "队伍" or "全体" or "密语" or "TEAM" or "ALL" or "WHISPER";

    internal bool ColorSelf { get; init; }
    internal bool ColorTeam { get; init; }
    internal bool ColorAll { get; init; }
    internal string? ChannelCandidate { get; init; }
    internal ChatEvidence? Evidence { get; init; }
    internal SpeakerOutline? Outline { get; init; }
    internal bool Segmented { get; init; }
    internal ChatAuthor? Author { get; init; }
    internal string? DisplayBody { get; init; }

    SpeakerEvidence Identify(string? nickname)
    {
        if (ChatParser.IsSelfLabel(Speaker)) return SpeakerEvidence.Label;
        if (MatchesNickname(nickname)) return SpeakerEvidence.Nickname;
        if (HasConflictingTag(nickname)) return SpeakerEvidence.ConflictingTag;
        return ColorSelf ? SpeakerEvidence.Color : SpeakerEvidence.Unknown;
    }

    internal bool IsSelf(string? nickname) => Identify(nickname) is not (SpeakerEvidence.Unknown or SpeakerEvidence.ConflictingTag);

    bool HasConflictingTag(string? nickname)
    {
        if (string.IsNullOrWhiteSpace(nickname)) return false;
        string mine = Language.Fingerprint(nickname), seen = Language.Fingerprint(Speaker);
        int a = mine.IndexOf('#'), b = seen.IndexOf('#');
        if (a < 0 || b < 0) return false;
        int role = seen.IndexOf('(', b);
        return mine[(a + 1)..] != (role < 0 ? seen[(b + 1)..] : seen[(b + 1)..role]);
    }
    internal ChatMatchKey MatchKeyFor(string? nickname) => new(NormalizeChannel(Channel),
        Language.Fingerprint(Speaker), ChatTracker.NormalizeBody(Body), Identify(nickname), ChatTracker.ShapeBody(Body), this);

    internal bool MatchesNickname(string? nickname)
    {
        if (string.IsNullOrWhiteSpace(nickname)) return false;
        static string[] Parts(string name) => Language.Fingerprint(name).Split('#', 2);
        var mine = Parts(nickname);
        bool SameId(string name)
        {
            var sender = Parts(name);
            // Chat may omit the Riot ID tag. Respect it when both names include one.
            return mine[0].Length > 0 && mine[0] == sender[0] &&
                (mine.Length == 1 || sender.Length == 1 || mine[1] == sender[1]);
        }
        var normalized = Speaker.Normalize(NormalizationForm.FormKC).TrimEnd();
        if (SameId(normalized)) return true;
        int role = normalized.LastIndexOf('(');
        return role > 0 && normalized.EndsWith(')') &&
            !string.IsNullOrWhiteSpace(normalized[(role + 1)..^1]) &&
            normalized[(role + 1)..^1].IndexOfAny(['(', ')']) < 0 &&
            SameId(normalized[..role]);
    }
}
public record Message(long Id, long At, Source Source, string Speaker, string Original, string Translation, long? SoundEnd = null)
{
    internal long ReadyAt { get; init; }
    internal string? CaptureTrace { get; init; }
    internal ChatAuthor? Author { get; init; }
    public string Speaker { get => Author?.Name ?? field; init; } = Speaker;
    public string Chinese => Source == Source.Dictation ? Original : Translation;
    internal bool FromSelf => Source switch
    {
        Source.Dictation => true,
        Source.Chat => ChatParser.IsSelfLabel(Speaker),
        _ => false
    };
    internal string? Channel { get => Author?.CurrentRoute?.Channel ?? field; init; }
    internal bool TeamColor { get => Author?.CurrentRoute?.TeamColor ?? field; init; }
    internal bool JapaneseOutput { get; init; }
    internal CopyResult? Copy { get; init; }
    internal bool? SendKeysComplete { get; init; }
    internal bool OriginalOnly { get; init; }
    internal bool PendingTranslation { get; init; }
    internal CaptionLanguage OriginalLanguage { get; init; }
    internal CaptionLanguage TranslationLanguage { get; init; }
}
public record Caption(Message Message, bool Latest)
{
    public string Primary => Message.PendingTranslation
        ? (Latest ? "" : Message.Original)
        : (Latest ? Message.Translation : Message.Chinese);
    public string? Secondary => Latest && !Message.OriginalOnly && Message.Original.Length > 0 ? Message.Original : null;
    public string? English => Latest && Message.Source == Source.Dictation ? Primary : Secondary;
    internal CaptionLanguage PrimaryLanguage => Message.PendingTranslation
        ? (Latest ? Message.TranslationLanguage : Message.OriginalLanguage)
        : (Latest || Message.Source != Source.Dictation ? Message.TranslationLanguage : Message.OriginalLanguage);
}

public sealed class Timeline(int capacity = Timeline.DefaultCapacity)
{
    public const int DefaultCapacity = 3;
    public const int HistoryCapacity = 8;
    readonly List<Message> rows = [];
    internal void Clear() => rows.Clear();
    internal bool Contains(long id) => rows.Exists(m => m.Id == id);
    internal bool IsPending(long id) => rows.Exists(m => m.Id == id && m.PendingTranslation);
    internal Caption[] Recent(int count) => rows.TakeLast(count)
        .Select(m => new Caption(m.Author?.Revision ?? m, m.Id == rows[^1].Id)).ToArray();
    public Caption[] Add(Message message, int? visible = null)
    {
        rows.RemoveAll(m => m.Id == message.Id);
        rows.Add(message);
        rows.Sort((a, b) => a.At == b.At ? a.Id.CompareTo(b.Id) : a.At.CompareTo(b.At));
        if (rows.Count > capacity) rows.RemoveAt(0);
        return Recent(visible ?? capacity);
    }
}

public static class Language
{
    public static ActionKind Classify(string body, Source source) => Classify(body, source, out _);
    internal static ActionKind Classify(string body, Source source, out string reason)
    {
        if (source == Source.Chat) return ClassifyIncoming(body, source, null, out reason, out _, out _);

        // Dictation input and English clipboard validation never use the incoming language threshold.
        bool han = false, latin = false, digit = false;
        reason = "unsupported";
        foreach (var c in body.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Han(c)) han = true;
            else if (c.IsAscii && Rune.IsLetter(c)) latin = true;
            else if (Rune.IsLetter(c)) return source == Source.Dictation ? ActionKind.ShowOriginal : ActionKind.Ignore;
            else if (Rune.IsDigit(c)) digit = true;
        }
        if (source == Source.Dictation)
        {
            // Site letters, agent names and terms such as "peek" can occur in a Chinese call.
            if (han) { reason = "chinese"; return ActionKind.Translate; }
            if (latin || digit) { reason = "no_chinese"; return ActionKind.ShowOriginal; }
            reason = "no_words";
            return ActionKind.Ignore;
        }
        if (latin && !han) { reason = "english"; return ActionKind.Translate; }
        reason = latin ? "mixed" : han ? "chinese" : "no_words";
        return ActionKind.Ignore;
    }

    internal static bool Han(Rune c) => c.Value is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF ||
        c.Value is >= 0x20000 and <= 0x3347F && Rune.IsLetter(c);

    internal static bool Kana(char c) => c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ';

    internal static bool Latin(char c) => char.IsAsciiLetter(c) || c is >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ';

    // Keep single-letter initials together (H.P.), but not adjacent words (hold.wait).
    internal static bool InitialSeparator(string text, int i) =>
        i > 0 && i + 1 < text.Length && Latin(text[i - 1]) && Latin(text[i + 1]) &&
        (i < 2 || !Latin(text[i - 2])) && (i + 2 == text.Length || !Latin(text[i + 2]));

    static bool Site(char c) => c is 'A' or 'B' or 'C' or 'a' or 'b' or 'c';

    static bool IsNonSpeech(string normalized, bool japan)
    {
        var marker = normalized.TrimEnd('.', '。', '!', '！').ToUpperInvariant();
        return japan && marker is ("[無音]" or "[音楽]" or "[雑音]" or "(無音)" or "(音楽)" or "(雑音)") ||
            marker is "<|NOSPEECH|>" or "<|NO_SPEECH|>" ||
            (marker.Length >= 3 && ((marker[0], marker[^1]) is ('[', ']') or ('(', ')') or ('<', '>')) &&
            (marker[1..^1].Trim() is "BLANK_AUDIO" or "NO SPEECH" or "NO_SPEECH" or "SILENCE" or "MUSIC" or "NOISE"
                or "静音" or "音乐" or "背景音乐" or "噪声" or "音效"));
    }

    internal static ActionKind ClassifyIncoming(string body, Source source, TranslationPlan? plan,
        out string reason, out int foreign, out int total)
    {
        foreign = total = 0;
        reason = "no_words";
        string text = body.Normalize(NormalizationForm.FormKC).Trim();
        bool japan = plan?.Japan == true;
        if (text.Length == 0 || source != Source.Chat && IsNonSpeech(text, japan)) return ActionKind.Ignore;
        if (source == Source.Dictation) return Classify(text, source, out reason);

        bool spoken = false;
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            Rune c = Rune.GetRuneAt(text, i);
            i += c.Utf16SequenceLength;
            if (!Rune.IsLetterOrDigit(c)) continue;
            spoken = true;
            if (Rune.IsDigit(c)) continue;
            if (c.IsAscii)
            {
                // English words, including contractions and slash names, count once.
                while (i < text.Length)
                {
                    if (char.IsAsciiLetter(text[i])) i++;
                    else if (text[i] == '/' && i == start + 1 && Site(text[start]) &&
                        InitialSeparator(text, i) && Site(text[i + 1])) break;
                    else if (text[i] == '.' && InitialSeparator(text, i)) i += 2;
                    else if (text[i] is '\'' or '’' or '‘' or 'ʼ' or '/' or '-' &&
                        i + 1 < text.Length && char.IsAsciiLetter(text[i + 1])) i += 2;
                    else break;
                }
                if (i == start + 1 && Site(text[start])) continue;
                foreign++;
                total++;
            }
            else if (Han(c) || Kana(text[start]))
            {
                // Restrict Japanese context to an uninterrupted run. Count Unicode scalars,
                // not UTF-16 code units, so that supplementary Han characters count once.
                bool kana = Kana(text[start]);
                int count = 1;
                while (i < text.Length)
                {
                    var next = Rune.GetRuneAt(text, i);
                    if (Kana(text[i])) kana = true;
                    else if (!Han(next) && !(kana && text[i] == 'ー')) break;
                    i += next.Utf16SequenceLength;
                    count++;
                }
                total += count;
                if (japan && (kana || plan!.Terms.JapaneseCall(text[start..i]))) foreign += count;
            }
            else total++;
        }
        if (source == Source.Voice && !spoken) return ActionKind.Ignore;
        if (total == 0) return ActionKind.ShowOriginal;
        reason = 2 * foreign > total ? "majority" : 2 * foreign == total ? "half" : "minority";
        return 2 * foreign >= total ? ActionKind.Translate : ActionKind.ShowOriginal;
    }

    public static string Fingerprint(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
}

public static partial class ChatParser
{
    // Read the label by shape, even when OCR loses a bracket. A bare "channel:" is the input prompt.
    [GeneratedRegex(@"^[\[【(〈<]?\s*(?:(?<channel>[^\[\]【】()〈〉<>:·]{1,32})[\]】)〉>·]|(?<channel>[\p{L}\p{N}_-]{1,32})\s+)\s*(?<content>.*)$")]
    private static partial Regex ChannelPrefix();
    [GeneratedRegex(@"^[\[【(〈<]|:")]
    private static partial Regex OtherHeader();

    // The team channel can show the local player as 我 (agent). Match the entire speaker field.
    [GeneratedRegex(@"\A(?:我(?:\s*[(（]\s*[^()（）\s][^()（）]*[)）])?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SelfLabel();
    internal static bool IsSelfLabel(string speaker) => SelfLabel().IsMatch(speaker.Normalize(NormalizationForm.FormKC).Trim());

    internal static bool IsExcluded(string channel) => ChatLine.NormalizeChannel(channel) is "广播" or "系统" or "群组";

    static string? SpellingHint(string channel)
    {
        if (channel.Length == 2)
            return channel switch
            {
                "全休" or "全本" or "金体" or "金體" => "全体",
                "队五" or "隊五" or "队仵" or "隊仵" => "队伍",
                _ => null
            };
        if (channel.Length is < 3 or > 5 || channel is "所有玩家" or "全体玩家" or "全體玩家") return null;
        return OneEdit(channel, "所有玩家") || OneEdit(channel, "全体玩家") || OneEdit(channel, "全體玩家")
            ? "全体" : null;
    }

    // A leading word from a clipped player name must not become a candidate
    // just because it is colored. Require both delimiters around the label.
    static string? ChannelCandidate(string text, Group label, ChatInk ink, ref string channel)
    {
        int end = label.Index + label.Length;
        if (ink.BodyOnly || end >= text.Length || (text[0], text[end]) is not
            (('(', ')') or ('[', ']') or ('【', '】') or ('〈', '〉') or ('<', '>'))) return null;
        string? hint = SpellingHint(channel);
        // Red narrows a player line to all chat. Blue can also mean a teammate
        // speaking in all chat, so never use blue alone to decide the channel.
        if (ink.Header != ChatHeader.All) return hint;
        if (hint != "全体") return null;
        if (channel.Length == 4)
        {
            string? clear = channel switch
            {
                "所有玩冢" or "所有玩冡" or "所右玩家" => "所有玩家",
                "全体玩冢" or "全休玩家" or "金体玩家" => "全体玩家",
                "全體玩冢" or "金體玩家" => "全體玩家",
                _ => null
            };
            if (clear != null) { channel = clear; return null; }
        }
        return hint;
    }

    static bool OneEdit(ReadOnlySpan<char> text, ReadOnlySpan<char> label)
    {
        int i = 0;
        while (i < Math.Min(text.Length, label.Length) && text[i] == label[i]) i++;
        if (i == Math.Min(text.Length, label.Length)) return text.Length != label.Length;
        return text[(i + (text.Length >= label.Length ? 1 : 0))..]
            .SequenceEqual(label[(i + (label.Length >= text.Length ? 1 : 0))..]);
    }

    static bool IsPrompt(string prefix)
    {
        string channel = ChatLine.NormalizeChannel(prefix);
        return channel is "队伍" or "全体" or "群组" or "密语" || SpellingHint(channel) != null;
    }

    public static List<ChatLine> Parse(IEnumerable<string> raw) => Parse(raw.Select(text => new OcrRow(text)));

    internal static List<ChatLine> Parse(IEnumerable<OcrRow> raw)
    {
        List<ChatLine> rows = [];
        bool canWrap = false;
        OcrRow? preceding = null;
        foreach (var line in raw)
        {
            string rawText = line.Text.Trim();
            var text = rawText.Normalize(NormalizationForm.FormKC);
            string? excluded = line.Ink.Header switch
            {
                ChatHeader.Broadcast => "广播",
                ChatHeader.System => "系统",
                ChatHeader.Party => "群组",
                _ => null
            };
            if (excluded != null)
            {
                rows.Add(new(excluded,"", ""));
                canWrap = false;
                preceding = line;
                continue;
            }
            if (text.Length == 0)
            {
                // A rejected candidate also breaks a spatial sequence. The text-only
                // API retains its original handling of blank fixture lines.
                if (line.Bounds.HasValue) { canWrap = false; preceding = line; }
                continue;
            }

            int promptColon = text.IndexOf(':');
            if (promptColon > 0 && IsPrompt(text[..promptColon]))
            {
                canWrap = false;
                preceding = line;
                continue;
            }
            if (!line.Ink.BodyOnly && IsPrompt(text))
            {
                canWrap = false;
                preceding = line;
                continue;
            }
            var match = ChannelPrefix().Match(text);
            string channel = match.Success ? Language.Fingerprint(match.Groups["channel"].Value) : "";
            string content = match.Success ? match.Groups["content"].Value : text;
            if (IsExcluded(channel))
            {
                rows.Add(new(channel, "", content));
                canWrap = false;
                preceding = line;
                continue;
            }
            // Ink alone can supply a missing label but never replace one.
            bool hasChannel = channel.Length > 0;
            if (!hasChannel && !line.Ink.BodyOnly && !"[(【〈<".Contains(text[0]))
                channel = line.Ink.Header switch
                {
                    ChatHeader.Team => "队伍",
                    ChatHeader.All => "全体",
                    _ => ""
                };
            int colon = content.IndexOf(':');
            if (channel.Length > 0 && colon is > 0 and <= 45)
            {
                string normalizedBody = content[(colon + 1)..].Trim();
                int contentStart = match.Success ? match.Groups["content"].Index : 0;
                int bodyOffset = contentStart + colon + 1;
                string? displayBody = rawText == text ? null : RawSuffix(rawText, text.AsSpan(0, bodyOffset), normalizedBody);
                var candidate = hasChannel ? ChannelCandidate(text, match.Groups["channel"], line.Ink, ref channel) : null;
                var parsed = new ChatLine(channel, content[..colon].Trim(), normalizedBody)
                {
                    ColorSelf = line.Ink.Self, ColorTeam = line.Ink.Header == ChatHeader.Team,
                    ColorAll = line.Ink.Header == ChatHeader.All, ChannelCandidate = candidate,
                    Outline = line.Outline, Segmented = line.Segmented,
                    Evidence = ChatEvidence.Parse(line, text, contentStart, contentStart + colon,
                        contentStart + content.Length, hasChannel),
                    DisplayBody = displayBody == normalizedBody ? null : displayBody
                };
                rows.Add(parsed);
                canWrap = parsed.Eligible;
            }
            else if (!line.Ink.BodyOnly && channel.Length > 0 && ChatLine.NormalizeChannel(channel) is
                "队伍" or "全体" or "群组" or "密语")
            {
                canWrap = false;
            }
            else if (canWrap && !OtherHeader().IsMatch(text) &&
                rows[^1].Body.Length + text.Length < 220 && Adjacent(preceding, line))
            {
                var previous = rows[^1];
                rows[^1] = previous with
                {
                    Body = (previous.Body + " " + text).Trim(),
                    Evidence = previous.Evidence?.Append(line, text),
                    DisplayBody = previous.DisplayBody != null || rawText != text ?
                        ((previous.DisplayBody ?? previous.Body) + " " + rawText).Trim() : null
                };
            }
            else canWrap = false;
            preceding = line;
        }
        return rows;
    }

    // Map only the already parsed colon back to the OCR input. Keep Body and the
    // existing parser/matcher/model normalization untouched.
    static string RawSuffix(string original, ReadOnlySpan<char> normalizedPrefix, string fallback)
    {
        int normalizedOffset = normalizedPrefix.Length;
        if (original.Length >= normalizedOffset && !char.IsHighSurrogate(original[normalizedOffset - 1]) &&
            original[..normalizedOffset].Normalize(NormalizationForm.FormKC).AsSpan().SequenceEqual(normalizedPrefix))
            return original[normalizedOffset..].Trim();
        var chars = StringInfo.GetTextElementEnumerator(original);
        int offset = 0;
        while (chars.MoveNext())
        {
            string element = chars.GetTextElement();
            offset += element.Normalize(NormalizationForm.FormKC).Length;
            if (offset == normalizedOffset) return original[(chars.ElementIndex + element.Length)..].Trim();
            if (offset > normalizedOffset) break;
        }
        return fallback;
    }

    static bool Adjacent(OcrRow? previous, OcrRow current)
    {
        if (previous?.Bounds is not { } a || current.Bounds is not { } b) return true;
        int scale = Math.Max(a.Height, b.Height);
        // Allow indentation; don't join disjoint columns or separated messages.
        return b.Top > a.Top && b.Top - a.Bottom <= scale * 3 / 4 && b.Left >= a.Left - scale / 2 &&
            b.Left <= a.Left + scale * 2 && !current.Ink.Self &&
            (current.Ink.BodyOnly || current.Ink.Header == ChatHeader.Unknown);
    }
}
