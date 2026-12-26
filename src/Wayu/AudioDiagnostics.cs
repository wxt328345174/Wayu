namespace Wayu;

// One per input for the entire session, including recorder restarts.
internal sealed class SegmentCounter
{
    int number;
    internal int Next() => Interlocked.Increment(ref number);
}

internal enum SegmentEnd { Silence, NoPackets, Limit, Released }

internal readonly record struct PauseSnapshot(
    int PauseMs,
    PauseMode Mode,
    int NoisePermille = -1,
    GapSource Gap = GapSource.None,
    int ShadowMs = 0,
    PauseMode ShadowMode = PauseMode.Fixed)
{
    static string FormatMode(PauseMode mode) => mode switch
    {
        PauseMode.Warmup => "warmup",
        PauseMode.Quiet => "quiet",
        PauseMode.Guarded => "guarded",
        PauseMode.Burst => "burst",
        _ => "fixed"
    };

    static string FormatGap(GapSource gap) => gap switch
    {
        GapSource.Poll => "poll",
        GapSource.Qpc => "qpc",
        GapSource.Arrival => "arrival",
        _ => ""
    };

    internal string Fields
    {
        get
        {
            string text = $"pauseMs={PauseMs} pauseMode={FormatMode(Mode)}";
            if (NoisePermille >= 0) text += $" noiseRms={NoisePermille}";
            if (Gap != GapSource.None) text += $" gapSource={FormatGap(Gap)}";
            if (ShadowMs > 0) text += $" shadowMs={ShadowMs} shadowMode={FormatMode(ShadowMode)}";
            return text;
        }
    }
}

internal readonly record struct SegmentBoundary(SegmentEnd End, int PreRollMs, int TailMs, int TrimMs,
    PauseSnapshot? Pause = null)
{
    string Reason => End switch
    {
        SegmentEnd.Silence => "silence",
        SegmentEnd.NoPackets => "no_packets",
        SegmentEnd.Limit => "limit",
        _ => "released"
    };
    internal string Fields => Pause is { } p
        ? $"reason={Reason} preRollMs={PreRollMs} tailMs={TailMs} trimMs={TrimMs} {p.Fields}"
        : $"reason={Reason} preRollMs={PreRollMs} tailMs={TailMs} trimMs={TrimMs}";
}

// Only detailed mode visits PCM. Use the frames already fed to Silero after
// gating and clearing silent packets, excluding the last frame's zero padding.
internal readonly record struct FrameLevels(int Samples, int Peak, int Clipped, long Squares, float Probability)
{
    internal static FrameLevels Measure(ReadOnlySpan<short> frame, float score)
    {
        long sum = 0;
        int high = 0, rails = 0;
        foreach (int sample in frame)
        {
            high = Math.Max(high, Math.Abs(sample));
            sum += (long)sample * sample;
            if (sample is short.MinValue or short.MaxValue) rails++;
        }
        return new(frame.Length, high, rails, sum, score);
    }
}

internal struct AudioLevels
{
    long samples, clipped;
    double squares;
    int peak, run, longest, rejected, positives;
    float probability;

    internal void Observe(in FrameLevels frame, bool voiced, bool rejectedStart)
    {
        samples += frame.Samples;
        squares += frame.Squares;
        peak = Math.Max(peak, frame.Peak);
        clipped += frame.Clipped;
        if (frame.Probability > probability) probability = frame.Probability;
        if (voiced)
        {
            positives++;
            longest = Math.Max(longest, ++run);
        }
        else EndRun(rejectedStart);
    }

    internal void EndRun(bool rejectedStart)
    {
        if (rejectedStart && run > 0) rejected++;
        run = 0;
    }

    // Polling worker only. Counters cover just the time detailed mode was on.
    readonly int Rms => samples == 0 ? 0 : (int)Math.Round(Math.Sqrt(squares / samples));
    readonly int Vad => (int)Math.Round(Math.Min(1, probability) * 1000);
    internal readonly string Fields => $"measuredMs={samples / 16} peak={peak} rms={Rms} clipped={clipped}" +
        $" vadPeak={Vad} vadRun={longest} rejectedStarts={rejected}";
    internal readonly string WindowFields => $"windowMs={samples / 16} windowPeak={peak} windowRms={Rms}" +
        $" windowClipped={clipped} windowVadPeak={Vad} windowVadRun={longest} windowVoiced={positives}";
}

internal readonly record struct AudioSnapshot(VoiceStats Stats, bool FirstGap, long FirstPacketMs, AudioLevels Levels,
    int DiscardedOnGap, int RejectedSegment, AudioLevels Window, long? MaxPacketGapMs, long? ReleaseGapMs,
    int PeakBufferedMs, int Overruns, long DroppedSamples)
{
    internal string Fields(bool detailed, bool includeWindow = false)
    {
        string fields = $"{Stats.Fields} firstGap={FirstGap}";
        if (Stats.Packets > 0) fields += $" firstPacketMs={FirstPacketMs}";
        if (MaxPacketGapMs != null) fields += $" maxPacketGapMs={MaxPacketGapMs}";
        if (ReleaseGapMs != null) fields += $" releaseGapMs={ReleaseGapMs}";
        if (PeakBufferedMs != 0 || Overruns != 0)
            fields += $" peakBufferedMs={PeakBufferedMs} overruns={Overruns} droppedSamples={DroppedSamples}";
        if (detailed) fields += $" {Levels.Fields}";
        if (detailed && includeWindow) fields += $" {Window.WindowFields}";
        return fields;
    }

    internal string? DiscardReason(string end, bool microphone, int alreadyReported)
    {
        if (microphone && Stats.Segments == 0 && end == "released")
            return Stats.Discarded != 0 ? "invalid" : Stats.Packets == 0 ? "no_packets" :
                Stats.VoicedFrames == 0 ? "no_voice" : "short_voice";
        return Stats.Discarded > alreadyReported || microphone && Stats.Segments == 0 ? end : null;
    }
}

// Invoked only by the recorder's polling worker, after releasing the gate lock.
internal sealed class AudioReports(LogScope log, string trace, bool microphone)
{
    int reportedGaps, reportedDrops;
    long nextGap;

    internal void Poll(VoiceGate gate)
    {
        if (microphone || gate.Gaps == reportedGaps || Environment.TickCount64 < nextGap) return;
        if (!gate.TryReadStats(false, out var snapshot)) return;
        ReportGaps(snapshot);
        nextGap = Environment.TickCount64 + 1000;
    }

    void ReportGaps(AudioSnapshot snapshot)
    {
        int gaps = snapshot.Stats.Gaps;
        if (microphone || gaps == reportedGaps) return;
        reportedGaps = gaps;
        if (snapshot.FirstGap && gaps == 1) return;
        string code = snapshot.DiscardedOnGap > reportedDrops ? "audio.discard" : "audio.gap";
        reportedDrops = snapshot.DiscardedOnGap;
        log.Warn(code, $"{trace} reason=gap gaps={gaps} firstGap={snapshot.FirstGap} discarded={reportedDrops}");
    }

    internal void Close(AudioSnapshot snapshot, string reason, string? endFields)
    {
        ReportGaps(snapshot);
        if (snapshot.DiscardReason(reason, microphone, reportedDrops) is { } dropped)
        {
            string segment = snapshot.RejectedSegment > 0 ? $" segment={snapshot.RejectedSegment}" : "";
            log.Info("audio.discard", $"{trace}{segment} reason={dropped} discarded={snapshot.Stats.Discarded}");
        }
        log.Info("audio.close", $"{trace} reason={reason} {snapshot.Fields(log.Detailed, !microphone)}{endFields}");
    }
}
