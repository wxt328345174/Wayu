using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

internal readonly record struct Callout(string Prefix, string Place = "")
{
    public bool Tentative => Prefix.Length == 0;
    public string English => Place.Length == 0 ? Prefix : Tentative ? Place : Prefix + " " + Place;
}

// Return only complete English clauses. Do not edit substrings of an unmatched sentence.
internal static partial class VoiceCallouts
{
    [GeneratedRegex(@"[\s,-]+|(?<=\b[1-5])(?=[a-z])|(?<=\btu)(?=[a-z])")]
    private static partial Regex Separators();

    public static Callout[]? Restore(string text)
    {
        if (text.Length is 0 or > 96) return null;
        var key = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
            .Replace('’', '\'').Trim().TrimEnd('.', '!', '。');
        ReadOnlySpan<string> words = Separators().Split(key);
        if (words.Length is 0 or > 16) return null;
        if (words is ["do", "not", ..] or ["don't" or "dont", ..])
        {
            words = words[(words[0] == "do" ? 2 : 1)..];
            if (words is ["peak" or "peek"]) return [new("don't peek")];
            if (words is ["rotate"]) return [new("don't rotate")];
            return words is ["go" or "rotate" or "push", ..] ? Command(words, true) : null;
        }
        if (words[0] == "spike" || Lexicon.Actions.ContainsKey(words[0]))
            return Command(words, false);

        // A direction is evidence for a place, never for a number. Suppress bare "to be"/"for a".
        if (words is ["to", "mid" or "ct" or "garage" or "heaven"] or ["to", _, _])
        {
            words = words[1..];
            return Place(ref words, true) is { } place && words.IsEmpty ? [new("", place)] : null;
        }

        List<Callout> result = [];
        int total = 0;
        while (!words.IsEmpty)
        {
            int count = Number(words[0]);
            total += count;
            if (count == 0 || total > Lexicon.Counts.Length || result.Count == 3) return null;
            // Only a non-adjectival location supports the "two" homophone. Never change "too long".
            if (words[0] is ("too" or "tu") && words is not [_, "mid" or "ct" or "heaven" or "garage", ..])
                return null;
            words = words[1..];
            if (count == 1 && words is ["enemy" or "guy", ..] ||
                count > 1 && words is ["enemies" or "guys", ..]) words = words[1..];
            if (words is ["at" or "on" or "in", ..]) words = words[1..];
            if (Place(ref words, true) is not { } location) return null;
            result.Add(new(Lexicon.Counts[count - 1].Word, location));
            if (words is ["and", _, ..]) words = words[1..];
        }
        return result.ToArray();
    }

    static int Number(string token)
    {
        if (token is "too" or "tu") return 2;
        if (token is [>= '1' and <= '5']) return token[0] - '0';
        return Array.FindIndex(Lexicon.Counts, entry => entry.Word == token) + 1;
    }

    static Callout[]? Command(ReadOnlySpan<string> words, bool negative)
    {
        string verb = words[0];
        words = words[1..];
        if (verb == "spike")
        {
            if (words is not ["down", ..]) return null;
            verb = "spike down";
            words = words[1..];
        }
        if (verb is ("go" or "rotate") && words is ["to", ..]) words = words[1..];
        // A compound location supplies context for a homophone. Leave ordinary "go see" alone.
        bool allowBeSee = verb is "rotate" or "all" or "last" || (verb != "go" && words.Length > 1);
        var place = Place(ref words, allowBeSee);
        if (place == null || !words.IsEmpty) return null;
        return [new(negative ? "don't " + verb : verb, place)];
    }

    static string? Place(ref ReadOnlySpan<string> words, bool allowBeSee)
    {
        if (words.IsEmpty) return null;
        string head = words[0] switch
        {
            "a" or "ay" or "aye" => "A", "b" or "bee" => "B", "c" or "sea" => "C",
            "be" when allowBeSee => "B", "see" when allowBeSee => "C",
            "ct" or "c.t" => "CT", "middle" => "mid", _ => words[0]
        };
        words = words[1..];
        if (head == "C" && words is ["t", ..]) { words = words[1..]; return "CT"; }
        if (head is ("A" or "B" or "C") && words is ["site" or "sight" or "side" or "main" or "long" or "short" or "heaven", ..])
        {
            string part = words[0];
            words = words[1..];
            return part is "site" or "sight" or "side" ? head : head + " " + part;
        }
        return Lexicon.Places.ContainsKey(head) ? head : null;
    }
}
