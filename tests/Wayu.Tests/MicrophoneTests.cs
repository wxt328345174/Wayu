using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MicrophoneGapVetoesReleaseEvenWhenPollWins(bool pollFirst)
    {
        var state = Permit.Capture;
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Partial press"), () => state,
            onRelease: true, waitForStop: true);
        var bytes = MemoryMarshal.AsBytes(Sound(192).AsSpan());
        gate.Samples(bytes, 0, 0, 0);
        state = Permit.Released;
        if (pollFirst)
        {
            Assert.False(gate.Poll());
            Assert.True(gate.AwaitingStop);
        }
        gate.Samples(bytes, AudioClientBufferFlags.DataDiscontinuity, 0, 0);
        gate.CompleteRelease();
        Assert.False(gate.AwaitingStop);
        Assert.False(gate.Poll());
        Assert.Equal(new VoiceStats(1, 192, 0, 6, 0, 1, 1, Permit.Gap), gate.Stats);
    }

    [Theory]
    [InlineData("released")]
    [InlineData("canceled")]
    [InlineData("invalid")]
    [InlineData("newPress")]
    public void StoppingMicrophoneNeverAcceptsLateSamplesOrInvalidPress(string end)
    {
        List<Clip> clips = [];
        long now = 150;
        var state = Permit.Capture;
        var gate = new VoiceGate(new Marker(), clips.Add, () => state, onRelease: true,
            pressedAt: 100, waitForStop: true, clock: () => now);
        Assert.False(gate.HasPackets);
        gate.Samples([], 0, 0, 0);
        Assert.False(gate.HasPackets);
        gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), AudioClientBufferFlags.DataDiscontinuity, 0, 0);
        Assert.True(gate.HasPackets);
        Assert.Equal(50, gate.Snapshot.FirstPacketMs);
        Assert.True(gate.Snapshot.FirstGap);
        now += 10;
        state = Permit.Released;
        Assert.False(gate.Poll());
        gate.Samples(MemoryMarshal.AsBytes(Sound(64, 9999).AsSpan()), 0, 0, 0);
        Assert.Empty(clips);
        if (end == "canceled") gate.Discard();
        if (end == "invalid") state = Permit.Invalid;
        if (end == "newPress") state = Permit.Capture;
        gate.CompleteRelease();
        gate.CompleteRelease();
        Assert.False(gate.AwaitingStop);
        if (end != "released")
        {
            Assert.Empty(clips);
            Assert.Equal(Permit.Invalid, gate.Stats.End);
        }
        else Assert.Equal(Clip.EncodeWave(Sound(96)), Assert.Single(clips).Wav);
    }

    [Theory]
    [InlineData("clockGap", false)]
    [InlineData("backwards", false)]
    [InlineData("missingClock", false)]
    [InlineData("releaseAfterStall", false)]
    [InlineData("clockError", true)]
    [InlineData("deliveryJitter", true)]
    [InlineData("silentPackets", true)]
    public void MicrophoneSeparatesSampleLossFromSilenceAndDeliveryJitter(string scenario, bool valid)
    {
        long now = 1000;
        var state = Permit.Capture;
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => state, onRelease: true,
            waitForStop: true, clock: () => now);
        var packet = MemoryMarshal.AsBytes(Sound(96).AsSpan());
        gate.Samples(packet, 0, 4800, 1_000_000);
        now += scenario is "clockError" or "backwards" or "clockGap" ? 96 : 500;
        switch (scenario)
        {
            case "clockGap": gate.Samples(packet, 0, 48000, 10_000_000); break;
            case "backwards": gate.Samples(packet, 0, 500, 1_960_000); break;
            case "clockError": gate.Samples(packet, AudioClientBufferFlags.TimestampError, 500, 10_000_000); break;
            case "deliveryJitter": gate.Samples(packet, 0, 9408, 1_960_000); break;
            case "missingClock": gate.Samples(packet, 0, 0, 0); break;
            case "silentPackets":
                gate.Samples(MemoryMarshal.AsBytes(Sound(640).AsSpan()), AudioClientBufferFlags.Silent, 9408, 1_960_000);
                now += 96;
                gate.Samples(packet, 0, 40128, 8_360_000);
                break;
        }
        state = Permit.Released;
        Assert.False(gate.Poll());
        gate.CompleteRelease();
        Assert.Equal(valid ? Permit.Released : Permit.Gap, gate.Stats.End);
        if (!valid) Assert.Empty(clips);
        else Assert.Equal(scenario == "silentPackets" ? 832 : 192, Assert.Single(clips).DurationMs);
    }

    [Fact]
    public void NewPressDuringFinalFrameCannotAuthorizeThePreviousClip()
    {
        var state = Permit.Capture;
        int checks = 0;
        Permit Check() => state == Permit.Released && ++checks > 2 ? Permit.Capture : state;
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Old clip submitted"), Check,
            onRelease: true, waitForStop: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(91).AsSpan()), 0, 0, 0);
        state = Permit.Released;
        Assert.False(gate.Poll());
        gate.CompleteRelease();
        Assert.Equal(Permit.Invalid, gate.Stats.End);
        Assert.Equal(1, gate.Stats.Discarded);
        Assert.Equal(0, gate.Stats.Segments);
    }

    // Generate an actual WAV through both capture modes without opening an endpoint.
    internal static Clip SyntheticClip(bool dictate)
    {
        List<Clip> clips = [];
        bool down = false;
        var keys = new MicrophoneKeys(new() { DictationEnabled = true }, _ => down);
        if (dictate)
        {
            Assert.Null(keys.Next());
            down = true;
            Assert.Equal(Source.Dictation, keys.Next());
        }
        var gate = new VoiceGate(new Marker(), clips.Add, () => dictate ? keys.Check() : Permit.Capture, dictate);
        gate.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
        gate.Samples(MemoryMarshal.AsBytes(Sound(512, 0).AsSpan()), 0, 0, 0);
        if (dictate)
        {
            Assert.Empty(clips);
            down = false;
            Assert.False(gate.Poll());
        }
        var clip = Assert.Single(clips);
        Assert.True(clip.DurationMs >= 192);
        return clip;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheConfiguredTranslationKeyIsPolled(bool japan)
    {
        HashSet<int> held = ['V'];
        var settings = new Options { DictationEnabled = true, DictationKey = 'G', JapanMode = japan };
        var keys = new MicrophoneKeys(settings, key =>
        {
            Assert.Equal('G', key);
            return held.Contains(key);
        });
        Assert.Null(keys.Next());
        held.Add('G');
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(Permit.Capture, keys.Check());
        held.Remove('G');
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
    }

    [Fact]
    public void DisabledDictationNeverPollsKeys()
    {
        var keys = new MicrophoneKeys(new() { TeamVoiceEnabled = true }, _ => throw new InvalidOperationException());
        Assert.Null(keys.Next());
    }

    [Theory]
    [InlineData(false, false, 'H')]
    [InlineData(true, true, 'H')]
    [InlineData(false, false, 'G')]
    [InlineData(true, true, 'G')]
    [InlineData(false, true, 0)]
    public void IneligibleDirectKeyIsNeverPolledAndOriginalKeyOnlyCopies(bool japan, bool enabled, int direct)
    {
        var settings = new Options
        {
            DictationEnabled = true, DictationKey = 'G', JapanMode = japan,
            DirectSendEnabled = enabled, DirectSendKey = direct
        };
        bool down = false;
        var keys = new MicrophoneKeys(settings, key =>
        {
            Assert.Equal('G', key);
            return down;
        });
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.False(keys.DirectSend);
        down = false;
        Assert.Equal(Permit.Released, keys.Check());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedKeyUsesTheSwitchAtPressTimeAndPollsOnlyOnce(bool enabled)
    {
        var config = new Options
        {
            DictationEnabled = true, DictationKey = 'G', DirectSendKey = 'G', DirectSendEnabled = enabled
        };
        int polls = 0;
        bool down = false;
        var keys = new MicrophoneKeys(config, key =>
        {
            Assert.Equal('G', key);
            polls++;
            return down;
        });
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(2, polls);
        Assert.Equal(enabled, keys.DirectSend);
        config.DirectSendEnabled = !enabled;
        Assert.Equal(Permit.Capture, keys.Check());
        Assert.Equal(enabled, keys.DirectSend);
        down = false;
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Equal(!enabled, keys.DirectSend);
        Assert.Equal(2, keys.Number);
    }

    [Fact]
    public void EnablingASeparateHeldKeyWaitsForReleaseAndDisablingDoesNotEndItsRecording()
    {
        var config = new Options { DictationEnabled = true, DictationKey = 'G', DirectSendKey = 'H' };
        HashSet<int> held = ['H'];
        var keys = new MicrophoneKeys(config, held.Contains);
        Assert.Null(keys.Next());
        config.DirectSendEnabled = true;
        Assert.Null(keys.Next());
        Assert.Null(keys.Next());
        held.Clear();
        Assert.Null(keys.Next());
        held.Add('H');
        Assert.Equal(Source.Dictation, keys.Next());
        config.DirectSendEnabled = false;
        Assert.Equal(Permit.Capture, keys.Check());
        Assert.True(keys.DirectSend);
        held.Clear();
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
        held.Add('H');
        Assert.Null(keys.Next());
        held.Add('G');
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.False(keys.DirectSend);
        Assert.Equal(2, keys.Number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstKeyOwnsTheRecordingAndEitherNextPressCancelsThePreviousRequest(bool direct)
    {
        var config = new Options
        {
            DictationEnabled = true, DictationKey = 'G', DirectSendEnabled = true, DirectSendKey = 'H'
        };
        int first = direct ? 'H' : 'G', other = direct ? 'G' : 'H';
        HashSet<int> held = [first];
        var keys = new MicrophoneKeys(config, held.Contains);
        using var presses = new DictationPresses(new MemoryClipboard(), default);
        Assert.Null(keys.Next()); // Already down at session start.
        held.Clear();
        Assert.Null(keys.Next());
        held.Add(first);
        Assert.Equal(Source.Dictation, keys.Next());
        var request = presses.Begin(keys.Number, keys.DirectSend);
        Assert.Equal(direct, request.DirectSend);
        held.Add(other);
        Assert.Equal(Permit.Capture, keys.Check());
        held.Remove(first);
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next()); // No handoff to the key still held.
        Assert.True(request.Current);
        held.Clear();
        Assert.Null(keys.Next());
        held.Add(other);
        Assert.Equal(Source.Dictation, keys.Next());
        var next = presses.Begin(keys.Number, keys.DirectSend);
        Assert.False(request.Current);
        Assert.Equal(direct, request.DirectSend);
        Assert.Equal(!direct, next.DirectSend);
        Assert.Equal(2, next.Press);
    }

    [Fact]
    public void SimultaneousKeysStayBlockedUntilBothHaveBeenReleased()
    {
        var config = new Options
        {
            DictationEnabled = true, DictationKey = 'G', DirectSendEnabled = true, DirectSendKey = 'H'
        };
        HashSet<int> held = [];
        var keys = new MicrophoneKeys(config, held.Contains);
        Assert.Null(keys.Next());
        held.UnionWith(['G', 'H']);
        Assert.Null(keys.Next());
        held.Remove('G');
        Assert.Null(keys.Next());
        held.Clear();
        Assert.Null(keys.Next());
        held.Add('H');
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.True(keys.DirectSend);
        Assert.Equal(1, keys.Number);
    }

    [Fact]
    public void CancelingDictationDoesNotBlockTheCableOrSubmitBufferedAudio()
    {
        bool down = false, active = true;
        var keys = new MicrophoneKeys(new() { DictationEnabled = true, TeamVoiceEnabled = true }, _ => down);
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Dictation, keys.Next());
        var mic = new VoiceGate(new Marker(), _ => Assert.Fail("Unconfirmed audio"),
            () => active ? keys.Check() : Permit.Invalid, onRelease: true);
        List<Clip> team = [];
        var cable = new VoiceGate(new Marker(), team.Add, () => Permit.Capture);
        foreach (var gate in new[] { mic, cable })
        {
            gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
            gate.Samples(MemoryMarshal.AsBytes(Sound(480, 0).AsSpan()), 0, 0, 0);
        }
        Assert.Single(team);
        Assert.Equal(0, mic.Stats.Segments);
        mic.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
        active = false;
        down = false;
        Assert.False(mic.Poll());
        Assert.Equal(Permit.Invalid, mic.Stats.End);
        Assert.Equal(0, mic.Stats.Segments);
    }
}
