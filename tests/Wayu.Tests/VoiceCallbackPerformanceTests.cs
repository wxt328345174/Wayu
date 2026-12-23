using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class VoiceCallbackPerformanceTests(ITestOutputHelper output)
{
    sealed class CountingDetector(IVoiceDetector detector) : IVoiceDetector
    {
        public int Frames { get; private set; }
        public float Probability(ReadOnlySpan<short> frame)
        {
            float result = detector.Probability(frame);
            Frames++;
            return result;
        }
        public void Reset() => detector.Reset();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TeamAudioProcessesEveryCompleteSileroFrameByTheEndOfEachBatch(bool buffered)
    {
        const int rate = 16_000, packetMs = 10, warmup = 320, measured = 6_400;
        var tone = new short[rate * packetMs / 1000];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = (short)(4000 * Math.Sin(2 * Math.PI * 200 * i / rate));
        var packet = MemoryMarshal.AsBytes(tone.AsSpan());
        var elapsed = new double[measured];
        using var model = new SileroModel();
        for (int round = 1; round <= 5; round++)
        {
            long now = 0;
            int mismatches = 0;
            var detector = new CountingDetector(model.CreateDetector());
            var gate = new VoiceGate(detector, _ => { }, () => Permit.Capture, clock: () => now, buffered: buffered);
            try
            {
                for (int i = 0; i < warmup + measured; i++)
                {
                    // Synthetic packet time advances independently of the host's load.
                    now += packetMs;
                    long start = Stopwatch.GetTimestamp();
                    gate.Samples(packet, 0, 0, 0);
                    double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    if (i >= warmup) elapsed[i - warmup] = us;
                    // Keep accelerated bursts within capacity. Exclude the drain from callback timing.
                    if (buffered && (i + 1) % 8 != 0) continue;
                    gate.Drain();
                    if (detector.Frames != (i + 1) * tone.Length / Utterances.Frame) mismatches++;
                }
                var stats = gate.Stats;
                Assert.Equal(0, mismatches);
                Assert.Equal(warmup + measured, stats.Packets);
                Assert.Equal(now, stats.ReceivedMs);
                Assert.Equal(0, stats.Gaps);
                Assert.Equal(0, stats.Discarded);
                Assert.Null(stats.End);
            }
            finally { gate.Discard(); }

            // Report scheduler outliers without using host-specific timing as a pass criterion.
            Array.Sort(elapsed);
            output.WriteLine($"buffered={buffered} round={round} packets={measured} p95Us={elapsed[measured * 95 / 100 - 1]:F2} " +
                $"p99Us={elapsed[measured * 99 / 100 - 1]:F2} maxUs={elapsed[^1]:F2} " +
                $"over10ms={elapsed.Count(us => us >= packetMs * 1000)}");
        }
    }
}
