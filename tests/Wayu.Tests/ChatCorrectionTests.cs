using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace Wayu.Tests;

public sealed class ChatCorrectionTests
{
    static readonly ChatLine Anchor = new("队伍", "Echo", "先等等");

    static ChatLine Read(string text, int weak = -1, long sample = 0, string name = "Peer",
        int weakName = -1, string channel = "队伍")
    {
        string row = $"({channel}) {name}: {text}";
        var scores = Enumerable.Repeat(.99f, row.Length).ToArray();
        if (weak >= 0) scores[row.Length - text.Length + weak] = .46f;
        if (weakName >= 0) scores[channel.Length + 3 + weakName] = .46f;
        return Assert.Single(ChatParser.Parse(new OcrRow[] { new(row, Scores: scores, Sample: sample) }));
    }

    static ChatLine ChannelRow(string channel, ChatHeader ink, long sample, string speaker = "Peer", string body = "gg")
    {
        string row = $"({channel}) {speaker}: {body}";
        return Assert.Single(ChatParser.Parse(new OcrRow[]
            { new(row, Ink: new(ink), Scores: Enumerable.Repeat(.99f, row.Length).ToArray(), Sample: sample) }));
    }

    sealed class Replay : IDisposable
    {
        internal readonly OfflineChatStub Api = new();
        internal readonly Timeline Timeline = new(Timeline.HistoryCapacity);
        internal readonly List<ChatAuthor> Changed = [];
        internal readonly ChatTracker Tracker = new();
        internal readonly LiveSession Session;
        internal Message[] Shown => Timeline.Recent(8).Select(c => c.Message).ToArray();
        LiveSession.PendingChat? pending;

        // Keep all eligible lines visible when testing the tracker's corrections.
        internal Replay(string nickname = "", bool filter = false) => Session = new(new() { ChatNickname = nickname, ChatChineseFilter = filter },
            Api.Services, m => Timeline.Add(m), _ => { }, Assert.Fail, default) { ChatAuthorChanged = Changed.Add };
        internal void Scan(params ChatLine[] rows) =>
            Session.AcceptScan(Tracker, rows.Length, rows, Session.Scans * 220L + 10);
        internal void Frame(params ChatLine[] rows) => Session.ProcessChatScan(Tracker, ref pending,
            new([], rows.Length, 0, rows.Length, 0, 0), rows, Session.Scans * 220L + 10, true);
        public void Dispose() => Api.Dispose();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PendingKeepsTheBetterReadingBeforeTranslationEvenWithAnAppend(bool correctFirst, bool append)
    {
        using var r = new Replay();
        var weak = Read("watch f1ank", 7, 1);
        var clear = Read("watch flank", sample: 2);
        var next = Read("收到");
        r.Frame(Anchor, correctFirst ? clear : weak);
        Assert.Empty(r.Api.Prompts);
        var second = correctFirst ? weak : clear;
        if (append) r.Frame(Anchor, second, next);
        else r.Frame(Anchor, second);
        var m = Assert.Single(r.Shown);
        Assert.Equal(("watch flank", 10L), (m.Original, m.At));
        if (append)
        {
            r.Frame(Anchor, clear, next);
            Assert.Equal(230L, r.Shown[1].At);
        }
        Assert.EndsWith("\nwatch flank", Assert.Single(r.Api.Prompts));
        Assert.Empty(r.Changed);
    }

    static ChatLine BarSuffix(string name, long sample)
    {
        var row = Read("ok", sample: sample, name: name, weakName: name.Length - 1);
        return row with { ColorTeam = true, Evidence = row.Evidence! with { HeaderInk = new(124, false) } };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingBarSuffixDriftPreservesFirstSampleAndConfirmsOnce(bool append)
    {
        using var r = new Replay();
        var first = BarSuffix("Cometll", 1);
        var reread = BarSuffix("Cometllll", 2);
        var next = Read("收到");
        r.Frame(first);
        Assert.Empty(r.Shown);
        if (append) r.Frame(reread, next);
        else r.Frame(reread);
        var shown = Assert.Single(r.Shown);
        Assert.Equal(("ok", 10L), (shown.Original, shown.At));
        if (append)
        {
            r.Frame(first, next);
            Assert.Equal(("收到", 230L), (r.Shown[1].Original, r.Shown[1].At));
        }
        r.Frame(reread);
        r.Frame(reread);
        Assert.Equal(append ? 2 : 1, r.Session.ChatRows);
        Assert.Equal(r.Session.ChatRows, r.Tracker.Count);
        Assert.Single(r.Api.Prompts);
        Assert.Empty(r.Changed);
    }

    [Fact]
    public void TwoVisibleBarSuffixNamesSendingTheSameBodyKeepBothMessages()
    {
        using var r = new Replay();
        var first = BarSuffix("Cometll", 1);
        var second = BarSuffix("Cometllll", 2);
        r.Frame(first);
        r.Frame(first, second);
        Assert.Equal(10L, Assert.Single(r.Shown).At);
        r.Frame(first, second);
        r.Frame(first, second);
        Assert.Equal(new[] { 10L, 230L }, r.Shown.Select(m => m.At));
        Assert.Equal(2, r.Tracker.Count);
        Assert.Single(r.Api.Prompts);
    }

    [Fact]
    public void AnotherPlayerUsingTheSamePhraseDoesNotCauseABarSuffixReplay()
    {
        using var r = new Replay();
        var peer = Read("ok", name: "Quartz");
        var first = BarSuffix("Cometll", 1);
        var reread = BarSuffix("Cometlll", 2);
        r.Scan(peer);
        r.Scan(peer, first);
        r.Scan(peer, reread);
        r.Scan(reread);
        Assert.Equal(2, r.Tracker.Count);
        Assert.Equal(new[] { 10L, 230L }, r.Shown.Select(m => m.At));
    }

    [Fact]
    public void BarSuffixVariantsStayLocalToOneRecentOccurrence()
    {
        using var r = new Replay();
        var first = BarSuffix("Cometll", 1);
        var shortName = BarSuffix("Comet", 2);
        var longName = BarSuffix("CometI|ll", 3);
        r.Scan(first);
        r.Scan(shortName);
        r.Scan(longName);
        Assert.Equal(1, r.Tracker.Count);
        r.Scan(Anchor);
        r.Scan(Read("再等等"));
        r.Scan(longName);
        Assert.Equal(3, r.Tracker.Count);
        var next = Read("出发");
        r.Scan(next);
        r.Scan(next, longName);
        r.Scan(BarSuffix("Cometll\u0399l", 4));
        r.Scan(next, shortName);
        r.Scan(first);
        Assert.Equal(5, r.Tracker.Count);
        Assert.Equal(2, r.Shown.Count(m => m.Original == "ok"));
        Assert.Single(r.Api.Prompts);
    }

    [Fact]
    public void ABarSuffixAloneCannotBridgeDifferentPlayersOrMessages()
    {
        var a = BarSuffix("Cometll", 1);
        var b = BarSuffix("Cometllll", 2);
        void Separate(ChatLine first, ChatLine second)
        {
            var tracker = new ChatTracker();
            Assert.Single(tracker.Advance([first]));
            Assert.Same(second, Assert.Single(tracker.Advance([second])));
        }
        Separate(a, b with { Evidence = null });
        Separate(a with { Evidence = a.Evidence! with { HeaderInk = default } },
            b with { Evidence = b.Evidence! with { HeaderInk = default } });
        Separate(a, b with { Evidence = b.Evidence! with { HeaderInk = new(130, false) } });
        Separate(a, b with { Evidence = b.Evidence! with { ExplicitChannel = false } });
        Separate(a, b with { Channel = "全体" });
        Separate(a, b with { ColorTeam = false, ColorAll = true, Evidence = b.Evidence! with { HeaderInk = new(124, true) } });
        Separate(a, b with { ColorSelf = true });
        Separate(a, b with { Body = "ok?" });
        Separate(a, BarSuffix("Comet1ll", 2));
        Separate(a, BarSuffix("CometllX", 2));
        Separate(BarSuffix("Comet#ll", 1), BarSuffix("Comet#llll", 2));
        Separate(BarSuffix("Xll", 1), BarSuffix("Xllll", 2));
    }

    [Fact]
    public void FilteredTailStillAnchorsHistoryAndDoesNotReplayAfterSwitchingOff()
    {
        using var r = new Replay(filter: true);
        var past = Read("wait here");
        var hidden = Read("先别 peek");
        r.Scan(past, hidden);
        Assert.Empty(r.Shown);
        Assert.Empty(r.Api.Prompts);
        Assert.Equal(2, r.Tracker.Count);
        Assert.Contains("ignored=1", r.Session.Translator.Summary);
        r.Session.Translator.Plan.ChatChineseFilter = false;
        r.Scan(past, hidden);
        Assert.Empty(r.Shown);
        var next = Read("收到");
        r.Scan(past, hidden, next);
        Assert.Equal(next.Body, Assert.Single(r.Shown).Original);
        r.Session.Translator.Plan.ChatChineseFilter = true;
        r.Scan(hidden, next, Read("别 peek"));
        Assert.Equal(new[] { "收到", "别 peek" }, r.Shown.Select(m => m.Original));
        Assert.EndsWith("\n别 peek", Assert.Single(r.Api.Prompts));
    }

    [Theory]
    [InlineData("watch f1ank", 7, "watch flank", 2)]
    [InlineData("please walt", 9, "please wait", 2)]
    [InlineData("注意脚布", 3, "注意脚步", 0)]
    public void CommittedReadingGetsOneRevisionWithoutChangingOrderOrReplaying(
        string first, int weak, string better, int expectedRequests)
    {
        using var r = new Replay();
        var a = Read(first, weak, 1);
        var b = Read(better, sample: 2);
        r.Scan(Anchor, a);
        var old = Assert.Single(r.Shown);
        var preview = r.Tracker.Evaluate([Anchor, b], null);
        Assert.False(preview.EmitTail);
        Assert.Equal(first, Assert.Single(r.Shown).Original);
        Assert.Empty(r.Changed);
        r.Scan(Anchor, b);
        r.Scan(Anchor, a);
        r.Scan(Anchor, b);
        var result = Assert.Single(r.Shown);
        Assert.Same(old.Author, Assert.Single(r.Changed));
        Assert.Equal((old.Id, old.At, better), (result.Id, result.At, result.Original));
        Assert.Equal(expectedRequests == 0 ? better : OfflineChatStub.Translation, result.Translation);
        Assert.Equal(expectedRequests == 0, result.OriginalOnly);
        Assert.Equal((2, 1, expectedRequests), (r.Tracker.Count, r.Session.ChatRows, r.Api.Prompts.Count));
        r.Scan(Anchor, b, Read("收到"), Read("继续"), Read("跟我来"));
        r.Scan(Anchor, b);
        r.Scan(Anchor, a);
        Assert.Equal(2, r.Session.ChatRows);
        Assert.Equal(better, r.Shown[0].Original);
    }

    [Fact]
    public void OnlyProvenConfusableGlyphsMayCorrectASingleton()
    {
        using var r = new Replay();
        r.Scan(Read("hell0", 4, 1));
        r.Scan(Read("hello", sample: 1)); // same cached inference
        Assert.Empty(r.Changed);
        r.Scan(Read("hello", sample: 2));
        Assert.Equal("hello", Assert.Single(r.Shown).Original);
        Assert.Single(r.Changed);
        r.Scan(Read("注意脚布", 3));
        r.Scan(Read("注意脚步"));
        Assert.Equal(3, r.Shown.Length);
        Assert.Single(r.Changed);
    }

    [Theory]
    [InlineData("go A", "go B", 3)]
    [InlineData("go Amain", "go Bmain", 3)]
    [InlineData("rotate now to Ashort", "rotate now to Bshort", 14)]
    [InlineData("120HP", "150HP", 1)]
    [InlineData("two mid", "two mad", 5)]
    [InlineData("dont peek", "dony peek", 3)]
    [InlineData("打左边", "打右边", 1)]
    [InlineData("不要动", "都要动", 0)]
    [InlineData("GG", "GL", 1)]
    [InlineData("wait", "walk", 2)]
    public void CriticalOrAmbiguousChangesRemainSeparate(string old, string current, int weak)
    {
        using var r = new Replay();
        var a = Read(old, weak);
        var b = Read(current);
        Assert.False(ChatTracker.BetterBody(a, b));
        r.Scan(Anchor, a);
        r.Scan(Anchor, b);
        Assert.Equal(new[] { old, current }, r.Shown.Select(m => m.Original));
        Assert.Empty(r.Changed);
    }

    [Fact]
    public void NoWeakEvidenceNoRewriteAndATrailingHistoricalRegionCannotAuthorizeIt()
    {
        using var r = new Replay();
        var a = Read("hell0", 4);
        var b = Read("hello");
        r.Scan(Anchor, a);
        r.Scan(Anchor, Read("hello", 4));
        r.Scan(Anchor, b with { Evidence = null });
        r.Scan(Anchor, b, new("系统", "", ""), new("广播", "", ""));
        Assert.Equal("hell0", Assert.Single(r.Shown).Original);
        Assert.Empty(r.Changed);
        Assert.Single(r.Api.Prompts);
    }

    [Fact]
    public void ExplicitChannelUpgradesAnAnchoredInkGuessButNotASeparateRepost()
    {
        using var r = new Replay();
        var ink = Assert.Single(ChatParser.Parse(new OcrRow[] { new("Peer: hello", Ink: new(ChatHeader.Team)) }));
        var all = Read("hello", channel: "所有玩家");
        r.Scan(Anchor, ink);
        r.Scan(Anchor, all);
        r.Scan(Anchor, ink);
        Assert.Equal("所有玩家", Assert.Single(r.Shown).Channel);
        Assert.False(r.Shown[0].TeamColor);
        Assert.Single(r.Changed);
        r.Scan(Anchor, all, Read("hello"));
        Assert.Equal(new[] { "所有玩家", "队伍" }, r.Shown.Select(m => m.Channel));
        Assert.Single(r.Api.Prompts);
    }

    [Theory]
    [InlineData("所有玩冢", "所有玩家")]
    [InlineData("全休玩家", "全体玩家")]
    [InlineData("全體玩冢", "全體玩家")]
    public void OnlyRedPlayerInkCanDirectlyRepairAConfusableFourGlyphLabel(string weak, string expected)
    {
        var red = ChannelRow(weak, ChatHeader.All, 1);
        Assert.Equal(expected, red.Channel);
        Assert.False(ChatTracker.NeedsChannelReview(red));
        var blue = ChannelRow(weak, ChatHeader.Team, 2);
        Assert.Equal(weak, blue.Channel);
        Assert.True(ChatTracker.NeedsChannelReview(blue));
        Assert.True(ChatTracker.BetterChannel(blue, ChannelRow(expected, ChatHeader.Team, 3)));
        Assert.False(ChatTracker.BetterChannel(blue, ChannelRow("队伍", ChatHeader.Team, 3)));
        var noInk = ChannelRow(weak, ChatHeader.Unknown, 4);
        Assert.Equal(weak, noInk.Channel);
        Assert.False(ChatTracker.NeedsChannelReview(noInk));
    }

    [Theory]
    [InlineData("所有玩甲", "所有玩家", true)]
    [InlineData("所有玩", "所有玩家", true)]
    [InlineData("全体玩玩家", "全体玩家", false)]
    [InlineData("全休", "全体", false)]
    [InlineData("队五", "队伍", false)]
    [InlineData("隊仵", "隊伍", false)]
    public void IndependentClearReadingUpdatesOnlyTheLabelWithoutReplaying(string weak, string clear, bool red)
    {
        using var r = new Replay();
        var ink = red ? ChatHeader.All : ChatHeader.Team;
        var a = ChannelRow(weak, ink, 1);
        var b = ChannelRow(clear, ink, 2);
        Assert.Equal(weak, a.Channel);
        Assert.True(ChatTracker.NeedsChannelReview(a));
        Assert.True(ChatTracker.BetterChannel(a, b));
        Assert.False(ChatTracker.BetterChannel(a, ChannelRow(clear, ink, 1)));
        Assert.False(ChatTracker.BetterChannel(a, ChannelRow(clear, ink, 3, speaker: "Second")));
        Assert.False(ChatTracker.BetterChannel(a, ChannelRow(clear, ink, 4, body: "hi")));
        r.Scan(a);
        var before = Assert.Single(r.Shown);
        r.Scan(b);
        r.Scan(a);
        r.Scan(b);
        var after = Assert.Single(r.Shown);
        Assert.Same(before.Author, Assert.Single(r.Changed));
        Assert.Equal((before.Id, before.At, before.Translation, clear, !red),
            (after.Id, after.At, after.Translation, after.Channel, after.TeamColor));
        Assert.Single(r.Api.Prompts);
        Assert.Equal(1, r.Tracker.Count);
    }

    [Fact]
    public void ChannelSpellingWithoutPlayerInkRequiresAnUnambiguousPredecessor()
    {
        var a = ChannelRow("所有玩冢", ChatHeader.Unknown, 1);
        var b = ChannelRow("所有玩家", ChatHeader.Unknown, 2);
        using var r = new Replay();
        r.Scan(Anchor, a);
        Assert.True(r.Tracker.Evaluate([b], null).EmitTail);
        Assert.True(r.Tracker.Evaluate([Anchor, a, b], null).EmitTail);
        r.Scan(Anchor, b);
        r.Scan(Anchor, a);
        Assert.Equal("所有玩家", Assert.Single(r.Shown).Channel);
        Assert.Single(r.Changed);
        Assert.Single(r.Api.Prompts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ChannelRepairPreservesSelfRepostBeforeAndAfterDispatch(bool teamFirst, bool beforeDispatch)
    {
        using var r = new Replay("Pilot");
        var first = ChannelRow(teamFirst ? "队伍" : "所有玩家", ChatHeader.Team, 1, "Pilot");
        var weak = ChannelRow(teamFirst ? "所有玩冢" : "队五", ChatHeader.Team, 2, "Pilot");
        var clear = ChannelRow(teamFirst ? "所有玩家" : "队伍", ChatHeader.Team, 3, "Pilot");
        r.Frame(first);
        r.Frame(first, weak);
        if (!beforeDispatch) r.Frame(first, weak);
        r.Frame(first, clear);
        r.Frame(first, weak);
        r.Frame(first, clear);
        Assert.Equal(new[] { first.Channel, clear.Channel }, r.Shown.Select(m => m.Channel));
        Assert.Equal(new[] { 1L, 2L }, r.Shown.Select(m => m.Id));
        Assert.Equal(new[] { 10L, 230L }, r.Shown.Select(m => m.At));
        Assert.All(r.Shown, m => Assert.True(m.FromSelf));
        Assert.Equal(beforeDispatch ? 0 : 1, r.Changed.Count);
        Assert.Equal(2, r.Tracker.Count);
        Assert.Single(r.Api.Prompts);
    }

    [Theory]
    [InlineData("新频道")]
    [InlineData("全员")]
    [InlineData("队友")]
    [InlineData("私人玩家")]
    [InlineData("密语")]
    [InlineData("全体")]
    [InlineData("队五")]
    public void RedCannotTurnAnUnrelatedLabelIntoAllChat(string label)
    {
        var row = ChannelRow(label, ChatHeader.All, 1);
        Assert.Equal(label, row.Channel);
        Assert.False(ChatTracker.NeedsChannelReview(row));
        Assert.False(ChatTracker.BetterChannel(row, ChannelRow("所有玩家", ChatHeader.All, 2)));
    }

    [Fact]
    public void NearChannelDraftsAndNoticesStayOutButAnExplicitSpeakerCanHaveTheSameName()
    {
        var rows = ChatParser.Parse(new OcrRow[]
        {
            new("(队伍) 甲: hi"),
            new("所有玩冢：draft", Ink: new(ChatHeader.All)),
            new("ignored continuation", Ink: new(ChatHeader.Unknown, BodyOnly: true)),
            new("队五: draft", Ink: new(ChatHeader.Team)),
            new("(广播) Peer: ignored", Ink: new(ChatHeader.All)),
            new("(所有玩冢) Peer: ignored", Ink: new(ChatHeader.Party)),
            new("(所有玩家) 所有玩冢: sage", Ink: new(ChatHeader.Team))
        });
        Assert.Equal(new[] { "hi", "sage" }, rows.Where(r => r.Eligible).Select(r => r.Body));
        Assert.Equal(("所有玩家", "所有玩冢"), (rows[^1].Channel, rows[^1].Speaker));
    }

    [Fact]
    public void TwoVisibleSpellingsWithAnAppendAreNotARevision()
    {
        using var r = new Replay();
        var a = Read("hell0", 4, 1);
        var b = Read("hello", sample: 2);
        r.Frame(Anchor, a);
        r.Frame(Anchor, a, b);
        Assert.Equal("hell0", Assert.Single(r.Shown).Original);
        r.Frame(Anchor, a, b);
        r.Frame(Anchor, a);
        r.Frame(Anchor, a, b);
        Assert.Equal(new[] { "hell0", "hello" }, r.Shown.Select(m => m.Original));
        Assert.Equal(new long[] { 10, 230 }, r.Shown.Select(m => m.At));
        Assert.Empty(r.Changed);
    }

    [Fact]
    public void ScriptedHundredMessageSessionLimitsPaidRepairsAndPreservesSamplingOrder()
    {
        using var r = new Replay();
        // Eight bad initial readings recover before submission, two after.
        // Each final scan repeats the original crop to check for oscillation.
        for (int i = 1; i <= 100; i++)
        {
            var good = Read($"watch flank {i}", sample: 2 * i);
            var first = i % 10 == 0 ? Read($"watch f1ank {i}", 7, 2 * i - 1) : good;
            long at = r.Session.Scans * 220L + 10;
            r.Frame(first);
            r.Frame(i % 50 == 0 ? first : good);
            r.Frame(good);
            r.Frame(first);
            var shown = r.Shown[^1];
            Assert.Equal((i, at, good.Body), (shown.Id, shown.At, shown.Original));
            Assert.Equal(i, r.Session.ChatRows);
        }
        Assert.Equal(400, r.Session.Scans);
        Assert.Equal(100, r.Tracker.Count);
        Assert.Equal(2, r.Changed.Count);
        Assert.Equal(102, r.Api.Prompts.Count);
        Assert.Equal(2, r.Api.Prompts.Count(p => p.Contains("watch f1ank")));
    }

    [Fact]
    public void ImprovedPendingBodyDoesNotReplayItsClippedWeakSpelling()
    {
        using var r = new Replay();
        var a = Read("注意脚布", 3, 1);
        var b = Read("注意脚步", sample: 2);
        r.Frame(Anchor, a);
        r.Frame(Anchor, b);
        r.Frame(a);
        r.Frame(a);
        Assert.Equal("注意脚步", Assert.Single(r.Shown).Original);
        Assert.Equal(2, r.Tracker.Count);
    }

    [Fact]
    public void StrongConfirmationOfTheSameSpellingRetiresAnEarlierWeakScore()
    {
        using var r = new Replay();
        r.Scan(Anchor, Read("watt", 2, 1));
        r.Scan(Anchor, Read("watt", sample: 2));
        r.Scan(Anchor, Read("wait", sample: 3));
        Assert.Empty(r.Changed);
        Assert.Equal(new[] { "watt", "wait" }, r.Shown.Select(m => m.Original));
    }

    [Fact]
    public void ConsecutiveWeakLinesCannotCorroborateOneAnother()
    {
        using var r = new Replay();
        r.Scan(Anchor, Read("walt", 2), Read("pink", 0));
        r.Scan(Anchor, Read("want"), Read("link"));
        Assert.Empty(r.Changed);
        Assert.Equal(new[] { "pink", "link" }, r.Shown.Select(m => m.Original));
    }

    [Fact]
    public void ChannelRepairAndARealRepostCanArriveInTheSameScan()
    {
        using var r = new Replay();
        var ink = Assert.Single(ChatParser.Parse(new OcrRow[] { new("Peer: hello", Ink: new(ChatHeader.Team)) }));
        var all = Read("hello", channel: "全体");
        r.Scan(Anchor, ink);
        r.Scan(Anchor, all, Read("hello"));
        r.Scan(Anchor, all, Read("hello"));
        Assert.Equal(new[] { "全体", "队伍" }, r.Shown.Select(m => m.Channel));
        Assert.Single(r.Api.Prompts);
    }

    [Fact]
    public void BodyUpdatePreservesTeamInkIfTheAllChannelRemainsTheSame()
    {
        using var r = new Replay();
        r.Scan(Anchor, Read("hell0", 4, channel: "全体") with { ColorTeam = true });
        r.Scan(Anchor, Read("hello", channel: "全体"));
        var m = Assert.Single(r.Shown);
        Assert.Equal("hello", m.Original);
        Assert.True(m.TeamColor);
    }

    [Fact]
    public void NicknameRepairIsLocalAndNeedsAUniqueAnchoredSlot()
    {
        var weak = Read("wait", name: "Noxa", weakName: 2);
        var clear = Read("wait", name: "Nova");
        using var r = new Replay("Nova");
        r.Scan(Anchor, weak);
        Assert.False(Assert.Single(r.Shown).FromSelf);
        r.Scan(Anchor, clear);
        r.Scan(Anchor, weak);
        Assert.True(Assert.Single(r.Shown).FromSelf);
        Assert.Single(r.Changed);
        Assert.Single(r.Api.Prompts);
        Assert.DoesNotContain("Noxa", r.Api.Prompts[0]);
        using var distinct = new Replay("Nova");
        distinct.Scan(Anchor, weak);
        distinct.Scan(Anchor, weak, clear);
        Assert.Equal(new[] { false, true }, distinct.Shown.Select(m => m.FromSelf));
        Assert.Empty(distinct.Changed);
        Assert.False(ChatTracker.BetterSpeaker(Read("wait", name: "Vera#A", weakName: 5),
            Read("wait", name: "Vera#B"), "Vera#B"));
    }

    [Fact]
    public async Task ExhaustedBudgetKeepsThePairAndExactCacheHitsRemainFree()
    {
        using var r = new Replay();
        await r.Session.Translator.IncomingAsync("watch flank", Source.Voice, "msg=1", 0, false);
        r.Scan(Anchor, Read("hell0", 4));
        r.Scan(Anchor, Read("hello"));
        r.Scan(Read("watch f1ank", 7));
        r.Scan(Read("watch flank"));
        Assert.Equal("watch flank", r.Shown[^1].Original);
        Assert.Equal(2, r.Changed.Count);
        var anchor = Read("收到");
        r.Scan(anchor, Read("please walt", 9));
        r.Scan(anchor, Read("please wait"));
        r.Scan(anchor, Read("please wait"));
        Assert.Equal("please walt", r.Shown[^1].Original);
        Assert.Equal(3, r.Session.ChatRows);
        Assert.Equal(5, r.Api.Prompts.Count);
        Assert.Equal(2, r.Changed.Count);
    }

    sealed class Deferred(bool failSecond = false, bool failFirst = false, int hold = 1) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int call = Interlocked.Increment(ref Calls);
            if (call <= hold) await Release.Task.WaitAsync(token);
            if (failFirst && call == 1) return new(HttpStatusCode.TooManyRequests);
            if (failSecond && call == 2) return new(HttpStatusCode.TooManyRequests);
            return new() { Content = JsonContent.Create(new { choices = new[] {
                new { message = new { content = call == 1 ? "初译" : "改译" } } } }) };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LateOriginalCannotOverwriteACompletedRepairAndFailureKeepsOriginal(bool fail, bool failFirst)
    {
        using var handler = new Deferred(fail, failFirst);
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        var author = new ChatAuthor("Peer");
        var first = tx.ChatAsync(Read("hell0", 4) with { Author = author }, 20);
        try
        {
            await tx.CorrectChatAsync(author, Read("hello"), 2, _ => Assert.Fail());
            await tx.CorrectChatAsync(author, Read("other"), 3, _ => Assert.Fail());
            Assert.Equal(2, handler.Calls);
        }
        finally { handler.Release.TrySetResult(); }
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        var message = Assert.Single(shown);
        Assert.Equal((1L, 20L), (message.Id, message.At));
        Assert.Equal(fail ? ("hell0", "初译") : ("hello", "改译"), (message.Original, message.Translation));
        if (failFirst) Assert.Equal(0, tx.Stats.Dropped);
    }

    [Fact]
    public async Task AQueueUsesTheBetterBodyBeforeStartingAndAnExtraRepairCannotCrowdItOut()
    {
        using var handler = new Deferred(hold: 4);
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        var authors = Enumerable.Range(0, 5).Select(i => new ChatAuthor("Peer" + i)).ToArray();
        var tasks = authors.Select((author, i) => tx.ChatAsync(Read(i == 0 ? "hell0" : i < 4 ? $"watch mid {i}" : "walt") with
            { Author = author }, i)).ToArray();
        try
        {
            Assert.Equal(4, handler.Calls);
            await tx.CorrectChatAsync(authors[0], Read("hello"), 1, null).WaitAsync(TimeSpan.FromSeconds(2));
            await tx.CorrectChatAsync(authors[4], Read("wait"), 2, null);
            Assert.Equal(4, handler.Calls);
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(5, shown.Count);
        Assert.Equal("wait", shown.Single(m => m.At == 4).Original);
        Assert.Equal(5, handler.Calls);
        Assert.Equal(0, tx.Stats.Dropped);
    }

    [Fact]
    public void InkSpeakerMatchesSmallWidthJitterAndDistinguishesDifferentHeaders()
    {
        var tracker = new ChatTracker();
        var shape = Enumerable.Repeat(0x1357UL, 40).ToArray();
        var first = Read("smoke", sample: 1, name: "Weak") with { Segmented = true, Outline = new(false, shape) };
        var jitter = Read("smoke", sample: 2, name: "Clear") with { Outline = new(false, [0, .. shape, 0]) };
        var wider = Read("smoke", sample: 3, name: "Wider") with { Outline = new(false, [.. shape, .. shape]) };
        var red = Read("smoke", sample: 4, name: "Red") with { Outline = new(true, shape) };
        var other = first with { Outline = new(false, Enumerable.Repeat(0x2ACEUL, 40).ToArray()) };

        Assert.Single(tracker.Advance([first]));
        Assert.Empty(tracker.Advance([jitter]));
        Assert.Single(tracker.Advance([first, other]));
        Assert.Single(tracker.Advance([wider]));
        Assert.Single(tracker.Advance([red]));
        Assert.Equal(4, tracker.Count);
    }

    [Theory]
    [InlineData("TEAM", "PARTY")]
    [InlineData("队伍", "PARTY")]
    [InlineData("队伍", "新频道")]
    [InlineData("全体", "密语")]
    public void IsolatedDifferentChannelKeepsIndependentMessages(string channel, string other)
    {
        var tracker = new ChatTracker();
        var a = Read("gg", channel: channel);
        var b = Read("gg", channel: other);
        Assert.Single(tracker.Advance([a]));
        Assert.Single(tracker.Advance([b]));
        Assert.Empty(tracker.Advance([b]));
        using var r = new Replay();
        r.Frame(a);
        r.Frame(a, b);
        r.Frame(a, b);
        Assert.Equal(new[] { channel, other }, r.Shown.Select(m => m.Channel));
    }

    [Fact]
    public void UnknownChannelRereadMatchesKnownHistoryWithoutReplayingOrBlockingDistinctChannels()
    {
        var tracker = new ChatTracker();
        var a1 = Read("afk", sample: 1, name: "Peer", channel: "所有玩家");
        var a2 = Read("G", sample: 2, name: "Peer", channel: "所有玩家");
        var a3 = Read("GG", sample: 3, name: "Peer", channel: "所有玩家");
        Assert.Single(tracker.Advance([a1]));
        Assert.Single(tracker.Advance([a1, a2]));
        Assert.Single(tracker.Advance([a1, a2, a3]));

        // Rereading the same history row with a garbled unknown channel must not replay it.
        var garbled = Read("GG", sample: 4, name: "Peer", channel: "误识标签");
        var garbledDigit = Read("GG", sample: 11, name: "Peer", channel: "所有玩5");
        Assert.Empty(tracker.Advance([a1, a2, garbled]));
        Assert.Empty(tracker.Advance([garbled]));
        Assert.Empty(tracker.Advance([a1, a2, garbledDigit]));
        Assert.Equal(3, tracker.Count);

        // Even after several more messages push GG beyond RecentLimit, an aligned history reread stays suppressed.
        var m4 = Read("one", sample: 5, name: "Other");
        var m5 = Read("two", sample: 6, name: "Other");
        var m6 = Read("three", sample: 7, name: "Other");
        var m7 = Read("four", sample: 8, name: "Other");
        Assert.Single(tracker.Advance([m4]));
        Assert.Single(tracker.Advance([m5]));
        Assert.Single(tracker.Advance([m6]));
        Assert.Single(tracker.Advance([m7]));
        Assert.Empty(tracker.Advance([a1, a2, garbled]));
        Assert.Equal(7, tracker.Count);

        // Distinct known channels from the same speaker still emit independently.
        var teamGg = Read("GG", sample: 9, name: "Peer", channel: "队伍");
        Assert.Single(tracker.Advance([teamGg]));
        // An unseen message with an unknown channel still emits normally.
        var freshUnknown = Read("hello", sample: 10, name: "Peer", channel: "新标签");
        Assert.Single(tracker.Advance([freshUnknown]));
        Assert.Equal(9, tracker.Count);
    }
}
