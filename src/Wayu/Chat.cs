using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

public enum Source { Chat, Voice, Dictation }
public enum ActionKind { Ignore, Translate }
public record ChatLine(string Channel, string Speaker, string Body)
{
    internal bool Eligible => !ChatParser.IsBroadcast(Channel) && Body.Length is > 0 and <= 220;
    // OCR may alternate spellings of a fixed channel label. Only alias it for alignment.
    string ChannelKey => Channel switch
    {
        "隊伍" => "队伍", "群組" => "群组", "全體" => "全体",
        "系統" => "系统", "密語" => "密语", "廣播" => "广播",
        _ => Channel
    };
    public string Key => Language.Fingerprint(ChannelKey + "|" + Speaker + "|" + Body);

    internal bool MatchesNickname(string? nickname)
    {
        if (string.IsNullOrWhiteSpace(nickname)) return false;
        static string[] Parts(string name) => Language.Fingerprint(name).Split('#', 2);
        var mine = Parts(nickname);
        var sender = Parts(Speaker);
        // Chat may omit the Riot ID tag. Respect it when both names include one.
        return mine[0].Length > 0 && mine[0] == sender[0] &&
            (mine.Length == 1 || sender.Length == 1 || mine[1] == sender[1]);
    }
}
public record Message(long Id, long At, Source Source, string Speaker, string Original, string Translation, long? SoundEnd = null)
{
    public string Chinese => Source == Source.Dictation ? Original : Translation;
    internal bool FromSelf => Source switch
    {
        Source.Dictation => true,
        Source.Chat => ChatParser.IsSelfLabel(Speaker),
        _ => Speaker.Trim() == "我"
    };
    internal CopyResult? Copy { get; init; }
}
public record Caption(Message Message, bool Latest)
{
    public string Primary => Latest ? Message.Translation : Message.Chinese;
    public string? Secondary => Latest && Message.Original.Length > 0 ? Message.Original : null;
    public string? English => Latest && Message.Source == Source.Dictation ? Primary : Secondary;
}

public sealed class Timeline(int capacity = Timeline.DefaultCapacity)
{
    public const int DefaultCapacity = 3;
    public const int HistoryCapacity = 8;
    readonly List<Message> rows = [];
    internal void Clear() => rows.Clear();
    internal bool Contains(long id) => rows.Exists(m => m.Id == id);
    internal Caption[] Recent(int count) => rows.TakeLast(count)
        .Select(m => new Caption(m, m.Id == rows[^1].Id)).ToArray();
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
        bool han = false, latin = false;
        reason = "unsupported";
        foreach (var c in body.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (c.Value is >= '\u3400' and <= '\u9fff') han = true;
            else if (c.IsAscii && Rune.IsLetter(c)) latin = true;
            else if (Rune.IsLetter(c)) return ActionKind.Ignore;
        }
        if (source == Source.Dictation)
        {
            // Site letters, agent names and terms such as "peek" can occur in a Chinese call.
            reason = han ? "chinese" : "no_chinese";
            return han ? ActionKind.Translate : ActionKind.Ignore;
        }
        if (latin && !han) { reason = "english"; return ActionKind.Translate; }
        reason = latin ? "mixed" : han ? "chinese" : "no_words";
        return ActionKind.Ignore;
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
    [GeneratedRegex(@"\A(?:我(?:\s*[(（]\s*[^()（）\s][^()（）]*[)）])?|You|Me)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SelfLabel();
    internal static bool IsSelfLabel(string speaker) => SelfLabel().IsMatch(speaker.Trim());

    internal static bool IsBroadcast(string channel) =>
        channel is "广播" or "廣播" || channel.Equals("Broadcast", StringComparison.OrdinalIgnoreCase);

    public static List<ChatLine> Parse(IEnumerable<string> raw)
    {
        List<ChatLine> rows = [];
        bool canWrap = false;
        foreach (var line in raw)
        {
            var text = line.Trim().Normalize(NormalizationForm.FormKC);
            if (text.Length == 0) continue;
            var match = ChannelPrefix().Match(text);
            if (match.Success)
            {
                var channel = Language.Fingerprint(match.Groups["channel"].Value);
                var content = match.Groups["content"].Value;
                int colon = content.IndexOf(':');
                if (channel.Length > 0 && colon is > 0 and <= 45)
                {
                    rows.Add(new(channel, content[..colon].Trim(), content[(colon + 1)..].Trim()));
                    canWrap = true;
                    continue;
                }
                // Announcements without a speaker still anchor alignment between scans.
                if (IsBroadcast(channel))
                {
                    rows.Add(new(channel, "", content));
                    canWrap = false;
                    continue;
                }
            }
            if (canWrap && !OtherHeader().IsMatch(text) && rows[^1].Body.Length + text.Length < 220)
            {
                var previous = rows[^1];
                rows[^1] = previous with { Body = (previous.Body + " " + text).Trim() };
            }
            else canWrap = false;
        }
        return rows;
    }
}

// Align snapshots before filtering. Repeated equal items are distinct positions, never a time-based blacklist.
public sealed class ChatTracker
{
    // Expanded chat, fading lines and temporary partial reads can have no rows in common.
    // Keep ordered views for this session, never a set of forbidden message texts.
    const int MaxViews = 4;
    readonly List<string[]> views = new(MaxViews);
    static bool Same(string a, string b)
    {
        if (a == b) return true;
        if (a.Length != b.Length || a.Length < 7) return false;
        int differences = 0;
        for (int i = 0; i < a.Length; ++i)
        {
            if (a[i] == b[i]) continue;
            if (++differences > 1 || !("0O".Contains(a[i]) && "0O".Contains(b[i]) ||
                "IL1|".Contains(a[i]) && "IL1|".Contains(b[i]))) return false;
        }
        return true;
    }

    static int Overlap(string[] prior, string[] now, out int prefix)
    {
        prefix = 0;
        int longest = 0, end = 0;
        for (int i = 0; i < prior.Length; i++)
            for (int j = 0; j < now.Length; j++)
            {
                int n = 0;
                while (i + n < prior.Length && j + n < now.Length && Same(prior[i + n], now[j + n])) n++;
                if (n == now.Length) return n;
                if (j == 0) prefix = Math.Max(prefix, n);
                if (n == 0 || (i + n != prior.Length && j + n != now.Length)) continue;
                if (n > longest || (n == longest && j + n < end))
                {
                    longest = n;
                    end = j + n;
                }
            }
        return end;
    }

    public IEnumerable<ChatLine> Advance(IReadOnlyList<ChatLine> rows) => Advance(rows, out _);

    // Only positions and the match strategy leave the tracker for diagnostics.
    internal readonly record struct Alignment(string Kind, int View, int Skipped);
    internal ChatLine[] Advance(IReadOnlyList<ChatLine> rows, out Alignment alignment)
    {
        alignment = new("empty", 0, 0);
        if (rows.Count == 0) return [];
        var now = rows.Select(r => r.Key).ToArray();
        int skip = 0, prefix = 0, matchedSize = 0, matchedView = 0;
        for (int i = 0; i < views.Count; i++)
        {
            var view = views[i];
            // Prefer the newest aligned view. An older, longer overlap can end before the latest row.
            skip = Overlap(view, now, out int common);
            if (skip > 0)
            {
                matchedView = i + 1;
                matchedSize = view.Length;
                break;
            }
            if (common > prefix) { prefix = common; matchedView = i + 1; }
        }
        // Both tails can change when a line drops out of OCR. Keep the shared prefix in that case.
        string kind = skip > 0 ? "overlap" : prefix > 0 ? "prefix" : views.Count == 0 ? "initial" : "unmatched";
        if (skip == 0) skip = prefix;
        alignment = new(kind, matchedView, skip);
        // A smaller fragment must not evict the complete history it came from.
        if (skip < now.Length || now.Length > matchedSize)
        {
            // Reuse identical keys across overlapping views. Positions still represent distinct sends.
            if (views.Count == MaxViews) views.RemoveAt(MaxViews - 1);
            for (int i = 0; i < now.Length; i++)
            {
                foreach (var view in views)
                {
                    int index = Array.IndexOf(view, now[i]);
                    if (index < 0) continue;
                    now[i] = view[index];
                    break;
                }
            }
            views.Insert(0, now);
        }
        if (skip == now.Length) return [];
        return rows.Skip(skip).Where(r => r.Eligible).ToArray();
    }
}
