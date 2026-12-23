using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

// Rows are category, then the standard name and aliases for zh, en, ja.
// Only literal matches are supplied to the model. Never rewrite the utterance.
internal sealed partial class TermBook
{
    static string[] Aliases(string[] row, int column) =>
        row[column + 1].Split('、', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal static IEnumerable<string> Names(string[] row, int column) =>
        Aliases(row, column).Prepend(row[column].Trim()).Where(s => s.Length != 0);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    internal static string Normalize(string text) =>
        Spaces().Replace(text.Normalize(NormalizationForm.FormKC).Replace('’', '\'').Trim().ToLowerInvariant(), " ");

    sealed record Entry(int Row, string Key, string Source, string Target);
    readonly Dictionary<char, Entry[]> incoming, outgoing;
    readonly HashSet<string> japanese = new(StringComparer.Ordinal);

    internal TermBook(string[][] rows, bool japan)
    {
        incoming = Index(rows, japan ? [5, 3] : [3], 1);
        outgoing = Index(rows, [1], japan ? 5 : 3);
        if (!japan) return;
        japanese.UnionWith(rows.SelectMany(row => Names(row, 5)).Select(Normalize));
        japanese.ExceptWith(rows.SelectMany(row => Names(row, 1)).Select(Normalize));
    }

    internal bool JapaneseCall(string text) => japanese.Contains(Normalize(text));

    static Dictionary<char, Entry[]> Index(string[][] rows, int[] columns, int target)
    {
        var unique = new Dictionary<string, Entry?>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Length; i++)
        {
            string to = Aliases(rows[i], target).FirstOrDefault() ?? rows[i][target].Trim();
            if (to.Length == 0) continue;
            foreach (var col in columns)
            foreach (var name in Names(rows[i], col))
            {
                string key = Normalize(name);
                if (key.Length == 0) continue;
                if (!unique.TryGetValue(key, out var previous))
                    unique.Add(key, new(i, key, name, to));
                else if (previous?.Target != to)
                    unique[key] = null; // Ambiguous across rows, even if a third row agrees.
            }
        }
        return unique.Values.OfType<Entry>().GroupBy(e => e.Key[0]).ToDictionary(g => g.Key, g => g.ToArray());
    }

    internal IReadOnlyList<(string Source, string Target)> Match(string raw, bool outgoing)
    {
        string text = Normalize(raw);
        var index = outgoing ? this.outgoing : incoming;
        var candidates = new List<(int Start, Entry Entry)>();
        for (int i = 0; i < text.Length; i++)
        {
            if (!index.TryGetValue(text[i], out var bucket)) continue;
            if (i > 0 && Word(text[i - 1]) && Word(text[i])) continue;
            foreach (var entry in bucket)
            {
                if (!text.AsSpan(i).StartsWith(entry.Key, StringComparison.Ordinal)) continue;
                int end = i + entry.Key.Length;
                if (end < text.Length && Word(text[end - 1]) && Word(text[end])) continue;
                candidates.Add((i, entry));
            }
        }

        var taken = new bool[text.Length];
        var accepted = new List<(int Start, Entry Entry)>();
        foreach (var hit in candidates.OrderByDescending(h => h.Entry.Key.Length))
        {
            var range = taken.AsSpan(hit.Start, hit.Entry.Key.Length);
            if (range.Contains(true)) continue;
            range.Fill(true);
            accepted.Add(hit);
        }
        return accepted.OrderBy(h => h.Start).DistinctBy(h => h.Entry.Row)
            .Select(h => (h.Entry.Source, h.Entry.Target)).ToArray();

        static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    }
}
