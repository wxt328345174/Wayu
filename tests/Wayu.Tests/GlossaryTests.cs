namespace Wayu.Tests;

public class GlossaryTests
{
    [Fact]
    public void GlossaryMatchesAgentsCalloutsWeaponsAndSlang()
    {
        var hits = Lexicon.MatchToChinese("Clove is lit A main with OP, spike down, nt!", Lexicon.TermStyleOfficial);
        Assert.Contains(("clove", "暮蝶"), hits);
        Assert.Contains(("a main", "A大"), hits);
        Assert.Contains(("lit", "残血"), hits);
        Assert.Contains(("op", "冥驹"), hits);
        Assert.Contains(("spike down", "掉包了"), hits);
        Assert.Contains(("nt", "可惜了"), hits);
    }

    [Fact]
    public void TermStylesAffectAgentsAndCalloutsOnly()
    {
        const string line = "Clove A main with Vandal, rotate";
        var official = Lexicon.MatchToChinese(line, Lexicon.TermStyleOfficial);
        Assert.Contains(("clove", "暮蝶"), official);
        Assert.Contains(("a main", "A大"), official);
        Assert.Contains(("vandal", "狂徒"), official);
        Assert.Contains(("rotate", "转点"), official);

        var english = Lexicon.MatchToChinese(line, Lexicon.TermStyleEnglish);
        Assert.Contains(("clove", "Clove"), english);
        Assert.DoesNotContain(english, h => h.Source == "a main");
        Assert.Contains(("vandal", "狂徒"), english);
        Assert.Contains(("rotate", "转点"), english);

        var bilingual = Lexicon.MatchToChinese(line, Lexicon.TermStyleBilingual);
        Assert.Contains(("clove", "暮蝶(Clove)"), bilingual);
        Assert.Contains(("a main", "A大(A main)"), bilingual);
        Assert.Contains(("vandal", "狂徒"), bilingual);
        Assert.Contains(("rotate", "转点"), bilingual);
    }

    [Fact]
    public void MatchToEnglishSkipsSingleHanCharactersAndHitsGameTerms()
    {
        var falseHits = Lexicon.MatchToEnglish("零点钟火力很强，墙壁也太厚了，门口有一只狗。");
        Assert.DoesNotContain(falseHits, h => h.Source is "零" or "火" or "墙" or "门" or "狗");

        var realHits = Lexicon.MatchToEnglish("让我吸球，暮蝶在A大下包，帮我拿一把狂徒。");
        Assert.Contains(("吸球", "orb"), realHits);
        Assert.Contains(("暮蝶", "Clove"), realHits);
        Assert.Contains(("A大", "A main"), realHits);
        Assert.Contains(("下包", "plant"), realHits);
        Assert.Contains(("狂徒", "Vandal"), realHits);
    }

    [Fact]
    public void PromptUsesLayeredTemplateAndKeepsCustomEnglishPromptUntouched()
    {
        string mt = Lexicon.Prompt("Clove A main", Lexicon.TermStyleOfficial, ["two mid => 中路两个"], dedicatedMt: true);
        Assert.Contains("最近对话参考（无需翻译上文）：\ntwo mid => 中路两个", mt);
        Assert.Contains("参考下面的翻译：", mt);
        Assert.Contains("clove 翻译成 暮蝶", mt);
        Assert.Contains(Lexicon.DefaultChinesePrompt, mt);
        Assert.DoesNotContain("同音听错", mt);

        string llm = Lexicon.Prompt("Clove A main", Lexicon.TermStyleBilingual, ["two mid => 中路两个"], dedicatedMt: false);
        Assert.Contains("参考术语：", llm);
        Assert.Contains("clove -> 暮蝶(Clove)", llm);
        Assert.Contains("同音听错", llm);
        Assert.Contains("中文(英文)", llm);

        Assert.Equal("自定义规则\n让我吸球", Lexicon.EnglishPrompt("让我吸球", "自定义规则", ["ignored"], dedicatedMt: false));
        string defaultEn = Lexicon.EnglishPrompt("让我吸球", null, dedicatedMt: false);
        Assert.Contains("吸球 -> orb", defaultEn);
        Assert.Contains(Lexicon.DefaultEnglishPrompt, defaultEn);
    }

    [Fact]
    public void AsrContextCoversModesAndEnforcesLengthCap()
    {
        string auto = Lexicon.AsrContext(null);
        string en = Lexicon.AsrContext("en");
        string zh = Lexicon.AsrContext("zh");
        Assert.Contains("VALORANT", auto);
        Assert.Contains("下包", auto);
        Assert.Contains("Clove", en);
        Assert.DoesNotContain("下包", en);
        Assert.Contains("吸球", zh);

        string longRecent = new('a', 1200);
        string capped = Lexicon.AsrContext("en", ["line1\nwrapped", longRecent]);
        Assert.True(capped.Length <= 900);
        Assert.DoesNotContain('\n', capped);
        Assert.DoesNotContain('\r', capped);
    }

    [Fact]
    public void RotateIncludesFastAliasAndPromptsRequireCountsAndWeapons()
    {
        var hits = Lexicon.MatchToEnglish("掉包了，快转B小");
        Assert.Contains(("快转", "rotate"), hits);
        Assert.Contains("敌人人数", Lexicon.LlmChinesePrompt);
        Assert.Contains("武器和血量", Lexicon.LlmChinesePrompt);
        Assert.Contains("敌人人数", Lexicon.DefaultChinesePrompt);
        Assert.Contains("武器和血量", Lexicon.DefaultChinesePrompt);
        Assert.Contains("武器、血量", Lexicon.DefaultEnglishPrompt);
        string domain = Lexicon.QwenMtDomain(false);
        Assert.Contains("enemy count", domain);
        Assert.Contains("weapons", domain);

        var autoVocab = Lexicon.AsrVocabulary(null);
        var enVocab = Lexicon.AsrVocabulary("en");
        var zhVocab = Lexicon.AsrVocabulary("zh");
        Assert.InRange(autoVocab.Count, 50, 97);
        Assert.InRange(enVocab.Count, 50, 97);
        Assert.InRange(zhVocab.Count, 50, 97);
        Assert.Equal(5, autoVocab["Clove"]);
        Assert.Equal(5, autoVocab["暮蝶"]);
        Assert.Equal(5, enVocab["KAY/O"]);
        Assert.Equal(5, zhVocab["快转"]);
    }
}
