namespace Wayu.Tests;

public class LanguageRoutingTests
{
    [Theory]
    [InlineData("Two mid", 2, 2, ActionKind.Translate)]
    [InlineData("别急 two mid", 2, 4, ActionKind.ShowOriginal)]
    [InlineData("别 one-way", 1, 2, ActionKind.ShowOriginal)]
    [InlineData("先别 peek", 1, 3, ActionKind.ShowOriginal)]
    [InlineData("别 push now", 2, 3, ActionKind.Translate)]
    [InlineData("等我 go now", 2, 4, ActionKind.ShowOriginal)]
    [InlineData("go now 快", 2, 3, ActionKind.Translate)]
    [InlineData("OP", 1, 1, ActionKind.Translate)]
    [InlineData("H.P. 低", 1, 2, ActionKind.ShowOriginal)]
    [InlineData("go.now 快", 2, 3, ActionKind.Translate)]
    [InlineData("A/B/C 120", 0, 0, ActionKind.ShowOriginal)]
    [InlineData("Cypher A main with OP", 4, 4, ActionKind.Translate)]
    [InlineData("That ability is OP", 4, 4, ActionKind.Translate)]
    [InlineData("stop", 1, 1, ActionKind.Translate)]
    [InlineData("Don't save me", 3, 3, ActionKind.Translate)]
    [InlineData("A 120", 0, 0, ActionKind.ShowOriginal)]
    [InlineData("捷风打了 120", 0, 4, ActionKind.ShowOriginal)]
    [InlineData("KAY/O 80", 1, 1, ActionKind.Translate)]
    [InlineData("spike down B", 2, 2, ActionKind.Translate)]
    [InlineData("别ＤＯＮ’Ｔ", 1, 2, ActionKind.ShowOriginal)]
    [InlineData("中 ＫＡＹ／Ｏ，A　Ｂ C", 1, 2, ActionKind.ShowOriginal)]
    [InlineData("A大，两个", 0, 3, ActionKind.ShowOriginal)]
    [InlineData("wait 𠮷", 1, 2, ActionKind.ShowOriginal)]
    [InlineData("안녕 wait", 1, 3, ActionKind.ShowOriginal)]
    [InlineData("ジェット mid", 1, 5, ActionKind.ShowOriginal)]
    [InlineData("120", 0, 0, ActionKind.ShowOriginal)]
    public void HongKongUsesTheSameUnitsForTextAndTeamVoice(string body, int foreign, int total, ActionKind expected)
    {
        var plan = new TranslationPlan();
        foreach (var source in new[] { Source.Chat, Source.Voice })
        {
            var action = Language.ClassifyIncoming(body, source, plan, out var reason, out int f, out int n);
            Assert.Equal((expected, foreign, total), (action, f, n));
            Assert.Equal(total == 0 ? "no_words" : 2 * foreign == total ? "half" :
                expected == ActionKind.Translate ? "majority" : "minority", reason);
        }
    }

    [Theory]
    [InlineData("ジェット mid", 5, 5, ActionKind.Translate)]
    [InlineData("我来 mid ね", 2, 4, ActionKind.ShowOriginal)]
    [InlineData("設置", 2, 2, ActionKind.Translate)]
    [InlineData("解除！", 2, 2, ActionKind.Translate)]
    [InlineData("下水道", 0, 3, ActionKind.ShowOriginal)]
    [InlineData("残り 30 HP", 3, 3, ActionKind.Translate)]
    [InlineData("Jett に 80 入れた", 5, 5, ActionKind.Translate)]
    [InlineData("先别 rush", 1, 3, ActionKind.ShowOriginal)]
    [InlineData("先别解除警报", 0, 6, ActionKind.ShowOriginal)]
    [InlineData("我来、ね", 1, 3, ActionKind.ShowOriginal)]
    [InlineData("ﾐｯﾄﾞに二人", 6, 6, ActionKind.Translate)]
    [InlineData("敌人在中路 ね", 1, 6, ActionKind.ShowOriginal)]
    [InlineData("敵発見", 0, 3, ActionKind.ShowOriginal)]
    public void JapanCountsEnglishAndJapaneseWithinTheirOwnBoundaries(string body, int foreign, int total, ActionKind expected)
    {
        var plan = new TranslationPlan(new Options { JapanMode = true });
        var action = Language.ClassifyIncoming(body, Source.Voice, plan, out _, out int f, out int n);
        Assert.Equal((expected, foreign, total), (action, f, n));
    }

    [Theory]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("［背景音乐］")]
    [InlineData("<|nospeech|>")]
    [InlineData("(雑音)！")]
    [InlineData("[無音]")]
    [InlineData("???")]
    [InlineData("……")]
    public void NonSpeechIsIgnoredBeforeRoutingAndChatReactionsStayVisible(string text)
    {
        var plan = new TranslationPlan(new Options { JapanMode = true });
        var action = Language.ClassifyIncoming(text, Source.Voice, plan, out var reason, out int f, out int n);
        Assert.Equal((ActionKind.Ignore, "no_words", 0, 0), (action, reason, f, n));
        Assert.Equal(ActionKind.ShowOriginal, Language.Classify("???", Source.Chat));
    }

    [Fact]
    public void OutgoingChineseAndEnglishValidationRemainIndependent()
    {
        Assert.Equal(ActionKind.Translate, Language.Classify("别 push now", Source.Dictation));
        Assert.Equal(ActionKind.Ignore, Language.Classify("别 push now", Source.Voice));
        Assert.Equal(ActionKind.Ignore, Language.Classify("go B", Source.Dictation));
        Assert.Equal(ActionKind.Translate, Language.Classify("go B", Source.Voice));
    }

    [Theory]
    [InlineData(false, "保安在A大拿大狙", "Cypher|A main|Operator")]
    [InlineData(false, "我的枪在地上", "my bad")]
    [InlineData(true, "奶妈在B大", "セージ|Bメイン")]
    [InlineData(true, "别拆包", "解除")]
    public void DictationExamplesKeepTheOriginalAndOfferOnlyLiteralCandidates(bool japan, string text, string terms)
    {
        var plan = new TranslationPlan(new Options { JapanMode = japan });
        var action = Language.ClassifyIncoming(text, Source.Dictation, plan, out _, out int f, out int n);
        Assert.Equal((ActionKind.Translate, 0, 0), (action, f, n));
        var (prompt, hits) = plan.Compose(text, Source.Dictation);
        Assert.Equal(terms.Split('|'), hits.Select(hit => hit.Target));
        Assert.EndsWith("\n" + text, prompt);
    }

    [Theory]
    [InlineData("先别转，等我！", "先别转 等我")]
    [InlineData("「ジェット、待って。」", "ジェット 待って")]
    [InlineData("   Hold...\r\nwait,then go! ", "Hold wait then go")]
    [InlineData("“Don't rush KAY/O!”", "Don't rush KAY/O")]
    [InlineData("ＫＡＹ／Ｏ，20 H.P.!", "ＫＡＹ／Ｏ 20 H.P")]
    [InlineData("go.now", "go now")]
    [InlineData("I’ll smoke A—wait 1.5s!", "I’ll smoke A wait 1.5s")]
    [InlineData("0:30，-120，50%！", "0:30 -120 50%")]
    [InlineData("1,200 credits, 4,500!", "1,200 credits 4,500")]
    [InlineData("都在吗？？", "都在吗")]
    [InlineData("???", "???")]
    [InlineData("??\r\n?", "???")]
    [InlineData("  👍！ ", "👍")]
    public void FinalTextSeparatesWordsAndKeepsMeaningfulSymbols(string input, string expected)
    {
        var result = CaptionText.Clean(input);
        Assert.Equal(expected, result);
        Assert.Equal(result, CaptionText.Clean(result));
    }

    [Theory]
    [InlineData("“/all wait”")]
    [InlineData("。／all wait")]
    [InlineData("! /w hello")]
    public void RemovingOuterQuotesCannotCreateALeadingSlash(string input)
    {
        Assert.NotEqual('/', CaptionText.Clean(input).Normalize(System.Text.NormalizationForm.FormKC)[0]);
    }

    [Fact]
    public async Task OnlyTheOverHalfPrivateChatBodyIsTranslated()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var translator = new Translator(api.Services, shown.Add, Assert.Fail, default);
        await translator.ChatAsync(new("密语", "SyntheticSender", "等我 go now!"), 1);
        await translator.ChatAsync(new("密语", "SyntheticSender", "快 go now!"), 2);
        Assert.Equal(new[] { true, false }, shown.Select(m => m.OriginalOnly));
        Assert.Equal(new[] { "等我 go now", "快 go now" }, shown.Select(m => m.Original));
        Assert.Equal("等我 go now", shown[0].Translation);
        string prompt = Assert.Single(api.Prompts);
        Assert.EndsWith("\n快 go now!", prompt);
        Assert.DoesNotContain("SyntheticSender", prompt);
        Assert.DoesNotContain("等我", prompt);
    }
}
