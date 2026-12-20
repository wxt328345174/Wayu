namespace Wayu.Tests;

public class GlossaryTests
{
    [Theory]
    [InlineData("Jett took 120, still alive", "took", "受到了伤害")]
    [InlineData("Reyna took 80 damage", "took", "受到了伤害")]
    [InlineData("one more heaven", "one more", "还有一人在")]
    [InlineData("save your Vandal", "save your", "保住你的")]
    [InlineData("save the Operator", "save the", "保住")]
    [InlineData("let's buy next round", "buy next round", "下回合起枪")]
    [InlineData("don’t buy this round", "don't buy", "别起枪")]
    [InlineData("just hold mid", "just hold", "只要守住")]
    [InlineData("flash for me in 3 seconds", "flash for me", "帮我丢闪")]
    [InlineData("can you flash for me in 3 seconds?", "in 3 seconds", "3秒后")]
    [InlineData("flash for us in 5 seconds", "in 5 seconds", "5秒后")]
    [InlineData("flash in 1 second", "in 1 second", "1秒后")]
    [InlineData("flash for us", "flash for us", "帮我们给闪")]
    [InlineData("don't swing", "don't swing", "别拉出去")]
    [InlineData("I'm reloading", "reloading", "换弹中")]
    [InlineData("cover me", "cover me", "掩护我")]
    [InlineData("play for time", "play for time", "拖时间")]
    public void HongKongCalloutsOnlyBiasIncomingHongKongTranslation(string text, string source, string target)
    {
        Assert.Contains((source, target), TermBook.HongKong.Match(text, false, Lexicon.TermStyleOfficial, 10));
        Assert.DoesNotContain((source, target), TermBook.Japan.Match(text, false, Lexicon.TermStyleOfficial, 10));
    }

    [Theory]
    [InlineData("Jett took 3 seconds", "took")]
    [InlineData("Jett took 3秒", "took")]
    [InlineData("Jett took the spike", "took")]
    [InlineData("It took 120", "took")]
    [InlineData("one more round", "one more")]
    [InlineData("one more marketplace", "one more")]
    [InlineData("just hold on", "just hold")]
    [InlineData("I died in 3 seconds", "in 3 seconds")]
    [InlineData("flash for me for 3 seconds", "for 3 seconds")]
    [InlineData("save your ult", "save your")]
    [InlineData("save the round", "save the")]
    public void HongKongCalloutsRequireTheRightAgentNumberWeaponOrLocation(string text, string source)
    {
        Assert.DoesNotContain(TermBook.HongKong.Match(text, false, Lexicon.TermStyleOfficial, 10), hit => hit.Source == source);
    }

    [Fact]
    public void HongKongCalloutsRespectOverridesAndLeaveSpeechAndDictationAlone()
    {
        var terms = TermBook.Defaults.Where(t => t.Id.StartsWith("hk/", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(terms);
        Assert.All(terms, t => Assert.True(t.Incoming && !t.Outgoing && !t.Japan && !t.Hotword));
        var save = terms.Single(t => t.Id == "hk/save-your");
        var custom = new TermBook(false, [save with { Chinese = "保下" }]);
        var hits = custom.Match("save your Vandal", false, Lexicon.TermStyleOfficial, 10);
        Assert.Contains(("save your", "保下"), hits);
        Assert.Contains(("vandal", "狂徒"), hits);
        var disabled = new TermBook(false, [save with { Enabled = false }]);
        Assert.DoesNotContain(disabled.Match("save your Vandal", false, Lexicon.TermStyleOfficial, 10),
            hit => hit.Source == "save your");
    }

    [Fact]
    public void FlashDelayHonorsPersonalTermsAndLimits()
    {
        const string text = "Flash for me in 12 seconds";
        var delay = TermBook.Defaults.Single(t => t.Id == "hk/flash-delay");
        var book = new TermBook(false, [delay with { Chinese = "等{n}秒" }]);
        Assert.Contains(("in 12 seconds", "等12秒"), book.Match(text, false, Lexicon.TermStyleOfficial, 10));
        Assert.Single(book.Match(text, false, Lexicon.TermStyleOfficial, 1));
        var disabled = new TermBook(false, [delay with { Enabled = false }]);
        Assert.DoesNotContain(disabled.Match(text, false, Lexicon.TermStyleOfficial, 10), t => t.Source == "in 12 seconds");
        var exact = new TermBook(false, [new("custom", "游戏黑话", "十二秒后", "in 12 seconds")]);
        var hits = exact.Match(text, false, Lexicon.TermStyleOfficial, 10);
        Assert.Contains(("in 12 seconds", "十二秒后"), hits);
        Assert.DoesNotContain(("in 12 seconds", "12秒后"), hits);
    }

    [Theory]
    [InlineData("他们在转B", "转B", "rotate to B", "Bにローテ")]
    [InlineData("转去C", "转去C", "rotate to C", "Cにローテ")]
    [InlineData("转A点", "转A点", "rotate to A", "Aにローテ")]
    [InlineData("包掉在中路了", "包掉", "Spike down", "スパイクが落ちてる")]
    [InlineData("小心绕后", "小心绕后", "watch flank", "裏に注意")]
    [InlineData("先别露头", "先别露头", "don't peek yet", "まだピークしないで")]
    [InlineData("这回合别起枪", "别起枪", "don't buy", "買わないで")]
    [InlineData("下回合全起", "全起", "full buy", "フルバイ")]
    [InlineData("别转点", "别转点", "don't rotate", "ローテしないで")]
    [InlineData("B大有两个，市场还有一个", "两个", "two players", "2人")]
    [InlineData("B大有两个，市场还有一个", "一个", "one player", "1人")]
    [InlineData("中路３个！", "3个", "three players", "3人")]
    [InlineData("帮我给个闪", "帮我给个闪", "flash for me", "フラッシュお願い")]
    [InlineData("我来下包", "我来下包", "I'll plant", "設置するね")]
    [InlineData("帮我补枪", "帮我补枪", "trade me", "トレードお願い")]
    public void DictationTermsUseTheCorrectTargetLanguage(string text, string source, string english, string japanese)
    {
        Assert.Contains((source, english), TermBook.HongKong.Match(text, true, "official", 8));
        Assert.Contains((source, japanese), TermBook.Japan.Match(text, true, "official", 8));
    }

    [Theory]
    [InlineData("我有两个", "两个")]
    [InlineData("中路有两个烟", "两个")]
    [InlineData("高台还有一个闪", "一个")]
    [InlineData("保住你的经济", "保住你的")]
    [InlineData("保住爆能器", "保住")]
    [InlineData("转ABC", "转A")]
    public void DictationDoesNotInventPlayersGunsOrSites(string text, string source)
    {
        foreach (var book in new[] { TermBook.HongKong, TermBook.Japan })
            Assert.DoesNotContain(book.Match(text, true, "official", 8), h => h.Source == source);
    }

    [Theory]
    [InlineData("我打了捷风120，她没死", "ジェットに120入れた")]
    [InlineData("打了芮娜 ８０点伤害", "レイナに80入れた")]
    [InlineData("打了捷风，剩120血", "ジェット")]
    [InlineData("打了捷风3个回合", "ジェット")]
    [InlineData("打了捷风 1200", "ジェット")]
    [InlineData("打了捷风80秒", "ジェット")]
    public void JapaneseDamageBindsTheNumberOnlyToAnIdentifiedTarget(string text, string expected)
    {
        var hits = TermBook.Japan.Match(text, true, "official", 8);
        Assert.Equal(expected, Assert.Single(hits).Target);
        Assert.DoesNotContain(TermBook.HongKong.Match(text, true, "official", 8), h => h.Source.Contains("打了"));
    }

    [Fact]
    public void JapaneseGunPhrasesUseActiveNamesAndRespectPersonalPhrases()
    {
        const string text = "保住你的狂徒";
        Assert.Equal((text, "ヴァンダルをセーブして"), Assert.Single(TermBook.Japan.Match(text, true, "official", 8)));
        Assert.Contains(("狂徒", "Vandal"), TermBook.HongKong.Match(text, true, "official", 8));
        Assert.Equal(("冥驹", "オペレーター"), Assert.Single(TermBook.Japan.Match("能帮我买把冥驹吗", true, "official", 8)));
        var gun = TermBook.Defaults.Single(t => t.English == "Vandal");
        var rename = new TermBook(true, [gun with { Japanese = "バンダル" }]);
        Assert.Equal((text, "バンダルをセーブして"), Assert.Single(rename.Match(text, true, "official", 8)));
        var custom = new TermBook(true, [new("mine", "游戏黑话", text, "", "個人用", HongKong: false)]);
        Assert.Equal((text, "個人用"), Assert.Single(custom.Match(text, true, "official", 8)));
        Assert.Empty(new TermBook(true, [gun with { Enabled = false }]).Match(text, true, "official", 8));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DictationDefaultsRespectOverridesAndStaySeparateFromSpeech(bool japan)
    {
        var settings = new Options { JapanMode = japan };
        var plan = new TranslationPlan(settings);
        const string text = "别起枪";
        var qwen = plan.Compose(text, Source.Dictation, "official", null, false, true);
        Assert.Contains(japan ? "Japanese" : "English", qwen.Prompt);
        Assert.True(qwen.Prompt.All(char.IsAscii));
        Assert.InRange(qwen.Prompt.Length, 1, Lexicon.MaxEnglishPromptLength);
        Assert.Single(qwen.Hits);
        foreach (bool dedicated in new[] { false, true })
        {
            var regular = plan.Compose(text, Source.Dictation, "official", null, dedicated, false);
            Assert.Contains(japan ? "フルバイ" : "full buy", regular.Prompt);
            Assert.EndsWith(text, regular.Prompt);
        }
        Assert.All(TermBook.Defaults.Where(t => t.Id.StartsWith("out/", StringComparison.Ordinal)),
            t => Assert.True(t.Valid() && t.Outgoing && !t.Incoming && !t.Hotword));
        settings.Rules = new() { UseTerms = false };
        var custom = new TranslationPlan(settings).Compose(text, Source.Dictation, "official", "Personal", false, true);
        Assert.Equal("Personal", custom.Prompt);
        Assert.Empty(custom.Hits);
    }

    [Theory]
    [InlineData(false, false, "auto")]
    [InlineData(false, false, "en")]
    [InlineData(true, false, "auto")]
    [InlineData(false, true, "zh")]
    [InlineData(true, true, "zh")]
    public void BuiltInSpeechHintsLeaveRoomForPersonalWords(bool japan, bool dictate, string language)
    {
        var plan = new TranslationPlan(new Options { JapanMode = japan });
        string? lang = language == "auto" ? null : language;
        var raw = TranslationPlan.ParseWords(TranslationPlan.DefaultWords(japan, lang));
        Assert.Equal(raw.Length, raw.DistinctBy(Lexicon.NormalizeEnglish).Count());
        foreach (bool weighted in new[] { false, true })
        {
            var hints = plan.Speech(dictate, language, weighted);
            Assert.Equal(TranslationPlan.DefaultContext(japan, lang), hints.Context);
            Assert.InRange(hints.Context!.Length, 1, 160);
            Assert.Equal(raw, hints.Vocabulary!.Keys);
            Assert.InRange(raw.Length, 1, 100);
            Assert.True(hints.Context.Length + 1 + string.Join("、", raw).Length <= 700);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultTranslationPromptsLeaveHeadroomIncludingTermStyle(bool japan)
    {
        var plan = new TranslationPlan(new Options { JapanMode = japan });
        foreach (var model in Providers.All.SelectMany(p => p.Text))
        foreach (var source in new[] { Source.Voice, Source.Chat, Source.Dictation })
        foreach (string style in new[] { "official", "english", "bilingual" })
        {
            if (japan && source == Source.Chat) continue;
            bool qwen = Lexicon.IsQwenMt(model);
            var (prompt, hits) = plan.Compose("", source, style, null, Lexicon.IsDedicatedMt(model), qwen);
            Assert.Empty(hits);
            Assert.InRange(prompt.TrimEnd().Length, 1, qwen ? 800 : 260);
            if (qwen) Assert.All(prompt, c => Assert.True(char.IsAscii(c)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HotwordsShareOneBudgetAcrossGlossaryAndLists(bool weighted)
    {
        var plan = new TranslationPlan(new Options
        {
            PersonalTerms = [new("mine", "其他", "自定义", "A Main", EnAliases: "Ａ　Ｍａｉｎ、a   main", Hotword: true)],
            HongKongRules = new() { VoiceWords = "a main、B Main、b MAIN、B  Main、C Main" }
        });
        var words = plan.Speech(false, "en", weighted).Vocabulary!;
        Assert.Equal(["A Main", "B Main", "C Main"], words.Keys);
        Assert.Equal(5, words["A main"]);
        var longWords = Enumerable.Range(0, 80).Select(i => new GameTerm($"id{i}", "其他", "词条", $"{i:D2}" + new string('x', 60), Hotword: true));
        var merged = new TranslationPlan(new Options { PersonalTerms = [.. longWords] }).Speech(false, "en", weighted).Vocabulary!;
        Assert.True(string.Join("、", merged.Keys).Length <= TranslationPlan.MaxWordText);
        Assert.Equal(63, merged.Count(w => w.Value == 5));
        Assert.All(merged.Keys, word => Assert.True(word.Length is 62 or < 20));
    }

    [Fact]
    public void ExpandedTermsStopAtWholeRowsWithoutTruncatingPromptOrMessage()
    {
        const string text = "捷风 狂徒 幽影 暮蝶 雷兹";
        string instruction = new('Z', 1200);
        foreach (int size in new[] { 450, 1189 })
        {
            var rules = new PromptRules { TermTemplate = "头\n" + new string('文', size) + "{原词} → {译词}" };
            var plan = new TranslationPlan(new Options { HongKongRules = rules });
            var (prompt, hits) = plan.Compose(text, Source.Dictation, "official", instruction, false, false);
            string tail = instruction + "\n" + text;
            Assert.EndsWith(tail, prompt);
            Assert.True(prompt.Length - tail.Length <= TranslationPlan.MaxTermText);
            Assert.Equal(size == 450 ? 2 : 0, hits.Count);
            string prefix = hits.Count == 0 ? "" : "头\n" +
                string.Concat(hits.Select(h => new string('文', size) + h.Source + " → " + h.Target + "\n"));
            Assert.Equal(prefix + tail, prompt);
            var qwen = plan.Compose(text, Source.Dictation, "official", instruction, false, true);
            Assert.Equal(instruction, qwen.Prompt);
            Assert.Equal(5, qwen.Hits.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LongAliasListsCannotOverflowThePerSentenceTermBudget(bool qwen)
    {
        var terms = Enumerable.Range(0, 12).Select(i =>
            new GameTerm($"id{i}", "其他", $"专名{i}", $"alias{i}", EnAliases: new string((char)('a' + i), 230))).ToArray();
        var plan = new TranslationPlan(new Options { PersonalTerms = terms });
        string line = string.Join(" ", terms.Select(t => t.EnAliases));
        var result = plan.Compose(line, Source.Voice, "official", null, false, qwen);
        Assert.InRange(result.Hits.Count, 4, 5);
        Assert.True(result.Hits.Sum(t => t.Source.Length + t.Target.Length) <= TranslationPlan.MaxTermText);
        Assert.All(result.Hits, hit => Assert.Equal(230, hit.Source.Length));
        if (!qwen) Assert.EndsWith(line, result.Prompt);
    }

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
    public void PromptUsesLayeredTemplateWithBothDefaultAndCustomInstructions()
    {
        string mt = Lexicon.Prompt("Clove A main", Lexicon.TermStyleOfficial, dedicatedMt: true);
        Assert.DoesNotContain("上文", mt);
        Assert.Contains("参考下面的翻译：", mt);
        Assert.Contains("clove 翻译成 暮蝶", mt);
        Assert.Contains(Lexicon.DefaultChinesePrompt, mt);
        Assert.DoesNotContain("同音听错", mt);

        string llm = Lexicon.Prompt("Clove A main", Lexicon.TermStyleBilingual, dedicatedMt: false);
        Assert.Contains("参考术语：", llm);
        Assert.Contains("clove -> 暮蝶(Clove)", llm);
        Assert.Contains("同音听错", llm);
        Assert.Contains("中文(英文)", llm);

        Assert.Equal("参考术语：\n吸球 -> orb\n自定义规则\n让我吸球", Lexicon.EnglishPrompt("让我吸球", "自定义规则", dedicatedMt: false));
        string defaultEn = Lexicon.EnglishPrompt("让我吸球", null, dedicatedMt: false);
        Assert.Contains("吸球 -> orb", defaultEn);
        Assert.Contains(Lexicon.DefaultEnglishPrompt, defaultEn);
    }

    [Fact]
    public void StaticSpeechReferencesCoverModesAndRespectLengthCap()
    {
        string auto = Lexicon.AsrContext(null);
        string en = Lexicon.AsrContext("en");
        string zh = Lexicon.AsrContext("zh");
        Assert.All(new[] { auto, zh, en, TranslationPlan.DefaultContext(true, "ja") }, hint => Assert.InRange(hint.Length, 1, 400));
        Assert.Contains("VALORANT", auto);
        Assert.Contains("中英混合", auto);
        Assert.Contains("one HP", en);
        Assert.DoesNotContain("下包", en);
        Assert.Contains("中文", zh);

        var plan = new TranslationPlan(new Options { HongKongRules = new() { VoiceContext = new string('a', 1200) } });
        string capped = plan.Speech(false, "en").Context!;
        Assert.Equal(900, capped.Length);
        Assert.DoesNotContain('\n', capped);
        Assert.DoesNotContain('\r', capped);
    }

    [Theory]
    [InlineData("Jett one HP", "一滴血")]
    [InlineData("ジェット 1hp", "一滴血")]
    [InlineData("1 HP", "一滴血")]
    [InlineData("one-shot", "一枪死")]
    [InlineData("one shot", "一枪死")]
    [InlineData("ジェットはロー", "残血")]
    [InlineData("ジェットロー", "残血")]
    [InlineData("激ロー", "大残")]
    public void DistinguishesExplicitHpFromLowAndOneShot(string text, string expected)
    {
        var hits = TermBook.Japan.Match(text, false, Lexicon.TermStyleOfficial, 10);
        Assert.Equal(expected, Assert.Single(hits, h => h.Target is "一滴血" or "一枪死" or "残血" or "大残").Target);
    }

    [Theory]
    [InlineData("リロード中")]
    [InlineData("フォローお願い")]
    [InlineData("ハロー")]
    [InlineData("11 HP")]
    [InlineData("101hp")]
    public void DoesNotInjectHealthFromPartialWordsOrDigits(string line) =>
        Assert.DoesNotContain(TermBook.Japan.Match(line, false, Lexicon.TermStyleOfficial, 10),
            h => h.Target is "一滴血" or "一枪死" or "残血");

    [Theory]
    [InlineData(false, "auto")]
    [InlineData(false, "en")]
    [InlineData(true, "auto")]
    [InlineData(true, "zh")]
    [InlineData(false, "zh")]
    public void DefaultHintsAreCompactAndUseTheSelectedLanguage(bool japan, string language)
    {
        bool outgoing = language == "zh";
        var settings = new Options { JapanMode = japan };
        var hints = new TranslationPlan(settings).Speech(outgoing, language, weighted: true);
        var vocab = hints.Vocabulary!;
        Assert.InRange(hints.Context!.Length, 1, 160);
        Assert.InRange(vocab.Count, 50, 100);
        Assert.All(vocab, pair => Assert.Equal(4, pair.Value));
        Assert.Contains(outgoing ? "捷风" : "Jett", vocab.Keys);
        Assert.Equal(japan && !outgoing, vocab.ContainsKey("ジェット"));
        Assert.Equal(TranslationPlan.ParseWords(TranslationPlan.DefaultWords(japan, language)).Length, vocab.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DictationKeepsAnExactHitPoint(bool japan)
    {
        var settings = new Options { JapanMode = japan };
        Assert.Equal(japan ? "残り1HP" : "one HP", Assert.Single(new TranslationPlan(settings).Terms
            .Match("捷风剩一滴血", true, "official", 8), t => t.Source == "一滴血").Target);
    }

    [Fact]
    public void PersonalHotwordsWinAndInvalidWordsDoNotConsumeSlots()
    {
        var settings = new Options
        {
            PersonalTerms = [new("custom", "其他", "自定义", "Jett", EnAliases: "jett、" + new string('甲', 16), Hotword: true)],
            HongKongRules = new() { VoiceWords = string.Join("、", Enumerable.Range(1, 200).Select(i => $"word{i}")) }
        };
        var vocab = new TranslationPlan(settings).Speech(false, "en", weighted: true).Vocabulary!;
        Assert.Equal(200, vocab.Count);
        Assert.Equal("Jett", vocab.Keys.First());
        Assert.Equal(5, vocab["Jett"]);
        Assert.Contains("word199", vocab.Keys);
        Assert.DoesNotContain("word200", vocab.Keys);
        settings.Rules = new();
        vocab = new TranslationPlan(settings).Speech(false, "en", weighted: true).Vocabulary!;
        Assert.Equal(5, vocab["Jett"]);
        Assert.Equal(4, vocab["Clove"]);
        settings.Rules = new() { UseHotwords = false };
        Assert.Empty(new TranslationPlan(settings).Speech(false, "en", weighted: true).Vocabulary!);
    }

    [Fact]
    public void WeightedWordsRespectModelLimitsWithoutDamagingSavedText()
    {
        string longWord = new string('甲', 16);
        string list = $"Jett、jett、{longWord}、one two three four five six seven eight、Test";
        var settings = new Options { HongKongRules = new() { VoiceWords = list } };
        var plan = new TranslationPlan(settings);
        var weighted = plan.Speech(false, "auto", weighted: true).Vocabulary!;
        Assert.Equal(["Jett", "Test"], weighted.Keys);
        Assert.All(weighted, pair => Assert.Equal(5, pair.Value));
        Assert.Equal(4, plan.Speech(false, "auto").Vocabulary!.Count);
        Assert.Equal(list, settings.Rules.VoiceWords);
        Assert.True(TranslationPlan.ValidWeightedWord(new string('甲', 15)));
        Assert.True(TranslationPlan.ValidWeightedWord("one two three four five six seven"));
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
        Assert.Equal(4, autoVocab["Clove"]);
        Assert.Equal(4, autoVocab["暮蝶"]);
        Assert.Equal(4, enVocab["KAY/O"]);
        Assert.Equal(4, zhVocab["快转"]);
    }
}
