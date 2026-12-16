namespace Wayu.Tests;

public class ChatTests
{
    [Theory]
    [InlineData("藍 雲", "藍雲", true)]
    [InlineData("藍 雲", "蓝云", false)]
    [InlineData("Ｎｏｖａ ７", "nova7", true)]
    [InlineData("Nova", "Nova#1234", true)]
    [InlineData("Nova#AB12", "Nova", true)]
    [InlineData("Nova#AB12", "nova＃ab12", true)]
    [InlineData("Nova#AB12", "Nova#CD34", false)]
    [InlineData("Nova2", "Nova", false)]
    [InlineData("No", "Nova", false)]
    [InlineData("Other", "Nova", false)]
    [InlineData("Nova", "", false)]
    [InlineData("Nova", null, false)]
    [InlineData("#1234", "#1234", false)]
    public void MatchesOnlyTheConfiguredChatSender(string speaker, string? nickname, bool expected)
    {
        var row = Assert.Single(ChatParser.Parse([$"（隊伍）{speaker}：Nova, wait"]));
        Assert.Equal(expected, row.MatchesNickname(nickname));
    }

    [Theory]
    [InlineData("我", true)]
    [InlineData("我 （聖祈）", true)]
    [InlineData("我(Sage)", true)]
    [InlineData("我 ( 聖 祈 )", true)]
    [InlineData("我和你", false)]
    [InlineData("等我（聖祈）", false)]
    [InlineData("我（聖祈）2", false)]
    [InlineData("我（ ）", false)]
    [InlineData("我（聖祈", false)]
    [InlineData("聖祈", false)]
    public void OnlyTheFullSpeakerLabelIdentifiesTheLocalPlayer(string speaker, bool expected)
    {
        var line = Assert.Single(ChatParser.Parse([$"（隊伍）{speaker}：wait"]));
        var message = new Message(1, 1, Source.Chat, line.Speaker, line.Body, "等等");
        Assert.Equal(expected, message.FromSelf);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Nova")]
    public void AgentLabelNeedsNoNicknameAndIgnoredChineseStillAnchorsRepeats(string nickname)
    {
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = nickname }, new(""), messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        const string mine = "（隊伍）我 （聖祈）：wait";
        const string skipped = "（隊伍）我 （聖祈）：對面在繞後";
        var first = ChatParser.Parse(["今天", "（群組）Nova：wait", mine, skipped, "隊伍："]);
        session.AcceptScan(tracker, 5, first, 10);
        session.AcceptScan(tracker, 2, ChatParser.Parse([skipped, mine]), 20);
        session.AcceptScan(tracker, 2, ChatParser.Parse([skipped, mine]), 30);

        Assert.Equal(new[] { nickname == "Nova", true, true }, messages.Select(m => m.FromSelf));
        Assert.Equal(new long[] { 10, 10, 20 }, messages.Select(m => m.At));
        Assert.All(messages, m => Assert.Equal("wait", m.Original));
        Assert.Equal(0, session.Translator.Stats.Calls);
    }

    [Fact]
    public void OwnAndOtherPlayersCanSendIdenticalMessagesWithoutChangingAlignment()
    {
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = "Nova" }, new(""), messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        var rows = ChatParser.Parse(["(隊伍) NOVA: go B", "(隊伍) Nova2: go B", "(隊伍) NOVA: go B"]);
        session.AcceptScan(tracker, 3, rows, 10);
        session.AcceptScan(tracker, 3, rows, 20);
        session.AcceptScan(tracker, 4, [.. rows, rows[0]], 30);
        Assert.Equal("NOVA", rows[0].Speaker);
        Assert.Equal(new[] { "我", "Nova2", "我", "我" }, messages.Select(m => m.Speaker));
        Assert.Equal(new[] { true, false, true, true }, messages.Select(m => m.FromSelf));
        Assert.All(messages, m => Assert.Equal("去 B 点", m.Translation));
        Assert.Equal(0, session.Translator.Stats.Calls);
    }

    [Theory]
    [InlineData("（隊伍）聖祈：go B", "go B", ActionKind.Translate)]
    [InlineData("（群組）玩家123：wait for me", "wait for me", ActionKind.Translate)]
    [InlineData("(群组) 我: 對面在繞後", "對面在繞後", ActionKind.Ignore)]
    [InlineData("(新頻道) 玩家: wait", "wait", ActionKind.Translate)]
    [InlineData("[Squad 2] Player Name: all: wait", "all: wait", ActionKind.Translate)]
    [InlineData("〈臨時〉廣播: go B", "go B", ActionKind.Translate)]
    [InlineData("(All) Another: Hello", "Hello", ActionKind.Translate)]
    [InlineData("（全體）我：wait", "wait", ActionKind.Translate)]
    [InlineData("【系統】System: disconnected", "disconnected", ActionKind.Translate)]
    [InlineData("(密語) 玩家: go B", "go B", ActionKind.Translate)]
    [InlineData("[Private] Player: broadcast", "broadcast", ActionKind.Translate)]
    [InlineData("[Team] Mia: Don't rotate", "Don't rotate", ActionKind.Translate)]
    [InlineData("【隊伍】聖祈：對面在繞後", "對面在繞後", ActionKind.Ignore)]
    [InlineData("(队伍) Sage: 等一下", "等一下", ActionKind.Ignore)]
    [InlineData("(隊伍) 小明: 别 peek，等我", "别 peek,等我", ActionKind.Ignore)]
    [InlineData("(隊伍) A: 對面在 B", "對面在 B", ActionKind.Ignore)]
    [InlineData("(隊伍) A: wait 𠮷", "wait 𠮷", ActionKind.Ignore)]
    [InlineData("(Team) Skye: 123", "123", ActionKind.Ignore)]
    public void ClassifiesBodyOnly(string raw, string body, ActionKind expected)
    {
        var row = Assert.Single(ChatParser.Parse([raw]));
        Assert.True(row.Eligible);
        Assert.Equal(body, row.Body);
        Assert.Equal(expected, Language.Classify(row.Body, Source.Chat));
    }

    [Theory]
    [InlineData("(廣播) 我為隊友購買了裝備")]
    [InlineData("(广播) 我为队友购买了装备")]
    [InlineData("(廣播) 玩家: wait")]
    [InlineData("[Broadcast] Player: wait")]
    [InlineData("群組：note: wait")]
    [InlineData("群组 : note: wait")]
    [InlineData("任意頻道：note: wait")]
    [InlineData("(群組) ：wait")]
    [InlineData("亂碼：possibly private")]
    public void BroadcastsAndIncompleteHeadersAreSkipped(string text)
    {
        Assert.Empty(new ChatTracker().Advance(ChatParser.Parse([text])));
    }
    [Fact]
    public void BroadcastsKeepTheirPlaceDuringAlignment()
    {
        var tracker = new ChatTracker();
        const string first = "(新頻道) 玩家: wait", excluded = "(廣播) 玩家: wait";
        var rows = ChatParser.Parse([first, excluded]);
        Assert.Equal(2, rows.Count);
        Assert.Single(tracker.Advance(rows));
        Assert.Single(tracker.Advance(ChatParser.Parse([excluded, first])));
        Assert.Empty(tracker.Advance(ChatParser.Parse([excluded, first])));
    }
    [Fact]
    public async Task PartyCalloutSurvivesOcrSpacingAndIgnoresInputLine()
    {
        var tracker = new ChatTracker();
        var rows = ChatParser.Parse(["今天", "(群組)玩家123:goB", "群組："]);
        var line = Assert.Single(tracker.Advance(rows));
        Assert.Equal("群組", line.Channel);
        Assert.Equal("玩家123", line.Speaker);
        List<Message> result = [];
        var translator = new Translator(new ModelServices(""), result.Add, Assert.Fail, default);
        await translator.ChatAsync(line, 1);
        Assert.Equal("去 B 点", Assert.Single(result).Chinese);
        Assert.Equal(0, translator.Stats.Calls);

        const string spaced = "(群组) 玩家123: go B";
        Assert.Empty(tracker.Advance(ChatParser.Parse([spaced, "群組：note: wait"])));
        Assert.Single(tracker.Advance(ChatParser.Parse([spaced, spaced])));
    }
    [Theory]
    [InlineData("GoA!", "Go A")]
    [InlineData("goC", "go C")]
    [InlineData("gob", "gob")]
    [InlineData("goBack", "goBack")]
    public void OnlySplitStandaloneSiteCallouts(string body, string expected)
    {
        Assert.Equal(expected, Lexicon.Key(body));
    }
    [Fact]
    public async Task OwnTextFollowsTheSamePolicy()
    {
        var rows = ChatParser.Parse(["(隊伍) 我：go B", "[Team] You: wait", "(队伍) 我: 好的", "(隊伍) 我: 别 peek", "(廣播) 我發出訊息"]);
        List<Message> result = [];
        var t = new Translator(new ModelServices(""), result.Add, Assert.Fail, default);
        foreach (var line in new ChatTracker().Advance(rows)) await t.ChatAsync(line, 1);
        Assert.Equal(new[] { "去 B 点", "等等" }, result.Select(m => m.Chinese));
        Assert.Equal("我", result[0].Speaker);
    }
    [Fact]
    public void TenFramesRealRepeatAndReopening()
    {
        var tracker = new ChatTracker();
        string first = "(隊伍) 聖祈: go B", next = "(隊伍) 蘇法: wait";
        ChatLine[] Add(params string[] lines) => tracker.Advance(ChatParser.Parse(lines)).ToArray();
        Assert.Single(Add(first));
        for (int i = 0; i < 9; i++) Assert.Empty(Add(first));
        Assert.Single(Add(first, first));
        Assert.Empty(Add());
        Assert.Empty(Add(first, first));
        Assert.Single(Add(first, first, next));
        Assert.Single(Add(first, next, first));
        Assert.Empty(Add(next, first));
        Assert.Empty(Add(first, next, first));
        Assert.Single(Add(first, next, first, "(隊伍) 蘇法: go B"));
    }
    [Fact]
    public void TogglingDisjointFragmentsDoesNotReplayHistory()
    {
        var tracker = new ChatTracker();
        ChatLine[] Scan(params string[] bodies) => tracker.Advance(
            bodies.Select(body => new ChatLine("群组", "玩家", body)).ToArray()).ToArray();

        Assert.Equal(3, Scan("go A", "wait", "go B").Length);
        Assert.Single(Scan("watch flank"));
        for (int i = 0; i < 10; i++)
        {
            Assert.Empty(Scan("go A"));
            Assert.Empty(Scan());
            Assert.Empty(Scan("watch flank"));
            Assert.Empty(Scan("wait", "go B"));
        }
        Assert.Empty(Scan("go A", "wait", "go B", "watch flank"));
        Assert.Equal("go A", Assert.Single(Scan("go B", "watch flank", "go A")).Body);
        Assert.Single(Scan("watch flank", "go A", "go A"));
    }

    [Fact]
    public void AlternatingSingleRowCropsStayQuietUntilAnotherOccurrenceAppears()
    {
        var tracker = new ChatTracker();
        var a = new ChatLine("群组", "玩家", "go B");
        var b = new ChatLine("群组", "玩家", "wait");
        Assert.Single(tracker.Advance([a]));
        Assert.Single(tracker.Advance([b]));
        for (int i = 0; i < 6; i++)
        {
            Assert.Empty(tracker.Advance([a]));
            Assert.Empty(tracker.Advance([b]));
        }
        Assert.Empty(tracker.Advance([a, b]));
        Assert.Single(tracker.Advance([b, a]));
        Assert.Single(tracker.Advance([a, b]));
        Assert.Single(tracker.Advance([b, b]));
        Assert.Single(tracker.Advance([b, b with { Speaker = "队友" }]));
    }

    [Fact]
    public void RestoredHistoryWithANewTailOnlyAddsTheTail()
    {
        var tracker = new ChatTracker();
        var a = new ChatLine("群组", "甲", "go B");
        var b = new ChatLine("群组", "乙", "wait");
        var c = new ChatLine("群组", "甲", "watch flank");
        var d = new ChatLine("群组", "乙", "go C");
        Assert.Equal(3, tracker.Advance([a, b, c]).Count());
        Assert.Single(tracker.Advance([d]));
        Assert.Equal(b, Assert.Single(tracker.Advance([a, b, c, b])));
        Assert.Empty(tracker.Advance([d]));
        Assert.Empty(tracker.Advance([a, b, c, b]));
    }

    [Fact]
    public void ExpandingHistoryKeepsTheMostRecentMatchedRow()
    {
        var tracker = new ChatTracker();
        var a = new ChatLine("群组", "甲", "go B");
        var b = new ChatLine("群组", "乙", "wait");
        var c = new ChatLine("群组", "甲", "watch flank");
        var d = new ChatLine("群组", "乙", "go C");
        Assert.Equal(3, tracker.Advance([a, b, c]).Count());
        Assert.Equal(d, Assert.Single(tracker.Advance([c, d])));
        Assert.Equal(a, Assert.Single(tracker.Advance([a, b, c, d, a])));
    }

    [Fact]
    public void ChangingOneTailRowDoesNotReplayTheUnchangedPrefix()
    {
        var tracker = new ChatTracker();
        var a = new ChatLine("群组", "甲", "wait");
        var b = new ChatLine("群组", "乙", "go A");
        var c = b with { Body = "go B" };
        Assert.Equal(2, tracker.Advance([a, b]).Count());
        Assert.Equal(c, Assert.Single(tracker.Advance([a, c])));
        Assert.Empty(tracker.Advance([a, b]));
        Assert.Empty(tracker.Advance([a, c]));
        Assert.Equal(b, Assert.Single(tracker.Advance([a, c, b])));
    }

    [Fact]
    public void WrapAndBroadcastStaySeparate()
    {
        var rows = ChatParser.Parse(["(隊伍) 聖祈: They are", "rotating B", "(广播) 发出提示"]);
        Assert.Equal("They are rotating B", Assert.Single(new ChatTracker().Advance(rows)).Body);
    }
    [Fact]
    public void LatestThreeCaptionsKeepRepostsAndIgnoreLateOlderResults()
    {
        var timeline = new Timeline();
        var chat = new Message(1, 10, Source.Chat, "甲", "wait", "等等");
        timeline.Add(chat);
        timeline.Add(chat with { Id = 3, At = 30 });
        timeline.Add(chat with { Id = 4, At = 30 });
        var voice = new Message(2, 20, Source.Voice, "队友", "Two mid", "中路两个");
        var rows = timeline.Add(voice);
        Assert.Equal(new long[] { 2, 3, 4 }, rows.Select(r => r.Message.Id));
        Assert.Equal(new string?[] { null, null, "wait" }, rows.Select(r => r.English));
        Assert.Equal(rows, timeline.Add(chat));
        Assert.Equal(rows, timeline.Add(voice));
        Assert.Equal(3, CaptionBoard.Sample().Length);
    }

    [Fact]
    public void HistoryKeepsEightInEventOrderEvenWhenOnlyThreeAreVisible()
    {
        var timeline = new Timeline(Timeline.HistoryCapacity);
        var chat = new Message(1, 1, Source.Chat, "甲", "wait", "等等");
        Assert.Empty(timeline.Recent(8));
        foreach (int id in new[] { 1, 2, 4, 5, 6, 8, 9, 10 })
            Assert.InRange(timeline.Add(chat with { Id = id, At = id }, 3).Length, 1, 3);
        var normal = timeline.Add(new(7, 6, Source.Voice, "我", "Go B", "去 B 点"), 3);
        Assert.Equal(new long[] { 8, 9, 10 }, normal.Select(c => c.Message.Id));
        Assert.Equal(normal, timeline.Add(chat with { Id = 3, At = 3 }, 3));
        Assert.Equal(normal, timeline.Add(chat, 3));
        var history = timeline.Recent(8);
        Assert.Equal(Enumerable.Range(3, 8).Select(i => (long)i), history.Select(c => c.Message.Id));
        Assert.Equal("去 B 点", history[4].Message.Chinese);
        Assert.Equal("wait", Assert.Single(history, c => c.Latest).English);
        Assert.All(history[..^1], c => Assert.Null(c.English));
        Assert.Equal(history, timeline.Add(chat with { Id = 8, At = 8 }));
        Assert.False(timeline.Contains(2));
        timeline.Clear();
        Assert.Empty(timeline.Recent(8));
    }
    [Fact]
    public void LateVoiceDoesNotStealLatest()
    {
        var t = new Timeline();
        var newer = new Message(1, 400, Source.Chat, "聖祈", "Wait", "等等");
        t.Add(newer);
        var older = new Message(2, 110, Source.Voice, "队友", "Go B", "去 B 点");
        var rows = t.Add(older);
        Assert.Null(rows[0].English);
        Assert.Equal("Wait", rows[1].English);
        Assert.Equal(2, t.Add(older).Length);
    }

    [Fact]
    public async Task HundredSyntheticChatEvents()
    {
        var rows = new List<Message>();
        var tx = new Translator(new ModelServices(""), rows.Add, _ => Assert.Fail(), default);
        var tracker = new ChatTracker();
        var buffer = new List<string>();
        for (int i = 0; i < 100; i++)
        {
            string text = i switch { < 40 => "go B", < 60 => "對面在繞後", < 75 => "对面在绕后", < 90 => "等等 go", _ => "wait" };
            buffer.Add($"({(i < 90 ? "全部" : "廣播")}) 玩家{i}: {text}");
            if (buffer.Count > 5) buffer.RemoveAt(0);
            foreach (var line in tracker.Advance(ChatParser.Parse(buffer))) await tx.ChatAsync(line, i);
        }
        Assert.Equal(40, rows.Count);
        Assert.Equal(Enumerable.Range(0, 40).Select(x => (long)x), rows.Select(x => x.At));
        Assert.All(rows, r => Assert.Equal("去 B 点", r.Chinese));
        Assert.Equal(0, tx.Stats.Calls);
    }
}
