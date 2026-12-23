using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Wayu.Tests;

public partial class VoiceTests
{
    // Hold one inference long enough to inspect the producer and both control paths.
    sealed class PausedDetector : IVoiceDetector, IDisposable
    {
        internal readonly ManualResetEventSlim Entered = new(), Resume = new();
        internal int Worker;

        public float Probability(ReadOnlySpan<short> block)
        {
            if (Worker == 0)
            {
                Worker = Environment.CurrentManagedThreadId;
                Entered.Set();
                if (!Resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }
            return block[0] == 0 ? 0f : 1f;
        }

        public void Reset() { }
        public void Dispose() { Entered.Dispose(); Resume.Dispose(); }
    }

    static void Offer(VoiceGate gate, short[] samples, AudioClientBufferFlags flags = 0) =>
        gate.Samples(MemoryMarshal.AsBytes(samples.AsSpan()), flags, 0, 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BufferedReleaseDrainsOnlyOwnedPcmAndLateFlagsCanVeto(bool gap)
    {
        using var vad = new PausedDetector();
        var state = Permit.Capture;
        List<Clip> clips = [];
        long now = 1000;
        var gate = new VoiceGate(vad, clips.Add, () => state, onRelease: true,
            clock: () => now, buffered: true);
        try
        {
            var leased = Sound(32);
            Offer(gate, leased);
            Assert.True(vad.Entered.Wait(TimeSpan.FromSeconds(2)));
            Assert.NotEqual(Environment.CurrentManagedThreadId, vad.Worker);
            Array.Fill(leased, (short)3600);
            now += 32;
            Offer(gate, leased);
            Array.Fill(leased, (short)4700);
            now += 32;
            Offer(gate, leased, AudioClientBufferFlags.Silent);
            now += 32;
            Offer(gate, leased);
            Array.Clear(leased); // The device reuses its memory as soon as the callback returns.
            state = Permit.Released;
            Assert.False(gate.Poll());
            Assert.True(gate.AwaitingStop);
            Offer(gate, Sound(32, 9900), gap ? AudioClientBufferFlags.DataDiscontinuity : 0);
            Assert.Empty(clips);
            vad.Resume.Set();
            gate.CompleteRelease();
            gate.CompleteRelease();
            if (gap) Assert.Empty(clips);
            else Assert.Equal(Clip.EncodeWave([.. Sound(32), .. Sound(32, 3600), .. Sound(32, 0),
                .. Sound(32, 4700)]), Assert.Single(clips).Wav);
            Assert.Equal(gap ? Permit.Gap : Permit.Released, gate.Stats.End);
            Assert.Equal(128, gate.Stats.ReceivedMs);
            Assert.Equal(32, gate.Stats.SilentMs);
        }
        finally { vad.Resume.Set(); gate.Discard(); }
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(256, true)]
    [InlineData(512, true)]
    [InlineData(128, false)]
    [InlineData(256, false)]
    [InlineData(512, false)]
    public void QueueFullInvalidatesMicAndStartsTeamAtTheNextContinuousBlock(int capacity, bool microphone)
    {
        using var vad = new PausedDetector();
        var state = Permit.Capture;
        long time = 1000;
        List<Clip> clips = [];
        var gate = new VoiceGate(vad, clips.Add, () => state, microphone,
            clock: () => time, buffered: true, bufferMs: capacity);
        try
        {
            Offer(gate, Sound(96));
            Assert.True(vad.Entered.Wait(TimeSpan.FromSeconds(2)));
            for (int ms = 0; ms < capacity; ms += 32)
            {
                time += 32;
                Offer(gate, Sound(32));
            }
            time += 96;
            Offer(gate, Sound(96, 3100));
            if (microphone) state = Permit.Released;
            Assert.Equal(!microphone, gate.Poll());
            vad.Resume.Set();
            gate.Drain();
            time += 500;
            gate.Poll();
            gate.Drain();
            gate.CompleteRelease();
            var snapshot = gate.Snapshot;
            Assert.Equal(1, snapshot.Stats.Gaps);
            Assert.Equal(capacity, snapshot.PeakBufferedMs);
            Assert.Equal(1, snapshot.Overruns);
            Assert.Equal(16 * (capacity + (microphone ? 96 : 0)), snapshot.DroppedSamples);
            if (microphone)
            {
                Assert.Equal(Permit.Gap, snapshot.Stats.End);
                Assert.Empty(clips);
            }
            else
            {
                Assert.Equal(1, snapshot.DiscardedOnGap);
                Assert.Equal(Clip.EncodeWave(Sound(96, 3100)), Assert.Single(clips).Wav);
            }
        }
        finally { vad.Resume.Set(); gate.Discard(); }
    }

    [Fact]
    public void OversizedBlockIsAnExplicitGapEvenWithNoSubsequentPackets()
    {
        WithAudioLog(false, (writer, log) =>
        {
            var gate = new VoiceGate(new Marker(), _ => Assert.Fail("cross-gap segment"),
                () => Permit.Capture, buffered: true, bufferMs: 128);
            try
            {
                Offer(gate, Sound(96));
                gate.Drain();
                Offer(gate, Sound(129));
                gate.Drain();
                var s = gate.Snapshot;
                Assert.Equal(1, s.DiscardedOnGap);
                Assert.Equal(1, s.Stats.Gaps);
                new AudioReports(log, "source=Voice input=cable", false).Close(s, "canceled", null);
                var close = Assert.Single(writer.Recent(), x => x.Code == "audio.close");
                Assert.True(close.Matches("overruns=1") && close.Matches("peakBufferedMs=96"));
                Assert.True(close.Matches("droppedSamples=2064"));
            }
            finally { gate.Discard(); }
        });
    }

    [Fact]
    public void QueuedAudioPrecedesIdlePollingAndWrapsWithoutChangingTheWave()
    {
        using var vad = new PausedDetector();
        long time = 320;
        List<Clip> clips = [];
        var gate = new VoiceGate(vad, clips.Add, () => Permit.Capture, buffered: true,
            bufferMs: 128, clock: () => time);
        try
        {
            Offer(gate, Sound(96));
            Assert.True(vad.Entered.Wait(TimeSpan.FromSeconds(2)));
            Offer(gate, Sound(64, 3100)); // Across the ring boundary.
            Offer(gate, Sound(64, 3400));
            time += 500;
            Assert.True(gate.Poll());
            vad.Resume.Set();
            gate.Drain();
            var clip = Assert.Single(clips);
            Assert.Equal(Clip.EncodeWave([.. Sound(96), .. Sound(64, 3100), .. Sound(64, 3400)]), clip.Wav);
            Assert.Equal(SegmentEnd.NoPackets, clip.Boundary.End);
            Assert.Equal(0, gate.Snapshot.Overruns);
        }
        finally { vad.Resume.Set(); gate.Discard(); }
    }

    [Fact]
    public void CancellationDoesNotDependOnFreeQueueSpaceOrTheOtherLane()
    {
        using var vad = new PausedDetector();
        List<Clip> canceled = [], team = [];
        var state = Permit.Capture;
        long time = 1000;
        var mic = new VoiceGate(vad, canceled.Add, () => state, true, buffered: true,
            clock: () => time);
        var cable = new VoiceGate(new Marker(), team.Add, () => Permit.Capture, buffered: true,
            clock: () => time);
        try
        {
            Offer(mic, Sound(64));
            Assert.True(vad.Entered.Wait(TimeSpan.FromSeconds(2)));
            Offer(mic, Sound(256));
            Assert.False(mic.TryReadStats(false, out _));
            state = Permit.Invalid;
            Assert.False(mic.Poll());
            Offer(cable, Sound(64));
            time += 500;
            cable.Poll();
            cable.Drain();
            Assert.Single(team);
            vad.Resume.Set();
            mic.Discard();
            Assert.True(mic.TryReadStats(false, out var snapshot));
            Assert.Equal(256, snapshot.PeakBufferedMs);
            state = Permit.Released;
            Offer(mic, Sound(64));
            mic.CompleteRelease();
            Assert.Empty(canceled);
            Assert.False(mic.Poll());
            Assert.Equal(Permit.Invalid, mic.Stats.End);
        }
        finally { vad.Resume.Set(); mic.Discard(); cable.Discard(); }
    }

    sealed class FailingDetector : IVoiceDetector
    {
        public float Probability(ReadOnlySpan<short> frame) => throw new ArithmeticException();
        public void Reset() { }
    }

    [Fact]
    public void WorkerFailureReachesThePollingOwnerWithoutLeakingAClip()
    {
        var gate = new VoiceGate(new FailingDetector(), _ => Assert.Fail("failed segment"),
            () => Permit.Capture, buffered: true);
        try
        {
            Offer(gate, Sound(32));
            Assert.Throws<InvalidOperationException>(gate.Drain);
            Assert.IsType<ArithmeticException>(Assert.Throws<InvalidOperationException>(() => gate.Poll()).InnerException);
        }
        finally { gate.Discard(); }
        Assert.False(gate.Poll());
    }
}
