namespace Wayu.Tests;

public class LanguageRoutingTests
{
    [Theory]
    [InlineData("Two mid", 2, 2, ActionKind.Translate)]
    [InlineData("别急 two mid", 2, 4, ActionKind.Translate)]
    [InlineData("别 one-way", 1, 2, ActionKind.Translate)]
    [InlineData("先别 peek", 1, 3, ActionKind.ShowOriginal)]
    [InlineData("别 push now", 2, 3, ActionKind.Translate)]
    [InlineData("等我 go now", 2, 4, ActionKind.Translate)]
    [InlineData("go now 快", 2, 3, ActionKind.Translate)]
    [InlineData("OP", 1, 1, ActionKind.Translate)]
    [InlineData("H.P. 低", 1, 2, ActionKind.Translate)]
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
    [InlineData("别ＤＯＮ’Ｔ", 1, 2, ActionKind.Translate)]
    [InlineData("中 ＫＡＹ／Ｏ，A　Ｂ C", 1, 2, ActionKind.Translate)]
    [InlineData("A大，两个", 0, 3, ActionKind.ShowOriginal)]
    [InlineData("wait 𠮷", 1, 2, ActionKind.Translate)]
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
    [InlineData("我来 mid ね", 2, 4, ActionKind.Translate)]
    [InlineData("等我 設置", 2, 4, ActionKind.Translate)]
    [InlineData("别 peek", 1, 2, ActionKind.Translate)]
    [InlineData("A/B/C 120", 0, 0, ActionKind.ShowOriginal)]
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
        const string half = "别 peek";
        Assert.Equal(ActionKind.Translate, Language.ClassifyIncoming(half, Source.Voice, null, out _, out _, out _));
        Assert.Equal(ActionKind.Translate, Language.ClassifyIncoming(half, Source.Dictation, null, out _, out _, out _));
        Assert.False(TranslationPlan.ValidDictation(half, "别探头", false));
        Assert.True(TranslationPlan.ValidDictation("Don't peek", "别探头", false));
        Assert.Equal(ActionKind.Translate, Language.Classify("别 push now", Source.Dictation));
        Assert.Equal(ActionKind.Ignore, Language.Classify("别 push now", Source.Voice));
        Assert.Equal(ActionKind.ShowOriginal, Language.Classify("go B", Source.Dictation));
        Assert.Equal(ActionKind.Translate, Language.Classify("go B", Source.Voice));
    }

    [Theory]
    [InlineData(false, "杰特在A大拿狙", "Jett|A main|OP")]
    [InlineData(false, "我的枪在地上", "mb")]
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
    [InlineData("先别转，等我！", "先别转，等我！")]
    [InlineData("别打。等我！", "别打。等我！")]
    [InlineData("别打，等我？", "别打，等我？")]
    [InlineData("Wait. Go now.  ", "Wait. Go now")]
    [InlineData("等等...", "等等...")]
    [InlineData("嗯……", "嗯……")]
    [InlineData("好。。", "好。。")]
    [InlineData("好．", "好．")]
    [InlineData("好！。", "好！。")]
    [InlineData("「ジェット、待って。」", "「ジェット、待って。」")]
    [InlineData("敵は図書館にいる。", "敵は図書館にいる")]
    [InlineData("   Hold...\r\nwait,then go! ", "Hold... wait,then go!")]
    [InlineData("“Don't rush KAY/O!”", "“Don't rush KAY/O!”")]
    [InlineData("ＫＡＹ／Ｏ，20 H.P.!", "ＫＡＹ／Ｏ，20 H.P.!")]
    [InlineData("20 H.P.", "20 H.P.")]
    [InlineData("No.", "No")]
    [InlineData("50%.", "50%")]
    [InlineData("go.now", "go.now")]
    [InlineData("I’ll smoke A—wait 1.5s!", "I’ll smoke A—wait 1.5s!")]
    [InlineData("0:30，-120，50%！", "0:30，-120，50%！")]
    [InlineData("1,200 credits, 4,500!", "1,200 credits, 4,500!")]
    [InlineData("真要打？！", "真要打？！")]
    [InlineData("???", "???")]
    [InlineData("。", "。")]
    [InlineData("??\r\n?", "?? ?")]
    [InlineData("  👍！ ", "👍！")]
    public void FinalTextKeepsPunctuationExceptOneUnquotedSentenceStop(string input, string expected)
    {
        var result = CaptionText.Format(input);
        Assert.Equal(expected, result);
        Assert.Equal(result, CaptionText.Format(result));
    }

    [Theory]
    [InlineData("“/all wait”")]
    [InlineData("。／all wait")]
    [InlineData("! /w hello")]
    public void FormattingRetainsPunctuationThatPrecedesASlash(string input)
    {
        Assert.Equal(input, CaptionText.Format(input));
        Assert.NotEqual('/', CaptionText.Format(input).Normalize(System.Text.NormalizationForm.FormKC)[0]);
    }

    [Theory]
    [InlineData(false, "隊友說，別衝。", "队友说，别冲", "Chinese")]
    [InlineData(true, "隊友說，別衝。", "队友说，别冲", "Chinese")]
    [InlineData(true, "對面在繞後！", "对面在绕后！", "Chinese")]
    [InlineData(true, "敵は図書館にいる。", "敵は図書館にいる", "Japanese")]
    [InlineData(true, "敵発見, wait！", "敵発見, wait！", "Japanese")]
    [InlineData(false, "敵発見。", "敵発見", "Japanese")]
    [InlineData(true, "隊長。", "隊長", "Japanese")]
    [InlineData(true, "ﾐｯﾄﾞに二人。", "ﾐｯﾄﾞに二人", "Japanese")]
    [InlineData(false, "Wait for me!", "Wait for me!", "Neutral")]
    public void CaptionLanguageProtectsJapaneseAndSimplifiesConfirmedChinese(bool japan, string input, string expected, string name)
    {
        var locale = CaptionText.OriginalLanguage(input, Source.Voice, japan);
        Assert.Equal(name, locale.ToString());
        Assert.Equal(expected, CaptionText.Format(input, locale));
        Assert.Equal(expected, CaptionText.Format(expected, locale));
    }

    [Fact]
    public async Task OriginalOCRKeepsWidePunctuationWithoutChangingTheParsedTextOrSpeaker()
    {
        var rows = ChatParser.Parse(["【隊伍】聖祈ﬀ：隊友說，別衝．", "接著等我？", "【隊伍】聖祈：。"]);
        Assert.Equal(2, rows.Count);
        var first = rows[0];
        Assert.Equal("隊友說,別衝. 接著等我?", first.Body);
        Assert.Equal("隊友說，別衝． 接著等我？", first.DisplayBody);
        Assert.Equal("聖祈ff", first.Speaker);
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var translator = new Translator(api.Services, shown.Add, Assert.Fail, default)
            { Plan = new(new Options { ChatChineseFilter = false }) };
        foreach (var row in rows) await translator.ChatAsync(row, 1);
        Assert.Equal("队友说，别冲． 接着等我？", shown[0].Original);
        Assert.Equal("聖祈ff", shown[0].Speaker);
        Assert.Equal("。", shown[1].Original);
        Assert.All(shown, item => Assert.True(item.OriginalOnly));
        Assert.Empty(api.Prompts);
    }

    [Fact]
    public async Task PrivateChatTranslatesOnlyTheCurrentBodyWhenAtLeastHalfForeign()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var translator = new Translator(api.Services, shown.Add, Assert.Fail, default)
            { Plan = new(new Options { ChatChineseFilter = false }) };
        await translator.ChatAsync(new("密语", "SyntheticSender", "先等我 go now!"), 0);
        await translator.ChatAsync(new("密语", "SyntheticSender", "等我 go now!"), 1);
        await translator.ChatAsync(new("密语", "SyntheticSender", "快 go now!"), 2);
        Assert.Equal(new[] { true, false, false }, shown.Select(m => m.OriginalOnly));
        Assert.Equal(new[] { "先等我 go now!", "等我 go now!", "快 go now!" }, shown.Select(m => m.Original));
        Assert.Equal("先等我 go now!", shown[0].Translation);
        Assert.All(shown.Skip(1), m => Assert.Equal(OfflineChatStub.Translation, m.Translation));
        Assert.Equal(2, api.Prompts.Count);
        Assert.EndsWith("\n等我 go now!", api.Prompts[0]);
        Assert.EndsWith("\n快 go now!", api.Prompts[1]);
        Assert.All(api.Prompts, prompt =>
        {
            Assert.DoesNotContain("SyntheticSender", prompt);
            Assert.DoesNotContain("先等我", prompt);
        });
        Assert.DoesNotContain("等我", api.Prompts[1]);
    }

    [Fact]
    public async Task ChineseFilterKeepsPureNumbersAndSymbolsInChat()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var translator = new Translator(api.Services, shown.Add, Assert.Fail, default)
            { Plan = new(new Options { ChatChineseFilter = true }) };
        await translator.ChatAsync(new("队伍", "队友", "？"), 0);
        await translator.ChatAsync(new("队伍", "队友", "???"), 1);
        await translator.ChatAsync(new("队伍", "队友", "120"), 2);
        await translator.ChatAsync(new("队伍", "队友", "A 80"), 3);
        await translator.ChatAsync(new("队伍", "队友", "纯中文消息"), 4);
        await translator.ChatAsync(new("队伍", "队友", "先别 peek"), 5);
        Assert.Equal(new[] { "？", "???", "120", "A 80" }, shown.Select(m => m.Original));
        Assert.All(shown, m => Assert.True(m.OriginalOnly));
        Assert.Empty(api.Prompts);
    }
}
