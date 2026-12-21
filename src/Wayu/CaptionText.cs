using System.Text;

namespace Wayu;

// Only for the final caption and clipboard. OCR alignment, routing, model requests and
// command validation need the original word boundaries and line breaks.
internal static class CaptionText
{
    internal static string Clean(string text)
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
        // A valid standalone chat reaction such as "???" must not turn into an empty row.
        return result.Length > 0 ? result.ToString() :
            string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)));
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
