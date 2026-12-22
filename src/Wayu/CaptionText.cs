using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

internal enum CaptionLanguage { Neutral, Chinese, Japanese }

internal static partial class CaptionText
{
    // This deliberately lossy key is only for comparing instructions and callouts.
    // It must not be used to build a caption or anything sent to the clipboard.
    internal static string MatchKey(string text)
    {
        var result = new StringBuilder(text.Length);
        bool separate = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c) ||
                (char.IsPunctuation(c) || c is '~' or '～') && !PartOfToken(text, i))
            {
                separate = result.Length != 0;
                continue;
            }
            if (separate) result.Append(' ');
            separate = false;
            result.Append(c);
        }
        // Keep symbol-only inputs comparable instead of collapsing them all to an empty key.
        return result.Length > 0 ? result.ToString() :
            string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)));
    }

    [GeneratedRegex(@"(?<![A-Za-z])(?:(?:[A-Za-z]\.){2,}|(?:mr|mrs|ms|dr|prof|sr|jr|st|vs|etc|approx)\.)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Abbreviation();

    [GeneratedRegex(@"[嗎吗們们您这這么麼牠哋嘅]|隊友|對面|別衝|別打|別急|別轉|別拆|沒血|幫我|已經|等我|還有|進點|我來|後面|隱藏|圖書館", RegexOptions.CultureInvariant)]
    private static partial Regex ChineseCue();

    [GeneratedRegex(@"[発図応読済処拡辻込畑働峠]|裏注意|解除|設置|了解", RegexOptions.CultureInvariant)]
    private static partial Regex JapaneseCue();

    internal static bool HasKana(string text) => text.Any(c => c is
        >= '\u3041' and <= '\u309f' or >= '\u30a1' and <= '\u30fa' or >= '\u30fc' and <= '\u30ff' or >= '\uff66' and <= '\uff9f');

    // Known output directions override inference. For source text, do not rewrite a
    // Japanese fragment based on the presence of Han alone, especially on the Japan server.
    internal static CaptionLanguage OriginalLanguage(string text, Source source, bool japan)
    {
        if (HasKana(text)) return CaptionLanguage.Japanese;
        if (!text.EnumerateRunes().Any(Language.Han)) return CaptionLanguage.Neutral;
        if (source == Source.Dictation || ChineseCue().IsMatch(text)) return CaptionLanguage.Chinese;
        if (japan || JapaneseCue().IsMatch(text)) return CaptionLanguage.Japanese;
        return CaptionLanguage.Chinese;
    }

    internal static string Format(string text, CaptionLanguage language = CaptionLanguage.Neutral)
    {
        var folded = new StringBuilder(text.Length);
        bool space = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = folded.Length > 0; continue; }
            if (space) folded.Append(' ');
            space = false;
            folded.Append(c);
        }
        string result = folded.ToString();
        if (language == CaptionLanguage.Chinese && !HasKana(result)) result = SimplifyChinese(result);
        if (result.Length < 2 || result[^1] is not ('.' or '。')) return result;
        var before = result.AsSpan(0, result.Length - 1).TrimEnd();
        if (before.IsEmpty || IsPunctuationOrSymbol(before) ||
            result[^1] == '.' && Abbreviation().IsMatch(result) || !result.EnumerateRunes().Any(Rune.IsLetterOrDigit))
            return result;
        return before.ToString();
    }

    static bool IsPunctuationOrSymbol(ReadOnlySpan<char> text)
    {
        // A numeric percentage is a token, not an expressive punctuation cluster.
        if (text.Length > 1 && (text[^1] is '%' or '％') && char.IsDigit(text[^2])) return false;
        return Rune.DecodeLastFromUtf16(text, out var last, out _) == System.Buffers.OperationStatus.Done &&
            (Rune.IsPunctuation(last) || Rune.IsSymbol(last));
    }

    const uint SimplifiedChinese = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength,
        [Out] char[]? destination, int destinationLength, nint version, nint reserved, nint sortHandle);

    static string SimplifyChinese(string text)
    {
        if (!OperatingSystem.IsWindows()) return text;
        // Apply NLS to Han spans only: punctuation and mixed Latin tokens are not rewritten.
        var output = new StringBuilder(text.Length);
        int offset = 0, start = -1;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Language.Han(rune))
            {
                if (start < 0) start = offset;
            }
            else
            {
                if (start >= 0) { output.Append(Map(text[start..offset])); start = -1; }
                output.Append(text.AsSpan(offset, rune.Utf16SequenceLength));
            }
            offset += rune.Utf16SequenceLength;
        }
        if (start >= 0) output.Append(Map(text[start..]));
        return output.ToString();

        static string Map(string han)
        {
            int length = LCMapStringEx("zh-CN", SimplifiedChinese, han, han.Length, null, 0, 0, 0, 0);
            if (length <= 0 || length > 2 * han.Length) return han;
            var buffer = new char[length];
            int written = LCMapStringEx("zh-CN", SimplifiedChinese, han, han.Length, buffer, length, 0, 0, 0);
            if (written != length) return han;
            // Windows leaves 後 unchanged even in a Chinese locale. This one-to-one
            // conversion is safe after deciding the span is Chinese; leave ambiguous
            // characters such as 乾 in names for NLS rather than guessing their sense.
            return new string(buffer).Replace('後', '后');
        }
    }

    static bool PartOfToken(string text, int i)
    {
        char left = i == 0 ? '\0' : text[i - 1];
        char right = i + 1 == text.Length ? '\0' : text[i + 1];
        bool numbers = char.IsDigit(left) && char.IsDigit(right);
        bool letters = Language.Latin(left) && Language.Latin(right);
        return text[i] switch
        {
            '\'' or '’' or '‘' or '＇' => letters,                       // don't
            '/' or '／' => letters || numbers,                       // KAY/O, 40/100
            '-' or '－' => letters || char.IsDigit(right),           // one-way, -120
            '.' or '．' => numbers || Language.InitialSeparator(text, i), // 1.5, H.P.
            ':' or '：' => numbers,                              // 0:30
            ',' => numbers && i + 3 < text.Length && char.IsDigit(text[i + 2]) && char.IsDigit(text[i + 3]) &&
                (i + 4 == text.Length || !char.IsDigit(text[i + 4])),  // 1,200
            '%' or '％' => char.IsDigit(left),
            _ => false
        };
    }
}
