using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData("ジェット", "捷风")]
    [InlineData("キルジョイ", "奇乐")]
    [InlineData("スモーク", "烟")]
    [InlineData("スパイク落ちた", "掉包")]
    [InlineData("アタッカースポーン", "匪家")]
    [InlineData("ナイストライ", "可惜")]
    public void JapaneseDictionaryMatchesWholeTermsOnlyInJapanMode(string line, string target)
    {
        var japan = new TranslationPlan(new Options { JapanMode = true });
        Assert.Equal((line, target), Assert.Single(japan.Terms.Match(line, false)));
        Assert.Empty(new TranslationPlan().Terms.Match(line, false));
    }

    [Theory]
    [InlineData("ジェットに120入れた、まだ生きてる。", "捷风")]
    [InlineData("レイズに ８０ 入れた", "雷兹")]
    [InlineData("Jettに35入れた", "捷风")]
    [InlineData("ジェットにヒール入れた", "治疗")]
    [InlineData("Aにスモーク入れた", "烟")]
    [InlineData("箱に120入れた", null)]
    [InlineData("NotJettに80入れた", null)]
    public void JapaneseDamageReportsGetLiteralTermsWithoutInferredDamage(string text, string? target)
    {
        var plan = new TranslationPlan(new Options { JapanMode = true });
        var (prompt, hits) = plan.Compose(text, Source.Voice);
        if (target == null) Assert.Empty(hits);
        else Assert.Contains(hits, hit => hit.Target == target);
        Assert.DoesNotContain(hits, hit => hit.Source == "入れた" || hit.Target == "造成伤害");
        Assert.EndsWith(text, prompt);
    }

    [Fact]
    public void JapaneseModelFormatsUseTheSameInstructionAndDictionary()
    {
        var plan = new TranslationPlan(new Options { JapanMode = true });
        const string line = "ジェット one HP";
        var domain = plan.Compose(line, Source.Voice, TranslationFormat.QwenMt);
        var plain = plan.Compose(line, Source.Voice);
        Assert.Equal(plan.Instruction(Source.Voice), domain.Prompt);
        Assert.True(domain.Prompt.All(char.IsAscii));
        Assert.Equal(new[] { ("ジェット", "捷风"), ("one HP", "一滴") }, domain.Hits);
        Assert.Equal(domain.Hits, plain.Hits);
        Assert.Contains("ジェット -> 捷风", plain.Prompt);
        Assert.EndsWith(domain.Prompt + "\n" + line, plain.Prompt);
        Assert.NotEqual(domain.Prompt, plan.Instruction(Source.Dictation));
        Assert.Empty(plan.Compose("等一下", Source.Dictation).Hits);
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
            return Task.FromResult(Translated(text.EndsWith("等一下") ? "待って！" : "模拟译文。"));
        }));
        var options = new Options { JapanMode = true, TeamVoiceChineseFilter = false };
        var translator = new LiveSession(options, new("demo", client: http), messages.Add, _ => {}, Assert.Fail, default).Translator;
        await translator.VoiceAsync(Spoken());
        await translator.VoiceAsync(Spoken());
        await translator.VoiceAsync(Spoken());
        await translator.DictateAsync(Spoken(), presses.Begin());
        await translator.DictateAsync(Spoken(), presses.Begin());
        var plan = new TranslationPlan(options);
        Assert.Equal(new[] {
            plan.Compose("ジェット one HP", Source.Voice).Prompt,
            plan.Compose("two mid", Source.Voice).Prompt,
            plan.Compose("等一下", Source.Dictation).Prompt
        }, prompts);
        Assert.Contains("ジェット -> 捷风", prompts[0]);
        Assert.DoesNotContain("ジェット", prompts[1]);
        Assert.Equal(plan.Instruction(Source.Dictation) + "\n等一下", prompts[2]);
        Assert.True(messages[2].OriginalOnly);
        Assert.Equal(new[] { "模拟译文", "模拟译文", "我来守", "待って！", "待って！" }, messages.Select(m => m.Translation));
        Assert.Equal(["待って！", "待って！"], clipboard.Writes);
        Assert.True(messages[^1].JapaneseOutput);
    }

    [Theory]
    [InlineData("ジェットは A main", ActionKind.Translate)]
    [InlineData("ﾍﾌﾞﾝに二人", ActionKind.Translate)]
    [InlineData("設置", ActionKind.Translate)]
    [InlineData("解除！", ActionKind.Translate)]
    [InlineData("敵発見", ActionKind.ShowOriginal)]
    [InlineData("下水道", ActionKind.ShowOriginal)]
    [InlineData("等我 mid スモーク", ActionKind.Translate)]
    [InlineData("等我 mid 裏", ActionKind.ShowOriginal)]
    [InlineData("watch flank", ActionKind.Translate)]
    [InlineData("去中央看看", ActionKind.ShowOriginal)]
    [InlineData("先别解除警报", ActionKind.ShowOriginal)]
    [InlineData("[無音]", ActionKind.Ignore)]
    [InlineData("<|nospeech|>", ActionKind.Ignore)]
    public void JapanRouting(string text, ActionKind expected)
    {
        var japan = new TranslationPlan(new Options { JapanMode = true });
        Assert.Equal(expected, Language.ClassifyIncoming(text, Source.Voice, japan, out _, out _, out _));
        Assert.Equal(ActionKind.ShowOriginal,
            Language.ClassifyIncoming("ジェットは A main", Source.Voice, null, out _, out _, out _));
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

    [Fact]
    public void JapanUsesTheSameNamesForVoiceRecognitionAndBothTranslationDirections()
    {
        var japan = new TranslationPlan(new Options { JapanMode = true });
        var team = japan.Speech(false);
        Assert.Equal(["ja", "en"], team.Languages!);
        Assert.Contains("ジェット", team.Vocabulary!);
        Assert.Contains("Jett", team.Vocabulary!);
        Assert.DoesNotContain("捷风", team.Vocabulary!);
        Assert.Contains(("ジェット", "捷风"), japan.Terms.Match("ジェットに一人", false));
        Assert.Contains(("Jett", "捷风"), japan.Terms.Match("Jett one HP", false));

        var dictate = japan.Speech(true);
        Assert.Equal(["zh"], dictate.Languages!);
        Assert.Contains("捷风", dictate.Vocabulary!);
        Assert.DoesNotContain("ジェット", dictate.Vocabulary!);
        Assert.Contains(("捷风", "ジェット"), japan.Terms.Match("捷风在中路", true));
        Assert.Contains(("捷风", "Jett"), new TranslationPlan().Terms.Match("捷风在中路", true));
    }

    [Fact]
    public void LegacyJapanControlsCannotReplacePromptsOrDisableTermsAndSpeechHints()
    {
        var options = JsonSerializer.Deserialize<Options>("""
            {
              "JapanMode": true,
              "JapanesePrompt": "old output",
              "JapanRules": { "VoicePrompt": "old input", "UseTerms": false, "UseSpeechContext": false, "UseHotwords": false },
              "Rules": { "VoiceWords": "特別", "VoiceContext": "old hint" },
              "PersonalTerms": [{ "Chinese": "替代词", "Japanese": "ジェット" }]
            }
            """)!;
        var plan = new TranslationPlan(options);
        var expected = new TranslationPlan(new Options { JapanMode = true });
        Assert.Equal(expected.Compose("ジェット", Source.Voice).Prompt, plan.Compose("ジェット", Source.Voice).Prompt);
        Assert.Equal(expected.Compose("捷风", Source.Dictation).Prompt, plan.Compose("捷风", Source.Dictation).Prompt);
        Assert.Equal(expected.Speech(false).Context, plan.Speech(false).Context);
        Assert.Equal(expected.Speech(false).Vocabulary, plan.Speech(false).Vocabulary);
        Assert.Contains(("ジェット", "捷风"), plan.Terms.Match("ジェット", false));
    }
}
