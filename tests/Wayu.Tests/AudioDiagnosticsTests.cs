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

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void AdaptiveAdvisorConsumerThreadDoesNotAllocatePerFrame(bool detailed, int advisorKind)
    {
        ITeamPauseAdvisor advisor = advisorKind switch
        {
            0 => new NoiseAdaptiveAdvisor(new NoiseAdaptiveConfig("AllocCheck", MinPauseFrames: 10)),
            1 => new ShadowPauseAdvisor(new NoiseAdaptiveAdvisor(new NoiseAdaptiveConfig("AllocCheck", MinPauseFrames: 10))),
            2 => new TeamPauseShadow(),
            _ => new TeamPauseAdaptive()
        };

        long consumerAllocated = -1;
        long before = 0;
        int seen = 0;
        const int warmup = 64;
        const int measureFrames = 2048;

        var detector = new MeasuringDetector(
            onFrame: () =>
            {
                seen++;
                if (seen == warmup) before = GC.GetAllocatedBytesForCurrentThread();
                else if (seen == warmup + measureFrames) consumerAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
            });

        var gate = new VoiceGate(detector, _ => Assert.Fail(), () => Permit.Capture,
            detailed: detailed, buffered: true, bufferMs: 512, pauseAdvisor: advisor);
        try
        {
            var data = new byte[Utterances.Frame * 2];
            int total = warmup + measureFrames;
            for (int i = 0; i < total; i++)
            {
                // 交替低噪与高噪以覆盖滑窗 P75 更新与突发保护分支
                short amp = (i % 97 is 0 or 1) ? (short)2000 : (short)30;
                var samples = MemoryMarshal.Cast<byte, short>(data.AsSpan());
                samples[0] = amp;
                samples[^1] = amp;
                gate.Samples(data, 0, 0, 0);
                if (i % 8 == 7) gate.Drain();
            }
            gate.Drain();
        }
        finally { gate.Discard(); }

        output.WriteLine($"detailed={detailed} advisorKind={advisorKind} frames={measureFrames} consumerAllocated={consumerAllocated}");
        Assert.True(consumerAllocated >= 0 && consumerAllocated < measureFrames,
            $"Consumer allocated {consumerAllocated} bytes across {measureFrames} frames");
    }

    [Fact]
    public void SegmentBoundaryLogWhitelistAcceptsExperimentalMetadataAndRejectsInvalidValues()
    {
        var folder = Directory.CreateTempSubdirectory("WayuPauseLogWhitelist-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = false };
            var log = writer.NewSession();
            var counter = new SegmentCounter();

            // 1. 默认无策略：原日志格式不变，不含 pauseMs / pauseMode / gapSource / shadowMs
            var fixedClips = new List<Clip>();
            var uFixed = new Utterances(new PositiveOnceDetector(), fixedClips.Add, counter: counter);
            uFixed.Gate(true);
            uFixed.Feed(Enumerable.Repeat((short)2100, 64 * 16).ToArray(), 64);
            uFixed.Feed(new short[416 * 16], 480);
            Assert.Single(fixedClips).LogSegment(log);

            // 2. 启用影子顾问：实际生效 416ms fixed 与影子建议 320ms quiet 严格分列
            var shadowClips = new List<Clip>();
            var shadow = new ShadowPauseAdvisor(new NoiseAdaptiveAdvisor(new NoiseAdaptiveConfig("WL", MinPauseFrames: 10)));
            var uShadow = new Utterances(new PositiveOnceDetector(), shadowClips.Add, counter: counter, pauseAdvisor: shadow);
            uShadow.Gate(true);
            uShadow.Feed(Enumerable.Repeat((short)10, 60 * 32 * 16).ToArray(), 1920);
            uShadow.Feed(Enumerable.Repeat((short)2100, 64 * 16).ToArray(), 1984);
            uShadow.Feed(Enumerable.Repeat((short)10, 416 * 16).ToArray(), 2400);
            Assert.Single(shadowClips).LogSegment(log);

            // 3. 停包 Poll 路径记录 gapSource=poll
            var pollClips = new List<Clip>();
            var uPoll = new Utterances(new PositiveOnceDetector(), pollClips.Add, counter: counter,
                pauseAdvisor: new FixedThresholdAdvisor(10));
            uPoll.Gate(true);
            uPoll.FeedPacket(Enumerable.Repeat((short)2100, 64 * 16).ToArray(), 100, 0, 0);
            uPoll.PollAt(100 + Utterances.PauseMs + Utterances.DeliveryGraceMs);
            Assert.Single(pollClips).LogSegment(log);

            var entries = writer.Recent();
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
            Assert.Equal(3, entries.Length);

            Assert.DoesNotContain("pauseMs=", entries[0].Fields);
            Assert.DoesNotContain("pauseMode=", entries[0].Fields);
            Assert.DoesNotContain("gapSource=", entries[0].Fields);

            Assert.True(entries[1].Matches("pauseMs=416") && entries[1].Matches("pauseMode=fixed")
                && entries[1].Matches("shadowMs=320") && entries[1].Matches("shadowMode=quiet"));
            Assert.Contains("noiseRms=", entries[1].Fields);

            Assert.True(entries[2].Matches("reason=no_packets") && entries[2].Matches("pauseMs=416")
                && entries[2].Matches("pauseMode=fixed") && entries[2].Matches("gapSource=poll"));

            // 4. 生产 TeamPauseShadow 8/9/10 三档独立计数与摘要日志白名单校验
            // 构造：60 帧安静预热 -> 2 帧语音 -> 9 帧句中停顿（应仅让 8/9 档复声，10 档不触发）-> 2 帧语音 -> 13 帧句尾
            var prodShadow = new TeamPauseShadow();
            var prodClips = new List<Clip>();
            var uProd = new Utterances(new PositiveOnceDetector(), prodClips.Add, counter: counter, pauseAdvisor: prodShadow);
            uProd.Gate(true);
            uProd.Feed(Enumerable.Repeat((short)10, 60 * 32 * 16).ToArray(), 1920);
            uProd.Feed(Enumerable.Repeat((short)2100, 64 * 16).ToArray(), 1984);
            uProd.Feed(Enumerable.Repeat((short)10, 9 * 32 * 16).ToArray(), 1984 + 288);
            uProd.Feed(Enumerable.Repeat((short)2100, 64 * 16).ToArray(), 1984 + 288 + 64);
            uProd.Feed(Enumerable.Repeat((short)10, 416 * 16).ToArray(), 1984 + 288 + 64 + 416);
            Assert.Single(prodClips).LogSegment(log);
            Assert.True(prodShadow.HasData);
            Assert.Equal((1, 0, 1, 96L * 16), (prodShadow.Triggers, prodShadow.Resumed, prodShadow.Confirmed, prodShadow.SavedSamples));
            Assert.Equal((2, 1, 1, 128L * 16), (prodShadow.Triggers9, prodShadow.Resumed9, prodShadow.Confirmed9, prodShadow.SavedSamples9));
            Assert.Equal((2, 1, 1, 160L * 16), (prodShadow.Triggers8, prodShadow.Resumed8, prodShadow.Confirmed8, prodShadow.SavedSamples8));
            log.Info("audio.shadow", $"input=cable source=Voice {prodShadow.SummaryFields}");

            var allEntries = writer.Recent();
            Assert.DoesNotContain(allEntries, e => e.Code == "log.invalid");
            var shadowEvent = Assert.Single(allEntries, e => e.Code == "audio.shadow");
            Assert.True(shadowEvent.Matches("shadowTriggers=1") && shadowEvent.Matches("shadowResumed=0")
                && shadowEvent.Matches("shadowConfirmed=1") && shadowEvent.Matches("shadowSavedMs=96")
                && shadowEvent.Matches("shadow9Triggers=2") && shadowEvent.Matches("shadow9Resumed=1")
                && shadowEvent.Matches("shadow9Confirmed=1") && shadowEvent.Matches("shadow9SavedMs=128")
                && shadowEvent.Matches("shadow8Triggers=2") && shadowEvent.Matches("shadow8Resumed=1")
                && shadowEvent.Matches("shadow8Confirmed=1") && shadowEvent.Matches("shadow8SavedMs=160"));

            // 5. 非法元数据值必须被白名单拦截为 log.invalid
            foreach (string invalid in new[]
            {
                "pauseMode=ptt",
                "pauseMode=unknown",
                "shadowMode=duration",
                "gapSource=clock",
                "pauseMs=-1",
                "noiseRms=-5",
                "shadowMs=abc"
            })
            {
                var rejected = LogEntry.Create("run1", 1, "INFO", "audio.segment", invalid);
                Assert.Equal("log.invalid", rejected.Code);
            }
        }
        finally
        {
            foreach (var f in folder.GetFiles("wayu*.log")) f.Delete();
            folder.Delete();
        }
    }

    sealed class ScriptedProbDetector : IVoiceDetector
    {
        public float Probability(ReadOnlySpan<short> frame) => frame[0] switch
        {
            2100 => 0.85f,
            700 => 0.40f,
            _ => 0.05f
        };
        public void Reset() { }
    }

    [Fact]
    public void TeamPauseAdaptiveCutsAtEightFramesWhenQuietAndGuardsWeakBurstAndLimit()
    {
        var folder = Directory.CreateTempSubdirectory("WayuAdaptive8-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = false };
            var log = writer.NewSession();
            var counter = new SegmentCounter();
            var adaptive = new TeamPauseAdaptive();
            var clips = new List<Clip>();
            var u = new Utterances(new ScriptedProbDetector(), clips.Add, counter: counter, pauseAdvisor: adaptive);
            u.Gate(true);

            long t = 0;
            void FeedFrames(int count, short amp)
            {
                for (int i = 0; i < count; i++)
                {
                    t += 32;
                    u.Feed(Enumerable.Repeat(amp, Utterances.Frame).ToArray(), t);
                }
            }

            // 1. 安静预热 60 帧，进入 8 帧（256 ms）自适应档
            FeedFrames(60, 10);
            FeedFrames(6, 2100);
            FeedFrames(7, 10);
            Assert.Empty(clips);
            FeedFrames(1, 10); // 第 8 帧静音触发早切
            var early = Assert.Single(clips);
            Assert.Equal(256, early.Boundary.Pause!.Value.PauseMs);
            Assert.Equal(PauseMode.Quiet, early.Boundary.Pause!.Value.Mode);
            Assert.Equal(1, adaptive.EarlyCuts);
            Assert.Equal(160L * 16, adaptive.SavedSamples);
            early.LogSegment(log);

            // 2. 弱音（0.40）否决：必须等到第 13 帧（416 ms）
            FeedFrames(6, 2100);
            FeedFrames(2, 10);
            FeedFrames(1, 700); // 弱音否决
            FeedFrames(9, 10);  // 共 12 帧静音，尚不能切
            Assert.Single(clips);
            FeedFrames(1, 10);  // 第 13 帧静音切段
            Assert.Equal(2, clips.Count);
            Assert.Equal(416, clips[1].Boundary.Pause!.Value.PauseMs);
            Assert.Equal(PauseMode.Guarded, clips[1].Boundary.Pause!.Value.Mode);
            Assert.Equal(1, adaptive.WeakVetoes);
            clips[1].LogSegment(log);

            // 3. 连续 2 帧突发高噪（RMS >= 0.035）：锁回 13 帧 Burst
            FeedFrames(6, 2100);
            FeedFrames(2, 10);
            FeedFrames(2, 2000); // 连续 2 帧低概率突发高噪（~0.061 RMS）
            FeedFrames(8, 10);   // 共 12 帧静音，尚不能切
            Assert.Equal(2, clips.Count);
            FeedFrames(1, 10);   // 第 13 帧静音切段
            Assert.Equal(3, clips.Count);
            Assert.Equal(416, clips[2].Boundary.Pause!.Value.PauseMs);
            Assert.Equal(PauseMode.Burst, clips[2].Boundary.Pause!.Value.Mode);
            Assert.Equal(1, adaptive.BurstEvents);
            clips[2].LogSegment(log);

            log.Info("audio.adaptive", $"input=cable source=Voice {adaptive.SummaryFields} shortDropped=0");
            var entries = writer.Recent();
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
            var summary = Assert.Single(entries, e => e.Code == "audio.adaptive");
            Assert.True(summary.Matches("earlyCuts=1") && summary.Matches("savedMs=160")
                && summary.Matches("weakVetoes=1") && summary.Matches("burstEvents=1") && summary.Matches("shortDropped=0"));
        }
        finally
        {
            foreach (var f in folder.GetFiles("wayu*.log")) f.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public void MinTeamSpeechFilterDropsIsolatedSub150msBurstsButPreservesShortCalloutsLimitTailAndDictation()
    {
        var clips = new List<Clip>();
        var u = new Utterances(new ScriptedProbDetector(), clips.Add, pauseAdvisor: new TeamPauseAdaptive(),
            minTeamSpeechMs: Utterances.MinTeamSpeechMs);
        u.Gate(true);

        long t = 0;
        void FeedFrames(int count, short amp)
        {
            for (int i = 0; i < count; i++)
            {
                t += 32;
                u.Feed(Enumerable.Repeat(amp, Utterances.Frame).ToArray(), t);
            }
        }

        // 安静预热
        FeedFrames(60, 10);

        // 2、3、4 帧（64/96/128 ms）孤立短脉冲全部被过滤
        foreach (int voiced in new[] { 2, 3, 4 })
        {
            FeedFrames(voiced, 2100);
            FeedFrames(13, 10);
        }
        Assert.Empty(clips);
        Assert.Equal(3, u.ShortDropped);

        // 5 帧（160 ms）短报点正常提交
        FeedFrames(5, 2100);
        FeedFrames(13, 10);
        Assert.Single(clips);
        Assert.Equal(3, u.ShortDropped);

        // 6 秒上限硬切后的 2 帧续接尾音绝不能被短语音过滤误删
        FeedFrames(187, 2100); // 187 * 32 = 5984 ms 达到上限切分
        Assert.Equal(2, clips.Count);
        Assert.Equal(SegmentEnd.Limit, clips[1].Boundary.End);
        FeedFrames(2, 2100);   // 续接仅 64 ms
        FeedFrames(13, 10);
        Assert.Equal(3, clips.Count);
        Assert.Equal(SegmentEnd.Silence, clips[2].Boundary.End);
        Assert.Equal(416, clips[2].Boundary.Pause!.Value.PauseMs);
        Assert.Equal(3, u.ShortDropped);

        // 按键翻译（onRelease: true）绝不受 minTeamSpeechMs 过滤影响
        var micClips = new List<Clip>();
        var mic = new Utterances(new ScriptedProbDetector(), micClips.Add, onRelease: true,
            minTeamSpeechMs: Utterances.MinTeamSpeechMs);
        mic.Gate(true);
        mic.Feed(Enumerable.Repeat((short)2100, 3 * Utterances.Frame).ToArray(), 96);
        mic.Gate(false);
        Assert.Single(micClips);
        Assert.Equal(0, mic.ShortDropped);
    }

    sealed class MeasuringDetector(Action onFrame) : IVoiceDetector
    {
        public float Probability(ReadOnlySpan<short> frame)
        {
            onFrame();
            return 0.1f;
        }
        public void Reset() { }
    }

    sealed class PositiveOnceDetector : IVoiceDetector
    {
        public float Probability(ReadOnlySpan<short> frame) => frame[0] == 2100 ? 0.9f : 0.05f;
        public void Reset() { }
    }
}
