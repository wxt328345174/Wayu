using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData("リロード中", "换弹中")]
    [InlineData("フォローお願い", "帮我掩护")]
    [InlineData("カバーお願い", "帮我掩护")]
    [InlineData("激ロー", "大残")]
    [InlineData("まだ出ないで", "先别出去")]
    [InlineData("解除フェイク", "假拆")]
    [InlineData("詰めてる", "正在前压")]
    [InlineData("詰めている", "正在前压")]
    [InlineData("裏来てる", "有人绕后")]
    [InlineData("裏から来てる", "有人绕后")]
    [InlineData("引いて", "撤退")]
    [InlineData("Aにローテ", "转点去A")]
    [InlineData("Bにローテート", "转点去B")]
    [InlineData("Cにローテ", "转点去C")]
    public void JapaneseCalloutsUseTheWholePhrase(string line, string target)
    {
        Assert.Equal((line, target), Assert.Single(TermBook.Japan.Match(line, false, "official", 10)));
        Assert.Empty(TermBook.HongKong.Match(line, false, "official", 10));
    }

    [Theory]
    [InlineData("ジェットに120入れた、まだ生きてる。", true)]
    [InlineData("レイズに ８０ 入れた", true)]
    [InlineData("Jettに35入れた", true)]
    [InlineData("ジェットにヒール入れた", false)]
    [InlineData("Aにスモーク入れた", false)]
    [InlineData("箱に120入れた", false)]
    [InlineData("クローヴは残り1HP", false)]
    [InlineData("セージに1200入れた", false)]
    [InlineData("NotJettに80入れた", false)]
    public void OnlyAgentDamageReportsUseTheDamageTerm(string text, bool damage)
    {
        var hits = TermBook.Japan.Match(text, false, "official", 10);
        Assert.Equal(damage, hits.Contains(("入れた", "造成伤害")));
    }

    [Fact]
    public void JapaneseIncomingDefaultsKeepDictationRecognitionAndUserOverridesSeparate()
    {
        var settings = new Options { JapanMode = true };
        var plan = new TranslationPlan(settings);
        const string line = "リロード中、フォローお願い";
        var domain = plan.Compose(line, Source.Voice, "official", null, false, true);
        Assert.True(domain.Prompt.All(char.IsAscii));
        Assert.Contains("ireta", domain.Prompt);
        Assert.Contains("naide", domain.Prompt);
        Assert.Equal(["帮我掩护", "换弹中"], domain.Hits.Select(t => t.Target));
        Assert.DoesNotContain("リロード中", plan.Speech(false, "auto", true).Vocabulary!.Keys);
        Assert.Empty(plan.Terms.Match("换弹中", true, "official", 8));
        Assert.Equal(TranslationPlan.JapanesePrompt, TranslationPlan.DefaultPrompt(true, true, false, false));
        Assert.DoesNotContain("ireta", TranslationPlan.DefaultPrompt(false, false, false, true));
        foreach (bool mt in new[] { false, true })
        {
            var prompt = plan.Compose(line, Source.Voice, "official", null, mt, false).Prompt;
            Assert.Contains("入れた", prompt);
            Assert.Contains("～ないで", prompt);
            Assert.EndsWith(line, prompt);
        }
        var cover = TermBook.Defaults.Single(t => t.Id == "ja/cover");
        settings.PersonalTerms = [cover with { Chinese = "掩护我" }];
        settings.Rules = new() { VoicePrompt = "Custom voice" };
        var custom = new TranslationPlan(settings).Compose(line, Source.Voice, "official", null, false, true);
        Assert.Equal("Custom voice", custom.Prompt);
        Assert.Contains(("フォローお願い", "掩护我"), custom.Hits);
        settings.Rules = settings.Rules with { UseTerms = false };
        Assert.Empty(new TranslationPlan(settings).Compose(line, Source.Voice, "official", null, false, true).Hits);
    }

    [Fact]
    public async Task JapanSessionDoesNotCaptureScreenOrSubmitChat()
    {
        var options = new Options { JapanMode = true, TextEnabled = true, TeamVoiceEnabled = true };
        using var http = new HttpClient(new Fake((_, _, _) => throw new InvalidOperationException()));
        var session = new LiveSession(options, new ModelServices("demo", client: http), _ => Assert.Fail(), _ => {}, Assert.Fail, default)
        {
            CreateOcr = () => throw new InvalidOperationException(),
            FindScreen = _ => throw new InvalidOperationException(),
            OpenCapture = (_,_) => throw new InvalidOperationException(),
            RunAudio = (_, _) => Task.CompletedTask
        };
        Assert.False(session.ReadsChat);
        await session.RunAsync();
        await session.Translator.ChatAsync(new("team", "test", "hello"), 1);
        Assert.Equal(0, session.Scans);
        Assert.Equal(0, session.Translator.Stats.Calls);
        Assert.True(options.TextEnabled);
    }

    [Fact]
    public async Task JapanVoiceAndDictationKeepTheirOwnPromptsCachesAndClipboard()
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var messages = new List<Message>();
        var prompts = new List<string>();
        var clips = new Queue<string>(["ジェット one HP", "two mid", "我来守", "等一下", "等一下"]);
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Task.FromResult(Transcript(clips.Dequeue()));
            var text = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
            prompts.Add(text);
            return Task.FromResult(Translated(text.EndsWith("等一下") ? "待って" : "模拟译文"));
        }));
        var options = new Options
        {
            JapanMode = true, EnglishPrompt = "old prompt", JapanesePrompt = "out",
            JapanRules = new() { VoicePrompt = "in" }
        };
        var translator = new LiveSession(options, new("demo", client: http), messages.Add, _ => {}, Assert.Fail, default).Translator;
        await translator.VoiceAsync(Spoken());
        await translator.VoiceAsync(Spoken());
        await translator.VoiceAsync(Spoken());
        await translator.DictateAsync(Spoken(), presses.Begin());
        await translator.DictateAsync(Spoken(), presses.Begin());
        Assert.Equal(3, prompts.Count);
        Assert.Contains("ジェット 翻译成 捷风", prompts[0]);
        Assert.EndsWith("in\nジェット one HP", prompts[0]);
        Assert.DoesNotContain("ジェット", prompts[1]);
        Assert.EndsWith("in\ntwo mid", prompts[1]);
        Assert.True(messages[2].OriginalOnly);
        Assert.Equal("参考下面的翻译：\n等一下 翻译成 待って\nout\n等一下", prompts[2]);
        Assert.Equal(["待って", "待って"], clipboard.Writes);
        Assert.True(messages[^1].JapaneseOutput);
    }

    [Theory]
    [InlineData("ジェットは A main", ActionKind.Translate)]
    [InlineData("ﾍﾌﾞﾝに二人", ActionKind.Translate)]
    [InlineData("設置", ActionKind.Translate)]
    [InlineData("解除！", ActionKind.Translate)]
    [InlineData("敵発見", ActionKind.Translate)]
    [InlineData("watch flank", ActionKind.Translate)]
    [InlineData("去中央看看", ActionKind.ShowOriginal)]
    [InlineData("先别解除警报", ActionKind.ShowOriginal)]
    [InlineData("[無音]", ActionKind.Ignore)]
    [InlineData("<|nospeech|>", ActionKind.Ignore)]
    public void JapanRouting(string text, ActionKind expected)
    {
        Assert.Equal(expected, Language.ClassifyVoiceCaption(text, out _, new(new Options { JapanMode = true })));
        Assert.Equal(ActionKind.ShowOriginal, Language.ClassifyVoiceCaption("ジェットは A main", out _));
    }

    [Theory]
    [InlineData("了解。")]
    [InlineData("解除！")]
    [InlineData("設置？")]
    [InlineData("敵発見!")]
    [InlineData("裏取り注意。")]
    public void JapaneseCalloutsAllowFinalPunctuation(string value) =>
        Assert.True(TranslationPlan.ValidDictation(value, "测试原文", true));

    [Theory]
    [InlineData("了解。", "了解")]
    [InlineData("等一下！", "等一下")]
    [InlineData("待って？", "待って。")]
    public void JapanesePunctuationDoesNotTurnAnEchoIntoATranslation(string result, string original) =>
        Assert.False(TranslationPlan.ValidDictation(result, original, true));

    [Theory]
    [InlineData("/all 待って")]
    [InlineData("／all 待って")]
    [InlineData("等一下")]
    [InlineData("翻译结果：待って")]
    [InlineData("let's go")]
    [InlineData("待って\n説明")]
    public void UnsafeOrWrongLanguageIsNotJapanese(string value) =>
        Assert.False(TranslationPlan.ValidDictation(value, "等一下", true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PersonalDictionaryRoundTripsAndKeepsModeScope(bool csv)
    {
        var original = TermBook.Defaults.Single(t => t.English == "heaven");
        var entry = original with { Chinese = "二楼", HongKong = false, EnAliases = "high,top", JaAliases = "ヘヴン", Hotword = true };
        GameTerm[] terms = [entry, new("sample","其他","例子","=example","テスト", EnAliases:"\"abc\"")];
        var restored = TermFiles.Read(TermFiles.Write(terms, csv), csv);
        Assert.Equal(terms, restored);
        var settings = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(new Options { PersonalTerms = restored }))!;
        Assert.Equal(terms, settings.PersonalTerms);
        Assert.Contains(("heaven", "高台"), new TranslationPlan(settings).Terms.Match("heaven", false, "official", 8));
        settings.JapanMode = true;
        var plan = new TranslationPlan(settings);
        Assert.Contains(("ヘヴン", "二楼"), plan.Terms.Match("ヘヴンに一人", false, "official", 8));
        Assert.Contains(("二楼", "ヘブン"), plan.Terms.Match("去二楼", true, "official", 8));
        Assert.Contains("ヘブン", plan.Speech(false, "en").Vocabulary!.Keys);
        Assert.Contains("二楼", plan.Speech(true, "en").Vocabulary!.Keys);
        Assert.True(TermPanel.Conflicts(entry, original with { Id = "other" }));
        Assert.Empty(new TermBook(true, [entry with { Enabled = false }]).Match("heaven", false, "official", 8));
        Assert.Throws<InvalidDataException>(() => TermFiles.Read(TermFiles.Write([entry, entry], csv), csv));
    }

    [Fact]
    public void OptionalBlocksAndTemplatesAreIndependent()
    {
        var options = new Options { JapanMode = true, JapanRules = new()
        {
            VoicePrompt = "custom", UseTerms = false, UseSpeechContext = false, UseHotwords = false,
            RecognitionHistory = false, TranslationHistory = false
        }};
        var plan = new TranslationPlan(options);
        Assert.Equal("custom\nジェット", plan.Compose("ジェット", Source.Voice, "official", null, false, false).Prompt);
        var hints = plan.Speech(false, "en");
        Assert.Empty(hints.Context!);
        Assert.Empty(hints.Vocabulary!);
        Assert.Equal(["ja","en"], hints.Languages!);
        options.Rules = new() { UseCustomPromptTerms = false, TermTemplate = "words\n{原词}={译词}", HistoryTemplate = "history {上文}",
            VoiceWords = "特別、特別", VoiceContext = "hint", SpeechHistoryTemplate = "last {上文}" };
        plan = new(options);
        hints = plan.Speech(false, "en");
        Assert.Equal("hint", hints.Context);
        Assert.Equal("特別", Assert.Single(hints.Vocabulary!).Key);
        Assert.StartsWith("words\nジェット=捷风\n",
            plan.Compose("ジェット",Source.Voice,"official",null,false,false).Prompt);
        Assert.False(TranslationPlan.ValidTemplate("format", "{原词}"));
        Assert.False(TranslationPlan.ValidTemplate("history", "hello"));
        Assert.Equal("words\n捷风=ジェット\nout\n捷风", plan.Compose("捷风",Source.Dictation,"official","out",false,false).Prompt);
        options.Rules = options.Rules with { UseTerms = false, UseCustomPromptTerms = true };
        Assert.Equal("out\n捷风", new TranslationPlan(options).Compose("捷风",Source.Dictation,"official","out",false,false).Prompt);
    }
}
