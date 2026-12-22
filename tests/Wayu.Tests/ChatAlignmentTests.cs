namespace Wayu.Tests;

public sealed class ChatAlignmentTests
{
    static ChatLine L(string body, string speaker = "Fixture", string channel = "队伍") => new(channel, speaker, body);

    static void Step(ChatTracker tracker, int retained, ChatLine? emitted, params ChatLine[] rows)
    {
        var actual = tracker.Advance(rows, 0, out var alignment);
        Assert.Equal(retained, alignment.Retained);
        if (emitted == null) Assert.Empty(actual);
        else Assert.Same(emitted, Assert.Single(actual));
    }

    [Fact]
    public void TailReportsTheFinalDecisionWithoutCommittingTheScan()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("hello");
        var excluded = L("hidden", "PrivateSpeaker", "广播");
        Step(tracker, 4, d, a, b, c, d);
        void Check(string expected, params ChatLine[] rows)
        {
            var plan = tracker.Evaluate(rows, null);
            Assert.Equal(expected, plan.Tail);
            Assert.Equal(expected == "new", plan.EmitTail);
            Assert.Equal(4, tracker.Count);
        }
        Check("empty", excluded);
        Check("exact", d);
        Check("fuzzy", L("hell0"));
        Check("aligned", b, c, d);
        Check("shared", a);
        Check("shared", L("hell0"), a);
        Check("exact", b, c, d, c);
        Check("fuzzy", b, c, d, L("hell0"));
        Check("trailing", b, c, L("新句"), excluded, excluded);
        Check("new", d, a);
        Check("new", b, c, d, d with { Channel = "全体" });
    }

    [Fact]
    public void RevisionsReportTheCommittedKeysOnlyForDispatchedChanges()
    {
        var tracker = new ChatTracker();
        var anchor = L("甲");
        var weak = L("hell0") with { Evidence = new([.99f, .99f, .99f, .99f, .45f], [], false) { SpeakerSample = 1 } };
        var all = weak with { Channel = "全体", Evidence = weak.Evidence! with { ExplicitChannel = true } };
        var mine = all with { ColorSelf = true };
        var clear = mine with { Body = "hello", Evidence = new([.99f, .99f, .99f, .99f, .99f], []) { SpeakerSample = 2 } };
        Step(tracker, 2, weak, anchor, weak);
        var author = tracker.AttachAuthor(weak);
        Assert.Equal(SpeakerEvidence.Unknown, author.InitialIdentity);
        Assert.False(author.ExplicitChannel);
        var changes = new List<(ChatMatchKey Old, ChatMatchKey Best)>();
        void Commit(ChatLine line)
        {
            var plan = tracker.Evaluate([anchor, line], null);
            Assert.Empty(tracker.Commit(in plan, out _, onRevision: (old, best) => changes.Add((old, best))));
        }
        Commit(all);
        Commit(mine);
        Commit(clear);
        Commit(clear);
        Assert.Equal(3, changes.Count);
        Assert.All(changes, pair =>
        {
            Assert.Same(author, pair.Old.Author);
            Assert.Same(author, pair.Best.Author);
        });
        Assert.Equal(("队伍", "全体"), (changes[0].Old.Channel, changes[0].Best.Channel));
        Assert.False(changes[1].Old.FromSelf);
        Assert.True(changes[1].Best.FromSelf);
        Assert.Null(changes[2].Old.Alternate);
        Assert.Equal("HELLO", changes[2].Best.Alternate);
        Assert.Equal(2, tracker.Count);
    }

    [Fact]
    public void ConfidenceUpgradesAndUndispatchedHistoryDoNotReportCorrections()
    {
        var tracker = new ChatTracker();
        var history = L("甲");
        var weak = L("wait") with { Evidence = new([.99f, .99f, .45f, .99f], []) { SpeakerSample = 1 } };
        var clear = weak with { Evidence = new([.99f, .99f, .99f, .99f], []) { SpeakerSample = 2 } };
        Step(tracker, 2, weak, history, weak);
        tracker.AttachAuthor(weak);
        var plan = tracker.Evaluate([history with { ColorSelf = true }, clear], null);
        Assert.Equal(2, plan.Revisions?.Count);
        Assert.Empty(tracker.Commit(in plan, out _, onRevision: (_, _) => Assert.Fail()));
    }

    [Fact]
    public void JointlyObservedOldSingletonIsHeldUntilHistoryRecovers()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, a);
        Step(tracker, 4, null, a);
        Step(tracker, 4, null);
        Step(tracker, 4, null, L("无关", channel: "广播"));
        Step(tracker, 4, null, a, b, c, d);
    }

    [Fact]
    public void OldSingletonRepostedWithExactTailContextEmitsOnce()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, a);
        Step(tracker, 5, a, b, c, d, a);
        Step(tracker, 5, null, b, c, d, a);
    }

    [Fact]
    public void AClippedFrameDoesNotEraseTheEarlierJointObservation()
    {
        var tracker = new ChatTracker();
        var rows = "甲乙丙丁戊己".Select(c => L(c.ToString())).ToArray();
        Step(tracker, 6, rows[^1], rows);
        Step(tracker, 6, null, rows[2], rows[4], rows[5]);
        Step(tracker, 6, null, rows[0]);
        Step(tracker, 6, null, rows);
    }

    [Theory]
    [InlineData("hello", "hell0")]
    [InlineData("HALO00", "HAL000")]
    public void ClippedOldVariantNeverPollutesTheSuffix(string original, string variant)
    {
        var tracker = new ChatTracker();
        var a = L(original); var b = L("乙"); var c = L("丙"); var d = L("丁"); var e = L("戊");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, L(variant));
        Step(tracker, 5, e, L(variant), e);
        Step(tracker, 5, null, a, b, c, d, e);
        var peer = L(variant, "Other");
        Step(tracker, 6, peer, peer);
    }

    [Fact]
    public void ClippingAndDriftDoNotReachTranslationButConfirmedRepostDoes()
    {
        using var api = new OfflineChatStub();
        List<Message> subtitles = [];
        var session = new LiveSession(new(), api.Services, subtitles.Add, _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        var a = L("hello"); var b = L("ready"); var c = L("wait"); var d = L("cover me");
        void Scan(params ChatLine[] rows) => session.AcceptScan(tracker, rows.Length, rows, 0);
        Scan(a, b, c, d);
        Scan(b, d);
        Scan();
        Scan(L("he11o"));
        Scan(a);
        Assert.Equal(d.Body, Assert.Single(subtitles).Original);
        Assert.Single(api.Prompts);
        Scan(d, a);
        Scan(d, a);
        Assert.Equal(new[] { d.Body, a.Body }, subtitles.Select(m => m.Original));
        Assert.Equal(2, api.Prompts.Count);
        Step(tracker, 5, null, d, a);
    }

    [Fact]
    public void ExactLastMessageAloneCanConfirmARepostAfterClipping()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, a);
        Step(tracker, 5, a, d, a);
        Step(tracker, 5, null, d, a);
    }

    [Fact]
    public void WeakLastMessageAloneCannotConfirmARepost()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("hello");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, L("hell0"), a);
        Step(tracker, 5, a, d, a);
    }

    [Fact]
    public void IndependentlyObservedSingletonCanBeRepostedImmediately()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁");
        Step(tracker, 1, a, a);
        Step(tracker, 2, b, b);
        Step(tracker, 3, c, c);
        Step(tracker, 4, d, d);
        Step(tracker, 5, a, a);
    }

    [Fact]
    public void SparseHistoryScrollDoesNotReorderRecordsOrMaskNewTail()
    {
        var tracker = new ChatTracker();
        var full = "甲乙丙丁戊己庚辛壬".Select(ch => L(ch.ToString())).ToArray();
        var (a, b, c, d, e, _, g, h, x) = (full[0], full[1], full[2], full[3], full[4], full[5], full[6], full[7], full[8]);
        Step(tracker, 8, h, full[..8]);
        Step(tracker, 8, null, a, c, d);
        Step(tracker, 8, null, b, e, g);
        Step(tracker, 8, null, a, d, h);
        Step(tracker, 9, x, c, e, h, x);
        Step(tracker, 9, null, c, e, h, x);
    }

    [Fact]
    public void LocalNoiseBetweenExactNeighborsIsNotRegistered()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁"); var e = L("戊");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, a, L("干扰行"), c, d);
        Step(tracker, 5, e, b, c, d, e);
    }

    [Fact]
    public void ExactContextAroundOcrVariantsAllowsOneNewTail()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("HALOOO"); var c = L("hello"); var d = L("丁"); var e = L("GG");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 5, e, a, L("HAL000"), L("he11o"), d, e);
        Step(tracker, 5, null, a, b, c, d, e);
    }

    [Fact]
    public void ATrulyNewTailOvertakesTheHeldResidualWithoutBackfill()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁"); var e = L("戊");
        Step(tracker, 4, d, a, b, c, d);
        Step(tracker, 4, null, a);
        Step(tracker, 5, e, a, e);
        Step(tracker, 5, null, a, b, c, d);
        Step(tracker, 5, null, e);
    }

    [Fact]
    public void AnUnregisteredVariantNeverBecomesTheBaseForTheNextComparison()
    {
        var tracker = new ChatTracker();
        var original = L("abcdefghijklmnop");
        var intermediate = L("zzcdefghijklmnop");
        var different = L("zzcdefghijklmnzz");
        Step(tracker, 1, original, original);
        Step(tracker, 1, null, intermediate);
        Step(tracker, 2, different, different);
    }

    [Fact]
    public void AmbiguousRepeatedPhraseUsesSurroundingOrderAndAllowsLaterRepost()
    {
        var tracker = new ChatTracker();
        var a = L("甲"); var b = L("乙"); var c = L("丙"); var d = L("丁");
        var e = L("戊"); var f = L("己"); var g = L("庚"); var r = L("重复短语");
        Step(tracker, 9, g, a, r, b, c, d, r, e, f, g);
        Step(tracker, 9, null, d, r, f, g);
        Step(tracker, 9, null, a, r, b);
        Step(tracker, 9, null, c, r, e);
        Step(tracker, 10, r, e, f, g, r);
        Step(tracker, 10, null, e, f, g, r);
    }

    [Fact]
    public void FuzzyEvidenceDoesNotCrossPlayerOrChannelIdentity()
    {
        var tracker = new ChatTracker();
        ChatLine original = L("hello"), second = L("hell0", "Other");
        var third = L("he11o", channel: "全体");
        Step(tracker, 1, original, original);
        Step(tracker, 2, second, second);
        Step(tracker, 3, third, third);
        var self = L("hello", "我"); var otherSelf = L("hell0", "我", "全体");
        Step(tracker, 4, self, self);
        Step(tracker, 5, otherSelf, otherSelf);
        Step(tracker, 5, null, self, otherSelf);
        Step(tracker, 5, null, otherSelf with { Channel = "所有玩家" });
    }

    [Theory]
    [InlineData("HALO00", "HAL000")]
    [InlineData("hello", "hell0")]
    [InlineData("hello", "he11o")]
    public void ShortOcrVariantDoesNotTranslateOrDisplayAgain(string first, string variant)
    {
        using var api = new OfflineChatStub();
        List<Message> subtitles = [];
        var session = new LiveSession(new(), api.Services, subtitles.Add, _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        void Scan(params ChatLine[] rows) => session.AcceptScan(tracker, rows.Length, rows, 0);
        Scan(L(first));
        Scan(L(variant));
        Scan();
        Scan(L(first));
        Scan(L(variant));
        Assert.Equal(first, Assert.Single(subtitles).Original);
        Assert.Single(api.Prompts);
        Step(tracker, 1, null, L(first));
    }

    [Theory]
    [InlineData("A", "B")]
    [InlineData("B", "8")]
    [InlineData("O", "0")]
    [InlineData("abLde", "ab1de")]
    [InlineData("A1", "A2")]
    [InlineData("1HP", "2HP")]
    [InlineData("-120", "-150")]
    [InlineData("go A", "go B")]
    [InlineData("one mid", "two mid")]
    [InlineData("GG", "GGS")]
    [InlineData("好", "好1")]
    [InlineData("好", "好的")]
    [InlineData("好", "好■")]
    [InlineData("everyone please rotate to site A", "everyone please rotate to site B")]
    [InlineData("I need your help at the doors after 120 damage", "I need your help at the doors after 150 damage")]
    [InlineData("enemy took 120dmg behind the box", "enemy took 150dmg behind the box")]
    [InlineData("please watch the left entrance until we rotate", "please watch the right entrance until we rotate")]
    [InlineData("hold this position we have three teammates ready", "hold this position we have two teammates ready")]
    public void TrueDifferencesAreNotCollapsed(string original, string next)
    {
        var tracker = new ChatTracker();
        ChatLine a = L(original), b = L(next);
        Step(tracker, 1, a, a);
        Step(tracker, 2, b, b);
    }

    [Fact]
    public void ConfusableSpeakerVerticalBarMatchesWithoutMergingShortOrNumericNames()
    {
        var tracker = new ChatTracker();
        var bar = L("?", "BB|蕾娜");
        var letter = L("?", "BBI蕾娜");
        Step(tracker, 1, bar, bar);
        Step(tracker, 1, null, letter);

        var bodyFirst = L("hold mid until rotate", "BB|蕾娜");
        var bodyJitter = L("hold mid unti1 rotate", "BBI蕾娜");
        Step(tracker, 2, bodyFirst, bodyFirst);
        Step(tracker, 2, null, bodyJitter);

        var peer1 = L("?", "Player1");
        var peer2 = L("?", "Player2");
        Step(tracker, 3, peer1, peer1);
        Step(tracker, 4, peer2, peer2);

        var shortA = L("?", "靜");
        var shortB = L("?", "菲德");
        Step(tracker, 5, shortA, shortA);
        Step(tracker, 6, shortB, shortB);
    }
}
