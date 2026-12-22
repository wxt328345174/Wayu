using System.Net.Http;

namespace Wayu.Tests;

public class ChatTests
{
    const string FullName = "星河星河星河月", ShortName = "星河星河月";
    static readonly ChatLine Anchor = new("队伍", "Echo", "watch flank");
    static ChatLine Said(string name, bool color = false) =>
        new("隊伍", name, "You can go Sage.") { ColorSelf = color };

    [Theory]
    [InlineData(false, ShortName, false)]
    [InlineData(true, ShortName, false)]
    [InlineData(false, "星河星河星月", false)]
    [InlineData(false, ShortName, true)]
    public void ConfirmedNicknameRepairsRepeatedGlyphLossWithoutRedispatch(bool correctFirst, string variant, bool yellow)
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        List<ChatAuthor> updates = [];
        var live = new LiveSession(new() { ChatNickname = FullName }, api.Services, shown.Add, _ => {}, Assert.Fail, default)
            { ChatAuthorChanged = updates.Add };
        var tracker = new ChatTracker();
        var full = Said(FullName);
        var partial = Said(variant, yellow);
        live.AcceptScan(tracker, 2, [Anchor, correctFirst ? full : partial], 10);
        var original = Assert.Single(shown);
        Assert.Equal(correctFirst || yellow, original.FromSelf);
        var preview = tracker.Evaluate([Anchor, full], FullName);
        Assert.False(preview.EmitTail);
        Assert.Empty(updates);
        Assert.Equal(correctFirst || yellow, original.FromSelf);
        live.AcceptScan(tracker, 2, [Anchor, full], 20);
        live.AcceptScan(tracker, 2, [Anchor, partial], 30);
        live.AcceptScan(tracker, 2, [Anchor, full], 40);
        Assert.Same(original, Assert.Single(shown));
        Assert.Equal((1L, 10L, "我", "You can go Sage", OfflineChatStub.Translation),
            (original.Id, original.At, original.Speaker, original.Original, original.Translation));
        if (correctFirst || yellow) Assert.Empty(updates);
        else Assert.Same(original.Author, Assert.Single(updates));
        Assert.Equal(2, tracker.Count);
        Assert.Equal(1, live.ChatRows);
        Assert.Single(api.Prompts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PendingColorFlipKeepsBestEvidenceAndFollowingPeer(bool colorFirst)
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var live = new LiveSession(new() { ChatNickname = FullName }, api.Services, shown.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        LiveSession.PendingChat? pending = null;
        void Frame(params ChatLine[] rows) => live.ProcessChatScan(tracker, ref pending,
            new([], rows.Length, 0, rows.Length, 0, 0), rows, live.Scans * 220, true);
        Frame(Said(ShortName, colorFirst));
        Assert.Empty(shown);
        Frame(Said(ShortName, !colorFirst));
        Assert.True(Assert.Single(shown).FromSelf);
        Frame(Said(ShortName), Said(FullName));
        Frame(Said(ShortName), Said(FullName));
        Frame(Said(ShortName), Said(FullName), Said("Other"));
        Frame(Said(ShortName), Said(FullName), Said("Other"));
        Assert.Equal(3, tracker.Count);
        Assert.Equal(new[] { "我", "我", "Other" }, shown.Select(m => m.Speaker));
        Assert.Single(api.Prompts);
    }

    [Fact]
    public void RapidAppendCanConfirmANameRepairWhileTheFirstTailIsPending()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var live = new LiveSession(new() { ChatNickname = FullName }, api.Services, shown.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        LiveSession.PendingChat? pending = null;
        void Frame(params ChatLine[] rows) => live.ProcessChatScan(tracker, ref pending,
            new([], rows.Length, 0, rows.Length, 0, 0), rows, live.Scans * 220, true);
        Frame(Anchor, Said(ShortName));
        var next = Said("Echo") with { Body = "thanks" };
        Frame(Anchor, Said(FullName), next);
        Assert.True(Assert.Single(shown).FromSelf);
        Assert.Equal(0, shown[0].At);
        Frame(Anchor, Said(ShortName), next);
        Assert.Equal(new[] { "我", "Echo" }, shown.Select(m => m.Speaker));
        Assert.Equal(3, tracker.Count);
        Assert.Equal(2, api.Prompts.Count);
    }

    [Fact]
    public void SimultaneousNameLossInAdjacentLinesKeepsTheirOrder()
    {
        var tracker = new ChatTracker();
        ChatLine[] Lines(string name) => [Said(name) with { Body = "wait a moment" }, Said(name)];
        Assert.Single(tracker.Advance(Lines(FullName), 0, out _, FullName));
        Assert.Empty(tracker.Advance(Lines(ShortName), 10, out _, FullName));
        Assert.Equal(2, tracker.Count);
    }

    [Fact]
    public async Task PendingTranslationUsesTheCorrectedAuthor()
    {
        using var handler = new DeferredChat();
        using var http = new HttpClient(handler);
        var ready = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = new LiveSession(new() { ChatNickname = FullName }, new("test", client: http),
            m => ready.TrySetResult(m), _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        var weak = Said(ShortName) with { Body = "older" };
        live.AcceptScan(tracker, 2, [Anchor, weak], 10);
        try
        {
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            live.AcceptScan(tracker, 2, [Anchor, weak with { Speaker = FullName }], 20);
            Assert.Equal(1, live.ChatRows);
            Assert.Equal(1, live.Translator.Stats.Calls);
        }
        finally { handler.Complete.TrySetResult(); }
        var message = await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(message.FromSelf);
        Assert.Equal(10, message.At);
    }

    [Fact]
    public void ExplicitConflictingTagCorrectsOnlyTheAnchoredColorGuess()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var live = new LiveSession(new() { ChatNickname = "Nova#A" }, api.Services, shown.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        var weak = Said("Other", true);
        var tagged = Said("Other#B", true);
        live.AcceptScan(tracker, 2, [Anchor, weak], 0);
        Assert.True(Assert.Single(shown).FromSelf);
        live.AcceptScan(tracker, 2, [Anchor, tagged], 100);
        live.AcceptScan(tracker, 2, [Anchor, weak], 200);
        Assert.Equal("Other#B", Assert.Single(shown).Speaker);
        live.AcceptScan(tracker, 3, [Anchor, tagged, Said("Other#C")], 300);
        Assert.Equal(new[] { "Other#B", "Other#C" }, shown.Select(m => m.Speaker));
    }

    [Theory]
    [InlineData("Player1", "Player2", false)]
    [InlineData("Player1", "Player2", true)]
    [InlineData("Nova#A", "Nova#B", true)]
    [InlineData("Nova#I", "Nova#L", false)]
    [InlineData("我", "甲", true)]
    [InlineData(FullName, ShortName, false)]
    [InlineData(FullName, "星河星河星河日", true)]
    public void EqualTextFromDistinctVisiblePlayersSurvivesClipping(string first, string second, bool color)
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var live = new LiveSession(new() { ChatNickname = FullName }, api.Services, shown.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        var a = Said(first, color);
        var b = Said(second, color);
        live.AcceptScan(tracker, 2, [Anchor, a], 0);
        live.AcceptScan(tracker, 3, [Anchor, a, b], 100);
        live.AcceptScan(tracker, 2, [Anchor, b], 200);
        live.AcceptScan(tracker, 2, [Anchor, a], 300);
        Assert.Equal(new long[] { 0, 100 }, shown.Select(m => m.At));
        Assert.NotSame(shown[0].Author, shown[1].Author);
        Assert.Equal(3, tracker.Count);
        Assert.Single(api.Prompts);
    }

    [Fact]
    public void SimilarNamesAloneCannotBridgeSendersChannelsOrUnrelatedContexts()
    {
        var full = Said(FullName);
        var other = Said(ShortName);
        foreach (var rows in new ChatLine[][] { [other], [Anchor with { Body = "new" }, other],
            [Anchor, other with { Channel = "全体" }], [Anchor, other with { Body = "You can go Sage now." }],
            [Anchor, Said("星河星河星河日")], [Anchor, Said(FullName + "#B")] })
        {
            var tracker = new ChatTracker();
            tracker.Advance([Anchor, full], 0, out _, FullName + "#A");
            Assert.Same(rows[^1], Assert.Single(tracker.Advance(rows, 100, out _, FullName + "#A")));
        }
    }

    [Fact]
    public async Task ColoredSelfDeduplicatesWithinOneChannelWhileTranslationIsPending()
    {
        using var handler = new DeferredChat();
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var completed = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new LiveSession(new(), new ModelServices("test-key", client: http),
            message => completed.TrySetResult(message), _ => {}, Assert.Fail, cancellation.Token);
        var tracker = new ChatTracker();
        const string body = "older";
        void Scan(long at, params OcrRow[] rows) =>
            session.AcceptScan(tracker, rows.Length, ChatParser.Parse(rows), at);
        Scan(0, new OcrRow("(队伍) 我: " + body, Ink: new(ChatHeader.Team, Self: true)));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            var corrected = Assert.Single(ChatParser.Parse(new OcrRow[] {
                new("(隊伍) 找: " + body, Ink: new(ChatHeader.Team, Self: true))
            }));
            Assert.Equal("找", corrected.Speaker);
            Assert.Equal("隊伍", corrected.Channel);
            Assert.True(corrected.IsSelf(null));
            Scan(10, new OcrRow("", Ink: new(ChatHeader.Broadcast)));
            Scan(20, new OcrRow("(隊伍) 找: " + body, Ink: new(ChatHeader.Team, Self: true)));
            Scan(30, new OcrRow("(队伍) 我: " + body, Ink: new(ChatHeader.Team)));
            Assert.Equal(1, session.ChatRows);
            Assert.Equal(1, session.Translator.Stats.Calls);
            handler.Complete.TrySetResult();
            var displayed = await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(displayed.FromSelf);
            Assert.Equal("我", displayed.Speaker);
            Assert.Equal(body, displayed.Original);
            Assert.Equal("队伍", displayed.Channel);
        }
        finally { handler.Complete.TrySetResult(); }
    }

    [Theory]
    [InlineData("队伍", "我", "全體", "我")]
    [InlineData("所有玩家", "Nova#A", "隊伍", "我（角色甲）")]
    [InlineData("隊伍", "我", "全体玩家", "找")]
    public async Task RapidSelfRepostAcrossChannelsSharesOnlyTheInFlightTranslation(
        string firstChannel, string firstSpeaker, string nextChannel, string nextSpeaker)
    {
        using var handler = new DeferredChat();
        using var http = new HttpClient(handler);
        var ready = new TaskCompletionSource<Message[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeline = new Timeline();
        void Display(Message message)
        {
            lock (timeline)
            {
                var visible = timeline.Add(message);
                if (visible.Length == 2) ready.TrySetResult(visible.Select(row => row.Message).ToArray());
            }
        }
        var session = new LiveSession(new() { ChatNickname = "Nova#A" }, new("test", client: http),
            Display, _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        LiveSession.PendingChat? pending = null;
        void Scan(long at, params OcrRow[] rows) => session.ProcessChatScan(tracker, ref pending,
            new(rows, rows.Length, 0, rows.Length, 0, 0), ChatParser.Parse(rows), at, changed: true);
        var first = new OcrRow($"({firstChannel}) {firstSpeaker}: older");
        var next = new OcrRow($"({nextChannel}) {nextSpeaker}: older",
            Ink: nextSpeaker == "找" ? new(ChatHeader.Team, Self: true) : default);
        Scan(10, first);
        Assert.Equal(0, session.ChatRows);
        try
        {
            Scan(230, first, next);
            Assert.Equal(1, session.ChatRows);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Scan(450, first, next);
            Scan(670, first, next);
            Scan(890, next);
            Assert.Equal(2, session.ChatRows);
            Assert.Equal(2, tracker.Count);
            Assert.Equal(1, session.Translator.Stats.Calls);
        }
        finally { handler.Complete.TrySetResult(); }
        var messages = await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(new[] { firstChannel, nextChannel }, messages.Select(m => m.Channel));
        Assert.Equal(new long[] { 10, 230 }, messages.Select(m => m.At));
        Assert.NotEqual(messages[0].Id, messages[1].Id);
        Assert.NotSame(messages[0].Author, messages[1].Author);
        Assert.All(messages, m =>
        {
            Assert.True(m.FromSelf);
            Assert.Equal("older", m.Original);
            Assert.Equal(OfflineChatStub.Translation, m.Translation);
        });
    }

    [Fact]
    public void InitialCrossChannelSelfHistoryRegistersBothRowsButOnlyDisplaysTheTail()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [];
        var session = new LiveSession(new() { ChatChineseFilter = false }, api.Services, shown.Add, _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        LiveSession.PendingChat? pending = null;
        void Scan(params OcrRow[] rows) => session.ProcessChatScan(tracker, ref pending,
            new(rows, rows.Length, 0, rows.Length, 0, 0), ChatParser.Parse(rows), session.Scans * 220L, true);
        var team = new OcrRow("(隊伍) 我: 收到");
        var all = new OcrRow("(所有玩家) 我: 收到");
        Scan(team, all);
        Assert.Empty(shown);
        Scan(team, all);
        Scan(team);
        Scan(team, all);
        Assert.Equal(2, tracker.Count);
        var tail = Assert.Single(shown);
        Assert.True(tail.FromSelf);
        Assert.Equal("所有玩家", tail.Channel);
        Assert.True(tail.OriginalOnly);
        Assert.Empty(api.Prompts);
    }

    [Fact]
    public void ColorCannotOverrideAnExplicitChannelOrConflictingRiotId()
    {
        var rows = ChatParser.Parse(new OcrRow[]
        {
            new("(全體) 找: stand by", Ink: new(ChatHeader.Team, Self: true)),
            new("(私聊) Nova#456（角色甲）: stand by", Ink: new(ChatHeader.All, Self: true)),
            new("(新频道) Peer: hold", Ink: new(ChatHeader.All)),
            new("Planet: hold", Ink: new(ChatHeader.All))
        });
        Assert.Equal(4, rows.Count);
        Assert.Equal("全體", rows[0].Channel);
        Assert.True(rows[0].IsSelf("Nova#123"));
        Assert.Equal("私聊", rows[1].Channel);
        Assert.False(rows[1].IsSelf("Nova#123"));
        Assert.Equal("新频道", rows[2].Channel);
        Assert.False(rows[2].IsSelf("Nova#123"));
        Assert.Equal("全体", ChatLine.NormalizeChannel(rows[3].Channel));
    }

    [Fact]
    public void ColorFilteredBlankHeaderBlocksWhiteContinuations()
    {
        var rows = ChatParser.Parse(new OcrRow[]
        {
            new("(隊伍) 角色甲: we are"),
            new("rotating now", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
            new("", Ink: new(ChatHeader.Broadcast)),
            new("this must not append", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
            new("", Ink: new(ChatHeader.System)),
            new("this must not append either", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
            new("", Ink: new(ChatHeader.Party)),
            new("nor should party continuation", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
            new("(队伍) 角色乙: go B")
        });
        Assert.Equal(new[] { "we are rotating now", "go B" },
            rows.Where(row => row.Eligible).Select(row => row.Body));
    }

    [Fact]
    public void ColorHintsDoNotCollapseDifferentPlayersOrChannelsInSharedTranslationCache()
    {
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new(),api.Services,messages.Add,_=>{},Assert.Fail,default);
        var tracker = new ChatTracker();
        void Scan(long time, string text, ChatHeader header) => session.AcceptScan(tracker,1,
            ChatParser.Parse(new OcrRow[] { new(text, Ink: new(header)) }),time);
        Scan(0, "(队伍) Player1: go B", ChatHeader.Team);
        Scan(100, "(队伍) Player2: go B", ChatHeader.Team);
        Scan(200, "(全体玩家) Player1: go B", ChatHeader.All);
        Assert.Equal(new[] {"Player1", "Player2", "Player1"}, messages.Select(m=>m.Speaker));
        Assert.Equal(new[] {"队伍", "队伍", "全体玩家"}, messages.Select(m=>m.Channel));
        Assert.All(messages, m => Assert.False(m.FromSelf));
        Assert.Single(api.Prompts);
    }

    [Theory]
    [InlineData("藍 雲", "藍雲", true)]
    [InlineData("藍 雲", "蓝云", false)]
    [InlineData("Ｎｏｖａ ７", "nova7", true)]
    [InlineData("Nova", "Nova#1234", true)]
    [InlineData("Nova#AB12", "Nova", true)]
    [InlineData("Nova#AB12", "nova＃ab12", true)]
    [InlineData("Nova#AB12", "Nova#CD34", false)]
    [InlineData("Nova #AB12 （角色甲）", "nova#AB12", true)]
    [InlineData("Nova#AB12(角色甲)", "nova#999", false)]
    [InlineData("Nova (角色甲)", "nova#AB12", true)]
    [InlineData("You", "you", true)]
    [InlineData("Me", "ME", true)]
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
    [InlineData("You", false)]
    [InlineData("Me", false)]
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
    public void AgentLabelNeedsNoNicknameAndChineseStillAnchorsRepeats(string nickname)
    {
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = nickname, ChatChineseFilter = false }, api.Services, messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        const string mine = "（隊伍）我 （聖祈）：wait";
        const string chinese = "（隊伍）我 （聖祈）：對面在繞後";
        var first = ChatParser.Parse(["今天", "（群組）Nova：ignored party", "（密語）Nova：wait", mine, chinese, "隊伍："]);
        session.AcceptScan(tracker, 1, [first[0]], 10);
        session.AcceptScan(tracker, 2, first.Take(2).ToArray(), 10);
        session.AcceptScan(tracker, 3, first.Take(3).ToArray(), 10);
        session.AcceptScan(tracker, 6, first, 10);
        session.AcceptScan(tracker, 2, ChatParser.Parse([chinese, mine]), 20);
        session.AcceptScan(tracker, 2, ChatParser.Parse([chinese, mine]), 30);

        Assert.Equal(new[] { nickname == "Nova", true, true }, messages.Select(m => m.FromSelf));
        Assert.Equal(new[] { "密語", "隊伍", "隊伍" }, messages.Select(m => m.Channel));
        Assert.Equal(new long[] { 10, 10, 10 }, messages.Select(m => m.At));
        Assert.Equal(new[] { "wait", "wait", "对面在绕后" }, messages.Select(m => m.Original));
        Assert.Equal(1, session.Translator.Stats.Calls);
    }

    [Fact]
    public void OwnAndOtherPlayersCanSendIdenticalMessagesWithoutChangingAlignment()
    {
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = "Nova" }, api.Services, messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        var rows = ChatParser.Parse(["(隊伍) NOVA: go B", "(隊伍) Nova2: go B", "(隊伍) NOVA: go B"]);
        session.AcceptScan(tracker, 1, [rows[0]], 10);
        session.AcceptScan(tracker, 2, rows.Take(2).ToArray(), 10);
        session.AcceptScan(tracker, 3, rows, 10);
        session.AcceptScan(tracker, 3, rows, 20);
        session.AcceptScan(tracker, 4, [.. rows, rows[0]], 30);
        Assert.Equal("NOVA", rows[0].Speaker);
        Assert.Equal(new[] { "我", "Nova2" }, messages.Select(m => m.Speaker));
        Assert.Equal(new[] { true, false }, messages.Select(m => m.FromSelf));
        Assert.All(messages, m => Assert.Equal(OfflineChatStub.Translation, m.Translation));
        Assert.Equal(1, session.Translator.Stats.Calls);
    }

    [Fact]
    public void CanonicalSelfIsUsedForTailAndNeighborBeforeDispatch()
    {
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = "Nova＃AB12" }, api.Services, messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        void Scan(long at, params string[] raw) => session.AcceptScan(tracker, raw.Length, ChatParser.Parse(raw), at);
        var first = Assert.Single(ChatParser.Parse(["(隊伍) Ｎｏｖａ #ab12: wait"]));
        session.AcceptScan(tracker, 1, [first], 0);
        Scan(220);
        Scan(440, "(廣播) 提示", "(队伍) 我（聖祈）: wait");
        Assert.Single(messages);
        Assert.True(messages[0].FromSelf);
        Assert.NotEqual("我", first.Speaker);
        Assert.Single(api.Prompts);
        Scan(660, "(队伍) 我 （角色甲）: wait", "(队伍) Sage: go B", "(廣播) note");
        Scan(770, "(隊伍) Ｎｏｖａ#AB12（角色甲）: wait");
        Assert.Equal(new[] {"wait","go B"}, messages.Select(m => m.Original));
        Scan(880, "(全體) Ｎｏｖａ#AB12（角色甲）: wait");
        Scan(1100, "(隊伍) Sage: go B");
        Assert.Equal(new[] {"wait","go B","wait"}, messages.Select(m => m.Original));
        Assert.Equal(new[] {true,false,true}, messages.Select(m => m.FromSelf));
        Assert.Equal(2, api.Prompts.Count);
    }

    [Theory]
    [InlineData("Nova#AB12", "(隊伍) Nova#CD34: wait")]
    [InlineData(null, "(隊伍) Nova#AB12: wait")]
    [InlineData(null, "(隊伍) You: wait")]
    [InlineData(null, "(隊伍) Me: wait")]
    [InlineData("Nova#AB12", "(隊伍) Nova2: wait")]
    public void DifferentTagOrUnsetNicknameDoesNotMergeWithSelf(string? nickname, string peer)
    {
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = nickname ?? "" }, api.Services, messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        session.AcceptScan(tracker, 1, ChatParser.Parse(["(队伍) 我: wait"]), 0);
        session.AcceptScan(tracker, 1, ChatParser.Parse([peer]), 220);
        Assert.Equal(new[] {true, false}, messages.Select(m => m.FromSelf));
        Assert.Single(api.Prompts);
    }

    [Fact]
    public void CacheReuseDoesNotCrossMatchChannelsOrReplaceCaptionIdentity()
    {
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = "Nova" }, api.Services, messages.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        void Scan(long at, params string[] raw) => session.AcceptScan(tracker, raw.Length, ChatParser.Parse(raw), at);
        Scan(0, "(密語) NOVA: Nova, wait");
        Assert.Single(messages);
        Scan(100, "(密语) 我: Nova, wait");
        Scan(220, "(隊伍) 我: Nova, wait");
        Scan(330, "(全體玩家) Nova（角色甲）: Nova, wait");
        Scan(440, "(队伍) Other: Nova, wait");
        Scan(490, "(隊伍) Peer: Nova, wait");
        Scan(550, "(所有玩家) Other: Nova, wait");
        Scan(600, "(全體) Other: Nova, wait");
        Scan(660, "(All) Other: Nova, wait");
        Assert.Equal(new[] {true,true,true,false,false,false,false}, messages.Select(m => m.FromSelf));
        Assert.Equal(new[] {"密語","隊伍","全體玩家","队伍","隊伍","所有玩家","ALL"}, messages.Select(m => m.Channel));
        Assert.Equal(new long[] {0,220,330,440,490,550,660}, messages.Select(m => m.At));
        var prompt = Assert.Single(api.Prompts);
        Assert.Equal(new TranslationPlan().Compose("Nova, wait", Source.Chat).Prompt, prompt);
        Assert.EndsWith("\nNova, wait", prompt);
        Assert.All(messages, m => Assert.Equal("Nova, wait", m.Original));
    }

    [Fact]
    public async Task OutOfOrderMockTranslationKeepsChannelAndOriginalCaptionTime()
    {
        using var handler = new DeferredChat();
        using var http = new HttpClient(handler);
        Timeline timeline = new();
        List<Message> displayed = [];
        var translator = new Translator(new ModelServices("test-key", client: http), message =>
        {
            displayed.Add(message);
            timeline.Add(message);
        }, Assert.Fail, default);
        Task older = translator.ChatAsync(new("All", "First", "older"), 10);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await translator.ChatAsync(new("Team", "Second", "newer"), 20);
        handler.Complete.TrySetResult();
        await older.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(new[] { "newer", "older" }, displayed.Select(m => m.Original));
        var rows = timeline.Recent(3);
        Assert.Equal(new[] {"older","newer"}, rows.Select(row => row.Message.Original));
        Assert.Equal(new[] {"All","Team"}, rows.Select(row => row.Message.Channel));
        Assert.Null(rows[0].Secondary);
        Assert.Equal("newer", rows[1].Secondary);
    }

    sealed class DeferredChat : HttpMessageHandler
    {
        internal int Calls;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if ((await request.Content!.ReadAsStringAsync(token)).Contains("older",StringComparison.Ordinal))
            {
                Started.TrySetResult();
                await Complete.Task.WaitAsync(token);
            }
            return new HttpResponseMessage
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[]
                    { new { message = new { content = OfflineChatStub.Translation } } } })
            };
        }
    }

    [Theory]
    [InlineData("（隊伍）聖祈：go B", "go B", ActionKind.Translate)]
    [InlineData("（密語）玩家123：wait for me", "wait for me", ActionKind.Translate)]
    [InlineData("(新頻道) 玩家: wait", "wait", ActionKind.Translate)]
    [InlineData("[Squad 2] Player Name: all: wait", "all: wait", ActionKind.Translate)]
    [InlineData("〈臨時〉廣播: go B", "go B", ActionKind.Translate)]
    [InlineData("(All) Another: Hello", "Hello", ActionKind.Translate)]
    [InlineData("（全體）我：wait", "wait", ActionKind.Translate)]
    [InlineData("【队伍】System: 系统有问题", "系统有问题", ActionKind.ShowOriginal)]
    [InlineData("(密語) 玩家: go B", "go B", ActionKind.Translate)]
    [InlineData("[Private] Player: broadcast", "broadcast", ActionKind.Translate)]
    [InlineData("[Broadcast] Player: wait", "wait", ActionKind.Translate)]
    [InlineData("[System] Player: wait", "wait", ActionKind.Translate)]
    [InlineData("[Team] Mia: Don't rotate", "Don't rotate", ActionKind.Translate)]
    [InlineData("【隊伍】聖祈：對面在繞後", "對面在繞後", ActionKind.ShowOriginal)]
    [InlineData("(队伍) Sage: 等一下", "等一下", ActionKind.ShowOriginal)]
    [InlineData("(隊伍) 小明: 别 peek，等我", "别 peek,等我", ActionKind.ShowOriginal)]
    [InlineData("(密語) 小明: go now 快", "go now 快", ActionKind.Translate)]
    [InlineData("(隊伍) A: 對面在 B", "對面在 B", ActionKind.ShowOriginal)]
    [InlineData("(隊伍) A: wait 𠮷", "wait 𠮷", ActionKind.Translate)]
    [InlineData("(Team) Skye: 123", "123", ActionKind.ShowOriginal)]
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
    [InlineData("(群組) 玩家123: wait for me")]
    [InlineData("(群组) 我: 對面在繞後")]
    [InlineData("【系統】我（角色甲）: wait")]
    [InlineData("[系统] Other: wait")]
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
        Assert.Empty(tracker.Advance(ChatParser.Parse([excluded, first])));
        Assert.Empty(tracker.Advance(ChatParser.Parse([excluded, first])));
    }
    [Fact]
    public async Task PrivateCalloutSurvivesOcrSpacingAndIgnoresInputLine()
    {
        var tracker = new ChatTracker();
        var rows = ChatParser.Parse(["今天", "(密語)玩家123:goB", "群組："]);
        var line = Assert.Single(tracker.Advance(rows));
        Assert.Equal("密語", line.Channel);
        Assert.Equal("玩家123", line.Speaker);
        List<Message> result = [];
        using var api = new OfflineChatStub();
        var translator = new Translator(api.Services, result.Add, Assert.Fail, default);
        await translator.ChatAsync(line, 1);
        Assert.Equal(OfflineChatStub.Translation, Assert.Single(result).Chinese);
        Assert.Equal(1, translator.Stats.Calls);
        var prompt = Assert.Single(api.Prompts);
        Assert.Equal(new TranslationPlan().Compose(line.Body, Source.Chat).Prompt, prompt);
        Assert.DoesNotContain(line.Speaker, prompt);
        Assert.DoesNotContain(line.Channel, prompt);

        const string spaced = "(密语) 玩家123: go B";
        Assert.Empty(tracker.Advance(ChatParser.Parse([spaced, "群組：note: wait"])));
        Assert.Empty(tracker.Advance(ChatParser.Parse([spaced, spaced])));
    }
    [Fact]
    public async Task OwnTextFollowsTheSamePolicy()
    {
        var rows = ChatParser.Parse(["(隊伍) 我：go B", "[隊伍] 我（角色甲）: wait", "(队伍) 我: 好的", "(隊伍) 我: 别 peek", "(廣播) 我發出訊息"]);
        List<Message> result = [];
        using var api = new OfflineChatStub();
        var t = new Translator(api.Services, result.Add, Assert.Fail, default)
            { Plan = new(new Options { ChatChineseFilter = false }) };
        var tracker = new ChatTracker();
        foreach (var row in rows)
            foreach (var line in tracker.Advance([row])) await t.ChatAsync(line, 1);
        Assert.Equal(new[] { OfflineChatStub.Translation, OfflineChatStub.Translation, "好的", OfflineChatStub.Translation },
            result.Select(m => m.Chinese));
        Assert.Equal(3, t.Stats.Calls);
        var original = Assert.Single(result, m => m.OriginalOnly);
        Assert.Equal("好的", original.Original);
        Assert.Equal(original.Original, new Caption(original, true).Primary);
        Assert.Null(new Caption(original, true).Secondary);
        Assert.Equal(original.Original, new Caption(original, false).Primary);
        Assert.Equal("别 peek", new Caption(result[3], true).Secondary);
        Assert.Equal("我", result[0].Speaker);
    }
    [Fact]
    public void ThirtyThousandSyntheticScansKeepExactlyTheExpectedOrderAndCount()
    {
        var tracker = new ChatTracker();
        ChatLine before = new("队伍","Fixture","S00000"), latest = before with { Body="S00001" };
        Assert.Same(latest,Assert.Single(tracker.Advance([before,latest],0,out _)));
        long at = 0;
        int added = 0;
        for(int i=0;i<6000;i++)
        {
            var next = latest with {Body=$"S{i+2:D5}"};
            Assert.Empty(tracker.Advance([],at+=220,out _));
            Assert.Empty(tracker.Advance([before],at+=220,out _));
            Assert.Empty(tracker.Advance([before,latest],at+=220,out _));
            var actual=tracker.Advance([before,latest,next],at+=220,out var match);
            Assert.Same(next,Assert.Single(actual));
            Assert.Equal(i + 3,match.Retained);
            added+=actual.Length;
            Assert.Empty(tracker.Advance([before,latest,next],at+=220,out _));
            (before,latest)=(latest,next);
        }
        Assert.Equal(6000,added);
    }

    static ChatLine Team(string body) => new("Team", "Mia", body);

    [Fact]
    public void IsolatedEqualTailDoesNotCreateAnotherSubtitleOrTranslation()
    {
        using var handler = new ChatTranslationStub();
        using var http = new HttpClient(handler);
        var displayed = new List<Message>();
        var session = new LiveSession(new(), new ModelServices("test-key", client: http), displayed.Add,
            _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        var a = Team("we should stick together");
        session.AcceptScan(tracker, 1, [a], 0);
        session.AcceptScan(tracker, 0, [], 250);
        session.AcceptScan(tracker, 1, [a], 500);
        session.AcceptScan(tracker, 2, [a, a], 750);
        session.AcceptScan(tracker, 2, [a, a], 1000);
        Assert.Single(displayed);

        Assert.All(displayed, m => Assert.Equal("一起走", m.Translation));
        Assert.Equal(1, handler.Calls);
    }

    sealed class ChatTranslationStub : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[]
                    { new { message = new { content = "一起走" } } } })
            });
        }
    }

    [Fact]
    public void WrapAndBroadcastStaySeparate()
    {
        var rows = ChatParser.Parse(["(隊伍) 聖祈: They are", "rotating B", "(广播) 发出提示"]);
        Assert.Equal("They are rotating B", Assert.Single(new ChatTracker().Advance(rows)).Body);
    }
    [Fact]
    public void ChineseSystemBroadcastAndPartyHeadersStopWrappingWithoutSending()
    {
        var raw = new[] { "（隊伍）甲: 系统有问题", "（系統）我（角色甲）: 请留意", "第一条折行",
            "【廣播】我: 买了装备", "第二条折行", "(系统) System: maintenance", "third line",
            "(广播) 提示", "第四条折行", "（群組）火奂411: hello", "第五条折行",
            "(群组) 我: wait", "sixth line", "（全体玩家）乙: 收到" };
        var valid = ChatParser.Parse(raw).Where(row => row.Eligible).ToArray();
        Assert.Equal(new[] { "系统有问题", "收到" }, valid.Select(row => row.Body));
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatChineseFilter = false }, api.Services, messages.Add, _ => {}, Assert.Fail, default);
        var tracker = new ChatTracker();
        session.AcceptScan(tracker, 1, ChatParser.Parse(raw[..1]), 0);
        session.AcceptScan(tracker, raw.Length, ChatParser.Parse(raw[..^1]), 50);
        session.AcceptScan(tracker, raw.Length, ChatParser.Parse(raw), 100);
        Assert.Equal(new[] { "系统有问题", "收到" }, messages.Select(m => m.Original));
        Assert.Empty(api.Prompts);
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
        var normal = timeline.Add(new(7, 6, Source.Voice, "队友", "Go B", "去 B 点"), 3);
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
        using var api = new OfflineChatStub();
        var tx = new Translator(api.Services, rows.Add, _ => Assert.Fail(), default)
            { Plan = new(new Options { ChatChineseFilter = false }) };
        var tracker = new ChatTracker();
        var buffer = new List<string>();
        for (int i = 0; i < 100; i++)
        {
            string text = i switch { < 40 => "go B", < 60 => "對面在繞後", < 75 => "对面在绕后", < 90 => "等等 go", _ => "wait" };
            buffer.Add($"({(i < 90 ? "全体" : "廣播")}) 玩家{i}: {text}");
            if (buffer.Count > 5) buffer.RemoveAt(0);
            foreach (var line in tracker.Advance(ChatParser.Parse(buffer))) await tx.ChatAsync(line, i);
        }
        Assert.Equal(90, rows.Count);
        Assert.Equal(Enumerable.Range(0, 90).Select(x => (long)x), rows.Select(x => x.At));
        Assert.All(rows.Take(40), r => Assert.Equal(OfflineChatStub.Translation, r.Chinese));
        Assert.Equal(Enumerable.Repeat("对面在绕后", 35)
            .Concat(Enumerable.Repeat("等等 go", 15)), rows.Skip(40).Select(r => r.Chinese));
        Assert.All(rows.Skip(40), r => Assert.True(r.OriginalOnly));
        Assert.Equal(1, tx.Stats.Calls);
    }

    [Fact]
    public async Task TeamInkAllChatCarriesTeamColorWhileEnemyAllStaysRed()
    {
        var messages = new List<Message>();
        using var api = new OfflineChatStub();
        var tx = new Translator(api.Services, messages.Add, _ => Assert.Fail(), default);
        var parsed = ChatParser.Parse(new OcrRow[]
        {
            new("(所有玩家) 瑟符: GGWP", Ink: new(ChatHeader.All)),
            new("(所有玩家) 菲德: G", Ink: new(ChatHeader.Team))
        });
        Assert.Equal(2, parsed.Count);
        Assert.False(parsed[0].ColorTeam);
        Assert.True(parsed[1].ColorTeam);
        foreach (var line in parsed) await tx.ChatAsync(line, 1);
        Assert.Equal(2, messages.Count);
        Assert.Equal("所有玩家", messages[0].Channel);
        Assert.False(messages[0].TeamColor);
        Assert.Equal("所有玩家", messages[1].Channel);
        Assert.True(messages[1].TeamColor);
    }
}

internal sealed class OfflineChatStub : HttpMessageHandler
{
    internal const string Translation = "模拟译文";
    readonly HttpClient client;
    internal readonly List<string> Prompts = [];
    internal OfflineChatStub() => client = new(this, disposeHandler: false);
    internal ModelServices Services => new("chat-test-only", client: client);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var data = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync(token).GetAwaiter().GetResult());
        Prompts.Add(data.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
        return Task.FromResult(new HttpResponseMessage
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[]
                { new { message = new { content = Translation } } } })
        });
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) client.Dispose();
        base.Dispose(disposing);
    }
}
