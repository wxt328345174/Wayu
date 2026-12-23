namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData(320, false)]
    [InlineData(384, false)]
    [InlineData(320, true)]
    [InlineData(384, true)]
    public void ContinuousDeviceTimeSurvivesLateDeliveryUntilTheIdleDeadline(int quiet, bool pollFirst)
    {
        foreach (int delay in new[] { 0, 8, 31, 32, 40, 95, 96, 120 })
        {
            List<Clip> clips = [];
            var stream = new Utterances(new Marker(), clips.Add);
            stream.Gate(true);
            int position = 0;
            void Feed(int ms, short value, int offset)
            {
                var packet = Sound(8, value);
                for (int j = 0; j < ms; j += 8)
                {
                    // Device at 48 kHz and client at 16 kHz. QPC refers to the packet start.
                    stream.FeedPacket(packet, position + 8 + offset, 100 + position * 48,
                        1_000_000 + position * 10_000L);
                    position += 8;
                }
            }
            Feed(192, 2100, 0);
            Feed(quiet, 0, 0);
            if (pollFirst) stream.PollAt(position + delay + 7);
            bool expired = pollFirst && quiet + delay + 7 >= Utterances.PauseMs + Utterances.DeliveryGraceMs;
            Assert.Equal(expired ? 1 : 0, clips.Count);
            Feed(192, 2100, delay);
            stream.PollAt(position + delay + 500);
            Assert.Equal(0, stream.ClockGaps);
            Assert.Equal(0, stream.ClockDrops);
            if (!expired)
            {
                var clip = Assert.Single(clips);
                Assert.Equal(0, clip.Start);
                Assert.Equal(position, clip.LastSound);
                Assert.Equal(Clip.EncodeWave([.. Sound(192), .. Sound(quiet, 0), .. Sound(192)]), clip.Wav);
            }
            else
            {
                Assert.Equal(2, clips.Count);
                Assert.Equal(252, clips[0].DurationMs);
                Assert.Equal(192, clips[1].DurationMs);
                Assert.Equal(position + delay, clips[1].LastSound);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    [InlineData(384)]
    [InlineData(416)]
    public void OnlyPacketStarvationUsesTheBoundedGrace(int quiet)
    {
        List<Clip> clips = [];
        var stream = new Utterances(new Marker(), clips.Add);
        stream.Gate(true);
        stream.FeedPacket(Sound(96), 196, 0, 0);
        stream.FeedPacket(Sound(quiet, 0), 196 + quiet, 0, 0);
        Assert.Equal(quiet == 416 ? 1 : 0, clips.Count);
        long deadline = 196 + Utterances.PauseMs + Utterances.DeliveryGraceMs;
        stream.PollAt(deadline - 1);
        Assert.Equal(quiet == 416 ? 1 : 0, clips.Count);
        stream.PollAt(deadline);
        stream.PollAt(deadline + 900);
        var clip = Assert.Single(clips);
        Assert.Equal(quiet == 416 ? SegmentEnd.Silence : SegmentEnd.NoPackets, clip.Boundary.End);
        Assert.Equal(196, clip.LastSound);
        Assert.Equal(96 + Math.Min(60, quiet), clip.DurationMs);
    }

    [Theory]
    [InlineData(100, 2_000_000)] // Device reset, QPC continuous.
    [InlineData(6000, 2_900_000)] // 90 ms of lost audio.
    [InlineData(6000, 1_000_000)] // QPC went backwards.
    public void BrokenDeviceTimeDropsTheOldSentenceWithoutSplicing(int device, long qpc)
    {
        List<Clip> clips = [];
        var stream = new Utterances(new Marker(), clips.Add);
        stream.Gate(true);
        stream.FeedPacket(Sound(96), 96, 5000, 1_040_000);
        stream.FeedPacket(Sound(128), 314, device, qpc);
        stream.PollAt(814);
        Assert.Equal(Clip.EncodeWave(Sound(128)), Assert.Single(clips).Wav);
        Assert.Equal(186, clips[0].Start);
        stream.Discard();
        Assert.Equal(1, stream.ClockGaps);
        Assert.Equal(1, stream.ClockDrops);
        stream.Gate(true);
        stream.FeedPacket(Sound(96), 2000, 1, 1);
        stream.Gate(false);
        Assert.Equal(2000, clips[1].LastSound);
        Assert.Equal(1, stream.ClockGaps);
    }

    [Fact]
    public void DeviceGapCanCompleteThePauseWithoutAnyDeliveryDelay()
    {
        List<Clip> clips = [];
        var stream = new Utterances(new Marker(), clips.Add);
        stream.Gate(true);
        stream.FeedPacket(Sound(96), 96, 0, 1_000_000);
        stream.FeedPacket(Sound(320, 0), 416, 4608, 1_960_000);
        stream.FeedPacket(Sound(96), 512, 24576, 6_120_000);
        Assert.Equal(SegmentEnd.NoPackets, Assert.Single(clips).Boundary.End);
        stream.Gate(false);
        Assert.Equal(2, clips.Count);
        Assert.Equal(156, clips[0].DurationMs);
        Assert.Equal(96, clips[1].DurationMs);
        Assert.Equal(0, stream.ClockDrops);
    }

    [Fact]
    public void MissingTimestampsRebaseWithoutInventingAnInterruption()
    {
        List<Clip> clips = [];
        var stream = new Utterances(new Marker(), clips.Add);
        stream.Gate(true);
        stream.FeedPacket(Sound(96), 96, 4800, 1_000_000);
        stream.FeedPacket(Sound(384, 0), 480, 0, 0);
        stream.FeedPacket(Sound(96), 608, 10, 100_000_000);
        Assert.Empty(clips);
        stream.FeedPacket(Sound(96), 3000, 0, 0);
        Assert.Equal(576, Assert.Single(clips).DurationMs);
        stream.Gate(false);
        Assert.Equal(2904, clips[1].Start);
        Assert.Equal(0, stream.ClockGaps);
    }

    [Fact]
    public void FractionalMillisecondPacketsAccumulateSamplesNotRoundedDurations()
    {
        List<Clip> clips = [];
        var stream = new Utterances(new Marker(), clips.Add);
        stream.Gate(true);
        var samples = Sound(4096);
        for (int offset = 0; offset < samples.Length;)
        {
            int n = offset == 0 ? 128 : Math.Min(147, samples.Length - offset);
            stream.FeedPacket(samples.AsSpan(offset, n), 200 + (offset + n) / 16,
                3L * offset, 1_000_000 + 625L * offset);
            offset += n;
        }
        stream.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(200, clip.Start);
        Assert.Equal(4296, clip.LastSound);
        Assert.Equal(Clip.EncodeWave(samples), clip.Wav);
    }

    [Fact]
    public void OnePressHasNoAutomaticEndpointEvenDuringLongPausesAndIdlePolls()
    {
        List<Clip> clips = [];
        var stream = new Utterances(new Marker(), clips.Add, onRelease: true);
        stream.Gate(true);
        stream.FeedPacket(Sound(6080), 6080, 0, 0);
        stream.FeedPacket(Sound(512, 0), 6592, 0, 0);
        stream.FeedPacket(Sound(96), 6688, 0, 0);
        stream.PollAt(8200);
        Assert.Empty(clips);
        stream.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(SegmentEnd.Released, clip.Boundary.End);
        Assert.Equal(6688, clip.DurationMs);
    }
}
