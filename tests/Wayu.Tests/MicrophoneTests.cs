using System.Runtime.InteropServices;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData(50, "too_short")]
    [InlineData(245, "released")]
    public void TalkIsRecheckedAfterDeviceStartup(int elapsedMs, string reason)
    {
        long now = 0;
        bool down = false;
        var keys = new MicrophoneKeys(new() { SelfVoiceEnabled = true },
            key => key == 'V' && down, clock: () => now);
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Voice, keys.Next());
        Assert.True(VoiceGate.CanRecord(keys.Check(Source.Voice)));

        now += elapsedMs;
        Assert.True(VoiceGate.CanRecord(keys.Check(Source.Voice)));
        down = false;
        var state = keys.Check(Source.Voice);
        Assert.False(VoiceGate.CanRecord(state));
        Assert.Equal(reason, AudioLane.EndReason(state));
        Assert.Null(keys.Next());
    }

    [Theory]
    [InlineData(80, false)]
    [InlineData(199, false)]
    [InlineData(200, true)]
    [InlineData(350, true)]
    public void TalkStartsAtKeyDownAndFiltersByHoldTimeInsteadOfSpeechLength(int holdMs, bool accepted)
    {
        long now = 1000;
        bool down = false;
        var keys = new MicrophoneKeys(new() { SelfVoiceEnabled = true },
            key => key == 'V' && down, clock: () => now);
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Voice, keys.Next());
        Assert.Equal(Permit.Buffering, keys.Check(Source.Voice));
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => keys.Check(Source.Voice));
        // A short callout is already complete before the hold threshold.
        now += 80;
        gate.Samples(MemoryMarshal.AsBytes(Sound(64).AsSpan()), 0, 0, 0);
        Assert.Equal(2, gate.Stats.VoicedFrames);
        Assert.Empty(clips);
        now = 1000 + holdMs;
        down = false;
        Assert.False(gate.Poll());
        Assert.Equal(accepted ? Permit.Released : Permit.TooShort, gate.Stats.End);
        Assert.Equal(accepted ? 0 : 1, gate.Stats.Discarded);
        now += 1000;
        Assert.False(gate.Poll());
        Assert.Equal(accepted ? 1 : 0, gate.Stats.Segments);
        if (accepted) Assert.Equal(64, Assert.Single(clips).DurationMs);
        else Assert.Empty(clips);
    }

    [Fact]
    public void NewHoldKeepsOnsetSplitsOnPausesAndNeverIncludesAnEarlierTap()
    {
        long now = 0;
        bool down = true;
        var keys = new MicrophoneKeys(new() { SelfVoiceEnabled = true, PushToTalk = 'G' },
            key => key == 'G' && down, clock: () => now);
        Assert.Null(keys.Next()); // Held at session start.
        List<Clip> clips = [];
        VoiceGate Press()
        {
            down = false;
            Assert.Null(keys.Next());
            down = true;
            Assert.Equal(Source.Voice, keys.Next());
            Assert.Null(keys.Next());
            Assert.Equal(Permit.Buffering, keys.Check(Source.Voice));
            return new VoiceGate(new Marker(), clips.Add, () => keys.Check(Source.Voice));
        }
        var tap = Press();
        now += 120;
        tap.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
        down = false;
        tap.Samples(MemoryMarshal.AsBytes(Sound(32).AsSpan()), 0, 0, 0);
        Assert.Equal(Permit.TooShort, tap.Stats.End);
        Assert.Empty(clips);

        now += 500;
        var live = Press();
        now += 100;
        live.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
        now += 128;
        Assert.Equal(Permit.Capture, keys.Check(Source.Voice));
        live.Samples(MemoryMarshal.AsBytes(Sound(128).AsSpan()), 0, 0, 0);
        now += 320;
        live.Samples(MemoryMarshal.AsBytes(Sound(480, 0).AsSpan()), 0, 0, 0);
        Assert.Equal(224 + 60, Assert.Single(clips).DurationMs);
        now += 85;
        live.Samples(MemoryMarshal.AsBytes(Sound(85).AsSpan()), 0, 0, 0);
        down = false;
        Assert.False(live.Poll());
        Assert.False(live.Poll());
        Assert.Equal(new[] { 284, 85 }, clips.Select(c => c.DurationMs));
    }

    [Fact]
    public void BufferingForTalkDoesNotBlockTheCableOrSubmitAfterCancellation()
    {
        long now = 0;
        bool down = false, active = true;
        var keys = new MicrophoneKeys(new() { SelfVoiceEnabled = true, TeamVoiceEnabled = true },
            key => key == 'V' && down, clock: () => now);
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Voice, keys.Next());
        var self = new VoiceGate(new Marker(), _ => Assert.Fail("Unconfirmed audio"),
            () => active ? keys.Check(Source.Voice) : Permit.Invalid);
        List<Clip> team = [];
        var cable = new VoiceGate(new Marker(), team.Add, () => Permit.Capture);
        // Even if a packet would complete a phrase, an unconfirmed hold cannot send it.
        foreach (var gate in new[] { self, cable })
        {
            gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
            gate.Samples(MemoryMarshal.AsBytes(Sound(480, 0).AsSpan()), 0, 0, 0);
        }
        Assert.Single(team);
        Assert.Equal(0, self.Stats.Segments);
        self.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
        active = false;
        now += 300;
        down = false;
        Assert.False(self.Poll());
        Assert.Equal(Permit.Invalid, self.Stats.End);
        Assert.Equal(0, self.Stats.Segments);
    }
}
