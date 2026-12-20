using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

// Offline glossary matching, layered MT prompts, and compact ASR context hints.
internal static partial class Lexicon
{
    internal const int MaxEnglishPromptLength = 1200;
    internal const string DefaultEnglishPrompt = "将以下中文翻译成自然、简短的 VALORANT 游戏英语，保留人数、点位、武器、血量状态、原意和语气，只输出一行英文。";
    internal const string DefaultChinesePrompt = "将以下 VALORANT 游戏交流内容翻译成简体中文，报点中数字加点位表示敌人人数，不要遗漏人数、点位、武器和血量信息，保留原意和语气，只输出简短自然的译文。";
    internal const string LlmChinesePrompt = "你是 VALORANT 游戏实时字幕翻译助手。将以下内容翻译成简短自然的简体中文，保留原意和语气；报点中数字加点位表示敌人人数；不要遗漏人数、点位、武器和血量信息；若原文疑似语音同音听错，可结合游戏语境与上文纠正后再翻译，只输出一行最终译文，不要解释。";

    internal const string LanguageAuto = "auto";
    internal const string LanguageEnglish = "en";
    internal const string TermStyleOfficial = "official";
    internal const string TermStyleEnglish = "english";
    internal const string TermStyleBilingual = "bilingual";

    const int MaxAsrContextLength = 900;
    const string EnglishAsrVocabulary =
        "VALORANT callouts: A main, B main, A short, B short, A long, mid, heaven, hell, CT, market, catwalk, tree, garden, wine, garage, window, hookah, lamps, showers, elbow, stairs, ramps, screens, sewer, vent, mail, default, site, backsite, spawn. " +
        "Agents: Jett, Reyna, Raze, Clove, Omen, Brimstone, Viper, Astra, Harbor, Sova, Skye, Fade, Gekko, Breach, KAY/O, Cypher, Killjoy, Sage, Chamber, Deadlock, Vyse, Iso, Neon, Yoru, Phoenix, Tejo, Waylay, Veto, Hush, Miks. " +
        "Terms: spike, plant, defuse, half, stick, tap, orb, ult, eco, force, save, bonus, thrifty, rotate, stack, lurk, flank, retake, trade, refrag, peek, swing, jiggle, lit, one-shot, dinked, molly, flash, smoke, Vandal, Phantom, Operator, Sheriff, Ghost, nt, ns, gg.";
    const string ChineseAsrVocabulary =
        "无畏契约 VALORANT 报点常用词：下包、拆包、假拆、强拆、掉包、爆能器、吸球、吃球、大招、封烟、单向烟、给闪、瞬爆闪、燃烧弹、探测箭、绊线、补枪、残血、一枪死、爆头、马枪、干拉、大拉、架点、转点、赌点、绕后、断后、回防、冲点、经济局、强起、半起、全起、保枪、奖励局、帮我起枪、手枪局、残局、A大、B大、A小、B小、中路、高台、高台下、水烟馆、灯房、市场、窄道、车库、狂徒、幻影、冥驹、正义、鬼魅、捷风、芮娜、雷兹、暮蝶、幽影、猎枭、贤者、斯凯、奇乐、尚勃勒、蝰蛇、黑梦、壹决、霓虹、夜露。";
    const string BilingualAsrVocabulary =
        "VALORANT / 无畏契约中英队内语音：A main, B main, mid, heaven, hell, CT, hookah, market, catwalk, tree, spike, plant, defuse, orb, ult, eco, force, save, rotate, flank, lurk, retake, trade, peek, lit, one-shot, smoke, flash, molly, nt, ns, gg. " +
        "Agents: Jett, Clove, Omen, Sova, Sage, Reyna, Raze, Skye, Viper, Cypher, Killjoy, Chamber, Iso, Neon, Yoru, Fade, Breach, KAY/O, Brimstone, Gekko, Deadlock, Tejo, Waylay. " +
        "常用中文：下包、拆包、吸球、大招、补枪、残血、强起、保枪、转点、绕后、回防、架点、封烟、给闪、狂徒、幻影、冥驹、暮蝶、捷风。";

    static readonly Dictionary<string, int> EnglishAsrHotwords = BuildHotwords(
    [
        "A main", "B main", "A short", "B short", "A long", "mid", "heaven", "hell", "CT",
        "market", "catwalk", "tree", "garden", "wine", "garage", "window", "hookah", "lamps", "showers", "elbow", "rafters", "default",
        "Jett", "Reyna", "Raze", "Clove", "Omen", "Brimstone", "Viper", "Astra", "Harbor", "Sova", "Skye",
        "Fade", "Gekko", "Breach", "KAY/O", "Cypher", "Killjoy", "Sage", "Chamber", "Deadlock", "Vyse",
        "Iso", "Neon", "Yoru", "Phoenix", "Tejo", "Waylay",
        "spike", "plant", "defuse", "orb", "ult", "eco", "force", "save", "bonus", "thrifty",
        "rotate", "stack", "lurk", "flank", "retake", "trade", "refrag", "peek", "swing", "lit",
        "one-shot", "dinked", "molly", "flash", "smoke", "Vandal", "Phantom", "Operator", "Sheriff", "Ghost"
    ]);

    static readonly Dictionary<string, int> ChineseAsrHotwords = BuildHotwords(
    [
        "下包", "拆包", "假拆", "强拆", "掉包", "爆能器", "吸球", "吃球", "大招",
        "封烟", "单向烟", "给闪", "瞬爆闪", "燃烧弹", "探测箭", "绊线", "补枪", "残血", "一枪死", "爆头", "马枪",
        "干拉", "大拉", "架点", "转点", "快转", "赌点", "绕后", "断后", "回防", "冲点", "露头", "拖时间",
        "经济局", "强起", "半起", "全起", "保枪", "奖励局", "帮我起枪", "手枪局", "残局",
        "A大", "B大", "A小", "B小", "中路", "高台", "高台下", "水烟馆", "灯房", "市场", "窄道", "车库",
        "狂徒", "幻影", "冥驹", "正义", "鬼魅",
        "捷风", "芮娜", "雷兹", "暮蝶", "幽影", "猎枭", "贤者", "斯凯", "奇乐", "尚勃勒", "蝰蛇", "黑梦", "壹决", "霓虹", "夜露"
    ]);

    static readonly Dictionary<string, int> BilingualAsrHotwords = BuildHotwords(
    [
        "A main", "B main", "A short", "B short", "mid", "heaven", "hell", "CT",
        "hookah", "market", "catwalk", "tree", "garden", "lamps", "garage",
        "Jett", "Reyna", "Raze", "Clove", "Omen", "Brimstone", "Viper", "Sova", "Skye",
        "Fade", "Gekko", "Breach", "KAY/O", "Cypher", "Killjoy", "Sage", "Chamber", "Deadlock", "Iso", "Neon", "Yoru", "Tejo", "Waylay",
        "spike", "plant", "defuse", "orb", "ult", "eco", "force", "save", "rotate", "flank", "lurk", "retake", "trade", "peek",
        "lit", "one-shot", "smoke", "flash", "molly", "Vandal", "Phantom", "Operator",
        "下包", "拆包", "爆能器", "吸球", "大招", "封烟", "给闪", "补枪", "残血", "一枪死",
        "强起", "保枪", "转点", "快转", "绕后", "回防", "架点", "露头", "拖时间",
        "狂徒", "幻影", "冥驹", "暮蝶", "捷风", "幽影", "猎枭", "芮娜", "雷兹"
    ]);

    static Dictionary<string, int> BuildHotwords(string[] words)
    {
        var map = new Dictionary<string, int>(words.Length, StringComparer.Ordinal);
        foreach (var word in words) map[word] = 5;
        return map;
    }

    internal static IReadOnlyDictionary<string, int> AsrVocabulary(string? language) => language switch
    {
        "zh" => ChineseAsrHotwords,
        LanguageEnglish => EnglishAsrHotwords,
        _ => BilingualAsrHotwords
    };

    readonly record struct PhraseEntry(string Key, GlossaryTerm Term, bool IsMultiWord);
    readonly record struct ChineseEntry(string Key, GlossaryTerm Term);

    static readonly PhraseEntry[] EnglishIndex = BuildEnglishIndex();
    static readonly ChineseEntry[] ChineseIndex = BuildChineseIndex();
    static readonly HashSet<string> AmbiguousShortWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "one", "two", "three", "four", "five", "here", "there", "no", "yes",
        "stop", "come", "back", "behind", "left", "right", "up", "down",
        "he", "she", "they", "it", "this", "that", "nice", "good", "bad", "ok", "okay"
    };

    static PhraseEntry[] BuildEnglishIndex()
    {
        var list = new List<PhraseEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string raw, GlossaryTerm term)
        {
            string key = NormalizeEnglish(raw);
            if (key.Length == 0 || !seen.Add($"{term.Kind}|{key}")) return;
            list.Add(new(key, term, key.Contains(' ')));
        }
        foreach (var term in GlossaryData.Terms)
        {
            Add(term.English, term);
            if (term.Aliases == null) continue;
            foreach (var alias in term.Aliases) Add(alias, term);
        }
        return [.. list.OrderByDescending(e => e.IsMultiWord).ThenByDescending(e => e.Key.Length).ThenBy(e => e.Key, StringComparer.Ordinal)];
    }

    static ChineseEntry[] BuildChineseIndex()
    {
        var list = new List<ChineseEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string raw, GlossaryTerm term)
        {
            string key = raw.Normalize(NormalizationForm.FormKC).Trim();
            if (key.Length == 0) return;
            // Skip single CJK characters (e.g. "零", "墙", "狗", "门", "桥") to avoid false hits in normal speech.
            if (key.Length == 1 && IsHan(key[0])) return;
            if (!seen.Add(key)) return;
            list.Add(new(key, term));
        }
        foreach (var term in GlossaryData.Terms)
        {
            Add(term.Chinese, term);
            if (term.ChineseAliases == null) continue;
            foreach (var alias in term.ChineseAliases) Add(alias, term);
        }
        return [.. list.OrderByDescending(e => e.Key.Length).ThenBy(e => e.Key, StringComparer.Ordinal)];
    }

    static bool IsHan(char c) => c is >= '\u3400' and <= '\u9fff';
    static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c);

    static string NormalizeEnglish(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC).Replace('’', '\'').Trim().ToLowerInvariant();
        return Whitespace().Replace(normalized, " ");
    }

    static string SanitizeSingleLine(string text) => Whitespace().Replace(text.Trim(), " ");

    internal static string NormalizeTeamLanguage(string? value) =>
        string.Equals(value, LanguageEnglish, StringComparison.OrdinalIgnoreCase) ? LanguageEnglish : LanguageAuto;

    internal static string NormalizeTermStyle(string? value) => value?.ToLowerInvariant() switch
    {
        TermStyleEnglish => TermStyleEnglish,
        TermStyleBilingual => TermStyleBilingual,
        _ => TermStyleOfficial
    };

    internal static bool IsDedicatedMt(string? model) =>
        model != null && model.StartsWith("hy-mt", StringComparison.OrdinalIgnoreCase);

    internal static bool IsQwenMt(string? model) =>
        model != null && model.StartsWith("qwen-mt", StringComparison.OrdinalIgnoreCase);

    internal static string QwenMtDomain(bool toEnglish, string termStyle = TermStyleOfficial,
        string? customEnglishPrompt = null, IReadOnlyList<string>? context = null)
    {
        const int maxLength = 1200;
        var sb = new StringBuilder();
        if (toEnglish && !string.IsNullOrWhiteSpace(customEnglishPrompt))
        {
            sb.Append(SanitizeSingleLine(customEnglishPrompt));
        }
        else if (toEnglish)
        {
            sb.Append("VALORANT real-time game chat and voice callouts. Translate Chinese to short, natural English game callouts preserving counts, positions, weapons, health status, original meaning and tone.");
        }
        else
        {
            sb.Append("VALORANT real-time game chat and voice callouts. Translate English to short, natural Simplified Chinese preserving counts, positions, weapons, health status, original meaning and tone. For mixed Chinese and English, translate the English parts and keep the full meaning in one Chinese line. Treat a number before a callout as enemy count and recognize common ASR homophone errors in game context.");
            string style = NormalizeTermStyle(termStyle);
            if (style == TermStyleEnglish) sb.Append(" Keep agent names and map callouts in English.");
            else if (style == TermStyleBilingual) sb.Append(" Format agent names and map callouts as Chinese(English).");
        }
        if (context != null && context.Count > 0)
        {
            var recent = context.Select(SanitizeSingleLine).Where(s => s.Length > 0).TakeLast(3).ToArray();
            if (recent.Length > 0)
                sb.Append(" Recent context (do not translate): ").Append(string.Join(" | ", recent));
        }
        string domain = sb.ToString();
        return domain.Length <= maxLength ? domain : domain[..maxLength].TrimEnd();
    }

    internal static string AsrContext(string? language, IReadOnlyList<string>? recent = null)
    {
        string vocab = language switch
        {
            "zh" => ChineseAsrVocabulary,
            LanguageEnglish => EnglishAsrVocabulary,
            _ => BilingualAsrVocabulary
        };
        if (recent == null || recent.Count == 0) return vocab;
        var tail = recent
            .Select(SanitizeSingleLine)
            .Where(s => s.Length > 0)
            .TakeLast(2)
            .ToArray();
        if (tail.Length == 0) return vocab;
        string combined = $"{vocab} Recent: {string.Join(" | ", tail)}";
        return combined.Length <= MaxAsrContextLength ? combined : combined[..MaxAsrContextLength].TrimEnd();
    }

    static string FormatChineseTarget(GlossaryTerm term, string termStyle) =>
        term.Kind is TermKind.Agent or TermKind.Callout
            ? NormalizeTermStyle(termStyle) switch
            {
                TermStyleEnglish => term.English,
                TermStyleBilingual => $"{term.Chinese}({term.English})",
                _ => term.Chinese
            }
            : term.Chinese;

    internal static IReadOnlyList<(string Source, string Target)> MatchToChinese(
        string text, string termStyle = TermStyleOfficial, int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(text) || limit <= 0) return [];
        string normalized = NormalizeEnglish(text);
        var results = new List<(string Source, string Target)>(Math.Min(limit, 8));
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var covered = new List<(int Start, int End)>();

        foreach (var entry in EnglishIndex)
        {
            int idx = FindUncoveredMatch(normalized, entry.Key, covered);
            if (idx < 0) continue;
            string target = FormatChineseTarget(entry.Term, termStyle);
            string dedupeKey = $"{entry.Term.Kind}|{entry.Term.English}|{target}";
            if (!seenTargets.Add(dedupeKey)) continue;
            // Avoid echoing identical ASCII source/target (e.g. English-style KAY/O -> KAY/O) unless helpful.
            if (string.Equals(entry.Key, target, StringComparison.OrdinalIgnoreCase) && entry.Term.Kind == TermKind.Callout)
                continue;
            covered.Add((idx, idx + entry.Key.Length));
            results.Add((entry.Key, target));
            if (results.Count >= limit) break;
        }
        return results;
    }

    static int FindUncoveredMatch(string haystack, string needle, List<(int Start, int End)> covered)
    {
        int start = 0;
        while ((start = haystack.IndexOf(needle, start, StringComparison.Ordinal)) >= 0)
        {
            int end = start + needle.Length;
            bool leftOk = start == 0 || !IsWordChar(haystack[start - 1]);
            bool rightOk = end == haystack.Length || !IsWordChar(haystack[end]);
            if (leftOk && rightOk && !covered.Any(span => start < span.End && end > span.Start))
                return start;
            start += 1;
        }
        return -1;
    }

    internal static IReadOnlyList<(string Source, string Target)> MatchToEnglish(string text, int limit = 8)
    {
        if (string.IsNullOrWhiteSpace(text) || limit <= 0) return [];
        string normalized = text.Normalize(NormalizationForm.FormKC);
        var results = new List<(string Source, string Target)>(Math.Min(limit, 8));
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var covered = new List<(int Start, int End)>();

        foreach (var entry in ChineseIndex)
        {
            int idx = FindUncoveredChinese(normalized, entry.Key, covered);
            if (idx < 0) continue;
            if (!seenTargets.Add(entry.Term.English)) continue;
            covered.Add((idx, idx + entry.Key.Length));
            results.Add((entry.Key, entry.Term.English));
            if (results.Count >= limit) break;
        }
        return results;
    }

    static int FindUncoveredChinese(string haystack, string needle, List<(int Start, int End)> covered)
    {
        bool asciiNeedle = needle.All(c => c < 128);
        int start = 0;
        while ((start = haystack.IndexOf(needle, start, asciiNeedle ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) >= 0)
        {
            int end = start + needle.Length;
            bool boundaryOk = !asciiNeedle ||
                ((start == 0 || !IsWordChar(haystack[start - 1])) && (end == haystack.Length || !IsWordChar(haystack[end])));
            if (boundaryOk && !covered.Any(span => start < span.End && end > span.Start))
                return start;
            start += 1;
        }
        return -1;
    }

    internal static bool NeedsContextRefresh(string text)
    {
        var words = WordTokens().Matches(NormalizeEnglish(text)).Select(m => m.Value).ToArray();
        if (words.Length is 0 or > 2) return false;
        return words.All(w => AmbiguousShortWords.Contains(w));
    }

    static string BuildGlossaryBlock(IReadOnlyList<(string Source, string Target)> hits, bool dedicatedMt)
    {
        if (hits.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine(dedicatedMt ? "参考下面的翻译：" : "参考术语：");
        foreach (var (src, tgt) in hits)
            sb.AppendLine(dedicatedMt ? $"{src} 翻译成 {tgt}" : $"{src} -> {tgt}");
        return sb.ToString();
    }

    static string BuildContextBlock(IReadOnlyList<string>? context)
    {
        if (context == null || context.Count == 0) return "";
        var lines = context.Select(SanitizeSingleLine).Where(s => s.Length > 0).TakeLast(3).ToArray();
        if (lines.Length == 0) return "";
        return "最近对话参考（无需翻译上文）：\n" + string.Join('\n', lines) + "\n";
    }

    internal static string Prompt(string text, string termStyle = TermStyleOfficial,
        IReadOnlyList<string>? context = null, bool dedicatedMt = false)
    {
        string style = NormalizeTermStyle(termStyle);
        var hits = MatchToChinese(text, style);
        var sb = new StringBuilder();
        sb.Append(BuildContextBlock(context));
        sb.Append(BuildGlossaryBlock(hits, dedicatedMt));
        sb.Append(dedicatedMt ? DefaultChinesePrompt : LlmChinesePrompt);
        if (style == TermStyleEnglish) sb.Append("特工名和地图点位保留英文。");
        else if (style == TermStyleBilingual) sb.Append("特工名和地图点位采用中文(英文)格式。");
        sb.Append('\n');
        sb.Append(text);
        return sb.ToString();
    }

    internal static string EnglishPrompt(string text, string? custom,
        IReadOnlyList<string>? context = null, bool dedicatedMt = false)
    {
        // Keep custom user prompts untouched.
        if (custom != null) return custom + "\n" + text;
        var hits = MatchToEnglish(text);
        var sb = new StringBuilder();
        sb.Append(BuildContextBlock(context));
        sb.Append(BuildGlossaryBlock(hits, dedicatedMt));
        sb.Append(DefaultEnglishPrompt);
        sb.Append('\n');
        sb.Append(text);
        return sb.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex WordTokens();
}
