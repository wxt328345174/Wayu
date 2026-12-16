using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Wayu.Tests;

public class CalloutTests
{
    [Theory]
    [InlineData("Tumid.", "Two mid", "中路两个")]
    [InlineData("Too mid!", "Two mid", "中路两个")]
    [InlineData("TOO MID, one bee.", "Two mid, one B", "中路两个，B 点一个")]
    [InlineData("２mid，１Ｂ。", "Two mid, one B", "中路两个，B 点一个")]
    [InlineData("Three on B site.", "Three B", "B 点三个")]
    [InlineData("Two on a side.", "Two A", "A 点两个")]
    [InlineData("Hold be long.", "Hold B long", "守住 B 长道")]
    [InlineData("Watch see short.", "Watch C short", "注意 C 短道")]
    [InlineData("All be.", "All B", "全在 B 点")]
    [InlineData("3A main", "Three A main", "A 主道三个")]
    [InlineData("One at C long", "One C long", "C 长道一个")]
    [InlineData("One bee", "One B", "B 点一个")]
    [InlineData("One see", "One C", "C 点一个")]
    [InlineData("Two sea", "Two C", "C 点两个")]
    [InlineData("Two guys on A site", "Two A", "A 点两个")]
    [InlineData("One enemy B-main", "One B main", "B 主道一个")]
    [InlineData("1CT", "One CT", "防守方出生点一个")]
    [InlineData("One C.T.", "One CT", "防守方出生点一个")]
    [InlineData("Two mid, one behind", "Two mid, one behind", "中路两个，身后一个")]
    [InlineData("Do not rotate", "Don't rotate", "别转点")]
    [InlineData("One C T", "One CT", "防守方出生点一个")]
    [InlineData("1 in heaven and 2 mid, one B", "One heaven, two mid, one B", "高台一个，中路两个，B 点一个")]
    [InlineData("Four C", "Four C", "C 点四个")]
    [InlineData("Five A", "Five A", "A 点五个")]
    [InlineData("Go to mid!", "Go mid", "去中路")]
    [InlineData("Rotate to sea", "Rotate C", "转 C")]
    [InlineData("Rotate to see.", "Rotate C", "转 C")]
    [InlineData("Don't rotate to see.", "Don't rotate C", "别转 C")]
    [InlineData("Rotate to be.", "Rotate B", "转 B")]
    [InlineData("Don’t peak.", "Don't peek", "别露头")]
    [InlineData("Do not rotate B", "Don't rotate B", "别转 B")]
    [InlineData("Don't go to A", "Don't go A", "别去 A 点")]
    [InlineData("Spike down B", "Spike down B", "B 点掉包了")]
    public void EntireReportGetsBilingualResult(string heard, string english, string chinese)
    {
        var clauses = VoiceCallouts.Restore(heard);
        Assert.NotNull(clauses);
        Assert.Equal(english, string.Join(", ", clauses.Select(c => c.English)), ignoreCase: true);
        Assert.Equal(chinese, string.Join("，", clauses.Select(Lexicon.Translate)));
    }

    [Theory]
    [InlineData("too long")]
    [InlineData("to be")]
    [InlineData("for a")]
    [InlineData("Won mid")]
    [InlineData("Whole domain.")]
    [InlineData("Gobi.")]
    [InlineData("Two on each side.")]
    [InlineData("Don't guess")]
    [InlineData("To be or not to be.")]
    [InlineData("For C.")]
    [InlineData("No one B")]
    [InlineData("too short")]
    [InlineData("Go see")]
    [InlineData("Go to see")]
    [InlineData("Don't rotate to see them.")]
    [InlineData("We need to be patient.")]
    [InlineData("Wait for a second.")]
    [InlineData("The whole domain.")]
    [InlineData("Whole domain name")]
    [InlineData("To see.")]
    [InlineData("Won a")]
    [InlineData("too be")]
    [InlineData("One moment")]
    [InlineData("Two enemies remaining")]
    [InlineData("Not two mid")]
    [InlineData("I want to be")]
    [InlineData("Watch out for a")]
    [InlineData("Waiting for a friend")]
    [InlineData("Go to be main")]
    [InlineData("I said go to mid")]
    [InlineData("Don't go to mid yet")]
    [InlineData("One A, two B, one C, one mid")]
    [InlineData("It's too long.")]
    [InlineData("Three people somewhere")]
    [InlineData("Don't peak until I am there")]
    [InlineData("don't go")]
    [InlineData("Don't rotate to B yet")]
    [InlineData("Go to B together")]
    [InlineData("It's too mid for me")]
    [InlineData("No one mid")]
    [InlineData("Tumid tissue")]
    [InlineData("Two mid, not one B")]
    [InlineData("One A or B")]
    [InlineData("Three B, two A, one mid")]
    [InlineData("Two mid and")]
    [InlineData("1.5 mid")]
    [InlineData("12B")]
    [InlineData("Two mid?")]
    [InlineData("one B 40 HP")]
    [InlineData("one mid, 先等")]
    [InlineData("two mid, B clear")]
    [InlineData("They went to mid")]
    [InlineData("One B. Don't rotate.")]
    [InlineData("Go to be")]
    [InlineData("See")]
    [InlineData("Bee")]
    [InlineData("")]
    public void UncertainOrIncompleteReportsRemainUntouched(string words) => Assert.Null(VoiceCallouts.Restore(words));

    [Theory]
    [InlineData("To mid.", "疑似中路")]
    [InlineData("To be main.", "疑似 B 主道")]
    [InlineData("To a main.", "疑似 A 主道")]
    public void AmbiguousDirectionsNeverInventACount(string text, string expected)
    {
        var match = Assert.Single(VoiceCallouts.Restore(text)!);
        Assert.True(match.Tentative);
        Assert.Equal(expected, Lexicon.Translate(match));
        Assert.Null(VoiceCallouts.Restore("Wait " + text));
    }

    [Fact]
    public void SharedLocationsAgreeWithCloudHintsWithoutExtendingChat()
    {
        foreach (string word in new[] { "mid", "ct", "flank", "behind", "heaven", "long", "short" })
        {
            string translation = Lexicon.Places[word];
            Assert.Contains($"{word} 翻译成 {translation}", Lexicon.Prompt(word));
            Assert.Equal(translation + "三个", Lexicon.Translate(new("three", word)));
        }
        Assert.False(Lexicon.Phrases.ContainsKey("three mid"));
        Assert.False(Lexicon.Phrases.ContainsKey("2A"));
        Assert.False(Lexicon.Phrases.ContainsKey("too mid"));
    }

    sealed class Hub(params string[] results) : HttpMessageHandler
    {
        int offset;
        public readonly List<string> Prompts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/sentence_recognition"))
                return new() { Content = JsonContent.Create(new { output = new { text = results[offset++] } }) };
            using var data = JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync(ct));
            Prompts.Add(data.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "云端结果" } } } }) };
        }
    }

    [Fact]
    public async Task UncertainDirectionPreservesTheRawTextAndDoesNotEnterTheChatCache()
    {
        var handler = new Hub("To mid.", "To mid.");
        using var client = new HttpClient(handler);
        List<Message> messages = [];
        var t = new Translator(new ModelServices("demo", client: client), messages.Add, Assert.Fail, default);
        await t.VoiceAsync(new(0, 800, new byte[44 + 32 * 850]));
        await t.VoiceAsync(new(1000, 2600, new byte[44 + 32 * 1650]), true);
        await t.ChatAsync(new("TEAM", "队友", "To mid."), 3000);
        Assert.Equal("To mid.", messages[0].Original);
        Assert.Equal(new[] { "疑似中路", "疑似中路", "云端结果" }, messages.Select(m => m.Chinese));
        Assert.EndsWith("To mid.", Assert.Single(handler.Prompts));
        Assert.Equal(3, t.Stats.Calls);
    }

    [Fact]
    public async Task VoiceOnlyCorrectsBothLanesBeforeTheSharedCacheAndPreservesRepeats()
    {
        var handler = new Hub("Tumid.", "Too mid.", "Too mid.", "Two mid, not one B", "Two mid 别转", "中路两个");
        using var client = new HttpClient(handler);
        List<Message> messages = [];
        var t = new Translator(new ModelServices("demo", client: client), messages.Add, Assert.Fail, default);
        await t.ChatAsync(new("TEAM", "队友", "Tumid."), 10);
        for (int i = 1; i <= 6; ++i) await t.VoiceAsync(new(i * 100, i * 100 + 80, new byte[44 + 3200]), i == 2);
        await t.ChatAsync(new("TEAM", "队友", "Tumid."), 800);
        Assert.Collection(handler.Prompts, p => Assert.EndsWith("Tumid.", p), p => Assert.EndsWith("Two mid, not one B", p));
        Assert.Equal(8, t.Stats.Calls);
        Assert.Equal(0, t.Stats.Dropped);
        Assert.Equal(6, messages.Count);
        Assert.Equal(6, messages.Select(m => m.Id).Distinct().Count());
        Assert.Equal("云端结果", messages.First().Chinese);
        Assert.Equal("云端结果", messages.Last().Chinese);
        Assert.Equal("我", messages[2].Speaker);
        Assert.Equal("队友", messages[1].Speaker);
        Assert.Equal(280, messages[2].SoundEnd);
        Assert.All(messages.Skip(1).Take(3), m =>
        {
            Assert.Equal("Two mid", m.Original);
            Assert.Equal("中路两个", m.Chinese);
        });
    }
}
