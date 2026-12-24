using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

public sealed partial class ChatTracker
{
    internal const int RecentLimit = 3, FuzzyMinLength = 12;
    readonly List<ChatMatchKey> conversation = [];
    readonly int[] shared = new int[LocalOcr.MaxLines];
    int sharedCount;
    internal int Count => conversation.Count;

    internal bool EndsWith(ChatMatchKey key) => conversation.Count != 0 &&
        Exact(conversation[^1], key) == Evidence.Exact;

    public IEnumerable<ChatLine> Advance(IReadOnlyList<ChatLine> rows) => Advance(rows, 0, out _);

    internal readonly record struct Alignment(string Kind, int Matched, int Retained,
        int History = 0, int Recent = 0, int Registered = 0);

    internal enum Evidence { Different, Fuzzy, Exact }

    internal static string NormalizeBody(string text) => TrimTail(Language.Fingerprint(Standardize(text)));

    internal static string ShapeBody(string text) => TrimTail(Standardize(text).Trim());

    static string Standardize(string text) => text.Normalize(NormalizationForm.FormKC)
        .Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u02bc', '\'')
        .Replace('\u2013', '-').Replace('\u2014', '-').Replace('\u2212', '-');

    static string TrimTail(string normalized)
    {
        var body = normalized.TrimEnd('.', '。', '!', '?', ',', '、', ';', '；', ':', '”', '」');
        return body.Length == 0 ? normalized : body;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[+-]?\p{Nd}+(?:[ \t]*(?:HP|DMG)|V\p{Nd}+)?|[ABC](?:\p{Nd}*|MAIN|SHORT|LONG|SITE|LINK|LOBBY|HEAVEN|TOWER|HALL|RAMP)|MID|LEFT|RIGHT|UP|DOWN|NORTH|SOUTH|EAST|WEST|BACK|FRONT|ONE|TWO|THREE|FOUR|FIVE|SIX|SEVEN|EIGHT|NINE|TEN|ZERO|NO|NOT|NEVER|DON['’]?T|CAN['’]?T|PUSH|HOLD|ROTATE|DEFEND|ATTACK|SMOKE|FLASH|RETREAT|INSIDE|OUTSIDE)(?![A-Za-z0-9])|[不没沒别別无無左右前後后上下东西南北零一二三四五六七八九十]|[ABC]点",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CriticalTokens();

    static bool CriticalDiffers(string a, string b)
    {
        // The original boundaries matter: "120 HP" and "120HP" are equivalent, but
        // an internal ambiguous glyph in a greeting isn't treated as a count.
        var aa = CriticalTokens().EnumerateMatches(a);
        var bb = CriticalTokens().EnumerateMatches(b);
        while (aa.MoveNext())
        {
            if (!bb.MoveNext()) return true;
            var x = aa.Current; var y = bb.Current;
            if (!a.AsSpan(x.Index, x.Length).Equals(b.AsSpan(y.Index, y.Length), StringComparison.OrdinalIgnoreCase) &&
                Language.Fingerprint(a.Substring(x.Index, x.Length)) != Language.Fingerprint(b.Substring(y.Index, y.Length)))
                return true;
        }
        return bb.MoveNext();
    }

    static bool Identity(ChatMatchKey a, ChatMatchKey b)
    {
        static ReadOnlySpan<char> WithoutRole(string name)
        {
            int role = name.IndexOf('(');
            return role >= 0 ? name.AsSpan(0, role) : name;
        }

        if (a.Channel != b.Channel) return false;
        if (a.FromSelf && b.FromSelf)
        {
            if (a.Speaker == b.Speaker) return true;
            if (a.Confirmed && b.Confirmed)
                return !a.Speaker.Contains('#') || !b.Speaker.Contains('#') ||
                    WithoutRole(a.Speaker).SequenceEqual(WithoutRole(b.Speaker));
            // Retain the known 我/找 OCR confusion only with corroborating color.
            // Other yellow names, even single glyphs, are distinct senders.
            return a.Evidence == SpeakerEvidence.Label && b.Speaker == "找" ||
                   b.Evidence == SpeakerEvidence.Label && a.Speaker == "找";
        }
        if (a.FromSelf != b.FromSelf) return a.Speaker == b.Speaker && SameBody(a, b);
        // A low-confidence name can change on a later pass. Width alone cannot
        // identify the speaker, especially when two players send the same phrase.
        if (a.Reading is { } first && b.Reading is { } second && (first.Segmented || second.Segmented) &&
            !a.Speaker.Contains('#') && !b.Speaker.Contains('#') &&
            first.Outline is { } x && second.Outline is { } y)
            return SameBody(a, b) && x.Matches(y);
        return SameSpeaker(a.Speaker, b.Speaker);
    }

    static bool SameSpeaker(string a, string b)
    {
        if (a == b) return true;
        if (a.Length != b.Length || a.Length < 3) return false;
        int tag = a.IndexOf('#');
        if (tag >= 0 && !a.AsSpan(tag).SequenceEqual(b.AsSpan(tag))) return false;
        static bool BarOrLine(char c) => c is '|' or 'I' or 'L';
        int diff = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            if (!BarOrLine(a[i]) || !BarOrLine(b[i]) || ++diff > 2) return false;
        }
        return true;
    }

    // The first accepted shape remains the only fuzzy reference. A verified
    // correction is an exact alias limited to this occurrence.
    static bool SameBody(ChatMatchKey a, ChatMatchKey b) =>
        a.Body == b.Body || a.Alternate == b.Body || b.Alternate == a.Body;

    static Evidence Exact(ChatMatchKey a, ChatMatchKey b) => SameBody(a, b) && Identity(a, b)
        ? Evidence.Exact : Evidence.Different;

    static int Confusion(Rune c) => c.Value switch
    {
        'O' or 'o' or '0' => 1, 'I' or 'i' or 'l' or '1' => 2,
        'S' or 's' or '5' => 3, 'B' or 'b' or '8' => 4, 'Z' or 'z' or '2' => 5, _ => 0
    };

    static bool Confusable(Rune a, Rune b) => Confusion(a) != 0 && Confusion(a) == Confusion(b) &&
        !(Rune.IsDigit(a) && Rune.IsDigit(b));

    static Evidence Compare(ChatMatchKey a, ChatMatchKey b, bool glyphsOnly = false)
    {
        if (!Identity(a, b)) return Evidence.Different;
        if (SameBody(a, b)) return Evidence.Exact;
        if (Math.Max(a.Body.Length, b.Body.Length) < 4) return Evidence.Different;
        string x = a.Shape, y = b.Shape;
        // Bound stack usage independently of any caller's OCR data.
        if (x.Length > 880 || y.Length > 880 || CriticalDiffers(x, y)) return Evidence.Different;
        Span<Rune> ra = stackalloc Rune[x.Length], rb = stackalloc Rune[y.Length];
        static int Fill(string value, Span<Rune> chars)
        {
            int n = 0;
            foreach (var c in value.EnumerateRunes()) if (!Rune.IsWhiteSpace(c)) chars[n++] = c;
            return n;
        }
        int m = Fill(x, ra), n = Fill(y, rb);
        if (glyphsOnly || m < FuzzyMinLength || n < FuzzyMinLength)
        {
            if (m != n || m < 4) return Evidence.Different;
            int stable = 0, confused = 0;
            for (int i = 0; i < m; i++)
            {
                if (Rune.ToUpperInvariant(ra[i]) == Rune.ToUpperInvariant(rb[i]))
                {
                    if (ra[i].IsAscii && Rune.IsLetter(ra[i])) stable++;
                }
                else if (Confusable(ra[i], rb[i])) confused++;
                else return Evidence.Different;
            }
            return stable >= 3 && confused is 1 or 2 ? Evidence.Fuzzy : Evidence.Different;
        }
        int bandwidth = Math.Max(m, n) / 5, limit = bandwidth * 4;
        if (Math.Abs(m - n) > bandwidth) return Evidence.Different;
        Span<int> cells = stackalloc int[n + 1];
        const int unreachable = 10000;
        for (int j = 0; j <= n; j++) cells[j] = j * 4;
        for (int i = 1; i <= m; i++)
        {
            int low = Math.Max(1, i - bandwidth), high = Math.Min(n, i + bandwidth);
            int diagonal = cells[low - 1];
            cells[low - 1] = low == 1 ? i * 4 : unreachable;
            for (int j = low; j <= high; j++)
            {
                int up = j == i + bandwidth && i > 1 ? unreachable : cells[j];
                int cost = Rune.ToUpperInvariant(ra[i - 1]) == Rune.ToUpperInvariant(rb[j - 1]) ? 0 :
                    Confusable(ra[i - 1], rb[j - 1]) ? 1 : 4;
                cells[j] = Math.Min(Math.Min(up, cells[j - 1]) + 4, diagonal + cost);
                diagonal = up;
            }
        }
        return cells[n] <= limit ? Evidence.Fuzzy : Evidence.Different;
    }

    ChatMatchKey ForSuffix(int id, List<Revision>? revisions)
    {
        var key = conversation[id];
        if (revisions != null)
            foreach (var change in revisions)
                if (change.Id == id && key.Channel != change.Key.Channel) return change.Key;
        return key;
    }

    int LatestMatch(ChatMatchKey key, ReadOnlySpan<ChatMatchKey> pending, out bool exact, List<Revision>? revisions = null)
    {
        int total = conversation.Count;
        int floor = Math.Max(0, total + pending.Length - RecentLimit);
        for (int i = total + pending.Length - 1; i >= floor; i--)
        {
            var seen = i >= total ? pending[i - total] : ForSuffix(i, revisions);
            if (Exact(seen, key) == Evidence.Exact) { exact = true; return i; }
        }
        for (int i = total + pending.Length - 1; i >= floor; i--)
        {
            var seen = i >= total ? pending[i - total] : ForSuffix(i, revisions);
            if (Compare(seen, key) == Evidence.Fuzzy) { exact = false; return i; }
        }
        exact = false;
        return -1;
    }

    internal readonly record struct Path(int Score, int ExactCount, int Count, int Start, int End, int VisibleEnd)
    {
        internal Path Skip(int penalty) => Score > penalty ? this with { Score = Score - penalty } : default;
        internal Path Hit(Evidence evidence, int id, int visible) => new(Score + (evidence == Evidence.Exact ? 32 : 4),
            ExactCount + (evidence == Evidence.Exact ? 1 : 0), Count + 1, Count == 0 ? id : Start, id, visible);
    }

    static Path Best(Path a, Path b)
    {
        if (a.Score != b.Score) return a.Score > b.Score ? a : b;
        if (a.ExactCount != b.ExactCount) return a.ExactCount > b.ExactCount ? a : b;
        if (a.End != b.End) return a.End > b.End ? a : b;
        return a.VisibleEnd <= b.VisibleEnd ? a : b;
    }

    Path Align(ReadOnlySpan<ChatMatchKey> keys)
    {
        int total = conversation.Count;
        if (keys.Length < 2 || total < 2) return default;
        // A contiguous all-exact alignment has the maximum possible score. Resolve
        // steady frames without building a matrix, preferring the nearest occurrence.
        for (int id = total - 1; id >= keys.Length - 1; id--)
        {
            int i = keys.Length - 1;
            while (i >= 0 && Exact(conversation[id - (keys.Length - 1 - i)], keys[i]) == Evidence.Exact) i--;
            if (i < 0) return new(32 * keys.Length, keys.Length, keys.Length, id - keys.Length + 1, id, keys.Length - 1);
        }
        var exactColumns = new Dictionary<string, int>(keys.Length, StringComparer.Ordinal);
        for (int i = 0; i < keys.Length; i++)
            exactColumns[keys[i].Body] = exactColumns.GetValueOrDefault(keys[i].Body) | 1 << i;

        Span<Path> previous = stackalloc Path[keys.Length + 1], row = stackalloc Path[keys.Length + 1];
        previous.Clear(); row.Clear();
        Path best = default;
        int scanned = -1, fuzzyUntil = scanned;
        for (int id = 0; id < total; id++)
        {
            var recorded = conversation[id];
            int exactMask = exactColumns.GetValueOrDefault(recorded.Body);
            if (recorded.Alternate != null) exactMask |= exactColumns.GetValueOrDefault(recorded.Alternate);
            if (exactMask == 0 && id > fuzzyUntil) continue;
            int skipped = id - scanned - 1;
            if (skipped > 0)
                for (int col = 1; col <= keys.Length; col++) previous[col] = previous[col].Skip(skipped * 2);
            scanned = id;
            for (int col = 1; col <= keys.Length; col++)
            {
                int visible = col - 1;
                var prefix = previous[col - 1];
                var evidence = (exactMask & (1 << visible)) != 0 && Identity(recorded, keys[visible]) ? Evidence.Exact : Evidence.Different;
                row[col] = Best(previous[col].Skip(2), row[col - 1].Skip(4));
                // Only inspect a weak pair next to an exact-qualified path; never run
                // the edit-distance matrix across every possible historical pairing.
                if (evidence == Evidence.Different && prefix.ExactCount > 0 &&
                    id - prefix.End <= 3 && visible - prefix.VisibleEnd <= 2 &&
                    Identity(recorded, keys[visible]) && Math.Abs(recorded.Body.Length - keys[visible].Body.Length) <= Math.Max(2, Math.Max(recorded.Body.Length, keys[visible].Body.Length) / 3))
                    evidence = Compare(recorded, keys[visible]);
                if (evidence == Evidence.Different) continue;
                var candidate = prefix.Hit(evidence, id, visible);
                fuzzyUntil = id + 3;
                row[col] = Best(row[col], candidate);
                if (candidate.ExactCount >= 2 || candidate.Count >= 2 && candidate.ExactCount == 1 && id == total - 1)
                    best = Best(best, candidate);
            }
            var swap = previous; previous = row; row = swap;
        }
        return best;
    }

    bool WasJointlySeen(ChatMatchKey key)
    {
        // A previously confirmed group can explain a clipped glyph variant.
        // Never use general edit distance or this weak hit as a history anchor.
        for (int i = 0; i < sharedCount; i++)
            if (Compare(conversation[shared[i]], key, glyphsOnly: true) != Evidence.Different) return true;
        return false;
    }

    bool IsKnownSubset(ReadOnlySpan<int> observations)
    {
        int i = 0;
        foreach (int id in observations)
        {
            while (i < sharedCount && shared[i] < id) i++;
            if (i == sharedCount || shared[i++] != id) return false;
        }
        return true;
    }

    internal static bool SameCandidate(ChatMatchKey a, ChatMatchKey b) => Compare(a, b) != Evidence.Different;

    // Only a missing/duplicated part of a repeated Han run, never general nickname
    // edit distance. In particular, suffix numbers and Riot tags cannot drift.
    static bool RepeatedName(string a, string b)
    {
        if (a.Length < b.Length) (a, b) = (b, a);
        int gap = a.Length - b.Length;
        if (b.Length < 5 || gap is < 1 or > 3 || a.Contains('#') || b.Contains('#')) return false;
        for (int width = gap; width <= 3; width++)
        for (int start = 0; start + 2 * width <= a.Length; start++)
        {
            var unit = a.AsSpan(start, width);
            if (unit.ContainsAnyExceptInRange('\u3400', '\u9fff') ||
                !unit.SequenceEqual(a.AsSpan(start + width, width))) continue;
            for (int i = start; i + gap <= start + 2 * width; i++)
                if (a.AsSpan(0, i).SequenceEqual(b.AsSpan(0, i)) &&
                    a.AsSpan(i + gap).SequenceEqual(b.AsSpan(i))) return true;
        }
        return false;
    }

    static bool SameOccurrence(IReadOnlyList<ChatMatchKey> prior, int id, ChatMatchKey[] current, int index)
    {
        var a = prior[id];
        var b = current[index];
        if (a.Channel != b.Channel || !SameBody(a, b)) return false;
        if (a.Speaker == b.Speaker) return true;
        // A different spelling needs a fixed predecessor and an unambiguous slot.
        // Never join two visible senders, or use another copy of the same text as an anchor.
        if (id == 0 || index == 0) return false;
        var before = prior[id - 1];
        var neighbor = current[index - 1];
        if (before.Body == a.Body || before.Body != neighbor.Body || before.Channel != neighbor.Channel) return false;
        // The same repeated nickname may lose a glyph on every line in the scan.
        if (!Identity(before, neighbor) && !(before.Speaker == a.Speaker && neighbor.Speaker == b.Speaker))
            return false;
        for (int i = 0; i < current.Length; i++)
            if (i != index && current[i].Body == b.Body) return false;
        for (int i = Math.Max(0, prior.Count - LocalOcr.MaxLines); i < prior.Count; i++)
            if (i != id && prior[i].Body == a.Body) return false;

        if (a.Evidence == SpeakerEvidence.ConflictingTag || b.Evidence == SpeakerEvidence.ConflictingTag)
        {
            var (tagged, plain) = a.Evidence == SpeakerEvidence.ConflictingTag ? (a, b) : (b, a);
            return plain.Evidence == SpeakerEvidence.Color && !plain.Speaker.Contains('#') &&
                tagged.Speaker.AsSpan(0, tagged.Speaker.IndexOf('#')).SequenceEqual(plain.Speaker);
        }
        return (a.Evidence == SpeakerEvidence.Nickname || b.Evidence == SpeakerEvidence.Nickname) &&
            RepeatedName(a.Speaker, b.Speaker);
    }

    internal readonly record struct Revision(int Id, ChatMatchKey Key);

    internal ChatMatchKey PendingReading(ChatMatchKey[] previous, ChatMatchKey[] current, string? nickname)
    {
        var tail = previous[^1];
        for (int i = 0; i < current.Length; i++)
        {
            if (current[i].Alternate == tail.Body && Identity(tail, current[i])) return current[i];
            if (PreferReading(previous, previous.Length - 1, current, i, nickname, out bool useNew))
                return useNew ? current[i] : tail;
            if (current[i].Evidence > tail.Evidence && SameOccurrence(previous, previous.Length - 1, current, i))
                return tail with { Speaker = current[i].Speaker, Evidence = current[i].Evidence };
        }
        return tail;
    }

    bool HasSharedPredecessor(int id)
    {
        int at = Array.BinarySearch(shared, 0, sharedCount, id);
        return at > 0 && shared[at - 1] == id - 1;
    }

    // OCR can drop several adjacent vertical strokes, even with high scores on
    // the letters it kept. Use the printed width only to check a reread of one
    // pending/recent occurrence. Never generalize the spelling to other messages.
    static bool SameBarSuffixReading(IReadOnlyList<ChatMatchKey> prior, int id, ChatMatchKey[] keys, int index)
    {
        var old = prior[id];
        var seen = keys[index];
        if (old.Channel != seen.Channel || old.Channel is not ("队伍" or "全体") ||
            old.Evidence != SpeakerEvidence.Unknown || seen.Evidence != SpeakerEvidence.Unknown ||
            old.Speaker == seen.Speaker || Math.Abs(old.Speaker.Length - seen.Speaker.Length) > 4 ||
            old.Speaker.Contains('#') || seen.Speaker.Contains('#') ||
            old.Reading is not { Evidence: { ExplicitChannel: true, HeaderInk.Width: > 0 } x } a ||
            seen.Reading is not { Evidence: { ExplicitChannel: true } y } b ||
            a.Body != b.Body || x.HeaderInk != y.HeaderInk)
            return false;

        // The model can also return Greek capital iota for a vertical stroke.
        static ReadOnlySpan<char> Stem(string speaker) => speaker.AsSpan().TrimEnd("|IL\u0399");
        var prefix = Stem(old.Speaker);
        if (prefix.Length < 3 || Math.Max(old.Speaker.Length, seen.Speaker.Length) - prefix.Length < 2 ||
            !prefix.SequenceEqual(Stem(seen.Speaker))) return false;

        // Two matching stems make the occurrence ambiguous. An unrelated
        // sender using the same short phrase is not a competing match.
        bool Competes(ChatMatchKey other, ReadOnlySpan<char> stem) =>
            other.Channel == seen.Channel && SameBody(other, seen) && stem.SequenceEqual(Stem(other.Speaker));
        for (int i = 0; i < keys.Length; i++)
            if (i != index && Competes(keys[i], prefix)) return false;
        for (int i = Math.Max(0, prior.Count - RecentLimit); i < prior.Count; i++)
            if (i != id && Competes(prior[i], prefix)) return false;
        return true;
    }

    static bool PossibleChannelReread(ChatMatchKey old, ChatMatchKey seen) =>
        old.Channel is "全体" or "队伍" && !ChatLine.IsKnownChannel(seen.Channel) &&
        seen.Channel.Length is >= 2 and <= 5 &&
        seen.Channel.Count(c => c is >= '\u3400' and <= '\u9fff') >= 2 &&
        old.Speaker == seen.Speaker && SameBody(old, seen) && old.FromSelf == seen.FromSelf &&
        (seen.Reading?.ChannelCandidate is not { } hint || hint == old.Channel) &&
        (seen.Reading?.ColorAll != true || old.Channel == "全体");

    // Learn an OCR spelling only for this occurrence, after two consecutive
    // exact anchors. Never use a guess to confirm a pending message.
    bool TryChannelReread(ChatMatchKey[] keys, int index, out int match)
    {
        match = -1;
        var seen = keys[index];
        if (ChatLine.IsKnownChannel(seen.Channel)) return false;
        for (int id = conversation.Count - 1; id >= Math.Max(0, conversation.Count - RecentLimit); id--)
        {
            var old = conversation[id];
            if (!PossibleChannelReread(old, seen)) continue;
            if (old.RereadChannel != seen.Channel &&
                (index < 2 || id < 2 || Exact(conversation[id - 1], keys[index - 1]) != Evidence.Exact ||
                 Exact(conversation[id - 2], keys[index - 2]) != Evidence.Exact)) continue;
            if (match >= 0) return false;
            for (int k = 0; k < keys.Length; k++)
                if (k != index && keys[k].Speaker == old.Speaker && SameBody(keys[k], old)) return false;
            match = id;
        }
        return match >= 0;
    }

    List<Revision>? Reconcile(ChatMatchKey[] keys, ChatLine[] players, ChatMatchKey[]? pending, string? nickname)
    {
        List<Revision>? revisions = null;
        // Visit bottom to top. A tentative repair must never become the exact
        // predecessor for a second repair in this same frame.
        for (int i = keys.Length - 1; i >= 0; i--)
        {
            var seen = keys[i];
            if (TryChannelReread(keys, i, out var matchedId))
            {
                var matched = keys[i] = conversation[matchedId];
                if (matched.RereadChannel != seen.Channel)
                    (revisions ??= []).Add(new(matchedId, matched with { RereadChannel = seen.Channel }));
                continue;
            }
            if (pending is { Length: > 0 })
            {
                var prior = pending[^1];
                if (PreferReading(pending, pending.Length - 1, keys, i, nickname, out bool useNew) ||
                    SameBarSuffixReading(pending, pending.Length - 1, keys, i))
                {
                    var best = useNew ? seen : prior;
                    if (!SameBody(prior, seen)) best = best with { Alternate = useNew ? prior.Body : seen.Body };
                    keys[i] = seen = best;
                    players[i] = seen.Reading!;
                }
                else if (prior.Evidence > seen.Evidence && SameOccurrence(pending, pending.Length - 1, keys, i))
                    keys[i] = seen = prior;
                else if (prior.Channel == seen.Channel && prior.Evidence == seen.Evidence &&
                    ConfirmedReading(seen.Reading, prior.Reading))
                    keys[i] = seen = prior;
            }

            for (int id = conversation.Count - 1; id >= Math.Max(0, conversation.Count - RecentLimit); id--)
            {
                var old = conversation[id];
                if (PreferReading(conversation, id, keys, i, nickname, out bool useNew))
                {
                    keys[i] = old;
                    if (useNew) (revisions ??= []).Add(new(id, seen));
                    break;
                }
                if (!SameBody(old, seen) || old.Channel != seen.Channel) continue;
                if (old.Speaker == seen.Speaker && (ConfirmedReading(old.Reading, seen.Reading) ||
                    old.Reading?.Evidence?.ExplicitChannel == false && seen.Reading?.Evidence?.ExplicitChannel != false))
                {
                    (revisions ??= []).Add(new(id, seen));
                    break;
                }
                if (old.Speaker == seen.Speaker && old.Evidence == seen.Evidence) break;
                if (SameBarSuffixReading(conversation, id, keys, i))
                {
                    keys[i] = seen with { Speaker = old.Speaker };
                    break;
                }
                if (old.Speaker != seen.Speaker && !HasSharedPredecessor(id)) continue;
                if (!SameOccurrence(conversation, id, keys, i)) continue;
                // Align against the original record. A speculative scan must not mutate
                // history or an already visible caption until it is committed.
                keys[i] = old;
                if (seen.Evidence > old.Evidence)
                    (revisions ??= []).Add(new(id, seen));
                break;
            }
        }
        return revisions;
    }

    internal readonly record struct ScanPlan(
        ChatLine[] Players,
        ChatMatchKey[] Keys,
        Path Path,
        int End,
        Alignment? EarlyAlignment,
        ChatMatchKey[] Pending,
        int[] Observations,
        int Observed,
        int Accepted,
        int Recent,
        bool EmitTail,
        bool TrailingHistory,
        string Tail,
        List<Revision>? Revisions = null);

    internal ScanPlan Evaluate(IReadOnlyList<ChatLine> rows, string? nickname, ChatMatchKey[]? previous = null)
    {
        int lastEligible = -1;
        for (int i = rows.Count - 1; i >= 0; i--)
            if (rows[i].Eligible) { lastEligible = i; break; }
        bool trailingHistory = lastEligible >= 0 && rows.Count - 1 - lastEligible >= 2;

        var players = rows.Where(row => row.Eligible).TakeLast(LocalOcr.MaxLines).ToArray();
        if (players.Length == 0)
            return new(players, [], default, -1, new("empty", 0, conversation.Count), [], [], 0, 0, 0, false, false, "empty");

        var keys = players.Select(row => row.MatchKeyFor(nickname)).ToArray();
        var revisions = trailingHistory ? null : Reconcile(keys, players, previous, nickname);
        var path = Align(keys);
        int end = path.Count == 0 ? -1 : path.VisibleEnd;
        if (end < 0 && LatestMatch(keys[^1], [], out bool tailExact) >= 0)
            return new(players, keys, path, end, new("recent", 1, conversation.Count, Recent: 1),
                [], [], 0, 0, 0, false, trailingHistory, tailExact ? "exact" : "fuzzy", revisions);

        if (end < 0 && keys.Length == 1 && WasJointlySeen(keys[0]))
            return new(players, keys, path, end, new("history", 1, conversation.Count, History: 1),
                [], [], 0, 0, 0, false, trailingHistory, "shared");

        // Stage every new record before touching the table. Reconstruct only exact
        // shared references, never store OCR variants or promote them to canon.
        int total = conversation.Count;
        var observations = new int[keys.Length];
        int observed = 0, accepted = 0, recent = 0;
        if (end >= 0)
        {
            int id = path.Start;
            for (int i = 0; i <= end && id <= path.End; i++)
            {
                int match = id;
                while (match <= path.End && Exact(conversation[match], keys[i]) != Evidence.Exact) match++;
                if (match <= path.End) { observations[observed++] = match; id = match + 1; }
            }
        }

        var pending = new ChatMatchKey[keys.Length - end - 1];
        bool emitTail = false;
        // Each suffix row supersedes the previous decision. Only the final one
        // describes the tail, which can also be part of the aligned path itself.
        string tail = "aligned";
        bool pastTail = end >= 0 && path.End == total - 1 && Exact(conversation[path.End], keys[end]) == Evidence.Exact;
        for (int i = end + 1; i < keys.Length; i++)
        {
            int existing = LatestMatch(keys[i], pending.AsSpan(0, accepted), out bool exact, revisions);
            // Once the original row itself is accounted for, a second visible
            // spelling is an append, even if the two differ only by O/0 etc.
            bool distinct = existing >= 0 && !exact && observations.AsSpan(0, observed).Contains(existing) &&
                keys[i].Reading?.Evidence != null &&
                (existing < total ? conversation[existing] : pending[existing - total]).Reading?.Evidence != null;
            if (existing >= 0 && !distinct)
            {
                tail = exact ? "exact" : "fuzzy";
                recent++;
                if (exact && existing == total - 1) pastTail = true;
                if (exact && (observed == 0 || existing > observations[observed - 1])) observations[observed++] = existing;
                continue;
            }
            // Older records have no per-row OCR evidence. Only the immediate
            // successor of two exact anchors can explain an old garbled label.
            if (i == end + 1 && end >= 1 && path.End >= 1 && path.End + 1 < total &&
                Exact(conversation[path.End], keys[end]) == Evidence.Exact &&
                Exact(conversation[path.End - 1], keys[end - 1]) == Evidence.Exact &&
                PossibleChannelReread(conversation[path.End + 1], keys[i]) &&
                !keys.Any(k => k.Channel == conversation[path.End + 1].Channel &&
                    k.Speaker == keys[i].Speaker && SameBody(k, keys[i])))
            {
                tail = "aligned";
                pastTail = path.End + 1 == total - 1;
                observations[observed++] = path.End + 1;
                continue;
            }
            // Two or more excluded lines below the last player message mark a historical
            // region; never dispatch or record an unmatched OCR fluctuation from there.
            if (trailingHistory)
            {
                tail = "trailing";
                continue;
            }
            // A known jointly seen residue remains ambiguous before the confirmed
            // tail, but a later confirmed tail anchor allows legitimate reposts.
            if (!pastTail && !distinct && WasJointlySeen(keys[i]))
            {
                tail = "shared";
                continue;
            }
            tail = "new";
            observations[observed++] = total + accepted;
            pending[accepted++] = keys[i];
            emitTail = i == keys.Length - 1;
        }

        return new(players, keys, path, end, null, pending, observations, observed, accepted, recent, emitTail, trailingHistory, tail, revisions);
    }

    internal Alignment PreviewPending(in ScanPlan plan) =>
        new("pending", plan.Path.Count + plan.Recent, conversation.Count, plan.Path.Count, plan.Recent, 0);

    internal bool TryPeekTail(IReadOnlyList<ChatLine> rows, string? nickname, out ChatMatchKey tail, out Alignment alignment)
    {
        var plan = Evaluate(rows, nickname);
        if (plan.EmitTail)
        {
            tail = plan.Keys[^1];
            alignment = PreviewPending(in plan);
            return true;
        }
        tail = default;
        alignment = default;
        return false;
    }

    internal ChatLine[] Advance(IReadOnlyList<ChatLine> rows, long _, out Alignment alignment, string? nickname = null)
    {
        var plan = Evaluate(rows, nickname);
        return Commit(in plan, out alignment);
    }

    internal ChatAuthor AttachAuthor(ChatLine line)
    {
        var key = conversation[^1];
        var author = new ChatAuthor(key.FromSelf ? "我" : line.Speaker)
        {
            CurrentRoute = new(line.Channel, line.ColorTeam),
            InitialIdentity = key.Evidence,
            ExplicitChannel = key.Reading?.Evidence?.ExplicitChannel
        };
        conversation[^1] = key with { Author = author };
        return author;
    }

    internal ChatLine[] Commit(in ScanPlan plan, out Alignment alignment, Action<ChatAuthor>? corrected = null,
        Action<ChatAuthor, ChatLine>? reviseBody = null, Action<ChatMatchKey, ChatMatchKey>? onRevision = null)
    {
        if (plan.Revisions != null) ApplyRevisions(plan.Revisions, corrected, reviseBody, onRevision);
        if (plan.EarlyAlignment is { } early)
        {
            alignment = early;
            return [];
        }

        for (int i = 0; i < plan.Accepted; i++)
        {
            conversation.Add(plan.Pending[i]);
            int expired = conversation.Count - RecentLimit - 1;
            if (expired >= 0) conversation[expired] = conversation[expired] with { Reading = null, Author = null, RereadChannel = null };
        }

        // A partial reread of the same group cannot invalidate its missing members.
        if (plan.Observed >= 2 && plan.Observations[plan.Observed - 1] == conversation.Count - 1 &&
            !IsKnownSubset(plan.Observations.AsSpan(0, plan.Observed)))
        {
            plan.Observations.AsSpan(0, plan.Observed).CopyTo(shared);
            sharedCount = plan.Observed;
        }
        else if (plan.Accepted != 0 && plan.Path.Count == 0 && plan.Observed < 2)
            sharedCount = 0;

        alignment = new(plan.EmitTail ? "latest" : plan.End == plan.Keys.Length - 1 || plan.TrailingHistory ? "history" : "recent",
            plan.Path.Count + plan.Recent, conversation.Count, plan.Path.Count, plan.Recent, plan.Accepted);
        return plan.EmitTail ? [plan.Players[^1]] : [];
    }

    void ApplyRevisions(List<Revision> revisions, Action<ChatAuthor>? corrected, Action<ChatAuthor, ChatLine>? reviseBody,
        Action<ChatMatchKey, ChatMatchKey>? onRevision)
    {
        foreach (var revision in revisions)
        {
            var old = conversation[revision.Id];
            var next = revision.Key;
            if (next.Reading is not { } reading) continue;
            bool bodyChanged = !SameBody(old, next);
            bool identityChanged = next.Evidence > old.Evidence;
            bool routeChanged = old.Channel != next.Channel;
            var best = old with { Reading = reading, Channel = next.Channel,
                RereadChannel = routeChanged ? null : next.RereadChannel ?? old.RereadChannel };
            if (identityChanged) best = best with { Speaker = next.Speaker, Evidence = next.Evidence };
            if (bodyChanged) best = best with { Alternate = next.Body };
            conversation[revision.Id] = best;
            if (old.Author is not { } author) continue;
            if (routeChanged) author.CurrentRoute = new(reading.Channel, reading.ColorTeam);
            bool selfChanged = old.FromSelf != best.FromSelf;
            if (selfChanged) author.Name = best.FromSelf ? "我" : reading.Speaker;
            if (bodyChanged || routeChanged || selfChanged || old.Speaker != best.Speaker) onRevision?.Invoke(old, best);
            if (routeChanged || selfChanged) corrected?.Invoke(author);
            if (bodyChanged) reviseBody?.Invoke(author, reading);
        }
    }
}
