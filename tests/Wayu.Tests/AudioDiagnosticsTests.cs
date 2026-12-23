using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Xunit.Abstractions;

namespace Wayu.Tests;

public partial class VoiceTests
{
    static void WithAudioLog(bool detailed, Action<LogWriter, LogScope> check)
    {
        var folder = Directory.CreateTempSubdirectory("WayuAudioDiagnostics-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = detailed };
            check(writer, writer.NewSession());
            Assert.DoesNotContain(writer.Recent(), entry => entry.Code == "log.invalid");
        }
        finally
        {
            foreach (var file in folder.GetFiles("wayu*.log")) file.Delete();
            folder.Delete();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecordingNumbersSurviveReopeningAndRemainSeparateFromPressNumbers(bool detailed)
    {
        WithAudioLog(detailed, (writer, log) =>
        {
            bool held = false;
            var keys = new MicrophoneKeys(new() { DictationEnabled = true }, _ => held, log: log);
            using var presses = new DictationPresses(new MemoryClipboard(), default);
            var counter = new SegmentCounter();
            var clips = new List<Clip>();
            for (int number = 1; number <= 3; number++)
            {
                Assert.Null(keys.Next());
                held = true;
                Assert.Equal(Source.Dictation, keys.Next());
                var request = presses.Begin(keys.Number);
                Assert.Equal(number, request.Press);
                var gate = new VoiceGate(new Marker(), clips.Add, keys.Check, true, counter, request.Press,
                    keys.PressedAt, detailed);
                int before = writer.Revision;
                if (number != 2)
                    gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
                held = false;
                Assert.False(gate.Poll());
                Assert.Equal(before, writer.Revision);
                var reports = new AudioReports(log, $"source=Dictation input=microphone press={number}", true);
                reports.Close(gate.Snapshot, AudioLane.EndReason(gate.Stats.End), keys.EndFields);
                if (number != 2) clips[^1].LogSegment(log);
            }
            var entries = writer.Recent();
            Assert.Equal(new[] { (1, 1), (3, 2) }, clips.Select(c => (c.Press, c.Segment)));
            for (int number = 1; number <= 3; number++)
            {
                var events = entries.Where(e => e.Matches($"press={number}")).ToArray();
                Assert.Single(events, e => e.Code == "hotkey.down");
                var close = Assert.Single(events, e => e.Code == "audio.close");
                Assert.True(close.Matches("via=poll"));
                Assert.Contains("heldMs=", close.Fields);
                Assert.Equal(detailed, close.Fields.Contains("rms="));
                if (number == 2)
                {
                    Assert.DoesNotContain("firstPacketMs=", close.Fields);
                    Assert.Single(events, e => e.Code == "audio.discard" && e.Matches("reason=no_packets"));
                    Assert.DoesNotContain(events, e => e.Code == "audio.segment");
                    continue;
                }
                Assert.Contains("firstPacketMs=", close.Fields);
                Assert.Single(events, e => e.Code == "audio.segment" && e.Matches("input=microphone") &&
                    e.Matches("reason=released") && e.Matches("audioMs=96"));
            }
        });
    }

    [Fact]
    public void MicrophoneReportsCallbackGapsSeparatelyFromTimeUntilRelease()
    {
        WithAudioLog(false, (writer, log) =>
        {
            long now = 100;
            var state = Permit.Capture;
            var gate = new VoiceGate(new Marker(), _ => { }, () => state,
                onRelease: true, waitForStop: true, clock: () => now);
            var packet = MemoryMarshal.AsBytes(Sound(32).AsSpan());
            foreach (int step in new[] { 18, 43, 21 })
            {
                now += step;
                gate.Samples(packet, 0, 0, 0);
            }
            now += 7;
            state = Permit.Released;
            Assert.False(gate.Poll());
            now += 80;
            gate.Samples(packet, 0, 0, 0);
            gate.CompleteRelease();
            var reports = new AudioReports(log, "source=Dictation input=microphone press=1", true);
            reports.Close(gate.Snapshot, "released", null);
            var close = Assert.Single(writer.Recent(), e => e.Code == "audio.close");
            Assert.True(close.Matches("firstPacketMs=18"));
            Assert.True(close.Matches("maxPacketGapMs=43"));
            Assert.True(close.Matches("releaseGapMs=7"));
            Assert.True(close.Matches("receivedMs=96"));
        });
    }

    [Fact]
    public void DetailedLevelsExcludeStaleSilentBytesAndSeparateSingleHitsFromSpeech()
    {
        var state = Permit.Capture;
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => state, true, detailed: true);
        var rails = Sound(32, 0);
        rails[0] = short.MinValue;
        rails[1] = short.MaxValue;
        var bytes = MemoryMarshal.AsBytes(rails.AsSpan());
        gate.Samples(bytes, AudioClientBufferFlags.DataDiscontinuity, 0, 0);
        gate.Samples(bytes, AudioClientBufferFlags.Silent, 0, 0);
        gate.Samples(MemoryMarshal.AsBytes(Sound(32).AsSpan()), 0, 0, 0);
        gate.Samples(bytes, AudioClientBufferFlags.Silent, 0, 0);
        gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
        state = Permit.Released;
        Assert.False(gate.Poll());
        Assert.Single(clips);
        var details = gate.Snapshot.Fields(true);
        var rms = Math.Round(Math.Sqrt((32768d * 32768 + 32767d * 32767 + 2100d * 2100 * 2048) / (7 * 512)));
        Assert.Contains("firstGap=True", details);
        Assert.Contains("silentMs=64", details);
        Assert.Contains($"measuredMs=224 peak=32768 rms={rms} clipped=2", details);
        Assert.Contains("vadPeak=500 vadRun=3 rejectedStarts=1", details);
        Assert.DoesNotContain("vadPeak", gate.Snapshot.Fields(false));
    }

    [Theory]
    [InlineData(0, "no_voice")]
    [InlineData(2100, "short_voice")]
    public void ReleaseWithoutTwoConsecutivePositiveFramesExplainsWhyNoClipWasSent(int amplitude, string reason)
    {
        var state = Permit.Capture;
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail(), () => state, true, detailed: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(32, (short)amplitude).AsSpan()), 0, 0, 0);
        state = Permit.Released;
        Assert.False(gate.Poll());
        Assert.Equal(reason, gate.Snapshot.DiscardReason("released", true, 0));
        Assert.Contains($"rejectedStarts={(amplitude == 0 ? 0 : 1)}", gate.Snapshot.Fields(true));
    }

    [Fact]
    public void CableDiagnosticWindowsSeparateQuietInputFromMissingPacketsAndPreserveTotals()
    {
        WithAudioLog(true, (writer, log) =>
        {
            var gate = new VoiceGate(new Marker(), _ => { }, () => Permit.Capture, detailed: true);
            var bytes = MemoryMarshal.AsBytes(Sound(96).AsSpan());
            gate.Samples(bytes, 0, 0, 0);
            var voiced = gate.ReadStats(finishWindow: true);
            Assert.Contains("windowMs=96 windowPeak=2100 windowRms=2100", voiced.Window.WindowFields);
            Assert.Contains("windowVadPeak=500 windowVadRun=3 windowVoiced=3", voiced.Window.WindowFields);
            Assert.DoesNotContain("windowMs", voiced.Fields(false, true));
            Assert.DoesNotContain("windowMs", voiced.Fields(true));

            gate.Samples(bytes, AudioClientBufferFlags.Silent, 0, 0);
            var quiet = gate.ReadStats(finishWindow: true);
            Assert.Contains("windowMs=96 windowPeak=0 windowRms=0", quiet.Window.WindowFields);
            Assert.Contains("windowVadPeak=490 windowVadRun=0 windowVoiced=0", quiet.Window.WindowFields);
            Assert.Contains("measuredMs=192 peak=2100 rms=1485", quiet.Levels.Fields);
            Assert.Contains("vadPeak=500 vadRun=3", quiet.Levels.Fields);
            Assert.Contains("windowMs=0 ", gate.ReadStats(finishWindow: true).Window.WindowFields);
            log.Debug("audio.stats", $"source=Voice input=cable {quiet.Fields(true, true)}");

            gate.Samples(bytes, 0, 0, 0);
            gate.Poll(false);
            gate.Samples(bytes, 0, 0, 0);
            gate.Poll(true);
            Assert.Contains("windowMs=0 ", gate.Snapshot.Window.WindowFields);
            gate.Samples(MemoryMarshal.AsBytes(Sound(32, short.MaxValue).AsSpan()), 0, 0, 0);
            gate.Discard();
            new AudioReports(log, "source=Voice input=cable", false).Close(gate.Snapshot, "canceled", null);
            var close = Assert.Single(writer.Recent(), e => e.Code == "audio.close");
            Assert.True(close.Matches("windowMs=32") && close.Matches("windowClipped=512"));
            Assert.True(close.Matches("measuredMs=320"));
        });
    }

    [Fact]
    public void EndingAMeterWindowBetweenTheFirstTwoVoicedFramesDoesNotResetSpeech()
    {
        List<Clip> clips = [];
        var state = Permit.Capture;
        var gate = new VoiceGate(new Marker(), clips.Add, () => state, detailed: true);
        var data = MemoryMarshal.AsBytes(Sound(32).AsSpan());
        gate.Samples(data, 0, 0, 0);
        gate.ReadStats(finishWindow: true);
        gate.Samples(data, 0, 0, 0);
        state = Permit.Released;
        Assert.False(gate.Poll());
        Assert.Equal(64, Assert.Single(clips).DurationMs);
        Assert.Contains("windowVadRun=1", gate.Snapshot.Window.WindowFields);
        Assert.Contains("vadRun=2", gate.Snapshot.Levels.Fields);
    }

    [Fact]
    public void LosingAuthorizationAtReleaseIdentifiesTheDiscardedSegment()
    {
        WithAudioLog(false, (writer, log) =>
        {
            int checks = 0;
            var gate = new VoiceGate(new Marker(), _ => Assert.Fail(), () => ++checks switch
            {
                1 => Permit.Capture,
                2 => Permit.Released,
                _ => Permit.Invalid
            }, true, new SegmentCounter(), press: 3);
            gate.Samples(MemoryMarshal.AsBytes(Sound(96).AsSpan()), 0, 0, 0);
            Assert.False(gate.Poll());
            var reports = new AudioReports(log, "source=Dictation input=microphone press=3", true);
            reports.Close(gate.Snapshot, AudioLane.EndReason(gate.Stats.End), null);
            var dropped = Assert.Single(writer.Recent(), e => e.Code == "audio.discard");
            Assert.True(dropped.Matches("press=3") && dropped.Matches("segment=1") && dropped.Matches("reason=invalid"));
            Assert.Equal(0, gate.Stats.Segments);
        });
    }

    [Fact]
    public void CableFirstDiscontinuityIsNotALostSentenceAndLaterDropsAreReportedOnce()
    {
        WithAudioLog(false, (writer, log) =>
        {
            var reports = new AudioReports(log, "source=Voice input=cable", false);
            var gate = new VoiceGate(new Marker(), _ => Assert.Fail(), () => Permit.Capture);
            var data = MemoryMarshal.AsBytes(Sound(96).AsSpan());
            gate.Samples(data, AudioClientBufferFlags.DataDiscontinuity, 0, 0);
            reports.Poll(gate);
            Assert.Empty(writer.Recent());
            gate.Samples(data, AudioClientBufferFlags.DataDiscontinuity | AudioClientBufferFlags.Silent, 0, 0);
            reports.Poll(gate);
            gate.Discard();
            reports.Close(gate.Snapshot, "canceled", null);
            var entries = writer.Recent();
            var drop = Assert.Single(entries, e => e.Code == "audio.discard");
            Assert.True(drop.Matches("reason=gap") && drop.Matches("discarded=1"));
            Assert.True(drop.Matches("gaps=2") && drop.Matches("firstGap=True"));
            Assert.DoesNotContain(entries, e => e.Fields.Contains("press="));
        });
    }

    [Fact]
    public void CableBoundaryAndSegmentIdAreVisibleBeforeAnyCloudRequest()
    {
        WithAudioLog(false, (writer, log) =>
        {
            var clips = new List<Clip>();
            var counter = new SegmentCounter();
            var first = new Utterances(new Marker(), clips.Add, counter: counter);
            first.Gate(true);
            first.Feed(Sound(64), 64);
            first.Feed(Sound(416, 0), 480);
            var second = new Utterances(new Marker(), clips.Add, counter: counter);
            second.Gate(true);
            second.Feed(Sound(64), 900);
            second.CheckPause(900 + Utterances.PauseMs);
            foreach (var clip in clips) clip.LogSegment(log);
            var entries = writer.Recent();
            Assert.Equal(2, entries.Length);
            Assert.All(entries, e => Assert.True(e.Code == "audio.segment" && e.Matches("source=Voice") &&
                e.Matches("input=cable") && !e.Fields.Contains("press=")));
            Assert.True(entries[0].Matches("segment=1") && entries[0].Matches("reason=silence") &&
                entries[0].Matches("trimMs=356") && entries[0].Matches("tailMs=60"));
            Assert.True(entries[1].Matches("segment=2") && entries[1].Matches("reason=no_packets"));
        });
    }

    [Fact]
    public async Task DictationKeepsTheOriginalCancellationCauseAndCountsOnlyActualCopyAttempts()
    {
        var clipboard = new MemoryClipboard { Busy = 2 };
        using var stop = new CancellationTokenSource();
        using var presses = new DictationPresses(clipboard, stop.Token);
        var old = presses.Begin();
        var current = presses.Begin();
        await Assert.ThrowsAsync<OperationCanceledException>(() => old.CopyAsync("old"));
        Assert.Equal(0, old.CopyAttempts);
        Assert.Equal(CopyResult.Copied, await current.CopyAsync("new"));
        Assert.Equal(3, current.CopyAttempts);
        stop.Cancel();
        Assert.Equal("new_press", old.CancelReason);
        Assert.Equal("pause", current.CancelReason);
    }
}

public class AudioDiagnosticsTests(ITestOutputHelper output)
{
    sealed class SilentDetector : IVoiceDetector
    {
        public float Probability(ReadOnlySpan<short> frame) => .1f;
        public void Reset() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeteringOnSyntheticFramesDoesNotAllocatePerCallback(bool detailed)
    {
        var gate = new VoiceGate(new SilentDetector(), _ => Assert.Fail(), () => Permit.Capture, detailed: detailed);
        var data = new byte[Utterances.Frame * 2];
        for (int i = 0; i < 128; i++) gate.Samples(data, 0, 0, 0);
        const int frames = 4096;
        long started = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < frames; i++) gate.Samples(data, 0, 0, 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        output.WriteLine($"detailed={detailed} frames={frames} elapsedMs={ms:F3} allocated={allocated}");
        Assert.True(allocated < frames, $"Allocated {allocated} bytes for {frames} frames");
        Assert.Contains($"measuredMs={(detailed ? (128 + frames) * 32 : 0)} ", gate.Snapshot.Levels.Fields);
    }
}
