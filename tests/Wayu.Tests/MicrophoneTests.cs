using System.Runtime.InteropServices;

namespace Wayu.Tests;

public partial class VoiceTests
{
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
