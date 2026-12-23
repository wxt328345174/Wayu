using System.Runtime.InteropServices;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData(TalkKey.Mouse4, 0x0040, 0x0080)]
    [InlineData(TalkKey.Mouse5, 0x0100, 0x0200)]
    public void SharedSideButtonKeepsTheOriginalRawPressAcrossSwitchChanges(int key, ushort down, ushort up)
    {
        var config = new Options { DictationEnabled = true, DictationKey = key, DirectSendKey = key };
        var side = new SideButtonState(key);
        var keys = new MicrophoneKeys(config, _ => false, side);
        Assert.Null(keys.Next());
        foreach (bool enabled in new[] { false, true })
        {
            side.Update(down, Environment.TickCount);
            Assert.Equal(Source.Dictation, keys.Next());
            config.DirectSendEnabled = !enabled;
            Assert.Equal(Permit.Capture, keys.Check());
            Assert.Equal(enabled, keys.DirectSend);
            Assert.Null(keys.Next());
            side.Update(up, Environment.TickCount);
            Assert.Equal(Permit.Released, keys.Check());
            Assert.Null(keys.Next());
        }
        Assert.Equal(2, keys.Number);
    }

    [Fact]
    public void SeparateSideButtonHeldBeforeEnablingCannotCreateAPress()
    {
        var config = new Options { DictationEnabled = true, DictationKey = 'G', DirectSendKey = TalkKey.Mouse5 };
        var direct = new SideButtonState(config.DirectSendKey);
        var keys = new MicrophoneKeys(config, _ => false, directSide: direct);
        Assert.Null(keys.Next());
        direct.Update(0x0100, Environment.TickCount);
        Assert.Null(keys.Next());
        config.DirectSendEnabled = true;
        Assert.Null(keys.Next());
        direct.Update(0x0200, Environment.TickCount);
        Assert.Null(keys.Next());
        direct.Update(0x0100, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.True(keys.DirectSend);
        Assert.Equal(1, keys.Number);
    }

    [Theory]
    [InlineData(TalkKey.Mouse4, TalkKey.Mouse5)]
    [InlineData(TalkKey.Mouse5, TalkKey.Mouse4)]
    public void BothSideButtonsShareOneRecorderButOnlyTheTriggerCanReleaseIt(int copyKey, int sendKey)
    {
        var config = new Options
        {
            DictationEnabled = true, DictationKey = copyKey, DirectSendEnabled = true, DirectSendKey = sendKey
        };
        var copy = new SideButtonState(copyKey);
        var send = new SideButtonState(sendKey);
        var keys = new MicrophoneKeys(config, _ => false, copy, directSide: send);
        void Input(ushort flags)
        {
            int now = Environment.TickCount;
            copy.Update(flags, now);
            send.Update(flags, now);
        }
        Assert.Null(keys.Next());
        Input(0x0140); // Both down in the same packet.
        Assert.Null(keys.Next());
        Input(0x0280);
        Assert.Null(keys.Next());

        Input(0x0040);
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(sendKey == TalkKey.Mouse4, keys.DirectSend);
        var clips = new List<Clip>();
        var gate = new VoiceGate(new Marker(), clips.Add, keys.Check, onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
        Input(0x0100);
        Assert.True(gate.Poll());
        Input(0x0080);
        Assert.False(gate.Poll());
        Assert.Single(clips);
        Assert.Null(keys.Next());
        Input(0x0200);
        Assert.Null(keys.Next());
        Input(0x0100);
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(sendKey == TalkKey.Mouse5, keys.DirectSend);
        Assert.Equal(2, keys.Number);
        Input(0x0200);
        Assert.Equal(Permit.Released, keys.Check());
    }

    [Fact]
    public void DirectSideButtonInvalidationDiscardsAudioWhenCopyUsesKeyboard()
    {
        var config = new Options
        {
            DictationEnabled = true, DictationKey = 'G', DirectSendEnabled = true, DirectSendKey = TalkKey.Mouse5
        };
        var send = new SideButtonState(config.DirectSendKey);
        var keys = new MicrophoneKeys(config, _ => false, directSide: send);
        Assert.Null(keys.Next());
        send.Update(0x0100, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.True(keys.DirectSend);
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Unexpected submission"), keys.Check, onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
        send.Cancel("removed");
        Assert.False(gate.Poll());
        Assert.Equal(Permit.Invalid, gate.Stats.End);
        Assert.Equal(1, gate.Stats.Discarded);
    }

    [Theory]
    [InlineData(TalkKey.Mouse4, 0x0040, 0x0080, 0x0100)]
    [InlineData(TalkKey.Mouse5, 0x0100, 0x0200, 0x0040)]
    public void SideButtonRecordsOnceWhenPollingMissesTheEntirePress(int key, ushort down, ushort up, ushort other)
    {
        var config = new Options { DictationEnabled = true, DictationKey = key };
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
        var gate = new VoiceGate(new Marker(), clips.Add, () => keys.Check(), onRelease: true);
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
        Assert.Equal(Permit.Capture, keys.Check());
        if (rawFirst) side.Update(0x80, Environment.TickCount);
        else polled = false;
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
        polled = false;
        side.Update(0x80, Environment.TickCount);
        Assert.Null(keys.Next());
        polled = true;
        Assert.Equal(Source.Dictation, keys.Next());
        polled = false;
        Assert.Equal(Permit.Released, keys.Check());
    }

    [Theory]
    [InlineData(TalkKey.Mouse4, 0x0040, 0x0080)]
    [InlineData(TalkKey.Mouse5, 0x0100, 0x0200)]
    public void PollingFirstCannotJoinTwoRawPressesBetweenChecks(int key, ushort down, ushort up)
    {
        bool held = false;
        var config = new Options { DictationEnabled = true, DirectSendEnabled = true };
        var copy = new SideButtonState(config.DictationKey);
        var send = new SideButtonState(config.DirectSendKey);
        var side = key == config.DictationKey ? copy : send;
        var keys = new MicrophoneKeys(config, k => k == key && held, copy, directSide: send);
        Assert.Null(keys.Next());
        held = true;
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(key == config.DirectSendKey, keys.DirectSend);
        Assert.Null(side.Current);
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, keys.Check, onRelease: true);
        var packet = MemoryMarshal.AsBytes(Sound(96).AsSpan());
        gate.Samples(packet, 0, 0, 0);

        int now = Environment.TickCount;
        side.Update(down, now);
        side.Update(up, now);
        side.Update(down, now);
        gate.Samples(packet, 0, 0, 0);
        Assert.False(gate.Poll());
        Assert.Equal(Permit.Released, gate.Stats.End);
        Assert.Equal(96, Assert.Single(clips).DurationMs);
        Assert.Contains("via=raw", keys.EndFields);
        Assert.Null(keys.Next());
        side.Update(up, now);
        held = false;
        Assert.Null(keys.Next());
        held = true;
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(2, keys.Number);
    }

    [Theory]
    [InlineData("removed", false)]
    [InlineData("removed", true)]
    [InlineData("canceled", false)]
    [InlineData("expired", true)]
    public void PollingFirstInvalidationDiscardsAudioEvenAfterAnotherRawDown(string reason, bool rawDown)
    {
        bool held = false;
        var side = new SideButtonState(TalkKey.Mouse4);
        var keys = new MicrophoneKeys(new() { DictationEnabled = true }, _ => held, side);
        Assert.Null(keys.Next());
        held = true;
        Assert.Equal(Source.Dictation, keys.Next());
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Unexpected submission"), keys.Check, onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
        int now = Environment.TickCount;
        if (rawDown) side.Update(0x40, now);
        if (reason == "expired") side.Pump(unchecked(now + SideButtonState.MaxLagMs + 1));
        else side.Cancel(reason);
        side.Update(0x40, Environment.TickCount);
        Assert.False(gate.Poll());
        Assert.Equal(Permit.Invalid, gate.Stats.End);
        Assert.Equal(1, gate.Stats.Discarded);
        Assert.Contains($"via={reason}", keys.EndFields);
        Assert.Null(keys.Next());
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("canceled")]
    [InlineData("stalled")]
    public void InvalidSideButtonHoldDiscardsTheBufferedAudio(string reason)
    {
        bool active = true;
        var side = new SideButtonState(TalkKey.Mouse4);
        var config = new Options { DictationEnabled = true };
        var keys = new MicrophoneKeys(config, _ => false, side);
        Assert.Null(keys.Next());
        side.Update(0x40, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Unexpected audio submission"),
            () => active ? keys.Check() : Permit.Invalid, onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
        switch (reason)
        {
            case "canceled": active = false; break;
            case "disconnect": side.Cancel(); break;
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
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
        var disabled = new MicrophoneKeys(new(), _ => false, side);
        Assert.Null(disabled.Next());
        side.Update(0x80, Environment.TickCount);
        side.Update(0x40, Environment.TickCount);
        Assert.Null(disabled.Next());
    }
}
