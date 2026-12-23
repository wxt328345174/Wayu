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
    SegmentCounter? counter = null, int press = 0)
{
    internal const int Frame = 512; // 32 ms
    internal const int MaxPressMs = 15000;
    internal const int PauseMs = 416; // 13 full frames
    // Only a missing-packet decision needs a delivery allowance. Actual silent
    // PCM still closes a team clip after exactly 13 frames.
    internal const int DeliveryGraceMs = 40;
    const int PreRoll = 10 * Frame, Tail = 60 * 16;
    readonly TeamEndpoint? team = onRelease ? null : new();
    PacketClock clock;
    readonly short[] frame = new short[Frame];
    // Ten frames of pre-roll plus the first positive frame while confirming the second.
    readonly short[] history = new short[PreRoll + Frame];
    readonly short[] speech = new short[onRelease ? MaxPressMs * 16 : TeamEndpoint.MaxSamples];
    int buffered, stored, length, silent, preRoll;
    bool candidate, continuing;
    long start, last, received;
    public bool Open { get; private set; }
    public bool HasSpeech => length > 0;
    public int VoicedFrames { get; private set; }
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
        Reset();
    }

    // Delivered packets have a sample timeline and a separate arrival clock.
    // Decide continuity before scoring any part of the next packet.
    internal void FeedPacket(ReadOnlySpan<short> samples, long arrivedAt, long devicePosition, long qpc)
    {
        if (!Open || samples.IsEmpty) return;
        long gap = clock.Advance(samples.Length, arrivedAt, devicePosition, qpc, out bool broken);
        bool ended = gap > 0 && FinishIfDue(gap);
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
        if (clock.Active && FinishIfDue(now - clock.ArrivedAt - DeliveryGraceMs))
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

    public void CheckPause(long now) => FinishIfDue(now - received);

    bool FinishIfDue(long gap)
    {
        if (team == null || !Open) return false;
        if (!continuing && length + stored + buffered == 0) return gap >= PauseMs;
        // The packet gap and the quiet samples before it share one deadline.
        // A partial frame might still contain speech. Check it before committing.
        int quiet = length > 0 || continuing ? silent + buffered : 0;
        if (gap < PauseMs - quiet / 16) return false;
        if (buffered > 0) ProcessFrame(received);
        if (gap < PauseMs - silent / 16) return false;
        Flush(SegmentEnd.NoPackets);
        return true;
    }

    void Finish(SegmentEnd reason)
    {
        // Pad only the model input. Never send padding or samples after key-up.
        if (buffered > 0) ProcessFrame(received);
        Flush(reason);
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
        if (Detailed)
        {
            var metrics = FrameLevels.Measure(frame.AsSpan(0, n), probability);
            bool rejected = length == 0 && candidate && !voiced;
            Levels.Observe(in metrics, voiced, rejected);
            if (team != null) Window.Observe(in metrics, voiced, rejected);
        }
        if (voiced) VoicedFrames++;
        if (length == 0)
        {
            if (continuing && !voiced && (silent += n) >= PauseMs * 16)
            {
                Reset();
                return;
            }
            if (!voiced || (!candidate && !continuing))
            {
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
        // A dictation is one bounded press, including pauses between clauses.
        if (team == null) return;
        switch (team.Decide(length, silent))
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
            continuing = true; // One more voiced frame suffices, but silence alone cannot start a clip.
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
    }

    void Emit(int samples, int quiet, long lastSound, SegmentEnd reason)
    {
        if (samples == 0) return;
        int trimmed = Math.Max(0, quiet - Tail);
        var pcm = speech.AsSpan(0, samples - trimmed);
        // After a limit the recurrent detector can still score digital silence as voice.
        if (!pcm.ContainsAnyExcept((short)0)) return;
        emit(new(start, lastSound, Clip.EncodeWave(pcm))
        {
            Press = press, Segment = counter?.Next() ?? 0,
            Boundary = new(reason, preRoll / 16, (quiet - trimmed) / 16, trimmed / 16)
        });
    }

    void Flush(SegmentEnd reason)
    {
        Emit(length, silent, last, reason);
        // The next word can start in the last two negative frames. Keep only
        // trimmed, non-empty audio for its pre-roll, never any part of the WAV.
        int keep = reason == SegmentEnd.Silence ? 2 * Frame : 0;
        if (keep > 0 && !speech.AsSpan(length - keep, keep).ContainsAnyExcept((short)0)) keep = 0;
        Reset(keep);
    }

    void Reset(int keep = 0)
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
        candidate = continuing = false;
        stored = keep;
        length = silent = buffered = preRoll = 0;
        detector.Reset();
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

        internal SegmentEnd? Decide(int samples, int quiet) =>
            quiet >= PauseMs * 16 ? SegmentEnd.Silence :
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

        internal long Advance(int count, long arrival, long devicePosition, long qpc, out bool broken)
        {
            long gap = 0;
            bool trusted = qpc > 0 && expectedQpc > 0;
            broken = devicePosition > 0 && devicePosition < position;
            if (!broken && trusted)
            {
                long delta = qpc - expectedQpc;
                broken = delta < -Tolerance || delta > Tolerance;
                if (broken) gap = delta / TimeSpan.TicksPerMillisecond;
            }
            else if (!broken && Active)
            {
                // Unknown timestamps cannot prove a loss. A long arrival gap
                // can still settle an old endpoint, as a poll would have done.
                gap = arrival - ArrivedAt - (count + 15) / 16 - DeliveryGraceMs;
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
