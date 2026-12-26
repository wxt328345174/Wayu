using System.IO;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Wayu;

public sealed record Clip(long Start, long LastSound, byte[] Wav)
{
    public int DurationMs => (Wav.Length - 44) / 32;
    internal int Press { get; init; }
    internal int Segment { get; init; }
    internal string TraceIds => (Segment > 0 ? $" segment={Segment}" : "") + (Press > 0 ? $" press={Press}" : "");
    internal SegmentBoundary Boundary { get; init; }

    // Call from the dispatch worker, never from a capture callback.
    internal void LogSegment(LogScope log)
    {
        if (Segment <= 0 || log.Writer == null) return;
        string route = Press > 0 ? "source=Dictation input=microphone" : "source=Voice input=cable";
        log.Info("audio.segment", $"{route}{TraceIds} audioMs={DurationMs} {Boundary.Fields}");
    }

    internal static byte[] EncodeWave(ReadOnlySpan<short> samples)
    {
        var wav = new byte[44 + samples.Length * 2];
        using var writer = new BinaryWriter(new MemoryStream(wav));
        writer.Write("RIFF"u8); writer.Write(wav.Length - 8); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(samples.Length * 2);
        writer.Write(MemoryMarshal.AsBytes(samples));
        return wav;
    }
}

internal interface IVoiceDetector
{
    float Probability(ReadOnlySpan<short> frame);
    void Reset();
}

internal enum PauseMode : byte { Fixed, Warmup, Quiet, Guarded, Burst }

internal enum GapSource : byte { None, Poll, Qpc, Arrival }

internal readonly record struct TeamFrameObservation(
    int Samples,
    float Probability,
    bool Voiced,
    bool InSpeech,
    bool Continuing,
    int SilentSamples,
    long SumSquares);

internal readonly record struct TeamPauseAdvice(
    int PauseFrames,
    PauseMode Mode,
    int NoisePermille = -1,
    bool AllowEarlyCut = false,
    int ShadowPauseFrames = 0,
    PauseMode ShadowMode = PauseMode.Fixed);

internal interface ITeamPauseAdvisor
{
    TeamPauseAdvice Current { get; }
    void Observe(in TeamFrameObservation frame);
    void OnLimitSplit();
    void OnReset(bool discarded);
}

// The ONNX session can be shared. Recurrent state and the 64-sample context belong to one input only.
internal sealed class SileroModel : IDisposable
{
    readonly InferenceSession session;

    public SileroModel()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "models", "silero_vad.onnx"), options);
    }

    public IVoiceDetector CreateDetector() => new Detector(session);
    public void Dispose() => session.Dispose();

    sealed class Detector : IVoiceDetector
    {
        readonly float[] samples = new float[64 + Utterances.Frame];
        readonly float[] state = new float[256];
        readonly NamedOnnxValue[] feed;
        readonly InferenceSession session;

        public Detector(InferenceSession session)
        {
            this.session = session;
            feed = [
                NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(samples, [1, samples.Length])),
                NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(state, [2, 1, 128])),
                NamedOnnxValue.CreateFromTensor("sr", new DenseTensor<long>(new long[] { 16000 }, Array.Empty<int>()))
            ];
        }

        public float Probability(ReadOnlySpan<short> frame)
        {
            if (frame.Length != Utterances.Frame) throw new ArgumentException(nameof(frame));
            samples.AsSpan(^64).CopyTo(samples);
            for (int i = 0; i < frame.Length; i++) samples[64 + i] = frame[i] / 32768f;
            using var outputs = session.Run(feed);
            DisposableNamedOnnxValue? stateN = null, output = null;
            foreach (var item in outputs)
            {
                if (item.Name == "stateN") stateN = item;
                else if (item.Name == "output") output = item;
            }
            var next = (DenseTensor<float>)(stateN ?? throw new InvalidOperationException()).AsTensor<float>();
            next.Buffer.Span.CopyTo(state);
            return (output ?? throw new InvalidOperationException()).AsTensor<float>().GetValue(0);
        }

        public void Reset()
        {
            Array.Clear(samples);
            Array.Clear(state);
        }
    }
}

// Mono 16 kHz signed PCM. Only an authorized source can feed this buffer.
internal sealed class Utterances(IVoiceDetector detector, Action<Clip> emit, bool onRelease = false,
    SegmentCounter? counter = null, int press = 0, ITeamPauseAdvisor? pauseAdvisor = null, int minTeamSpeechMs = 0)
{
    internal const int Frame = 512; // 32 ms
    internal const int MaxPressMs = 15000;
    internal const int PauseFrames = 13;
    internal const int PauseMs = PauseFrames * 32; // 416 ms (13 full frames)
    internal const int MinTeamSpeechMs = 150;
    // Only a missing-packet decision needs a delivery allowance. Actual silent
    // PCM still closes a team clip after exactly 13 frames.
    internal const int DeliveryGraceMs = 40;
    const int PreRoll = 10 * Frame, Tail = 60 * 16;
    readonly TeamEndpoint? team = onRelease ? null : new();
    readonly ITeamPauseAdvisor? advisor = onRelease ? null : pauseAdvisor;
    PacketClock clock;
    readonly short[] frame = new short[Frame];
    // Ten frames of pre-roll plus the first positive frame while confirming the second.
    readonly short[] history = new short[PreRoll + Frame];
    readonly short[] speech = new short[onRelease ? MaxPressMs * 16 : TeamEndpoint.MaxSamples];
    int buffered, stored, length, silent, preRoll;
    bool candidate, continuing, afterLimitSplit;
    long start, last, received;
    public bool Open { get; private set; }
    public bool HasSpeech => length > 0;
    public int VoicedFrames { get; private set; }
    internal int ShortDropped { get; private set; }
    internal int ClockGaps { get; private set; }
    internal int ClockDrops { get; private set; }
    internal bool Detailed;
    internal AudioLevels Levels, Window;

    public void Gate(bool on)
    {
        if (on == Open) return;
        Open = on;
        if (!on)
        {
            clock = default;
            Finish(SegmentEnd.Released);
        }
    }

    public void Discard()
    {
        Open = false;
        clock = default;
        Reset(discarded: true);
    }

    // Delivered packets have a sample timeline and a separate arrival clock.
    // Decide continuity before scoring any part of the next packet.
    internal void FeedPacket(ReadOnlySpan<short> samples, long arrivedAt, long devicePosition, long qpc)
    {
        if (!Open || samples.IsEmpty) return;
        long gap = clock.Advance(samples.Length, arrivedAt, devicePosition, qpc, out bool broken, out var gapSource);
        bool ended = gap > 0 && FinishIfDue(gap, gapSource);
        // The press gate owns microphone continuity and can veto the entire press.
        if (team != null && broken && !ended)
        {
            ClockGaps++;
            if (HasSpeech) ClockDrops++;
            Reset();
        }
        Append(samples, clock.EndSample);
    }

    // Called only after the consumer has drained all available packets.
    internal void PollAt(long now)
    {
        if (clock.Active && FinishIfDue(now - clock.ArrivedAt - DeliveryGraceMs, GapSource.Poll))
            clock = default;
    }

    // Exact timeline for callers that already know the audio end time.
    public void Feed(ReadOnlySpan<short> samples, long end)
    {
        if (!Open || samples.IsEmpty) return;
        CheckPause(end - samples.Length / 16);
        Append(samples, end * 16 + 15); // Round frame ends up as in end - remaining / 16.
    }

    void Append(ReadOnlySpan<short> samples, long endSample)
    {
        // Floor at 16 samples/ms even if a replay starts before its time origin.
        static long Milliseconds(long sample) => sample >> 4;
        received = Milliseconds(endSample);
        while (!samples.IsEmpty)
        {
            int n = Math.Min(Frame - buffered, samples.Length);
            samples[..n].CopyTo(frame.AsSpan(buffered));
            samples = samples[n..];
            buffered += n;
            if (buffered == Frame) ProcessFrame(Milliseconds(endSample - samples.Length));
        }
    }

    public void CheckPause(long now) => FinishIfDue(now - received, GapSource.None);

    bool FinishIfDue(long gap, GapSource gapSource)
    {
        if (team == null || !Open) return false;
        if (!continuing && length + stored + buffered == 0) return gap >= PauseMs;
        // The packet gap and the quiet samples before it share one deadline.
        // A partial frame might still contain speech. Check it before committing.
        int quiet = length > 0 || continuing ? silent + buffered : 0;
        if (gap < PauseMs - quiet / 16) return false;
        if (buffered > 0) ProcessFrame(received);
        if (gap < PauseMs - silent / 16) return false;
        Flush(SegmentEnd.NoPackets, gapSource);
        return true;
    }

    void Finish(SegmentEnd reason)
    {
        // Pad only the model input. Never send padding or samples after key-up.
        if (buffered > 0) ProcessFrame(received);
        Flush(reason);
    }

    static long ComputeSumSquares(ReadOnlySpan<short> samples)
    {
        long sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            long s = samples[i];
            sum += s * s;
        }
        return sum;
    }

    void ProcessFrame(long end)
    {
        int n = buffered;
        buffered = 0;
        // A retained suffix or a partial frame can leave less than a full frame free.
        if (team != null && length + n > speech.Length) SplitAtLimit(team);
        frame.AsSpan(n).Clear();
        float probability = detector.Probability(frame);
        bool voiced = probability >= .5f;
        long sumSquares = -1;
        if (Detailed)
        {
            var metrics = FrameLevels.Measure(frame.AsSpan(0, n), probability);
            sumSquares = metrics.Squares;
            bool rejected = length == 0 && candidate && !voiced;
            Levels.Observe(in metrics, voiced, rejected);
            if (team != null) Window.Observe(in metrics, voiced, rejected);
        }
        else if (advisor != null && !voiced && n == Frame)
        {
            sumSquares = ComputeSumSquares(frame.AsSpan(0, n));
        }
        if (voiced) VoicedFrames++;
        if (length == 0)
        {
            if (continuing && !voiced)
            {
                silent += n;
                if (advisor != null)
                    advisor.Observe(new(n, probability, false, false, true, silent, sumSquares));
                if (silent >= PauseMs * 16)
                {
                    Reset();
                    return;
                }
            }
            if (!voiced || (!candidate && !continuing))
            {
                if (advisor != null && !(continuing && !voiced))
                    advisor.Observe(new(n, probability, voiced, false, continuing, silent, sumSquares));
                candidate = voiced;
                if (stored + n > history.Length)
                {
                    history.AsSpan(n).CopyTo(history);
                    stored -= n;
                }
                frame.AsSpan(0, n).CopyTo(history.AsSpan(stored));
                stored += n;
                return;
            }
            length = continuing ? Math.Min(stored, PreRoll) : stored;
            start = end - (length + n) / 16;
            preRoll = continuing ? length : Math.Max(0, length - Frame);
            history.AsSpan(stored - length, length).CopyTo(speech);
            history.AsSpan(0, stored).Clear();
            stored = silent = 0;
            candidate = continuing = false;
        }
        if (voiced) team?.ObservePause(length, silent, last, end - n / 16);
        frame.AsSpan(0, n).CopyTo(speech.AsSpan(length));
        length += n;
        if (voiced) { silent = 0; last = end; }
        else silent += n;
        if (advisor != null)
            advisor.Observe(new(n, probability, voiced, true, false, silent, sumSquares));
        // A dictation is one bounded press, including pauses between clauses.
        if (team == null) return;
        int pauseSamples = PauseMs * 16;
        if (advisor != null && !voiced && n == Frame)
        {
            var advice = advisor.Current;
            if (advice.AllowEarlyCut && advice.PauseFrames is >= 1 and < PauseFrames)
                pauseSamples = advice.PauseFrames * Frame;
        }
        switch (team.Decide(length, silent, pauseSamples))
        {
            case SegmentEnd.Silence: Flush(SegmentEnd.Silence); break;
            case SegmentEnd.Limit: SplitAtLimit(team); break;
        }
    }

    void SplitAtLimit(TeamEndpoint endpoint)
    {
        var split = endpoint.Split;
        endpoint.Split = default;
        // A size limit ends only the WAV. Keep the detector state and never
        // rescore or duplicate samples that already belong to the next WAV.
        if (split.Position == 0)
        {
            Emit(length, silent, last, SegmentEnd.Limit);
            speech.AsSpan(0, length).Clear();
            length = preRoll = 0;
            continuing = afterLimitSplit = true; // One more voiced frame suffices, but silence alone cannot start a clip.
            advisor?.OnLimitSplit();
            return;
        }
        int leading = Math.Min(PreRoll, split.Silence - Tail);
        int cut = split.Position - leading;
        Emit(cut, split.Silence - leading, split.LastSound, SegmentEnd.Limit);
        length -= cut;
        speech.AsSpan(cut, length).CopyTo(speech);
        speech.AsSpan(length, cut).Clear();
        start = split.Resume - leading / 16;
        preRoll = leading;
        afterLimitSplit = true;
        advisor?.OnLimitSplit();
    }

    PauseSnapshot? CapturePauseSnapshot(int quiet, SegmentEnd reason, GapSource gapSource)
    {
        if (advisor == null || reason is not (SegmentEnd.Silence or SegmentEnd.NoPackets))
            return null;
        var advice = advisor.Current;
        int shadowMs = advice.ShadowPauseFrames > 0 ? advice.ShadowPauseFrames * 32 : 0;
        if (reason == SegmentEnd.NoPackets)
            return new(PauseMs, PauseMode.Fixed, advice.NoisePermille, gapSource, shadowMs, advice.ShadowMode);
        bool early = advice.AllowEarlyCut && advice.PauseFrames is >= 1 and < PauseFrames
            && quiet < PauseMs * 16 && quiet >= advice.PauseFrames * Frame;
        int effectiveMs = early ? advice.PauseFrames * 32 : PauseMs;
        PauseMode effectiveMode = early || advice.PauseFrames == PauseFrames ? advice.Mode : PauseMode.Fixed;
        return new(effectiveMs, effectiveMode, advice.NoisePermille, GapSource.None, shadowMs, advice.ShadowMode);
    }

    void Emit(int samples, int quiet, long lastSound, SegmentEnd reason, GapSource gapSource = GapSource.None)
    {
        if (samples == 0) return;
        // Skip ultra-short isolated bursts (< 150 ms pure speech) on team silence cuts to avoid
        // non-speech clicks/breaths triggering ASR 400s, while preserving limit-split continuations.
        if (team != null && minTeamSpeechMs > 0 && reason == SegmentEnd.Silence && !afterLimitSplit &&
            samples - preRoll - quiet < minTeamSpeechMs * 16)
        {
            ShortDropped++;
            return;
        }
        int trimmed = Math.Max(0, quiet - Tail);
        var pcm = speech.AsSpan(0, samples - trimmed);
        // After a limit the recurrent detector can still score digital silence as voice.
        if (!pcm.ContainsAnyExcept((short)0)) return;
        emit(new(start, lastSound, Clip.EncodeWave(pcm))
        {
            Press = press, Segment = counter?.Next() ?? 0,
            Boundary = new(reason, preRoll / 16, (quiet - trimmed) / 16, trimmed / 16,
                CapturePauseSnapshot(quiet, reason, gapSource))
        });
    }

    void Flush(SegmentEnd reason, GapSource gapSource = GapSource.None)
    {
        Emit(length, silent, last, reason, gapSource);
        // The next word can start in the last two negative frames. Keep only
        // trimmed, non-empty audio for its pre-roll, never any part of the WAV.
        int keep = reason == SegmentEnd.Silence ? Math.Min(2 * Frame, Math.Max(0, silent - Tail)) : 0;
        if (keep > 0 && !speech.AsSpan(length - keep, keep).ContainsAnyExcept((short)0)) keep = 0;
        Reset(keep);
    }

    void Reset(int keep = 0, bool discarded = false)
    {
        Array.Clear(history);
        speech.AsSpan(length - keep, keep).CopyTo(history);
        speech.AsSpan(0, length).Clear();
        Array.Clear(frame);
        if (Detailed)
        {
            Levels.EndRun(length == 0 && candidate);
            Window.EndRun(false);
        }
        if (team != null) team.Split = default;
        candidate = continuing = afterLimitSplit = false;
        stored = keep;
        length = silent = buffered = preRoll = 0;
        detector.Reset();
        advisor?.OnReset(discarded);
    }

    // Automatic endpoint decisions belong only to the team stream.
    sealed class TeamEndpoint
    {
        internal const int MaxSamples = 6000 * 16 / Frame * Frame;
        const int LookBack = 1000 * 16, ShortPause = 4 * Frame;
        internal (int Position, int Silence, long LastSound, long Resume) Split;

        internal void ObservePause(int samples, int quiet, long last, long resume)
        {
            // Prefer the latest longest completed pause in the last second.
            if (samples >= MaxSamples - LookBack && quiet >= ShortPause && quiet >= Split.Silence)
                Split = (samples, quiet, last, resume);
        }

        internal SegmentEnd? Decide(int samples, int quiet, int pauseSamples) =>
            quiet >= pauseSamples ? SegmentEnd.Silence :
            samples >= MaxSamples ? SegmentEnd.Limit : null;
    }

    // One per capture. QPC is the time of the first sample, in 100 ns units.
    // Its epoch and the endpoint's native position rate need not match ours.
    struct PacketClock
    {
        const long SampleTicks = TimeSpan.TicksPerSecond / 16000;
        const long Tolerance = 40 * TimeSpan.TicksPerMillisecond;
        long expectedQpc, position;
        internal bool Active;
        internal long EndSample, ArrivedAt;

        internal long Advance(int count, long arrival, long devicePosition, long qpc,
            out bool broken, out GapSource gapSource)
        {
            long gap = 0;
            gapSource = GapSource.None;
            bool trusted = qpc > 0 && expectedQpc > 0;
            broken = devicePosition > 0 && devicePosition < position;
            if (!broken && trusted)
            {
                long delta = qpc - expectedQpc;
                broken = delta < -Tolerance || delta > Tolerance;
                if (broken)
                {
                    gap = delta / TimeSpan.TicksPerMillisecond;
                    if (gap > 0) gapSource = GapSource.Qpc;
                }
            }
            else if (!broken && Active)
            {
                // Unknown timestamps cannot prove a loss. A long arrival gap
                // can still settle an old endpoint, as a poll would have done.
                gap = arrival - ArrivedAt - (count + 15) / 16 - DeliveryGraceMs;
                if (gap > 0) gapSource = GapSource.Arrival;
            }

            // Use sample counts through delivery jitter, including fractional-ms
            // packets. Re-anchor after a gap or a clock outage. A burst of early
            // packets may tighten the initial wall-clock estimate.
            EndSample += count;
            if (!Active || broken || EndSample / 16 > arrival ||
                (!trusted && arrival - EndSample / 16 > DeliveryGraceMs))
                EndSample = arrival * 16;
            Active = true;
            ArrivedAt = arrival;
            position = devicePosition;
            expectedQpc = qpc > 0 ? qpc + count * SampleTicks : 0;
            return gap;
        }
    }
}

// Local trial-only zero-side-effect shadow observer for team voice.
// Always keeps fixed 13-frame (416 ms) endpointing while tracking 8/9/10-frame
// (256/288/320 ms) noise-adaptive + weak-voice-vetoed tiers in parallel.
internal sealed class TeamPauseShadow : ITeamPauseAdvisor
{
    const int MaxFrames = Utterances.PauseFrames;
    const int WarmupFrames = 16, WindowSize = 25, BurstConsecutive = 2;
    const float MaxNoiseProb = 0.25f, WeakVoiceProb = 0.35f;
    const double QuietRms = 0.003, LoudRms = 0.035, BurstRms = 0.035;
    const double RiseAlpha = 0.20, FallAlpha = 0.05, MaxRiseStep = 1.0, MaxFallStep = 0.25;

    readonly double[] window = new double[WindowSize];
    int windowHead, windowCount, warmupCount, consecutiveBurst;
    double noiseRms = LoudRms;
    bool inTailPause, weakVoiceVetoed, burstActive, limitSplitVetoed;
    ShadowTier tier10 = new(10), tier9 = new(9), tier8 = new(8);
    TeamPauseAdvice current = new(MaxFrames, PauseMode.Fixed, -1, false);

    internal int ObservedFrames { get; private set; }
    internal int Triggers => tier10.Triggers;
    internal int Resumed => tier10.Resumed;
    internal int Confirmed => tier10.Confirmed;
    internal int Ended => tier10.Ended;
    internal long SavedSamples => tier10.SavedSamples;
    internal int Triggers9 => tier9.Triggers;
    internal int Resumed9 => tier9.Resumed;
    internal int Confirmed9 => tier9.Confirmed;
    internal long SavedSamples9 => tier9.SavedSamples;
    internal int Triggers8 => tier8.Triggers;
    internal int Resumed8 => tier8.Resumed;
    internal int Confirmed8 => tier8.Confirmed;
    internal long SavedSamples8 => tier8.SavedSamples;
    internal int WeakVetoes { get; private set; }
    internal int BurstEvents { get; private set; }
    internal bool HasData => ObservedFrames > 0;
    internal string SummaryFields =>
        $"shadowTriggers={tier10.Triggers} shadowResumed={tier10.Resumed} shadowConfirmed={tier10.Confirmed}" +
        $" shadowEnded={tier10.Ended} shadowSavedMs={tier10.SavedSamples / 16}" +
        $" shadowWeakVetoes={WeakVetoes} shadowBurstEvents={BurstEvents}" +
        $" shadow9Triggers={tier9.Triggers} shadow9Resumed={tier9.Resumed} shadow9Confirmed={tier9.Confirmed} shadow9SavedMs={tier9.SavedSamples / 16}" +
        $" shadow8Triggers={tier8.Triggers} shadow8Resumed={tier8.Resumed} shadow8Confirmed={tier8.Confirmed} shadow8SavedMs={tier8.SavedSamples / 16}";

    public TeamPauseAdvice Current => current;

    public void Observe(in TeamFrameObservation frame)
    {
        ObservedFrames++;
        bool complete = frame.Samples == Utterances.Frame;
        bool lowProbNeg = complete && !frame.Voiced && frame.Probability < MaxNoiseProb;
        double frameRms = 0;
        bool hasRms = lowProbNeg && frame.SumSquares >= 0;
        if (hasRms) frameRms = Math.Sqrt(frame.SumSquares / (double)frame.Samples) / 32768.0;

        bool burstThisFrame = false, burstTriggered = false;
        if (hasRms && frameRms >= BurstRms)
        {
            burstThisFrame = true;
            if (++consecutiveBurst >= BurstConsecutive)
            {
                burstTriggered = true;
                if (!burstActive) BurstEvents++;
                burstActive = true;
            }
        }
        else consecutiveBurst = 0;

        bool pastGuard = !frame.InSpeech || frame.SilentSamples > 2 * Utterances.Frame;
        if (hasRms)
        {
            if (pastGuard) UpdateNoise(frameRms, burstTriggered);
            else if (burstTriggered) noiseRms = Math.Max(noiseRms, frameRms);
        }

        bool warmedUp = warmupCount >= WarmupFrames;
        double logRatio = noiseRms <= QuietRms ? 0.0
            : noiseRms >= LoudRms ? 1.0
            : (Math.Log(noiseRms) - Math.Log(QuietRms)) / (Math.Log(LoudRms) - Math.Log(QuietRms));
        tier10.UpdateBase(warmedUp, burstTriggered, logRatio);
        tier9.UpdateBase(warmedUp, burstTriggered, logRatio);
        tier8.UpdateBase(warmedUp, burstTriggered, logRatio);

        int noisePermille = warmupCount > 0
            ? (int)Math.Clamp(Math.Round(noiseRms * 10000.0, MidpointRounding.AwayFromZero), 0, 10000) : -1;

        if (!frame.InSpeech)
        {
            tier10.EndPending();
            tier9.EndPending();
            tier8.EndPending();
            inTailPause = weakVoiceVetoed = false;
            if (!burstThisFrame && consecutiveBurst == 0) burstActive = false;
            current = new(MaxFrames, PauseMode.Fixed, noisePermille, false);
            return;
        }

        if (frame.Voiced)
        {
            tier10.OnVoiced();
            tier9.OnVoiced();
            tier8.OnVoiced();
            inTailPause = weakVoiceVetoed = burstActive = false;
            current = new(MaxFrames, PauseMode.Fixed, noisePermille, false);
            return;
        }

        if (!inTailPause)
        {
            inTailPause = true;
            tier10.Latch(warmedUp, limitSplitVetoed, burstActive);
            tier9.Latch(warmedUp, limitSplitVetoed, burstActive);
            tier8.Latch(warmedUp, limitSplitVetoed, burstActive);
        }

        if (frame.Probability >= WeakVoiceProb)
        {
            if (!weakVoiceVetoed && tier10.LatchedFrames < MaxFrames) WeakVetoes++;
            weakVoiceVetoed = true;
        }

        tier10.StepPause(warmedUp, complete, burstThisFrame, burstActive, weakVoiceVetoed, limitSplitVetoed, frame.SilentSamples);
        tier9.StepPause(warmedUp, complete, burstThisFrame, burstActive, weakVoiceVetoed, limitSplitVetoed, frame.SilentSamples);
        tier8.StepPause(warmedUp, complete, burstThisFrame, burstActive, weakVoiceVetoed, limitSplitVetoed, frame.SilentSamples);

        current = new(MaxFrames, PauseMode.Fixed, noisePermille, false,
            tier10.ActiveShadowFrames, tier10.ActiveShadowMode);
    }

    public void OnLimitSplit()
    {
        tier10.EndPending();
        tier9.EndPending();
        tier8.EndPending();
        limitSplitVetoed = true;
        inTailPause = weakVoiceVetoed = false;
        current = new(MaxFrames, PauseMode.Fixed, current.NoisePermille, false);
    }

    public void OnReset(bool discarded)
    {
        tier10.EndPending();
        tier9.EndPending();
        tier8.EndPending();
        inTailPause = weakVoiceVetoed = burstActive = limitSplitVetoed = false;
        consecutiveBurst = 0;
        if (discarded)
        {
            windowHead = windowCount = warmupCount = 0;
            Array.Clear(window);
            noiseRms = LoudRms;
            tier10.ResetBase();
            tier9.ResetBase();
            tier8.ResetBase();
        }
        int noisePermille = warmupCount > 0
            ? (int)Math.Clamp(Math.Round(noiseRms * 10000.0, MidpointRounding.AwayFromZero), 0, 10000) : -1;
        current = new(MaxFrames, PauseMode.Fixed, noisePermille, false);
    }

    void UpdateNoise(double frameRms, bool burstTriggered)
    {
        warmupCount++;
        window[windowHead] = frameRms;
        windowHead = (windowHead + 1) % WindowSize;
        if (windowCount < WindowSize) windowCount++;

        Span<double> sorted = stackalloc double[windowCount];
        for (int i = 0; i < windowCount; i++)
        {
            double v = window[i];
            int j = i - 1;
            while (j >= 0 && sorted[j] > v) { sorted[j + 1] = sorted[j]; j--; }
            sorted[j + 1] = v;
        }
        double measured = sorted[(int)Math.Clamp(Math.Round((windowCount - 1) * 0.75), 0, windowCount - 1)];
        if (warmupCount <= WarmupFrames)
        {
            noiseRms = burstTriggered ? Math.Max(measured, frameRms) : measured;
            return;
        }
        if (burstTriggered) measured = Math.Max(measured, frameRms);
        double alpha = measured >= noiseRms ? RiseAlpha : FallAlpha;
        if (burstTriggered) alpha = Math.Max(alpha, 0.5);
        noiseRms = (1.0 - alpha) * noiseRms + alpha * measured;
    }

    struct ShadowTier(int minFrames)
    {
        readonly int minFrames = minFrames;
        double smoothFrames = MaxFrames;
        int currentBaseFrames = MaxFrames;
        internal int LatchedFrames = MaxFrames;
        PauseMode latchedMode = PauseMode.Warmup;
        bool hasPending, confirmedInPause;
        int triggerSilentSamples;
        internal int ActiveShadowFrames;
        internal PauseMode ActiveShadowMode;
        internal int Triggers, Resumed, Confirmed, Ended;
        internal long SavedSamples;

        internal void ResetBase()
        {
            smoothFrames = MaxFrames;
            currentBaseFrames = LatchedFrames = MaxFrames;
            latchedMode = PauseMode.Warmup;
        }

        internal void UpdateBase(bool warmedUp, bool burstTriggered, double logRatio)
        {
            if (!warmedUp) { smoothFrames = currentBaseFrames = MaxFrames; return; }
            double target = burstTriggered ? MaxFrames : minFrames + logRatio * (MaxFrames - minFrames);
            double delta = target - smoothFrames;
            double maxRise = burstTriggered ? MaxFrames : MaxRiseStep;
            if (delta > maxRise) delta = maxRise;
            else if (delta < -MaxFallStep) delta = -MaxFallStep;
            smoothFrames = Math.Clamp(smoothFrames + delta, minFrames, MaxFrames);
            currentBaseFrames = Math.Clamp((int)Math.Round(smoothFrames, MidpointRounding.AwayFromZero), minFrames, MaxFrames);
        }

        internal void Latch(bool warmedUp, bool limitSplitVetoed, bool burstActive)
        {
            if (!warmedUp) { LatchedFrames = MaxFrames; latchedMode = PauseMode.Warmup; }
            else if (limitSplitVetoed) { LatchedFrames = MaxFrames; latchedMode = PauseMode.Guarded; }
            else if (burstActive) { LatchedFrames = MaxFrames; latchedMode = PauseMode.Burst; }
            else
            {
                LatchedFrames = currentBaseFrames;
                latchedMode = currentBaseFrames < MaxFrames ? PauseMode.Quiet : PauseMode.Guarded;
            }
        }

        internal void StepPause(bool warmedUp, bool complete, bool burstThisFrame, bool burstActive,
            bool weakVoiceVetoed, bool limitSplitVetoed, int silentSamples)
        {
            if (burstActive) { LatchedFrames = MaxFrames; latchedMode = PauseMode.Burst; }
            else if (weakVoiceVetoed || limitSplitVetoed) { LatchedFrames = MaxFrames; latchedMode = PauseMode.Guarded; }
            else if (warmedUp && currentBaseFrames > LatchedFrames)
            {
                LatchedFrames = currentBaseFrames;
                if (LatchedFrames >= MaxFrames) latchedMode = PauseMode.Guarded;
            }

            bool allow = !burstThisFrame && !burstActive && !weakVoiceVetoed && !limitSplitVetoed
                && warmedUp && LatchedFrames < MaxFrames;
            if (!hasPending && complete && allow
                && silentSamples >= LatchedFrames * Utterances.Frame
                && silentSamples < Utterances.PauseMs * 16)
            {
                hasPending = true;
                confirmedInPause = false;
                Triggers++;
                triggerSilentSamples = silentSamples;
                ActiveShadowFrames = LatchedFrames;
                ActiveShadowMode = latchedMode;
            }

            if (hasPending && !confirmedInPause && silentSamples >= Utterances.PauseMs * 16)
            {
                confirmedInPause = true;
                Confirmed++;
                SavedSamples += Math.Max(0, silentSamples - triggerSilentSamples);
            }
        }

        internal void OnVoiced()
        {
            if (hasPending && !confirmedInPause) Resumed++;
            Clear();
        }

        internal void EndPending()
        {
            if (hasPending && !confirmedInPause) Ended++;
            Clear();
        }

        void Clear()
        {
            hasPending = confirmedInPause = false;
            triggerSilentSamples = ActiveShadowFrames = 0;
            ActiveShadowMode = PauseMode.Fixed;
        }
    }
}

// Production noise-adaptive endpoint advisor for team voice (default floor 8 frames = 256 ms).
// Guards early cuts with a P75 noise window, 0.35-0.49 weak-voice veto, 2-frame burst guard,
// monotonic per-pause latching, and 6 s limit-split fallback to fixed 416 ms.
internal sealed class TeamPauseAdaptive(int minFrames = TeamPauseAdaptive.DefaultMinFrames) : ITeamPauseAdvisor
{
    internal const int DefaultMinFrames = 8;
    const int MaxFrames = Utterances.PauseFrames;
    const int WarmupFrames = 16, WindowSize = 25, BurstConsecutive = 2;
    const float MaxNoiseProb = 0.25f, WeakVoiceProb = 0.35f;
    const double QuietRms = 0.003, LoudRms = 0.035, BurstRms = 0.035;
    const double RiseAlpha = 0.20, FallAlpha = 0.05, MaxRiseStep = 1.0, MaxFallStep = 0.25;

    readonly int minFrames = Math.Clamp(minFrames, 1, MaxFrames);
    readonly double[] window = new double[WindowSize];
    int windowHead, windowCount, warmupCount, consecutiveBurst;
    double noiseRms = LoudRms;
    double smoothFrames = MaxFrames;
    int currentBaseFrames = MaxFrames, latchedFrames = MaxFrames;
    PauseMode latchedMode = PauseMode.Warmup;
    bool inTailPause, weakVoiceVetoed, burstActive, limitSplitVetoed;
    TeamPauseAdvice current = new(MaxFrames, PauseMode.Warmup, -1, false);

    internal int ObservedFrames { get; private set; }
    internal int EarlyCuts { get; private set; }
    internal long SavedSamples { get; private set; }
    internal int WeakVetoes { get; private set; }
    internal int BurstEvents { get; private set; }
    internal bool HasData => ObservedFrames > 0;
    internal string SummaryFields =>
        $"earlyCuts={EarlyCuts} savedMs={SavedSamples / 16} weakVetoes={WeakVetoes} burstEvents={BurstEvents}";

    public TeamPauseAdvice Current => current;

    public void Observe(in TeamFrameObservation frame)
    {
        ObservedFrames++;
        bool complete = frame.Samples == Utterances.Frame;
        bool lowProbNeg = complete && !frame.Voiced && frame.Probability < MaxNoiseProb;
        double frameRms = 0;
        bool hasRms = lowProbNeg && frame.SumSquares >= 0;
        if (hasRms) frameRms = Math.Sqrt(frame.SumSquares / (double)frame.Samples) / 32768.0;

        bool burstThisFrame = false, burstTriggered = false;
        if (hasRms && frameRms >= BurstRms)
        {
            burstThisFrame = true;
            if (++consecutiveBurst >= BurstConsecutive)
            {
                burstTriggered = true;
                if (!burstActive) BurstEvents++;
                burstActive = true;
            }
        }
        else consecutiveBurst = 0;

        bool pastGuard = !frame.InSpeech || frame.SilentSamples > 2 * Utterances.Frame;
        if (hasRms)
        {
            if (pastGuard) UpdateNoise(frameRms, burstTriggered);
            else if (burstTriggered) noiseRms = Math.Max(noiseRms, frameRms);
        }

        bool warmedUp = warmupCount >= WarmupFrames;
        double logRatio = noiseRms <= QuietRms ? 0.0
            : noiseRms >= LoudRms ? 1.0
            : (Math.Log(noiseRms) - Math.Log(QuietRms)) / (Math.Log(LoudRms) - Math.Log(QuietRms));
        UpdateBase(warmedUp, burstTriggered, logRatio);

        int noisePermille = warmupCount > 0
            ? (int)Math.Clamp(Math.Round(noiseRms * 10000.0, MidpointRounding.AwayFromZero), 0, 10000) : -1;

        if (!frame.InSpeech)
        {
            inTailPause = weakVoiceVetoed = false;
            if (!burstThisFrame && consecutiveBurst == 0) burstActive = false;
            current = new(MaxFrames, warmedUp ? PauseMode.Guarded : PauseMode.Warmup, noisePermille, false);
            return;
        }

        if (frame.Voiced)
        {
            inTailPause = weakVoiceVetoed = burstActive = false;
            current = new(MaxFrames, warmedUp ? PauseMode.Guarded : PauseMode.Warmup, noisePermille, false);
            return;
        }

        if (!inTailPause)
        {
            inTailPause = true;
            if (!warmedUp) { latchedFrames = MaxFrames; latchedMode = PauseMode.Warmup; }
            else if (limitSplitVetoed) { latchedFrames = MaxFrames; latchedMode = PauseMode.Guarded; }
            else if (burstActive) { latchedFrames = MaxFrames; latchedMode = PauseMode.Burst; }
            else
            {
                latchedFrames = currentBaseFrames;
                latchedMode = currentBaseFrames < MaxFrames ? PauseMode.Quiet : PauseMode.Guarded;
            }
        }

        if (frame.Probability >= WeakVoiceProb)
        {
            if (!weakVoiceVetoed && latchedFrames < MaxFrames) WeakVetoes++;
            weakVoiceVetoed = true;
        }

        if (burstActive) { latchedFrames = MaxFrames; latchedMode = PauseMode.Burst; }
        else if (weakVoiceVetoed || limitSplitVetoed) { latchedFrames = MaxFrames; latchedMode = PauseMode.Guarded; }
        else if (warmedUp && currentBaseFrames > latchedFrames)
        {
            latchedFrames = currentBaseFrames;
            if (latchedFrames >= MaxFrames) latchedMode = PauseMode.Guarded;
        }

        bool allowEarlyCut = !burstThisFrame && !burstActive && !weakVoiceVetoed && !limitSplitVetoed
            && warmedUp && latchedFrames < MaxFrames;
        if (allowEarlyCut && complete && frame.SilentSamples >= latchedFrames * Utterances.Frame &&
            frame.SilentSamples < Utterances.PauseMs * 16)
        {
            EarlyCuts++;
            SavedSamples += Utterances.PauseMs * 16 - frame.SilentSamples;
        }

        current = allowEarlyCut
            ? new(latchedFrames, latchedMode, noisePermille, true)
            : new(MaxFrames, latchedMode, noisePermille, false);
    }

    public void OnLimitSplit()
    {
        limitSplitVetoed = true;
        inTailPause = weakVoiceVetoed = false;
        latchedFrames = MaxFrames;
        latchedMode = PauseMode.Guarded;
        current = new(MaxFrames, PauseMode.Guarded, current.NoisePermille, false);
    }

    public void OnReset(bool discarded)
    {
        inTailPause = weakVoiceVetoed = burstActive = limitSplitVetoed = false;
        consecutiveBurst = 0;
        if (discarded)
        {
            windowHead = windowCount = warmupCount = 0;
            Array.Clear(window);
            noiseRms = LoudRms;
            smoothFrames = MaxFrames;
            currentBaseFrames = latchedFrames = MaxFrames;
            latchedMode = PauseMode.Warmup;
        }
        int noisePermille = warmupCount > 0
            ? (int)Math.Clamp(Math.Round(noiseRms * 10000.0, MidpointRounding.AwayFromZero), 0, 10000) : -1;
        current = new(MaxFrames, warmupCount >= WarmupFrames ? PauseMode.Guarded : PauseMode.Warmup, noisePermille, false);
    }

    void UpdateBase(bool warmedUp, bool burstTriggered, double logRatio)
    {
        if (!warmedUp) { smoothFrames = currentBaseFrames = MaxFrames; return; }
        double target = burstTriggered ? MaxFrames : minFrames + logRatio * (MaxFrames - minFrames);
        double delta = target - smoothFrames;
        double maxRise = burstTriggered ? MaxFrames : MaxRiseStep;
        if (delta > maxRise) delta = maxRise;
        else if (delta < -MaxFallStep) delta = -MaxFallStep;
        smoothFrames = Math.Clamp(smoothFrames + delta, minFrames, MaxFrames);
        currentBaseFrames = Math.Clamp((int)Math.Round(smoothFrames, MidpointRounding.AwayFromZero), minFrames, MaxFrames);
    }

    void UpdateNoise(double frameRms, bool burstTriggered)
    {
        warmupCount++;
        window[windowHead] = frameRms;
        windowHead = (windowHead + 1) % WindowSize;
        if (windowCount < WindowSize) windowCount++;

        Span<double> sorted = stackalloc double[windowCount];
        for (int i = 0; i < windowCount; i++)
        {
            double v = window[i];
            int j = i - 1;
            while (j >= 0 && sorted[j] > v) { sorted[j + 1] = sorted[j]; j--; }
            sorted[j + 1] = v;
        }
        double measured = sorted[(int)Math.Clamp(Math.Round((windowCount - 1) * 0.75), 0, windowCount - 1)];
        if (warmupCount <= WarmupFrames)
        {
            noiseRms = burstTriggered ? Math.Max(measured, frameRms) : measured;
            return;
        }
        if (burstTriggered) measured = Math.Max(measured, frameRms);
        double alpha = measured >= noiseRms ? RiseAlpha : FallAlpha;
        if (burstTriggered) alpha = Math.Max(alpha, 0.5);
        noiseRms = (1.0 - alpha) * noiseRms + alpha * measured;
    }
}
