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
    internal const int PauseMs = 450;
    const int MaxSamples = 6000 * 16 / Frame * Frame;
    readonly short[] frame = new short[Frame];
    // Ten frames of pre-roll plus the first positive frame while confirming the second.
    readonly short[] history = new short[11 * Frame];
    readonly short[] speech = new short[onRelease ? MaxPressMs * 16 : MaxSamples];
    int buffered, stored, length, silent, preRoll;
    bool candidate;
    long start, last, received;
    public bool Open { get; private set; }
    public bool HasSpeech => length > 0;
    public int VoicedFrames { get; private set; }
    internal bool Detailed;
    internal AudioLevels Levels, Window;

    public void Gate(bool on)
    {
        if (on == Open) return;
        Open = on;
        if (!on) Finish(SegmentEnd.Released);
    }

    public void Discard()
    {
        Open = false;
        Reset();
    }

    public void Feed(ReadOnlySpan<short> samples, long end)
    {
        if (!Open || samples.IsEmpty) return;
        CheckPause(end - samples.Length / 16);
        received = end;
        while (!samples.IsEmpty)
        {
            int n = Math.Min(Frame - buffered, samples.Length);
            samples[..n].CopyTo(frame.AsSpan(buffered));
            samples = samples[n..];
            buffered += n;
            if (buffered == Frame) ProcessFrame(end - samples.Length / 16);
        }
    }

    public void CheckPause(long now)
    {
        if (!onRelease && Open && now - received >= PauseMs && (length + stored + buffered > 0))
            Finish(SegmentEnd.NoPackets);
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
        frame.AsSpan(n).Clear();
        float probability = detector.Probability(frame);
        bool voiced = probability >= .5f;
        if (Detailed)
        {
            var metrics = FrameLevels.Measure(frame.AsSpan(0, n), probability);
            bool rejected = length == 0 && candidate && !voiced;
            Levels.Observe(in metrics, voiced, rejected);
            if (!onRelease) Window.Observe(in metrics, voiced, rejected);
        }
        if (voiced) VoicedFrames++;
        if (length == 0)
        {
            if (!voiced || !candidate)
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
            start = end - (stored + n) / 16;
            preRoll = Math.Max(0, stored - Frame);
            history.AsSpan(0, stored).CopyTo(speech);
            length = stored;
        }
        frame.AsSpan(0, n).CopyTo(speech.AsSpan(length));
        length += n;
        if (voiced) { silent = 0; last = end; }
        else silent += n;
        // A dictation is one bounded press, including pauses between clauses.
        if (!onRelease && (silent >= PauseMs * 16 || length >= MaxSamples))
            Flush(silent >= PauseMs * 16 ? SegmentEnd.Silence : SegmentEnd.Limit);
    }

    void Flush(SegmentEnd reason)
    {
        int trimmed = Math.Max(0, silent - 60 * 16);
        int count = length - trimmed;
        if (count > 0) emit(new(start, last, Clip.EncodeWave(speech.AsSpan(0, count)))
        {
            Press = press, Segment = counter?.Next() ?? 0,
            Boundary = new(reason, preRoll / 16, (silent - trimmed) / 16, trimmed / 16)
        });
        Reset();
    }

    void Reset()
    {
        speech.AsSpan(0, length).Clear();
        Array.Clear(history);
        Array.Clear(frame);
        if (Detailed)
        {
            Levels.EndRun(length == 0 && candidate);
            Window.EndRun(false);
        }
        candidate = false;
        length = silent = buffered = stored = preRoll = 0;
        detector.Reset();
    }
}
