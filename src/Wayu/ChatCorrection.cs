namespace Wayu;

public sealed partial class ChatTracker
{
    internal const float WeakScore = .78f;
    const float StrongScore = .92f, MinGain = .20f;

    // Only replace one unambiguous glyph. A high mean line score does not tell us
    // which side of a disagreement is right. Never vote twice for a cached crop.
    static int StrongerGlyph(string a, string b, float[] old, float[] next)
    {
        if (a.Length != b.Length || old.Length != a.Length || next.Length != b.Length) return -1;
        int index = -1;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            if (index != -1 || char.IsSurrogate(a[i]) || char.IsSurrogate(b[i]) ||
                !(old[i] is >= 0 and <= WeakScore && next[i] is >= StrongScore and <= 1 && next[i] - old[i] >= MinGain))
                return -1;
            index = i;
        }
        return index;
    }

    static bool DifferentSamples(long a, long b) => a == 0 || b == 0 || a != b;

    static bool ConfirmedReading(ChatLine? a, ChatLine? b)
    {
        if (a?.Evidence is not { } old || b?.Evidence is not { } next || a.Body != b.Body ||
            a.Speaker != b.Speaker || old.ExplicitChannel && !next.ExplicitChannel) return false;
        if (!old.ExplicitChannel && next.ExplicitChannel) return true;
        bool improved = false;
        bool NoNewDoubt(float[] x, float[] y)
        {
            if (x == y) return true;
            if (x.Length != y.Length) return false;
            for (int i = 0; i < x.Length; i++)
            {
                if (y[i] <= WeakScore && !(x[i] <= WeakScore)) return false;
                if (x[i] <= WeakScore && y[i] >= StrongScore) improved = true;
            }
            return true;
        }
        return NoNewDoubt(old.Body, next.Body) && NoNewDoubt(old.Speaker, next.Speaker) && improved;
    }

    internal static bool BetterBody(ChatLine old, ChatLine next)
    {
        if (old.Evidence is not { } a || next.Evidence is not { } b) return false;
        string x = old.Body, y = next.Body;
        int i = StrongerGlyph(x, y, a.Body, b.Body);
        if (i < 0 || !DifferentSamples(a.BodySample(i), b.BodySample(i)) || CriticalDiffers(x, y)) return false;
        if (Language.Han(new(x[i])) && Language.Han(new(y[i])))
            return x.Count(char.IsLetter) >= 3;
        if (char.ToUpperInvariant(x[i]) == char.ToUpperInvariant(y[i]) ||
            !(char.IsAsciiLetter(x[i]) && char.IsAsciiLetter(y[i]) || Confusable(new(x[i]), new(y[i]))))
            return false;
        // Never turn a standalone number or a site code into a word.
        return (i > 0 && char.IsAsciiLetter(x[i - 1]) || i + 1 < x.Length && char.IsAsciiLetter(x[i + 1])) &&
            x.Count(char.IsAsciiLetter) - (char.IsAsciiLetter(x[i]) ? 1 : 0) >= 3;
    }

    internal static bool BetterSpeaker(ChatLine old, ChatLine next, string? nickname)
    {
        if (old.Evidence is not { } a || next.Evidence is not { } b ||
            !DifferentSamples(a.SpeakerSample, b.SpeakerSample) ||
            old.Speaker.Contains('#') || next.Speaker.Contains('#')) return false;
        int i = StrongerGlyph(old.Speaker, next.Speaker, a.Speaker, b.Speaker);
        if (i < 0 || !char.IsLetter(old.Speaker[i]) || !char.IsLetter(next.Speaker[i])) return false;
        if (old.Speaker == "找" && next.Speaker == "我") return old.ColorSelf || next.ColorSelf;
        return old.Speaker.Length >= 3 && next.MatchesNickname(nickname) &&
               !old.MatchesNickname(nickname) && !ChatParser.IsSelfLabel(old.Speaker);
    }

    internal static bool NeedsChannelReview(ChatLine line) =>
        line.ChannelCandidate != null && (line.ColorAll || line.ColorTeam || line.ColorSelf) && line.Eligible;

    internal static bool BetterChannel(ChatLine old, ChatLine next) =>
        NeedsChannelReview(old) && ConfirmsChannel(old, next);

    static bool ConfirmsChannel(ChatLine old, ChatLine next) =>
        old.ChannelCandidate is { } candidate && next.Evidence?.ExplicitChannel != false &&
        next.Speaker == old.Speaker && next.Body == old.Body && ChatLine.NormalizeChannel(next.Channel) == candidate &&
        DifferentSamples(old.Evidence?.SpeakerSample ?? 0, next.Evidence?.SpeakerSample ?? 0);

    // A changed reading needs an unambiguous place in the previously seen
    // sequence. A lone row also needs glyph agreement or matching player ink.
    bool PreferReading(IReadOnlyList<ChatMatchKey> prior, int id, ChatMatchKey[] keys, int index,
        string? nickname, out bool useNew)
    {
        useNew = false;
        var old = prior[id];
        var seen = keys[index];
        if (old.Reading is not { } a || seen.Reading is not { } b ||
            a.Evidence == null && b.Evidence == null && a.ChannelCandidate == null && b.ChannelCandidate == null) return false;
        bool bodyChanged = !SameBody(old, seen);
        if (!bodyChanged && old.Speaker == seen.Speaker && old.Channel == seen.Channel) return false;
        bool anchored = id > 0 && index > 0 && (prior != conversation || HasSharedPredecessor(id)) &&
            Exact(prior[id - 1], keys[index - 1]) == Evidence.Exact;
        bool singleton = id == prior.Count - 1 && index == 0;
        string? confirmedChannel = null;

        if (old.Channel != seen.Channel)
        {
            if (bodyChanged || old.Speaker != seen.Speaker) return false;
            if (a.ChannelCandidate != null || b.ChannelCandidate != null)
            {
                useNew = ConfirmsChannel(a, b);
                if (!useNew && !ConfirmsChannel(b, a)) return false;
                if (!anchored && !(singleton && NeedsChannelReview(useNew ? a : b))) return false;
                confirmedChannel = useNew ? seen.Channel : old.Channel;
            }
            else
            {
                if (!anchored || old.Channel is not ("队伍" or "全体") || seen.Channel is not ("队伍" or "全体") ||
                    a.Evidence?.ExplicitChannel != false && b.Evidence?.ExplicitChannel != false) return false;
                useNew = b.Evidence?.ExplicitChannel != false;
            }
        }
        else if (bodyChanged)
        {
            if (!anchored && !(singleton && Compare(old, seen, glyphsOnly: true) == Evidence.Fuzzy)) return false;
            if (old.Speaker != seen.Speaker || old.Alternate != null || !Identity(old, seen)) return false;
            useNew = BetterBody(a, b);
            if (!useNew && !BetterBody(b, a)) return false;
        }
        else if (old.Speaker != seen.Speaker)
        {
            if (!anchored) return false;
            useNew = BetterSpeaker(a, b, nickname);
            if (!useNew && !BetterSpeaker(b, a, nickname)) return false;
        }
        else return false;

        // A genuine append or two senders sharing a phrase must keep separate IDs.
        bool OtherChannel(ChatMatchKey item) => confirmedChannel != null && item.Speaker == old.Speaker &&
            item.Channel is "队伍" or "全体" && item.Channel != confirmedChannel &&
            item.Reading is { } reading && reading.Evidence?.ExplicitChannel != false;
        for (int i = 0; i < keys.Length; i++)
        {
            if (i == index || !SameBody(keys[i], old) && !SameBody(keys[i], seen)) continue;
            if (OtherChannel(keys[i])) continue;
            // An explicitly labelled repost can immediately follow the label
            // recovered for the preceding row. The two channels are independent.
            if (confirmedChannel == null && useNew && old.Channel != seen.Channel && i == index + 1 &&
                keys[i].Channel == old.Channel && keys[i].Speaker == seen.Speaker &&
                keys[i].Reading?.Evidence?.ExplicitChannel != false) continue;
            return false;
        }
        for (int i = Math.Max(0, prior.Count - LocalOcr.MaxLines); i < prior.Count; i++)
            if (i != id && (SameBody(prior[i], old) || SameBody(prior[i], seen)) && !OtherChannel(prior[i])) return false;
        return true;
    }
}
