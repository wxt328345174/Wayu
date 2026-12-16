using System.Text.RegularExpressions;

namespace Wayu;

public static class Lexicon
{
    static readonly Dictionary<string, string> Terms = new()
    {
        ["flank"] = "绕后",
        ["mid"] = "中路",
        ["heaven"] = "高台",
        ["hell"] = "高台下",
        ["rotate"] = "转点",
        ["rotating"] = "转点",
        ["spike"] = "爆能器",
        ["plant"] = "下包",
        ["defuse"] = "拆包",
        ["smoke"] = "封烟",
        ["peek"] = "露头",
        ["site"] = "包点",
        ["save"] = "保枪",
        ["ct"] = "防守方出生点",
        ["long"] = "长道",
        ["short"] = "短道",
        ["default"] = "默认包位",
        ["retake"] = "回防",
        ["behind"] = "身后",
        ["heal"] = "治疗",
        ["sage"] = "贤者",
        ["jett"] = "捷风",
        ["omen"] = "幽影",
        ["sova"] = "猎枭",
        ["reyna"] = "芮娜",
        ["clove"] = "暮蝶",
        ["skye"] = "斯凯",
        ["kj"] = "奇乐",
        ["raze"] = "雷兹",
        ["viper"] = "蝰蛇",
        ["cypher"] = "零"
    };

    internal static readonly (string Word, string Chinese)[] Counts =
        [("one", "一个"), ("two", "两个"), ("three", "三个"), ("four", "四个"), ("five", "五个")];

    // Keep the cloud hint set stable. Local place names reuse those translations.
    internal static readonly Dictionary<string, string> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = "A 点", ["B"] = "B 点", ["C"] = "C 点",
        ["mid"] = Terms["mid"], ["heaven"] = Terms["heaven"], ["hell"] = Terms["hell"],
        ["CT"] = Terms["ct"], ["long"] = Terms["long"], ["short"] = Terms["short"],
        ["site"] = Terms["site"], ["behind"] = Terms["behind"], ["flank"] = Terms["flank"],
        ["main"] = "主道", ["garage"] = "车库", ["spawn"] = "出生点", ["market"] = "市场",
        ["elbow"] = "肘部", ["stairs"] = "楼梯"
    };

    internal static readonly Dictionary<string, string> Actions = new()
    {
        ["go"] = "去", ["rotate"] = "转", ["push"] = "推进", ["hold"] = "守住",
        ["watch"] = "注意", ["last"] = "最后一个在", ["all"] = "全在"
    };

    // The original chat allowlist stays exact. Compose the shared location phrases only once.
    public static readonly IReadOnlyDictionary<string, string> Phrases = Common();

    static Dictionary<string, string> Common()
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["go"] = "走", ["wait"] = "等等", ["wait for me"] = "等我一下",
            ["watch flank"] = "小心绕后", ["watch out"] = "小心", ["watch our flank"] = "注意身后",
            ["they're rotating b"] = "他们转 B 了", ["don't rotate"] = "别转点",
            ["don't peek"] = "别露头", ["hold on"] = "等一下", ["save"] = "保枪",
            ["nice try"] = "可惜了", ["nt"] = "可惜了", ["good job"] = "干得好",
            ["nice"] = "漂亮", ["my bad"] = "我的问题", ["on my way"] = "我在路上",
            ["thank you"] = "谢谢", ["thanks"] = "谢谢", ["need help"] = "需要支援",
            ["behind you"] = "在你身后", ["come back"] = "回来", ["fall back"] = "先撤",
            ["plant"] = "下包", ["defuse"] = "拆包", ["spike down"] = "掉包了"
        };
        p["dont rotate"] = p["don't rotate"];
        foreach (string site in new[] { "A", "B", "C" })
        {
            p[site] = Places[site];
            p["go " + site] = Render("go", site);
        }
        foreach (string prefix in new[] { "one", "two", "all", "rotate" })
            foreach (string site in new[] { "A", "B" }) p[prefix + " " + site] = Render(prefix, site);
        foreach (string prefix in new[] { "one", "two", "last" }) p[prefix + " mid"] = Render(prefix, "mid");
        p["two mid one b"] = p["two mid"] + "，" + p["one b"];
        return p;
    }

    internal static string Translate(Callout clause) =>
        Phrases.TryGetValue(clause.English, out var phrase) ? phrase : Render(clause.Prefix, clause.Place);

    static string Render(string prefix, string place)
    {
        string location = place.Length > 2 && place[1] == ' '
            ? place[..2] + Places[place[2..]] : Places[place];
        string target = char.IsAsciiLetter(location[0]) ? " " + location : location;
        if (prefix.Length == 0) return "疑似" + target;
        if (prefix == "spike down") return location + "掉包了";
        foreach (var (word, chinese) in Counts)
            if (word == prefix) return location + chinese;

        bool negative = prefix.StartsWith("don't ", StringComparison.Ordinal);
        string action = negative ? prefix[6..] : prefix;
        if (action == "rotate" && place is "A" or "B" or "C") target = " " + place;
        return (negative ? "别" : "") + Actions[action] + target;
    }

    public static string Key(string body)
    {
        var key = Regex.Replace(body.Trim().Replace('’', '\''), @"[\s,，]+", " ")
            .TrimEnd('.', '!', '?', '。', '！', '？', ' ');
        // OCR can join "go B" into "goB". Require an uppercase site letter to avoid matching words like "gob".
        return key is ['g' or 'G', 'o', 'A' or 'B' or 'C'] ? key.Insert(2, " ") : key;
    }
    public static string Prompt(string body)
    {
        var words = Regex.Matches(body.ToLowerInvariant(), "[a-z]+").Select(m => m.Value).Distinct();
        var hints = words.Where(Terms.ContainsKey).Select(t => $"{t} 翻译成 {Terms[t]}");
        return "以下内容来自 VALORANT 队友的简短报点。保留人数、方向、否定和 A/B/C 点位。\n" +
            string.Join("\n", hints) + "\n将下列队友原话译成简体中文，只输出简短译文。\n" + body;
    }

    internal const int MaxEnglishPromptLength = 1200;
    const string ExampleHeading = "【风格示例】";
    // Keep counts, places and instructions out of examples. Lite can copy them into other calls.
    internal const string DefaultEnglishPrompt =
        "这是 VALORANT 国际服队内聊天。像真实玩家打字一样，尽可能简短、自然、口语化。\n" +
        "优先使用游戏术语和常见英文缩写。可省略不必要的主语和冠词，不必写完整句子。人数用阿拉伯数字。\n" +
        "保留原意、人数、方向、角色名、A/B/C 等点位、否定和不确定性。不添加原文没有的信息，不用生硬的书面语。\n" +
        ExampleHeading + "\n" +
        "这次我的锅 → my bad\n" +
        "我在赶来的路上 → omw\n" +
        "这波打得漂亮 → nice play\n" +
        "【示例结束】只模仿写法，所有信息以最后的原话为准。\n" +
        "将以下中文翻译为英语，只输出一行英文，不加引号、标签、解释或句末句号。";

    internal static string EnglishPrompt(string body, string? instructions = null)
    {
        // Avoid one-character matches such as 零 in a number and duplicate hints for 转点.
        var hints = Terms.Concat(Places)
            .Where(pair => pair.Value.Length > 1 && body.Contains(pair.Value, StringComparison.Ordinal))
            .DistinctBy(pair => pair.Value)
            .Select(pair => $"{pair.Value} 翻译成 {pair.Key}");
        var prompt = string.IsNullOrWhiteSpace(instructions) ? DefaultEnglishPrompt : instructions;
        // Preserve the built-in order. A custom prompt needs no placeholder or example section.
        int examples = prompt.IndexOf("\n" + ExampleHeading, StringComparison.Ordinal);
        string terms = string.Join("\n", hints);
        if (examples >= 0) prompt = prompt.Insert(examples, "\n" + terms);
        else if (terms.Length > 0) prompt = terms + "\n" + prompt;
        return prompt + "\n" + body;
    }
}
