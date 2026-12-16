using System.Runtime.InteropServices;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData(TalkKey.Mouse4, 0x0040, 0x0080, 0x0100)]
    [InlineData(TalkKey.Mouse5, 0x0100, 0x0200, 0x0040)]
    public void SideButtonRecordsOnceWhenPollingMissesTheEntirePress(int key, ushort down, ushort up, ushort other)
    {
        var config = new Options { SelfVoiceEnabled = true, PushToTalk = 'V', DictationEnabled = true, DictationKey = key };
        var side = new SideButtonState(key);
        var keys = new MicrophoneKeys(config, _ => false, side);
        Assert.Null(keys.Next());
        side.Update(other, Environment.TickCount);
        Assert.False(side.Matches(other));
        Assert.Null(keys.Next());
        side.Update(down, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        var press = side.Current;
        side.Update(down, Environment.TickCount);
        Assert.Same(press, side.Current);
        Assert.Null(keys.Next());
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => keys.Check(Source.Dictation), onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
        Assert.Empty(clips);
        Assert.True(gate.Poll());
        side.Update(up, Environment.TickCount);
        Assert.False(gate.Poll());
        Assert.False(gate.Poll());
        Assert.Equal(192, Assert.Single(clips).DurationMs);
        Assert.Equal(Permit.Released, gate.Stats.End);
        Assert.Null(keys.Next());
        side.Update(down, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PollingAndRawEventsShareOnePressAndEitherReleaseClosesIt(bool rawFirst)
    {
        bool polled = false;
        var side = new SideButtonState(TalkKey.Mouse4);
        var keys = new MicrophoneKeys(new() { DictationEnabled = true }, key => key == TalkKey.Mouse4 && polled, side);
        Assert.Null(keys.Next());
        side.Update(0x40, Environment.TickCount);
        polled = !rawFirst;
        Assert.Equal(Source.Dictation, keys.Next());
        polled = true;
        Assert.Equal(Permit.Capture, keys.Check(Source.Dictation));
        if (rawFirst) side.Update(0x80, Environment.TickCount);
        else polled = false;
        Assert.Equal(Permit.Released, keys.Check(Source.Dictation));
        Assert.Null(keys.Next());
        polled = false;
        side.Update(0x80, Environment.TickCount);
        Assert.Null(keys.Next());
        polled = true;
        Assert.Equal(Source.Dictation, keys.Next());
        polled = false;
        Assert.Equal(Permit.Released, keys.Check(Source.Dictation));
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("canceled")]
    [InlineData("talk")]
    [InlineData("stalled")]
    public void InvalidSideButtonHoldDiscardsTheBufferedAudio(string reason)
    {
        bool talk = false, active = true;
        var side = new SideButtonState(TalkKey.Mouse4);
        var config = new Options { DictationEnabled = true, SelfVoiceEnabled = true, PushToTalk = 'V' };
        var keys = new MicrophoneKeys(config, k => k == 'V' && talk, side);
        Assert.Null(keys.Next());
        side.Update(0x40, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Unexpected audio submission"),
            () => active ? keys.Check(Source.Dictation) : Permit.Invalid, onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
        switch (reason)
        {
            case "canceled": active = false; break;
            case "disconnect": side.Cancel(); break;
            case "talk": talk = true; break;
            case "stalled": side.Pump(unchecked(Environment.TickCount + SideButtonState.MaxLagMs + 1)); break;
        }
        Assert.False(gate.Poll());
        side.Update(0x80, Environment.TickCount);
        Assert.Equal(Permit.Invalid, gate.Stats.End);
        Assert.Equal(1, gate.Stats.Discarded);
        Assert.Equal(0, gate.Stats.Segments);
    }

    [Fact]
    public void StaleOrSupersededPressCannotAuthorizeAnotherRecording()
    {
        var side = new SideButtonState(TalkKey.Mouse4);
        int start = int.MaxValue - 25;
        side.Update(0x40, start);
        var old = Assert.IsType<SideButtonState.Press>(side.Current);
        for (int i = 1; i <= 30; i++) side.Pump(unchecked(start + 50 * i));
        Assert.Equal(Permit.Capture, old.Check(unchecked(start + 1500)));
        Assert.Equal(Permit.Invalid, old.Check(unchecked(start + 2000)));
        side.Update(0x80, unchecked(start + 2100));
        Assert.Equal(Permit.Invalid, old.State);
        var keys = new MicrophoneKeys(new() { DictationEnabled = true }, _ => false, side);
        Assert.Null(keys.Next());
        side.Update(0x40, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        side.Update(0x80, Environment.TickCount);
        side.Update(0x40, Environment.TickCount);
        Assert.Equal(Permit.Released, keys.Check(Source.Dictation));
        Assert.Null(keys.Next());
        var disabled = new MicrophoneKeys(new(), _ => false, side);
        Assert.Null(disabled.Next());
        side.Update(0x80, Environment.TickCount);
        side.Update(0x40, Environment.TickCount);
        Assert.Null(disabled.Next());
    }
}
