using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Wayu.Tests;

public class CalloutTests
{
    const string ToChinese = Lexicon.DefaultChinesePrompt;

    sealed class Hub(params string[] transcripts) : HttpMessageHandler
    {
        int offset;
        public bool FailNext { get; set; }
        public readonly List<string> Prompts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/sentence_recognition"))
                return new() { Content = JsonContent.Create(new { output = new { text = transcripts[offset++] } }) };
            using var data = JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync(ct));
            var msg = Assert.Single(data.RootElement.GetProperty("messages").EnumerateArray());
            Prompts.Add(msg.GetProperty("content").GetString()!);
            if (FailNext)
            {
                FailNext = false;
                return new(HttpStatusCode.BadRequest);
            }
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "模拟译文" } } } }) };
        }
    }

    [Theory]
    [InlineData("wait", "wait, Jett", "Tumid.", "Too mid.")]
    [InlineData("go B", "Skye, don't go B", "One bee.", "Rotate to sea")]
    public async Task TextAndBothVoiceLanesUseOnePlainPromptAndLiteralTranscripts(string shortText,
        string addressedText, string teamWords, string selfWords)
    {
        using var handler = new Hub(teamWords, selfWords, teamWords);
        using var client = new HttpClient(handler);
        List<Message> messages = [];
        var t = new Translator(new ModelServices("demo", client: client), messages.Add, Assert.Fail, default);

        await t.ChatAsync(new("TEAM", "sender", shortText), 10);
        await t.ChatAsync(new("ALL", "second", addressedText), 20);
        await t.VoiceAsync(new(30, 130, new byte[44 + 3200]));
        await t.VoiceAsync(new(140, 240, new byte[44 + 3200]), true);
        await t.VoiceAsync(new(250, 350, new byte[44 + 3200]), true);
        await t.ChatAsync(new("ALL", "third", teamWords), 400);

        Assert.Equal(new[]
            {
                Lexicon.Prompt(shortText, dedicatedMt: true),
                Lexicon.Prompt(addressedText, context: [$"{shortText} => 模拟译文"], dedicatedMt: true),
                Lexicon.Prompt(teamWords, context: [$"{shortText} => 模拟译文", $"{addressedText} => 模拟译文"], dedicatedMt: true),
                Lexicon.Prompt(selfWords, context: [$"{shortText} => 模拟译文", $"{addressedText} => 模拟译文", $"{teamWords} => 模拟译文"], dedicatedMt: true)
            },
            handler.Prompts);
        Assert.Equal(new[] { shortText, addressedText, teamWords, selfWords, teamWords, teamWords },
            messages.Select(m => m.Original));
        Assert.Equal(new[] { "sender", "second", "队友", "我", "我", "third" }, messages.Select(m => m.Speaker));
        Assert.Equal(new string?[] { "TEAM", "ALL", null, null, null, "ALL" }, messages.Select(m => m.Channel));
        Assert.Equal(6, messages.Select(m => m.Id).Distinct().Count());
        Assert.All(messages, m => Assert.Equal("模拟译文", m.Chinese));
        Assert.Equal(7, t.Stats.Calls); // 3 ASR, 4 MT, 2 cache hits.
        Assert.Equal(0, t.Stats.Dropped);
    }

    [Fact]
    public async Task EnglishWithoutConfigurationWarnsWhileOriginalChatRemainsAvailable()
    {
        var messages = new List<Message>();
        var warnings = new List<string>();
        var t = new Translator(new ModelServices(""), messages.Add, warnings.Add, default);
        await t.ChatAsync(new("Team", "sender", "wait"), 0);
        await t.ChatAsync(new("Team", "sender", "???"), 100);
        Assert.True(Assert.Single(messages).OriginalOnly);
        Assert.Equal("???", messages[0].Original);
        Assert.Contains("模型配置", Assert.Single(warnings));
        Assert.Equal(0, t.Stats.Calls);
    }

    [Fact]
    public async Task FailedTranslationIsNotCachedAndSuccessfulRetryCanBeShared()
    {
        using var handler = new Hub { FailNext = true };
        using var client = new HttpClient(handler);
        var messages = new List<Message>();
        var warnings = new List<string>();
        var t = new Translator(new ModelServices("demo", client: client), messages.Add, warnings.Add, default);
        await t.ChatAsync(new("Team", "first", "go B"), 0);
        Assert.Empty(messages);
        Assert.Single(warnings);
        await t.ChatAsync(new("Team", "second", "go B"), 1);
        await t.ChatAsync(new("All", "third", "go B"), 2);
        Assert.Equal(new[]
            {
                Lexicon.Prompt("go B", dedicatedMt: true),
                Lexicon.Prompt("go B", dedicatedMt: true)
            }, handler.Prompts);
        Assert.Equal(new[] { "second", "third" }, messages.Select(m => m.Speaker));
        Assert.Equal(new[] { "Team", "All" }, messages.Select(m => m.Channel));
        Assert.NotEqual(messages[0].Id, messages[1].Id);
        Assert.Equal(1, t.Stats.Dropped);
    }

    [Fact]
    public async Task ContextSkipsWhispersAndShortAmbiguousCallsBypassStaticCache()
    {
        using var handler = new Hub();
        using var client = new HttpClient(handler);
        List<Message> messages = [];
        var t = new Translator(new ModelServices("demo", client: client), messages.Add, Assert.Fail, default);

        await t.ChatAsync(new("密语", "SecretNick", "private secret"), 1);
        await t.ChatAsync(new("TEAM", "PlayerOne", "here"), 2);
        await t.ChatAsync(new("TEAM", "PlayerTwo", "two mid"), 3);
        await t.ChatAsync(new("TEAM", "PlayerThree", "here"), 4);

        Assert.Equal(4, handler.Prompts.Count);
        Assert.DoesNotContain("SecretNick", handler.Prompts[1]);
        Assert.DoesNotContain("private secret", handler.Prompts[1]);
        Assert.DoesNotContain("PlayerOne", handler.Prompts[2]);
        Assert.Contains("two mid => 模拟译文", handler.Prompts[3]);
    }
}
