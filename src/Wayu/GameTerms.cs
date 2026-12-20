using System.Text.RegularExpressions;

namespace Wayu;

// Persist only personal entries and per-id overrides. The built-in table follows the app.
public sealed record GameTerm(string Id, string Category, string Chinese, string English, string Japanese = "",
    string ZhAliases = "", string EnAliases = "", string JaAliases = "",
    bool HongKong = true, bool Japan = true, bool Incoming = true, bool Outgoing = true,
    bool Hotword = false, bool Enabled = true)
{
    internal static readonly string[] Categories = ["特工", "地图点位", "武器", "游戏黑话", "技能", "其他"];
    internal bool Applies(bool japan) => japan ? Japan : HongKong;
    internal IEnumerable<string> Names(string language)
    {
        var (name, aliases) = language switch
        {
            "zh" => (Chinese, ZhAliases),
            "ja" => (Japanese, JaAliases),
            _ => (English, EnAliases)
        };
        return aliases.Split(['、', ',', '，', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Prepend(name).Where(x => !string.IsNullOrWhiteSpace(x));
    }

    internal bool Valid() => Categories.Contains(Category) && !string.IsNullOrWhiteSpace(Id) &&
        !string.IsNullOrWhiteSpace(Chinese) && (HongKong || Japan) && (Incoming || Outgoing || Hotword) &&
        (!HongKong || !string.IsNullOrWhiteSpace(English)) &&
        (!Japan || !string.IsNullOrWhiteSpace(Japanese) || !string.IsNullOrWhiteSpace(English)) &&
        new[] { Id, Chinese, English, Japanese, ZhAliases, EnAliases, JaAliases }
            .All(x => x != null && x.Length <= 240 && !x.Any(char.IsControl)) &&
        new[] { Chinese, Japanese, English }.All(x => x.Length <= 64);

    internal string Search => string.Join(" ", Chinese, English, Japanese, ZhAliases, EnAliases, JaAliases);
}

internal sealed class TermBook
{
    static readonly Dictionary<string, string> Japanese = new(StringComparer.Ordinal)
    {
        ["Astra"]="アストラ", ["Breach"]="ブリーチ", ["Brimstone"]="ブリムストーン|ブリム",
        ["Chamber"]="チェンバー", ["Clove"]="クローヴ|クローブ", ["Cypher"]="サイファー",
        ["Deadlock"]="デッドロック", ["Fade"]="フェイド", ["Gekko"]="ゲッコー", ["Harbor"]="ハーバー",
        ["Iso"]="アイソ", ["Jett"]="ジェット", ["KAY/O"]="ケイオー", ["Killjoy"]="キルジョイ",
        ["Neon"]="ネオン", ["Omen"]="オーメン", ["Phoenix"]="フェニックス", ["Raze"]="レイズ",
        ["Reyna"]="レイナ", ["Sage"]="セージ", ["Skye"]="スカイ", ["Sova"]="ソーヴァ|ソーバ",
        ["Tejo"]="テホ", ["Viper"]="ヴァイパー|バイパー", ["Vyse"]="ヴァイス",
        ["Waylay"]="ウェイレイ", ["Yoru"]="ヨル",
        ["A main"]="Aメイン|A メイン", ["B main"]="Bメイン|B メイン", ["C main"]="Cメイン|C メイン",
        ["A short"]="Aショート", ["B short"]="Bショート", ["A long"]="Aロング",
        ["B long"]="Bロング", ["C long"]="Cロング", ["A site"]="Aサイト", ["B site"]="Bサイト",
        ["C site"]="Cサイト", ["heaven"]="ヘブン|ヘヴン", ["hell"]="ヘル", ["site"]="サイト",
        ["mid"]="ミッド|中央", ["market"]="マーケット", ["garage"]="ガレージ", ["window"]="ウィンドウ",
        ["tree"]="ツリー", ["elbow"]="エルボー", ["garden"]="ガーデン", ["stairs"]="階段",
        ["tower"]="タワー", ["rope"]="ロープ", ["lobby"]="ロビー", ["kitchen"]="キッチン",
        ["Operator"]="オペレーター|オペ", ["Vandal"]="ヴァンダル|バンダル", ["Phantom"]="ファントム",
        ["Sheriff"]="シェリフ", ["Ghost"]="ゴースト", ["Outlaw"]="アウトロー", ["Classic"]="クラシック",
        ["Guardian"]="ガーディアン", ["Marshal"]="マーシャル", ["Odin"]="オーディン", ["Judge"]="ジャッジ",
        ["Bulldog"]="ブルドッグ", ["Stinger"]="スティンガー", ["Spectre"]="スペクター", ["Spike"]="スパイク",
        ["defuse"]="解除", ["defusing"]="解除中", ["plant"]="設置", ["planted"]="設置済み",
        ["planting"]="設置中", ["fake defuse"]="解除フェイク", ["spike down"]="スパイク落ちた",
        ["flank"]="裏取り", ["watch flank"]="裏取り注意", ["retake"]="リテイク", ["rotate"]="ローテ|ローテート",
        ["low"]="ロー", ["one-shot"]="ワンショット|ミリ", ["one HP"]="残り1HP", ["eco"]="エコ", ["save"]="セーブ",
        ["rush"]="ラッシュ", ["peek"]="ピーク", ["dont peek"]="ピークしないで", ["fall back"]="引いて",
        ["push"]="詰める", ["hold"]="ホールド", ["wait for me"]="待って", ["ult"]="ウルト",
        ["smoke"]="スモーク|モク", ["flash"]="フラッシュ", ["orb"]="オーブ", ["drone"]="ドローン",
        ["heal"]="ヒール", ["revive"]="蘇生", ["turret"]="タレット", ["stun"]="スタン",
        ["nt"]="ナイストライ", ["gj"]="ナイス", ["np"]="ドンマイ", ["ty"]="ありがとう", ["mb"]="ごめん"
    };

    static GameTerm BuiltIn(GlossaryTerm t)
    {
        var names = Japanese.GetValueOrDefault(t.English, "").Split('|');
        // Keep both ASR spellings and the original profile id. Dictation uses the contraction.
        if (t.English is "dont rotate" or "dont peek")
            return new($"{t.Kind}/{t.English}", GameTerm.Categories[(int)t.Kind], t.Chinese,
                t.English.Replace("dont ", "don't "), names[0], string.Join("、", t.ChineseAliases ?? []), t.English);
        return new($"{t.Kind}/{t.English}", GameTerm.Categories[(int)t.Kind], t.Chinese, t.English,
            names[0], string.Join("、", t.ChineseAliases ?? []), string.Join("、", t.Aliases ?? []),
            string.Join("、", names.Skip(1)));
    }

    internal static readonly GameTerm[] Defaults = [
        .. GlossaryData.Terms.Select(BuiltIn),
        // Chinese push-to-talk only. Do not introduce new matches into incoming voice or ASR.
        new("out/spike-down", "游戏黑话", "包掉", "Spike down", "スパイクが落ちてる", Incoming: false),
        new("out/watch-flank", "游戏黑话", "小心绕后", "watch flank", "裏に注意", ZhAliases: "注意绕后", Incoming: false),
        new("out/wait-peek", "游戏黑话", "先别露头", "don't peek yet", "まだピークしないで", ZhAliases: "先别对枪", Incoming: false),
        new("out/wait-smoke", "游戏黑话", "先别封烟", "don't smoke yet", "まだモクを焚かないで", Incoming: false),
        new("out/flash-me", "游戏黑话", "帮我给个闪", "flash for me", "フラッシュお願い", ZhAliases: "帮我给闪、给我个闪、帮我丢个闪", Incoming: false),
        new("out/save", "游戏黑话", "保住你的", "save your", "{武器}をセーブして", Incoming: false),
        new("out/save-gun", "游戏黑话", "保住", "save", "{武器}をセーブして", Incoming: false),
        new("out/no-buy", "游戏黑话", "别起枪", "don't buy", "買わないで", ZhAliases: "不要起枪、别买枪", Incoming: false),
        new("out/jp-hit", "游戏黑话", "打了{特工}{n}", "", "{特工}に{n}入れた", HongKong: false, Incoming: false),
        new("out/rotate-a", "游戏黑话", "转A", "rotate to A", "Aにローテ", ZhAliases: "转去A、转A点", Incoming: false),
        new("out/rotate-b", "游戏黑话", "转B", "rotate to B", "Bにローテ", ZhAliases: "转去B、转B点", Incoming: false),
        new("out/rotate-c", "游戏黑话", "转C", "rotate to C", "Cにローテ", ZhAliases: "转去C、转C点", Incoming: false),
        new("out/cover", "游戏黑话", "帮我架一下", "cover me", "カバーして", ZhAliases: "帮我架着、掩护我、帮我掩护", Incoming: false),
        new("out/reload", "游戏黑话", "我在换弹", "I'm reloading", "リロード中", ZhAliases: "我在换子弹、我换弹了", Incoming: false),
        new("out/trade", "游戏黑话", "帮我补枪", "trade me", "トレードお願い", ZhAliases: "给我补枪", Incoming: false),
        new("out/swing", "游戏黑话", "我先拉", "I'll swing first", "先にピークする", ZhAliases: "我先拉出去", Incoming: false),
        new("out/wait-swing", "游戏黑话", "先别拉出去", "don't swing yet", "まだ出ないで", ZhAliases: "先别拉、先别出去", Incoming: false),
        new("out/no-push", "游戏黑话", "别前压", "don't push", "詰めないで", ZhAliases: "不要前压", Incoming: false),
        new("out/not-planted", "游戏黑话", "还没下包", "haven't planted yet", "まだ設置してない", ZhAliases: "还没安包", Incoming: false),
        new("out/plant", "游戏黑话", "我来下包", "I'll plant", "設置するね", ZhAliases: "我来安包", Incoming: false),
        new("out/count-1", "游戏黑话", "一个", "one player", "1人", ZhAliases: "1个", Incoming: false),
        new("out/count-2", "游戏黑话", "两个", "two players", "2人", ZhAliases: "2个", Incoming: false),
        new("out/count-3", "游戏黑话", "三个", "three players", "3人", ZhAliases: "3个", Incoming: false),
        new("out/count-4", "游戏黑话", "四个", "four players", "4人", ZhAliases: "4个", Incoming: false),
        new("out/count-5", "游戏黑话", "五个", "five players", "5人", ZhAliases: "5个", Incoming: false),
        new("out/jp-full-buy", "游戏黑话", "全起", "", "フルバイ", HongKong: false, Incoming: false),
        new("out/jp-force-buy", "游戏黑话", "强起", "", "フォースバイ", HongKong: false, Incoming: false),
        new("out/jp-stall", "游戏黑话", "拖时间", "", "時間を稼ぐ", HongKong: false, Incoming: false),
        new("out/jp-rotate", "游戏黑话", "别转点", "", "ローテしないで", HongKong: false, Incoming: false),
        // Hong Kong incoming callouts only. Keep named weapons and locations as separate hits.
        new("hk/took", "游戏黑话", "受到了伤害", "took", Japan: false, Outgoing: false),
        new("hk/one-more", "游戏黑话", "还有一人在", "one more", Japan: false, Outgoing: false),
        new("hk/save-your", "游戏黑话", "保住你的", "save your", Japan: false, Outgoing: false),
        new("hk/save-the", "游戏黑话", "保住", "save the", Japan: false, Outgoing: false),
        new("hk/buy-next", "游戏黑话", "下回合起枪", "buy next round", Japan: false, Outgoing: false),
        new("hk/no-buy", "游戏黑话", "别起枪", "don't buy", EnAliases: "dont buy", Japan: false, Outgoing: false),
        new("hk/hold", "游戏黑话", "只要守住", "just hold", Japan: false, Outgoing: false),
        new("hk/flash-me", "游戏黑话", "帮我丢闪", "flash for me", Japan: false, Outgoing: false),
        new("hk/flash-us", "游戏黑话", "帮我们给闪", "flash for us", Japan: false, Outgoing: false),
        new("hk/flash-delay", "游戏黑话", "{n}秒后", "in {n} seconds", Japan: false, Outgoing: false),
        new("hk/no-swing", "游戏黑话", "别拉出去", "don't swing", EnAliases: "dont swing", Japan: false, Outgoing: false),
        new("hk/reload", "游戏黑话", "换弹中", "reloading", Japan: false, Outgoing: false),
        new("hk/cover", "游戏黑话", "掩护我", "cover me", Japan: false, Outgoing: false),
        new("hk/play-time", "游戏黑话", "拖时间", "play for time", Japan: false, Outgoing: false),
        new("ja/enemy", "游戏黑话", "发现敌人", "enemy spotted", "敵発見", HongKong: false),
        new("ja/steps", "游戏黑话", "有脚步", "footsteps", "足音", HongKong: false),
        // Japanese voice callouts only. Leave English matches and Chinese dictation unchanged.
        new("ja/reloading", "游戏黑话", "换弹中", "", "リロード中", HongKong: false, Outgoing: false),
        new("ja/cover", "游戏黑话", "帮我掩护", "", "フォローお願い", JaAliases: "カバーお願い", HongKong: false, Outgoing: false),
        new("ja/very-low", "游戏黑话", "大残", "", "激ロー", HongKong: false, Outgoing: false),
        new("ja/stay-back", "游戏黑话", "先别出去", "", "まだ出ないで", HongKong: false, Outgoing: false),
        new("ja/pushing", "游戏黑话", "正在前压", "", "詰めてる", JaAliases: "詰めている", HongKong: false, Outgoing: false),
        new("ja/flanking", "游戏黑话", "有人绕后", "", "裏来てる", JaAliases: "裏から来てる", HongKong: false, Outgoing: false),
        new("ja/damage", "游戏黑话", "造成伤害", "", "入れた", HongKong: false, Outgoing: false),
        new("ja/rotate-a", "游戏黑话", "转点去A", "", "Aにローテ", JaAliases: "Aにローテート", HongKong: false, Outgoing: false),
        new("ja/rotate-b", "游戏黑话", "转点去B", "", "Bにローテ", JaAliases: "Bにローテート", HongKong: false, Outgoing: false),
        new("ja/rotate-c", "游戏黑话", "转点去C", "", "Cにローテ", JaAliases: "Cにローテート", HongKong: false, Outgoing: false),
        new("ja/last", "游戏黑话", "还剩一个", "last one", "あと一人", JaAliases: "あと1人", HongKong: false)
    ];
    internal static readonly TermBook HongKong = new(false, []);
    internal static readonly TermBook Japan = new(true, []);
    internal static GameTerm[] Merge(IEnumerable<GameTerm>? edits, bool? japan = null) =>
        [.. (edits ?? []).Where(x => x?.Valid() == true && (japan == null || x.Applies(japan.Value)))
            .Concat(Defaults.Where(x => japan == null || x.Applies(japan.Value))).DistinctBy(t => t.Id)];

    readonly record struct Entry(string Key, string Name, GameTerm Term, string Language);
    readonly Entry[] incoming, outgoing;
    readonly bool japan;
    readonly GameTerm[] active;
    internal TermBook(bool japan, GameTerm[]? edits)
    {
        this.japan = japan;
        active = [.. Merge(edits, japan).Where(t => t.Enabled)];
        incoming = Index(active.Where(t => t.Incoming), japan ? ["en","ja"] : ["en"]);
        var zh = Index(active.Where(t => t.Outgoing && (japan ? t.Japanese : t.English).Length > 0), ["zh"]);
        outgoing = japan ? JapaneseWeaponPhrases(zh) : zh;
    }

    // Japanese places the weapon before the verb. Match both together so MT retains the name.
    static Entry[] JapaneseWeaponPhrases(Entry[] entries)
    {
        var templates = entries.Where(e => e.Term.Id is ("out/save" or "out/save-gun")
            && e.Term.Japanese.Contains("{武器}", StringComparison.Ordinal)).ToArray();
        if (templates.Length == 0) return entries;
        var phrases = from prefix in templates
                      from gun in entries
                      where gun.Term.Category == "武器" && gun.Term.English != "Spike"
                      let term = prefix.Term with { Japanese = prefix.Term.Japanese.Replace("{武器}", gun.Term.Japanese) }
                      select new Entry(prefix.Key + gun.Key, prefix.Name + gun.Name, term, "zh");
        // Prefer an explicit personal phrase over an expansion of the same length.
        return [.. entries.Except(templates).Concat(phrases).OrderByDescending(e => e.Key.Length).DistinctBy(e => e.Key)];
    }

    // Bind the damage to its recipient. Leave HP reports, time and round counts alone.
    Entry[] JapaneseDamagePhrases(string input)
    {
        var rule = outgoing.FirstOrDefault(e => e.Term.Id == "out/jp-hit" && e.Key == "打了{特工}{n}").Term;
        if (rule == null) return outgoing;
        var phrases = new List<Entry>();
        foreach (Match hit in Regex.Matches(input, @"打了\s*([\p{L}·/]{1,16})\s*([0-9]{1,3})(?=\s*(?:$|[，。！？、,.!?]|点?伤害))"))
        {
            var agent = outgoing.FirstOrDefault(e => e.Key == hit.Groups[1].Value && e.Term.Category == "特工").Term;
            if (agent == null) continue;
            string target = rule.Japanese.Replace("{特工}", agent.Japanese).Replace("{n}", hit.Groups[2].Value);
            phrases.Add(new(hit.Value, hit.Value, rule with { Japanese = target }, "zh"));
        }
        return phrases.Count == 0 ? outgoing : [.. outgoing.Concat(phrases).OrderByDescending(e => e.Key.Length)];
    }

    static Entry[] Index(IEnumerable<GameTerm> terms, string[] langs) =>
        [.. (from term in terms from lang in langs from name in term.Names(lang)
             let key = Normalize(name)
             where key.Length > 0 && !(lang == "zh" && key.Length == 1 && key[0] is >= '\u3400' and <= '\u9fff')
             orderby key.Length descending
             select new Entry(key, name, term, lang)).DistinctBy(e => e.Key)];

    static string Normalize(string text) => Lexicon.NormalizeEnglish(text);
    static bool Word(char c) => char.IsAsciiLetterOrDigit(c);
    static bool Katakana(char c) => c is >= 'ァ' and <= 'ヺ' or 'ー';
    internal bool JapaneseCall(string text)
    {
        // Han-only phrases can be shared with Chinese. Require a standalone callout.
        var call = text.Trim('。', '！', '？', '!', '?', '.', '、', ' ');
        return incoming.Any(e => e.Language == "ja" && e.Key == call);
    }
    internal IEnumerable<string> Hotwords(bool dictate, bool englishOnly) =>
        active.Where(t => t.Hotword).SelectMany(t => dictate ? t.Names("zh") :
            t.Names("en").Concat(japan ? t.Names("ja") : englishOnly ? [] : t.Names("zh")));

    // 入れた also means putting something somewhere. Only bias a numeric hit on a named agent.
    bool FollowsDamageCall(string input, int start)
    {
        var prefix = input[..start].TrimEnd();
        int particle = prefix.LastIndexOf('に');
        if (particle <= 0) return false;
        var number = prefix[(particle + 1)..].Trim();
        if (number.Length is < 1 or > 3 || !number.All(char.IsAsciiDigit)) return false;
        return EndsWithAgent(prefix[..particle].TrimEnd());
    }

    bool EndsWithAgent(string subject)
    {
        return incoming.Any(e => e.Term.Category == "特工" && subject.EndsWith(e.Key, StringComparison.Ordinal)
            && (!Word(e.Key[0]) || subject.Length == e.Key.Length || !Word(subject[^(e.Key.Length + 1)])));
    }

    bool FollowedBy(string input, int end, string category)
    {
        string next = input[end..].TrimStart();
        return incoming.Any(e => e.Term.Category == category && next.StartsWith(e.Key, StringComparison.Ordinal)
            && (next.Length == e.Key.Length || !Word(next[e.Key.Length])));
    }

    // Only bare counts following a known location refer to players. "中路有两个烟" is equipment.
    bool PlayerCount(string input, int start, int end)
    {
        var rest = input.AsSpan(end).TrimStart();
        if (!rest.IsEmpty && !char.IsPunctuation(rest[0])) return false;
        var prefix = input[..start].TrimEnd();
        if (prefix.EndsWith("还有", StringComparison.Ordinal)) prefix = prefix[..^2].TrimEnd();
        else if (prefix.EndsWith('有')) prefix = prefix[..^1].TrimEnd();
        return outgoing.Any(e => e.Term.Category == "地图点位" && prefix.EndsWith(e.Key, StringComparison.Ordinal)
            && (!Word(e.Key[0]) || prefix.Length == e.Key.Length || !Word(prefix[^(e.Key.Length + 1)])));
    }

    // Avoid turning "took the spike" or "it took 3 seconds" into damage reports.
    bool TookDamage(string input, int start, int end)
    {
        var next = input.AsSpan(end).TrimStart();
        int digits = 0;
        while (digits < next.Length && char.IsAsciiDigit(next[digits])) digits++;
        if (digits is < 1 or > 3) return false;
        var rest = next[digits..].TrimStart();
        if (!rest.IsEmpty && char.IsLetterOrDigit(rest[0]) && !rest.StartsWith("damage") && !rest.StartsWith("dmg")) return false;
        return EndsWithAgent(input[..start].TrimEnd());
    }

    internal IReadOnlyList<(string Source, string Target)> Match(string text, bool dictate, string style, int limit)
    {
        var result = new List<(string, string)>();
        if (limit <= 0 || string.IsNullOrWhiteSpace(text)) return result;
        string input = Normalize(text);
        var used = new bool[input.Length];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        var entries = !dictate ? incoming : japan && input.Contains("打了", StringComparison.Ordinal)
            ? JapaneseDamagePhrases(input) : outgoing;
        foreach (var entry in entries)
        {
            var key = entry.Key;
            int pos = 0;
            while ((pos = input.IndexOf(key, pos, StringComparison.Ordinal)) >= 0)
            {
                int start = pos, end = start + key.Length;
                pos++;
                if (Word(key[0]) && start > 0 && Word(input[start-1]) ||
                    Word(key[^1]) && end < input.Length && Word(input[end]) ||
                    used.AsSpan(start, key.Length).Contains(true)) continue;
                // A short call like ロー also occurs inside リロード and フォロー.
                // A longer recognized neighbor (ジェットロー) is a valid boundary.
                if (entry.Language == "ja" && key.Length <= 2 && key.All(Katakana) &&
                    (start > 0 && Katakana(input[start - 1]) && !used[start - 1] ||
                     end < input.Length && Katakana(input[end]) && !used[end])) continue;
                if (entry.Term.Id == "ja/damage" && key == "入れた" && !FollowsDamageCall(input, start)) continue;
                if (dictate && entry.Term.Id.StartsWith("out/count-", StringComparison.Ordinal) &&
                    !PlayerCount(input, start, end)) continue;
                if (dictate && entry.Term.Id is ("out/save" or "out/save-gun") && key is ("保住你的" or "保住") &&
                    !outgoing.Any(e => e.Term.Category == "武器" && e.Term.English != "Spike" &&
                        input.AsSpan(end).TrimStart().StartsWith(e.Key, StringComparison.Ordinal))) continue;
                if (!japan && !dictate)
                {
                    if (entry.Term.Id == "hk/took" && key == "took" && !TookDamage(input, start, end)) continue;
                    if ((entry.Term.Id, key) is ("hk/one-more", "one more") or ("hk/hold", "just hold")
                        && !FollowedBy(input, end, "地图点位")) continue;
                    if ((entry.Term.Id, key) is ("hk/save-your", "save your") or ("hk/save-the", "save the")
                        && !FollowedBy(input, end, "武器")) continue;
                }
                used.AsSpan(start, key.Length).Fill(true);
                var t = entry.Term;
                string target = dictate ? japan ? t.Japanese : t.English : t.Chinese;
                if (!dictate && t.English.Length > 0 && t.Category is "特工" or "地图点位")
                {
                    if (style == Lexicon.TermStyleEnglish) target = t.English;
                    if (style == Lexicon.TermStyleBilingual) target = $"{t.Chinese}({t.English})";
                }
                if (!seen.Add(dictate ? target : $"{t.Category}/{t.English}/{target}") || t.Category == "地图点位" && key.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add((entry.Language == "en" ? key : entry.Name, target));
                if (result.Count == limit) return result;
            }
        }
        // Keep the delay separate from the flash duration. Explicit personal phrases win.
        if (!japan && !dictate && input.Contains("flash ", StringComparison.Ordinal) &&
            incoming.FirstOrDefault(e => e.Term.Id == "hk/flash-delay" && e.Key == "in {n} seconds").Term is { } delay)
        {
            foreach (Match match in Regex.Matches(input, @"\bflash(?: for (?:me|us))? (in ([1-9][0-9]?) seconds?)\b"))
            {
                var time = match.Groups[1];
                if (used.AsSpan(time.Index, time.Length).Contains(true) || !seen.Add(time.Value)) continue;
                result.Add((time.Value, delay.Chinese.Replace("{n}", match.Groups[2].Value)));
                if (result.Count == limit) break;
            }
        }
        return result;
    }
}
