using Xunit;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class ChatReplayTests(ITestOutputHelper output)
{
    record Frame(long At, ChatLine[] Rows, int[] New);
    static ChatLine L(string body) => new("Team", "Fixture", body);

    [Fact]
    public void ReopeningWithMissingTailDoesNotRewindTheReference()
    {
        var tracker = new ChatTracker();
        ChatLine a = L("gather"), b = L("ready"), c = L("moving"), x = L("older"), d = L("arrived");
        Frame[] frames = [new(0,[a],[0]),new(220,[a,b],[1]),new(440,[a,b,c],[2]),new(660,[],[]),
            new(880,[x,a,b],[]),new(1100,[x,a,b,c],[]),new(1320,[x,a,b,c,d],[4])];
        List<string> errors=[];
        foreach(var frame in frames)
        {
            var actual=tracker.Advance(frame.Rows,frame.At,out _);
            var positions=actual.Select(row=>Array.FindIndex(frame.Rows,r=>ReferenceEquals(r,row))).ToArray();
            if(!positions.SequenceEqual(frame.New)) errors.Add($"{frame.At}:[{string.Join(',',positions)}]");
        }
        Assert.Empty(errors);
    }

    [Fact]
    public void ReopeningWithBroadcastOnlyAndEmptyFramesKeepsPlayerTail()
    {
        var a=L("go B"); var b=L("wait"); var c=L("cover me");
        ChatLine Broadcast(string text) => new("广播","",text);
        var one=Broadcast("one"); var two=Broadcast("two"); var three=Broadcast("three");
        var four=Broadcast("four"); var five=Broadcast("five");
        Frame[] script = [new(0,[a],[0]),new(220,[b],[0]),new(440,[c],[0]),new(660,[],[]),
            new(880,[one,two,three,four,a,b,c],[]),new(1100,[],[]),new(1320,[five],[]),
            new(1540,[],[]),new(1760,[five],[]),new(4495,[one,two,three,four,b,c,five],[])];
        var tracker=new ChatTracker();
        List<string> mismatches=[];
        foreach(var f in script)
        {
            var actual=tracker.Advance(f.Rows,f.At,out _);
            output.WriteLine($"{f.At} ms -> [{string.Join(',',actual.Select(row=>Array.FindIndex(f.Rows,r=>ReferenceEquals(r,row))))}]");
            if(!actual.SequenceEqual(f.New.Select(index=>f.Rows[index]))) mismatches.Add(f.At.ToString());
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void PenultimateTailCanPersistThroughBlankWithoutRewinding()
    {
        var tracker = new ChatTracker();
        ChatLine a = L("gather"), b = L("moving");
        Assert.Same(b,Assert.Single(tracker.Advance([a,b],0,out _)));
        Assert.Empty(tracker.Advance([a],220,out var cropped));
        Assert.Equal(("recent",1,2),(cropped.Kind,cropped.Matched,cropped.Retained));
        Assert.Empty(tracker.Advance([a],440,out _));
        Assert.Empty(tracker.Advance([],660,out _));
        Assert.Empty(tracker.Advance([a,b],880,out _));
    }

    [Theory]
    [InlineData(15000)]
    [InlineData(15001)]
    [InlineData(41000)]
    public void ReopeningKnownTailDoesNotDependOnTime(int time)
    {
        var tracker = new ChatTracker();
        ChatLine a = L("go B"), b = L("wait");
        ChatLine[] expanded = [new("广播","","one"),new("广播","","two"),
            new("广播","","three"),new("广播","","four"),a,b];
        Assert.Same(b, Assert.Single(tracker.Advance(expanded,0,out _)));
        Assert.Empty(tracker.Advance([],220,out _));
        Assert.Empty(tracker.Advance(expanded,time,out _));
        Assert.Empty(tracker.Advance(expanded,time+220,out _));
        Assert.Empty(tracker.Advance([],time+440,out _));
        Assert.Empty(tracker.Advance(expanded,time+660,out _));
    }

    [Fact]
    public void ExpansionDispatchesOnlyTheLastPlayerBeforeTrailingBroadcast()
    {
        var tracker = new ChatTracker();
        ChatLine a=L("go B"), b=L("wait"), c=L("cover me"),
            d=L("rotate") with { Speaker = "Second" }, e=L("hold mid") with {Speaker="Third"};
        ChatLine[] expanded=[a,b,c,new("广播","","four"),new("广播","","five"),
            d,e,new("广播","","six")];
        Assert.Same(c,Assert.Single(tracker.Advance([c],0,out _)));
        Assert.Same(e,Assert.Single(tracker.Advance(expanded,220,out _)));
        Assert.Empty(tracker.Advance(expanded,440,out _));
        Assert.Empty(tracker.Advance([d,e,expanded[^1]],660,out _));
        Assert.Empty(tracker.Advance(expanded,880,out _));
    }

    [Fact]
    public void UnknownScreenFallsBackToOneAndNewSessionIsIndependent()
    {
        var tracker=new ChatTracker();
        ChatLine a=L("go B"), d=L("rotate"), e=L("hold mid"), f=L("cover me");
        Assert.Same(a,Assert.Single(tracker.Advance([a],0,out _)));
        Assert.Same(f,Assert.Single(tracker.Advance([d,e,f],220,out _)));
        Assert.Empty(tracker.Advance([d,e,f],440,out _));
        Assert.Same(f,Assert.Single(new ChatTracker().Advance([f],660,out _)));
    }

    [Fact]
    public void EqualTailIsSuppressedButAnotherSpeakerOrChannelIsDistinct()
    {
        var tracker=new ChatTracker();
        ChatLine x=L("hold mid"), a=L("go B"), b=L("wait"), repeat=b with {};
        Assert.Same(a,Assert.Single(tracker.Advance([a],0,out _)));
        Assert.Same(b,Assert.Single(tracker.Advance([a,b],220,out _)));
        Assert.Empty(tracker.Advance([a,b,repeat],440,out _));
        Assert.Empty(tracker.Advance([x,a,b,repeat],660,out _));
        var peer=b with { Speaker="Second" };
        var otherChannel=b with { Channel="All" };
        Assert.Same(peer,Assert.Single(tracker.Advance([b,repeat,peer],880,out _)));
        Assert.Same(otherChannel,Assert.Single(tracker.Advance([peer,otherChannel],1100,out _)));
    }

    [Fact]
    public void RecentWindowCountsAcceptedRowsRatherThanScansOrElapsedTime()
    {
        var tracker = new ChatTracker();
        var a = L("go A");
        var b = L("go B");
        var c = L("hold");
        var d = L("wait");
        foreach (var row in new[] { a, b, c })
            Assert.Same(row, Assert.Single(tracker.Advance([row],0,out _)));
        Assert.Empty(tracker.Advance([a],1,out var recent));
        Assert.Equal(("recent",1,3), (recent.Kind,recent.Matched,recent.Retained));
        for (int i = 0; i < 16; i++)
        {
            Assert.Empty(tracker.Advance([],20000+i,out var blank));
            Assert.Equal(("empty",0,3), (blank.Kind,blank.Matched,blank.Retained));
            Assert.Empty(tracker.Advance([new("系統","我","not a player"), a],50000+i,out var again));
            Assert.Equal(3, again.Retained);
        }
        Assert.Same(d, Assert.Single(tracker.Advance([d],60000,out var fresh)));
        Assert.Equal(("latest",0,4), (fresh.Kind,fresh.Matched,fresh.Retained));
        Assert.Same(a, Assert.Single(tracker.Advance([a],60001,out var repeated)));
        Assert.Equal(5, repeated.Retained);
        Assert.Same(a, Assert.Single(new ChatTracker().Advance([a])));
    }

    [Fact]
    public void MultipleRowsCanProvideHistoryEvenAfterEveryRowAgedOutOfRecentWindow()
    {
        var tracker = new ChatTracker();
        var rows = Enumerable.Range(0, 7).Select(i => L($"call {i}")).ToArray();
        Assert.Same(rows[5], Assert.Single(tracker.Advance(rows[..6], 0, out var initial)));
        Assert.Equal(6, initial.Retained);
        Assert.Empty(tracker.Advance([new("廣播","我","banner")], 10, out var filtered));
        Assert.Equal(6, filtered.Retained);
        Assert.Empty(tracker.Advance(rows[..3], 120000, out var history));
        Assert.Equal("history",history.Kind);
        Assert.Equal(6,history.Retained);
        Assert.Empty(tracker.Advance(rows[2..5], 120100, out var inner));
        Assert.Equal("history",inner.Kind);
        Assert.Equal(6,inner.Retained);
        Assert.Empty(tracker.Advance(rows[..6], 120200, out var restored));
        Assert.Equal(6,restored.Retained);
        Assert.Same(rows[6],Assert.Single(tracker.Advance(rows,120300,out var add)));
        Assert.Equal(7,add.Retained);
    }

    [Fact]
    public void SameFrameRegistersEachNewTailButNeverBackfillsWhenLastRowIsRepeated()
    {
        var tracker = new ChatTracker();
        var a = L("A");
        var b = L("B");
        var c = L("C");
        var d = L("D");
        Assert.Same(b,Assert.Single(tracker.Advance([a,b],0,out var first)));
        Assert.Equal(2,first.Retained);
        Assert.Empty(tracker.Advance([a,b,c,d,b],1,out var suppressed));
        Assert.Equal(4,suppressed.Retained);
        Assert.Empty(tracker.Advance([c],2,out _));
        Assert.Empty(tracker.Advance([d],3,out _));
        Assert.Empty(tracker.Advance([a,b,c,d,b],4,out var frozen));
        Assert.Equal(4,frozen.Retained);
        // A was observed together with B, C and D. The isolated old row is now a
        // clipped remnant candidate, not a confirmed repeat after the current end.
        Assert.Empty(tracker.Advance([a],5,out var isolated));
        Assert.Equal(4,isolated.Retained);
    }

    [Theory]
    [InlineData("abcdefghijk","abcdefghijz",false)] // 11-character strings stay exact.
    [InlineData("abcdefghijkl","abcdefghijzz",true)]
    [InlineData("abcdefghijkl","abcdefghi",false)] // Both must have at least 12 characters.
    [InlineData("abcdefghijklmno","abcdefghijklxyz",true)] // Exactly 80%.
    [InlineData("abcdefghijklmno","abcdefghijkwxyz",false)]
    [InlineData("1HP","2HP",false)]
    [InlineData("go A","go B",false)]
    [InlineData("A","B",false)]
    [InlineData("Ａ","a",true)]
    [InlineData("Don't go!","don’t go.",true)]
    [InlineData("???","!!!",false)]
    public void MatchingRespectsShortCalloutsAndTheLongSimilarityBoundary(string original, string seen, bool match)
    {
        var tracker = new ChatTracker();
        Assert.Single(tracker.Advance([L(original)]));
        var replay = L(seen);
        var dispatched = tracker.Advance([replay],1,out var info);
        if (match) Assert.Empty(dispatched);
        else Assert.Same(replay,Assert.Single(dispatched));
        Assert.Equal(match ? 1 : 2,info.Retained);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LongOcrTailAndPunctuationNeverRewriteTheFirstAcceptedBody(bool clippedFirst)
    {
        var tracker = new ChatTracker();
        ChatLine full = L("Hold mid until I arrive then go.");
        ChatLine clipped = L("Hold mid until I arrive then");
        ChatLine first = clippedFirst ? clipped : full;
        Assert.Same(first,Assert.Single(tracker.Advance([first])));
        Assert.Empty(tracker.Advance([clippedFirst ? full : clipped]));
        Assert.Empty(tracker.Advance([full with { Body = "Hold mid until I arrive then go!" }], 1, out var info));
        Assert.Equal(1, info.Retained);
    }

    [Fact]
    public void TrailingExcludedRowsKeepUnmatchedHistoricalFluctuationsFromReplaying()
    {
        var tracker = new ChatTracker();
        var msg1 = L("??") with { Speaker = "PlayerA" };
        var msg2 = L("?") with { Speaker = "PlayerB" };
        var b1 = new ChatLine("广播", "", "one");
        var b2 = new ChatLine("广播", "", "two");

        // Even on the very first scan, two trailing excluded lines suppress dispatch and avoid recording.
        Assert.False(tracker.TryPeekTail([msg1, b1, b2], null, out _, out _));
        Assert.Empty(tracker.Advance([msg1, b1, b2], 0, out var firstHistory));
        Assert.Equal("history", firstHistory.Kind);
        Assert.Equal(0, firstHistory.Retained);

        Assert.Same(msg1, Assert.Single(tracker.Advance([msg1], 0, out _)));
        Assert.Same(msg2, Assert.Single(tracker.Advance([msg2], 1, out _)));

        // Reopening with 2+ trailing broadcasts suppresses unmatched speaker/body OCR drift.
        ChatLine[] driftedHistory = [L("?") with { Speaker = "PlayerB'" }, b1, b2];
        Assert.False(tracker.TryPeekTail(driftedHistory, null, out _, out _));
        Assert.Empty(tracker.Advance(driftedHistory, 2, out var alignment));
        Assert.Equal("history", alignment.Kind);
        Assert.Equal(2, alignment.Retained);

        // One trailing broadcast can still accompany a real new message at the bottom.
        var fresh = L("new call") with { Speaker = "PlayerC" };
        Assert.True(tracker.TryPeekTail([fresh, b1], null, out _, out _));
        Assert.Same(fresh, Assert.Single(tracker.Advance([fresh, b1], 3, out _)));
    }
}
