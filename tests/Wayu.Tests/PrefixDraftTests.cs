using System.IO;

namespace Wayu.Tests;

public sealed class PrefixDraftTests
{
    static ChatHeader[] Hints => [ChatHeader.Unknown, ChatHeader.Team, ChatHeader.All];

    [Theory]
    [InlineData("隊伍：draft")]
    [InlineData("所有玩家：draft")]
    public void ActiveDraftNeverBecomesPlayerChat(string draft)
    {
        foreach (var hint in Hints)
            Assert.DoesNotContain(ChatParser.Parse(new OcrRow[] { new(draft, Ink: new(hint)) }),
                row => row.Eligible);
    }

    [Theory]
    [InlineData(" 隊 伍 ： d")]
    [InlineData("队伍: dr")]
    [InlineData("所有 玩家　：　dra")]
    [InlineData("全体: draft")]
    [InlineData("全體：draft")]
    [InlineData("全体玩家 : draft: more")]
    [InlineData("全體玩家: 【隊伍】Nova: draft")]
    [InlineData("群组: (所有玩家) 我: pasted message")]
    [InlineData("群 組: ［隊伍］Nova: paste")]
    [InlineData(" 密语 : draft ")]
    [InlineData("密語：draft : more")]
    [InlineData("隊伍：")]
    [InlineData("所有玩家：　")]
    public void InputPrefixVariantsCannotRegisterTranslateOrDisplay(string draft)
    {
        using var api = new OfflineChatStub();
        var displayed = new List<Message>();
        var session = new LiveSession(new(), api.Services, displayed.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        foreach (var hint in Hints)
        {
            var parsed = ChatParser.Parse(new OcrRow[] { new(draft, Ink: new(hint)) });
            Assert.DoesNotContain(parsed, row => row.Eligible);
            Assert.Empty(tracker.Advance(parsed, 0, out var state));
            Assert.Equal(0, state.Retained);
            session.AcceptScan(tracker, 1, parsed, 0);
            session.AcceptScan(tracker, 0, [], 100); // cancelled/closed
        }
        Assert.Equal(0, session.ChatRows);
        Assert.Empty(displayed);
        Assert.Empty(api.Prompts);
    }

    [Theory]
    [InlineData("隊伍", "队伍")]
    [InlineData("所有玩家", "全体")]
    public void SendingTheSameDraftCreatesExactlyOneFreshRequest(string channel, string canonical)
    {
        using var api = new OfflineChatStub();
        var displayed = new List<Message>();
        var session = new LiveSession(new(), api.Services, displayed.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        var hint = canonical == "队伍" ? ChatHeader.Team : ChatHeader.All;
        void Scan(long at, string text, ChatHeader ink, bool self = false) =>
            session.AcceptScan(tracker, 1, ChatParser.Parse(new OcrRow[] { new(text, Ink: new(ink, self)) }), at);
        Scan(0, channel + "：", hint);
        Scan(100, channel + " : wai", hint);
        Scan(200, channel + " : wait: mid", hint);
        session.AcceptScan(tracker, 0, [], 300);
        Assert.Empty(displayed);
        Assert.Empty(api.Prompts);
        Assert.Equal(0, session.ChatRows);
        // Closing the input bar doesn't hide the bottom real message; a second scan doesn't replay it.
        Scan(400, "（" + channel + "）我（角色甲）：wait: mid", hint, true);
        Scan(500, "（" + channel + "）我（角色甲）：wait: mid", ChatHeader.Unknown);
        session.AcceptScan(tracker, 0, [], 600);
        Scan(700, "（" + channel + "）我（角色甲）：wait: mid", hint, true);
        var sent = Assert.Single(displayed);
        Assert.Equal("wait: mid", sent.Original);
        Assert.True(sent.FromSelf);
        Assert.Equal(canonical, ChatLine.NormalizeChannel(sent.Channel!));
        Assert.Equal(1, session.ChatRows);
        Assert.Equal(new TranslationPlan().Compose("wait: mid", Source.Chat).Prompt, Assert.Single(api.Prompts));
    }

    [Fact]
    public void DraftBoundaryPreservesOnlyThePriorRealWrapAndNeverLogsTheDraft()
    {
        using var api = new OfflineChatStub();
        var displayed = new List<Message>();
        var directory = Directory.CreateTempSubdirectory("WayuDraftTests-");
        try
        {
            using var log = new LogWriter(directory.FullName) { Detailed = true };
            var session = new LiveSession(new(), api.Services, displayed.Add, _ => {}, Assert.Fail, default)
                { Log = log.NewSession() };
            var tracker = new ChatTracker();
            OcrRow[] rows = [new("", Ink: new(ChatHeader.System)),
                new("(隊伍) 我: wait"),
                new("for me", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
                new("隊伍：DraftSecret: !", Ink: new(ChatHeader.Team)),
                new("DraftContinuationSecret", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
                new("", Ink: new(ChatHeader.Broadcast))];
            var parsed = ChatParser.Parse(rows);
            var legitimate = Assert.Single(parsed, row => row.Eligible);
            Assert.Equal("wait for me", legitimate.Body);
            session.AcceptScan(tracker, rows.Length, parsed, 0);
            Assert.Equal("wait for me", Assert.Single(displayed).Original);
            Assert.Equal(new TranslationPlan().Compose("wait for me", Source.Chat).Prompt, Assert.Single(api.Prompts));
            Assert.DoesNotContain(log.Recent(), entry => entry.ToString().Contains("DraftSecret") ||
                entry.ToString().Contains("DraftContinuationSecret"));
        }
        finally
        {
            foreach (var file in directory.GetFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("（隊伍）Nova：請看隊伍：我到了", "請看隊伍:我到了")]
    [InlineData("（所有玩家）我：draft: keep", "draft: keep")]
    [InlineData("Nova: look at 隊伍: sent", "look at 隊伍: sent")]
    [InlineData("Team: replied", "replied")]
    public void ExactPrefixFilterDoesNotEraseSentMessages(string raw, string body)
    {
        foreach (var hint in Hints)
        {
            if (!raw.StartsWith("（", StringComparison.Ordinal) && hint == ChatHeader.Unknown) continue;
            var msg = Assert.Single(ChatParser.Parse(new OcrRow[] {new(raw, Ink: new(hint))}), row => row.Eligible);
            Assert.Equal(body, msg.Body);
        }
    }

    [Theory]
    [InlineData("隊伍")]
    [InlineData("所有玩家")]
    [InlineData("隊伍 draft")]
    [InlineData("所有玩家 jiahao")]
    [InlineData("群組 hello")]
    public void MissingColonChannelDraftBreaksWrapAndNeverAppendsToPreviousMessage(string draft)
    {
        foreach (var hint in Hints)
        {
            var rows = ChatParser.Parse(new OcrRow[]
            {
                new("(所有玩家) 珂樂芙: ez"),
                new(draft, Ink: new(hint)),
                new("trailing text", Ink: new(ChatHeader.Unknown, BodyOnly: true))
            });
            var actual = Assert.Single(rows, row => row.Eligible);
            Assert.Equal("ez", actual.Body);
        }
    }

    [Fact]
    public void DisjointRightNoiseAndSelfColoredRowDoNotWrapIntoPreviousMessage()
    {
        var previous = new OcrRow("(隊伍) 珂樂芙: ez", new SkiaSharp.SKRectI(10, 100, 180, 124));
        var disjointRight = new OcrRow("5", new SkiaSharp.SKRectI(280, 130, 300, 154), new ChatInk(ChatHeader.Unknown, BodyOnly: true));
        var selfRow = new OcrRow("我 jiahao", new SkiaSharp.SKRectI(10, 130, 140, 154), new ChatInk(ChatHeader.Unknown, Self: true));
        var parsed = ChatParser.Parse(new[] { previous, disjointRight, selfRow });
        Assert.Equal("ez", Assert.Single(parsed, row => row.Eligible).Body);
    }
}
