using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

internal enum TranslationFormat { Inline, System, QwenMt }

internal sealed class TranslationPlan
{
    internal bool Japan { get; }
    // The UI can change these independently while the session is running.
    internal volatile bool ChatChineseFilter;
    internal volatile bool TeamVoiceChineseFilter;
    internal bool FilterOriginal(Source source) => source switch
    {
        Source.Chat => ChatChineseFilter,
        Source.Voice => TeamVoiceChineseFilter,
        _ => false
    };
    internal LanguagePack Resources => Snapshot.Pack;
    internal string State => Snapshot.State;
    internal TermBook Terms => Japan ? Resources.Japan : Resources.HongKong;

    internal TranslationPlan(Options? settings = null, LanguagePack? resources = null)
    {
        Japan = settings?.JapanMode == true;
        ChatChineseFilter = settings?.ChatChineseFilter ?? true;
        TeamVoiceChineseFilter = settings?.TeamVoiceChineseFilter ?? true;
        Snapshot = resources != null ? new(resources, "builtin") : LanguagePack.ReadLocal();
    }

    internal LanguageSnapshot Snapshot { get; }

    internal SpeechHints Speech(bool dictate)
    {
        var context = Resources.Data.Contexts[dictate ? 2 : Japan ? 1 : 0];
        var words = dictate ? Resources.Chinese : Japan ? Resources.JapanVoice : Resources.HongKongVoice;
        // Supplement Chinese recognition only. The signed vocabulary always takes priority.
        const string treeHouse = "树屋";
        if ((dictate || !Japan) && words.Length < LanguagePack.MaxSpeechWords &&
            !words.Any(word => TermBook.Normalize(word) == treeHouse))
            words = [.. words, treeHouse];
        return new(dictate ? "zh" : null, context, words, dictate ? ["zh"] : Japan ? ["ja", "en"] : null);
    }

    internal string Instruction(Source source) =>
        Resources.Data.Prompts[(source == Source.Dictation ? 2 : 0) + (Japan ? 1 : 0)];

    internal (string Prompt, IReadOnlyList<(string Source, string Target)> Hits)
        Compose(string text, Source source, TranslationFormat format = TranslationFormat.Inline)
    {
        var hits = Terms.Match(text, source == Source.Dictation);
        string instruction = Instruction(source);
        if (format == TranslationFormat.QwenMt) return (instruction, hits);
        if (format == TranslationFormat.System && hits.Count == 0) return (instruction, hits);
        var prompt = new StringBuilder();
        if (hits.Count > 0)
        {
            prompt.Append("Suggested terms\n");
            foreach (var (from, to) in hits)
                prompt.Append(from).Append(" -> ").Append(to).Append('\n');
        }
        prompt.Append(instruction);
        if (format == TranslationFormat.Inline) prompt.Append('\n').Append(text);
        return (prompt.ToString(), hits);
    }

    internal static bool ValidDictation(string result, string original, bool japan,
        IReadOnlyList<(string Source, string Target)>? hits = null)
    {
        string text = result.Normalize(NormalizationForm.FormKC).Trim();
        if (text.Length == 0 || Regex.IsMatch(text, @"^(?:翻译|日语|日文|訳文|日本語|翻訳|Translation)\s*:|^(?:以下是|翻译结果|译文|翻訳結果|こちらが訳)", RegexOptions.IgnoreCase))
            return false;
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.TrimStart().StartsWith("/", StringComparison.Ordinal)) return false;
        if (!japan)
            return !text.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c)) &&
                Language.Classify(text, Source.Voice) == ActionKind.Translate;
        if (text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return false;
        static string Callout(string s) => Language.Fingerprint(CaptionText.MatchKey(s));
        string call = Callout(text);
        return call != Callout(original) &&
            (text.Any(Language.Kana) || call is "了解" or "解除" or "設置" or "敵発見" or "裏注意" or "裏取り注意" ||
             hits?.Any(hit => call == Callout(hit.Target)) == true);
    }
}
