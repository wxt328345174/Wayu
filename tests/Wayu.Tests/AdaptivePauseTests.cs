using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class AdaptivePauseTests(ITestOutputHelper output)
{
    // -------------------------------------------------------------------------
    // 合成检测器与基础工具
    // -------------------------------------------------------------------------

    sealed class MarkerDetector(short voiceMarker = 2100) : IVoiceDetector
    {
        public int Calls { get; private set; }
        public int Resets { get; private set; }

        public float Probability(ReadOnlySpan<short> frame)
        {
            Assert.Equal(Utterances.Frame, frame.Length);
            Calls++;
            return frame[0] == voiceMarker ? 0.92f : 0.05f;
        }

        public void Reset() => Resets++;
    }

    sealed class ScriptedDetector(float[] probs) : IVoiceDetector
    {
        int index;
        public int Calls { get; private set; }
        public int Resets { get; private set; }

        public float Probability(ReadOnlySpan<short> frame)
        {
            Assert.Equal(Utterances.Frame, frame.Length);
            Calls++;
            return index < probs.Length ? probs[index++] : 0.05f;
        }

        public void Reset() => Resets++;
    }

    static short[] VoiceFrames(int frames, short marker = 2100)
    {
        var pcm = new short[frames * Utterances.Frame];
        for (int f = 0; f < frames; f++)
        {
            int start = f * Utterances.Frame;
            pcm[start] = marker;
            for (int i = 1; i < Utterances.Frame; i++)
                pcm[start + i] = (short)(marker / 2 * Math.Sin(2 * Math.PI * 300 * i / 16000.0));
        }
        return pcm;
    }

    static short[] ConstantNoiseFrames(int frames, double targetRms, int seed = 101)
    {
        var pcm = new short[frames * Utterances.Frame];
        if (targetRms <= 0) return pcm;
        var rng = new Random(seed);
        for (int f = 0; f < frames; f++)
        {
            int start = f * Utterances.Frame;
            double sum = 0;
            var tmp = new double[Utterances.Frame];
            for (int i = 0; i < Utterances.Frame; i++)
            {
                double u1 = Math.Max(1e-12, rng.NextDouble());
                double u2 = rng.NextDouble();
                double g = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
                tmp[i] = g;
                sum += g * g;
            }
            double scale = targetRms * 32768.0 / Math.Sqrt(sum / Utterances.Frame);
            for (int i = 0; i < Utterances.Frame; i++)
                pcm[start + i] = (short)Math.Clamp(Math.Round(tmp[i] * scale), -32000, 32000);
            if (pcm[start] == 2100) pcm[start] = 2099;
        }
        return pcm;
    }

    static short[] GaussianNoise(int samples, double targetRms, int seed)
    {
        var pcm = new short[samples];
        if (targetRms <= 0 || samples == 0) return pcm;
        var rng = new Random(seed);
        var buf = new double[samples];
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            double u1 = Math.Max(1e-12, rng.NextDouble());
            double u2 = rng.NextDouble();
            double g = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            buf[i] = g;
            sum += g * g;
        }
        double scale = targetRms * 32768.0 / Math.Sqrt(sum / samples + 1e-12);
        for (int i = 0; i < samples; i++)
            pcm[i] = (short)Math.Clamp(Math.Round(buf[i] * scale), short.MinValue, short.MaxValue);
        return pcm;
    }

    static short[] BurstNoise(int samples, double targetRms, int seed, int burstPeriodMs = 150)
    {
        var pcm = new short[samples];
        if (targetRms <= 0 || samples == 0) return pcm;
        var rng = new Random(seed);
        var buf = new double[samples];
        int step = Math.Max(16, burstPeriodMs * 16);
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            double u1 = Math.Max(1e-12, rng.NextDouble());
            double u2 = rng.NextDouble();
            double g = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            int local = i % step;
            int len = Math.Min(step, samples - (i - local));
            double hann = len <= 1 ? 1.0 : 0.5 * (1.0 - Math.Cos(2 * Math.PI * local / (len - 1)));
            double val = g * hann * 3.0;
            buf[i] = val;
            sum += val * val;
        }
        double scale = targetRms * 32768.0 / Math.Sqrt(sum / samples + 1e-12);
        for (int i = 0; i < samples; i++)
            pcm[i] = (short)Math.Clamp(Math.Round(buf[i] * scale), short.MinValue, short.MaxValue);
        return pcm;
    }

    static short[] ScaleAudio(ReadOnlySpan<short> pcm, double gain)
    {
        var res = new short[pcm.Length];
        for (int i = 0; i < pcm.Length; i++)
            res[i] = (short)Math.Clamp(Math.Round(pcm[i] * gain), short.MinValue, short.MaxValue);
        return res;
    }

    static short[] Mix(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        int n = Math.Max(a.Length, b.Length);
        var res = new short[n];
        for (int i = 0; i < n; i++)
        {
            int va = i < a.Length ? a[i] : 0;
            int vb = i < b.Length ? b[i] : 0;
            res[i] = (short)Math.Clamp(va + vb, short.MinValue, short.MaxValue);
        }
        return res;
    }

    static short[] LoadEmbeddedPcm(string resourceName)
    {
        using var stream = typeof(Utterances).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"Missing resource: {resourceName}");
        byte[] wav = new byte[stream.Length];
        stream.ReadExactly(wav);
        int offset = 12;
        while (offset + 8 <= wav.Length)
        {
            string id = Encoding.ASCII.GetString(wav, offset, 4);
            int size = BitConverter.ToInt32(wav, offset + 4);
            if (id == "data")
            {
                int count = Math.Min(size, wav.Length - offset - 8) / 2;
                var pcm = new short[count];
                MemoryMarshal.Cast<byte, short>(wav.AsSpan(offset + 8, count * 2)).CopyTo(pcm);
                return pcm;
            }
            offset += 8 + size + (size & 1);
        }
        throw new InvalidDataException($"No data chunk in {resourceName}");
    }

    static (int First, int Last) MeasureCleanSpeechBounds(SileroModel model, ReadOnlySpan<short> pcm)
    {
        var detector = model.CreateDetector();
        var frameBuf = new short[Utterances.Frame];
        int totalFrames = (pcm.Length + Utterances.Frame - 1) / Utterances.Frame;
        int firstConsecutive = -1;
        int lastVoiced = -1;
        bool prevVoiced = false;
        for (int f = 0; f < totalFrames; f++)
        {
            Array.Clear(frameBuf);
            int start = f * Utterances.Frame;
            int len = Math.Min(Utterances.Frame, pcm.Length - start);
            pcm.Slice(start, len).CopyTo(frameBuf);
            bool voiced = detector.Probability(frameBuf) >= 0.5f;
            if (voiced)
            {
                if (prevVoiced && firstConsecutive < 0) firstConsecutive = f - 1;
                lastVoiced = f;
            }
            prevVoiced = voiced;
        }
        if (firstConsecutive < 0 || lastVoiced < 0)
            throw new InvalidOperationException("Reference speech sample has no confirmed voice.");
        return (firstConsecutive * 32, (lastVoiced + 1) * 32);
    }

    static short[] ExtractFrameSlice(ReadOnlySpan<short> pcm, int startFrame, int endFrameInclusive)
    {
        int start = startFrame * Utterances.Frame;
        int end = Math.Min(pcm.Length, (endFrameInclusive + 1) * Utterances.Frame);
        return pcm.Slice(start, end - start).ToArray();
    }

    static NoiseAdaptiveConfig NoiseConfig(string name, int minFrames, bool resetOnReset = true) => new(
        Name: name,
        MinPauseFrames: minFrames,
        MaxPauseFrames: Utterances.PauseFrames,
        NoiseQuietRms: 0.003,
        NoiseLoudRms: 0.035,
        RiseAlpha: 0.20,
        FallAlpha: 0.05,
        MaxRiseStepPerUpdate: 1.0,
        MaxFallStepPerUpdate: 0.25,
        MinWarmupFrames: 16,
        WindowFrames: 25,
        WindowPercentile: 0.75,
        BurstFastProtectRms: 0.035,
        BurstFastProtectConsecutive: 2,
        WeakVoiceVeto: true,
        ResetEstimatorOnReset: resetOnReset);

    // =========================================================================
    // Part 1：确定性合成帧回归测试（覆盖设计文档第 4 / 5 / 6 / 8 节全部边界）
    // =========================================================================

    [Fact]
    public void Synthetic_ColdStartFallsBackTo13FramesAndQuietWarmupShortensEndpoint()
    {
        var cfg = NoiseConfig("Noise_10to13", minFrames: 10);

        // 1) 冷启动预热不足：首句必须严格维持 13 帧（416ms），不提前切段
        {
            List<(Clip Clip, long EmitAt)> fixedOut = [], adaptOut = [];
            long clock = 0;
            var uFixed = new Utterances(new MarkerDetector(), c => fixedOut.Add((c, clock)));
            var advisor = new NoiseAdaptiveAdvisor(cfg);
            var uAdapt = new Utterances(new MarkerDetector(), c => adaptOut.Add((c, clock)), pauseAdvisor: advisor);
            uFixed.Gate(true);
            uAdapt.Gate(true);

            short[] stream = [.. ConstantNoiseFrames(10, 0), .. VoiceFrames(3), .. ConstantNoiseFrames(14, 0)];
            for (int f = 0; f < stream.Length / Utterances.Frame; f++)
            {
                clock = (f + 1) * 32;
                var span = stream.AsSpan(f * Utterances.Frame, Utterances.Frame);
                uFixed.Feed(span, clock);
                uAdapt.Feed(span, clock);
            }

            long speechEnd = (10 + 3) * 32;
            Assert.Single(fixedOut);
            Assert.Single(adaptOut);
            Assert.Equal(speechEnd + 13 * 32, fixedOut[0].EmitAt);
            Assert.Equal(speechEnd + 13 * 32, adaptOut[0].EmitAt);
            Assert.Equal(fixedOut[0].Clip.Wav, adaptOut[0].Clip.Wav);
            Assert.Equal(416, adaptOut[0].Clip.Boundary.Pause!.Value.PauseMs);
            Assert.Equal(PauseMode.Warmup, adaptOut[0].Clip.Boundary.Pause!.Value.Mode);
        }

        // 2) 安静预热后，2 帧极短报点在 10 帧（320ms）收尾且 WAV 与固定组逐字节一致
        {
            List<(Clip Clip, long EmitAt)> fixedOut = [], adaptOut = [];
            long clock = 0;
            var uFixed = new Utterances(new MarkerDetector(), c => fixedOut.Add((c, clock)));
            var advisor = new NoiseAdaptiveAdvisor(cfg);
            var uAdapt = new Utterances(new MarkerDetector(), c => adaptOut.Add((c, clock)), pauseAdvisor: advisor);
            uFixed.Gate(true);
            uAdapt.Gate(true);

            short[] stream = [.. ConstantNoiseFrames(60, 0.0005), .. VoiceFrames(2), .. ConstantNoiseFrames(15, 0.0005)];
            for (int f = 0; f < stream.Length / Utterances.Frame; f++)
            {
                clock = (f + 1) * 32;
                var span = stream.AsSpan(f * Utterances.Frame, Utterances.Frame);
                uFixed.Feed(span, clock);
                uAdapt.Feed(span, clock);
            }

            long speechEnd = (60 + 2) * 32;
            Assert.Single(fixedOut);
            Assert.Single(adaptOut);
            Assert.Equal(speechEnd + 13 * 32, fixedOut[0].EmitAt);
            Assert.Equal(speechEnd + 10 * 32, adaptOut[0].EmitAt);
            Assert.Equal(320, adaptOut[0].Clip.Boundary.PreRollMs);
            Assert.Equal(60, adaptOut[0].Clip.Boundary.TailMs);
            Assert.Equal(320, adaptOut[0].Clip.Boundary.Pause!.Value.PauseMs);
            Assert.Equal(PauseMode.Quiet, adaptOut[0].Clip.Boundary.Pause!.Value.Mode);
            Assert.Equal(fixedOut[0].Clip.Wav, adaptOut[0].Clip.Wav);
        }
    }

    [Theory]
    [InlineData(0.35f)]
    [InlineData(0.49f)]
    public void Synthetic_WeakVoiceThresholdVetoesEarlyCutWithoutAlteringSilentOrLastSound(float weakProb)
    {
        // 60 帧安静预热 (p=0.05) + 3 帧语音 (0.92) + 1 帧弱音 (0.35 或 0.49) + 12 帧静音 (0.05)
        // 验证：弱音只否决提前（必须满 13 帧），绝不重置 silent、不推后 LastSound、不改变 60ms TailMs。
        var probs = new float[60 + 3 + 13];
        Array.Fill(probs, 0.05f);
        probs[60] = probs[61] = probs[62] = 0.92f;
        probs[63] = weakProb;

        List<(Clip Clip, long EmitAt)> fixedOut = [], adaptOut = [];
        long clock = 0;
        var uFixed = new Utterances(new ScriptedDetector(probs), c => fixedOut.Add((c, clock)));
        var advisor = new NoiseAdaptiveAdvisor(NoiseConfig("Noise_10to13", minFrames: 10));
        var uAdapt = new Utterances(new ScriptedDetector(probs), c => adaptOut.Add((c, clock)), pauseAdvisor: advisor);
        uFixed.Gate(true);
        uAdapt.Gate(true);

        short[] stream = [.. ConstantNoiseFrames(60, 0.0005), .. VoiceFrames(3), .. ConstantNoiseFrames(13, 0.0005)];
        for (int f = 0; f < stream.Length / Utterances.Frame; f++)
        {
            clock = (f + 1) * 32;
            var span = stream.AsSpan(f * Utterances.Frame, Utterances.Frame);
            uFixed.Feed(span, clock);
            uAdapt.Feed(span, clock);
        }

        long expectedLastSound = 63 * 32;
        Assert.Single(fixedOut);
        Assert.Single(adaptOut);
        Assert.Equal(expectedLastSound, fixedOut[0].Clip.LastSound);
        Assert.Equal(expectedLastSound, adaptOut[0].Clip.LastSound);
        Assert.Equal(expectedLastSound + 13 * 32, adaptOut[0].EmitAt);
        Assert.Equal(60, adaptOut[0].Clip.Boundary.TailMs);
        Assert.Equal(356, adaptOut[0].Clip.Boundary.TrimMs);
        Assert.Equal(PauseMode.Guarded, adaptOut[0].Clip.Boundary.Pause!.Value.Mode);
        Assert.Equal(fixedOut[0].Clip.Wav, adaptOut[0].Clip.Wav);

        // 长时间持续边缘分数（0.42）也不会锁死状态机，严格按满 13 帧结束。
        var sustainedEdge = new float[60 + 3 + 13];
        Array.Fill(sustainedEdge, 0.05f);
        sustainedEdge[60] = sustainedEdge[61] = sustainedEdge[62] = 0.92f;
        for (int i = 63; i < sustainedEdge.Length; i++) sustainedEdge[i] = 0.42f;
        List<Clip> edgeClips = [];
        var uEdge = new Utterances(new ScriptedDetector(sustainedEdge), edgeClips.Add,
            pauseAdvisor: new NoiseAdaptiveAdvisor(NoiseConfig("Noise_10to13", minFrames: 10)));
        uEdge.Gate(true);
        for (int f = 0; f < stream.Length / Utterances.Frame; f++)
            uEdge.Feed(stream.AsSpan(f * Utterances.Frame, Utterances.Frame), (f + 1) * 32);
        var clip = Assert.Single(edgeClips);
        Assert.Equal(expectedLastSound, clip.LastSound);
        Assert.Equal(60, clip.Boundary.TailMs);
    }

    [Fact]
    public void Synthetic_PostSpeechGuardStrictlySkipsFirstTwoNegativeFrames()
    {
        // 验证修复草稿的 >= 越界缺陷：句尾第 1、2 阴性帧（silent == 1*Frame, 2*Frame）不得进入底噪估测，
        // 直到第 3 阴性帧（silent == 3*Frame > 2*Frame）才计入 ObservedNonVoiceFrames。
        var advisor = new NoiseAdaptiveAdvisor(NoiseConfig("Noise_10to13", minFrames: 10));
        var u = new Utterances(new MarkerDetector(), _ => { }, pauseAdvisor: advisor);
        u.Gate(true);

        short[] voice = VoiceFrames(3);
        short[] neg = ConstantNoiseFrames(3, 0.001, seed: 77);
        u.Feed(voice, 96);
        Assert.Equal(0, advisor.ObservedNonVoiceFrames);

        // 第 1 个句尾阴性帧（silent = 512）
        u.Feed(neg.AsSpan(0, Utterances.Frame), 128);
        Assert.Equal(0, advisor.ObservedNonVoiceFrames);

        // 第 2 个句尾阴性帧（silent = 1024 == 2 * Frame），仍必须跳过！
        u.Feed(neg.AsSpan(Utterances.Frame, Utterances.Frame), 160);
        Assert.Equal(0, advisor.ObservedNonVoiceFrames);

        // 第 3 个句尾阴性帧（silent = 1536 > 2 * Frame），开始计入！
        u.Feed(neg.AsSpan(2 * Utterances.Frame, Utterances.Frame), 192);
        Assert.Equal(1, advisor.ObservedNonVoiceFrames);
    }

    [Fact]
    public void Synthetic_FirstBurstFrameVetoesImmediateEarlyCutAndTwoFramesRaiseTo13()
    {
        // 安静预热 60 帧后说话 3 帧，随后 9 帧安静 + 第 10 帧突发强噪（恰逢 10 帧提前门槛！）
        // 必须由首帧突发噪立刻暂缓当帧提前，避免误提交；随后第 11 帧复声保持为 1 段！
        var cfg = NoiseConfig("Noise_10to13", minFrames: 10);
        List<Clip> clips = [];
        var advisor = new NoiseAdaptiveAdvisor(cfg);
        var u = new Utterances(new MarkerDetector(), clips.Add, pauseAdvisor: advisor);
        u.Gate(true);

        short[] stream = [
            .. ConstantNoiseFrames(60, 0.0005, seed: 41),
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(9, 0.0005, seed: 42),
            .. ConstantNoiseFrames(1, 0.0600, seed: 43), // 第 10 帧首帧高噪，必须拦住当帧提前！
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(14, 0.0005, seed: 44)
        ];

        for (int f = 0; f < stream.Length / Utterances.Frame; f++)
            u.Feed(stream.AsSpan(f * Utterances.Frame, Utterances.Frame), (f + 1) * 32);

        Assert.Single(clips);

        // 连续 2 帧强噪直接拉升状态机至 13 帧保护（句中 11 帧强噪保持 1 段）
        List<Clip> burstClips = [];
        var burstAdvisor = new NoiseAdaptiveAdvisor(cfg);
        var uBurst = new Utterances(new MarkerDetector(), burstClips.Add, pauseAdvisor: burstAdvisor);
        uBurst.Gate(true);
        short[] burstStream = [
            .. ConstantNoiseFrames(60, 0.0005, seed: 45),
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(11, 0.0600, seed: 46),
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(14, 0.0600, seed: 47)
        ];
        for (int f = 0; f < burstStream.Length / Utterances.Frame; f++)
            uBurst.Feed(burstStream.AsSpan(f * Utterances.Frame, Utterances.Frame), (f + 1) * 32);

        var single = Assert.Single(burstClips);
        Assert.Equal(416, single.Boundary.Pause!.Value.PauseMs);
        Assert.Equal(PauseMode.Burst, single.Boundary.Pause!.Value.Mode);
    }

    [Fact]
    public void Synthetic_PacketStarvationAndContinuingStayFixedAt13FramesAndLimitClearsEligibility()
    {
        // 1) 停包（NoPackets）即使注入 10 帧顾问，仍严格遵守固定 13 帧 + 40ms 容差（解耦！）
        {
            List<Clip> fixedClips = [], adaptClips = [];
            var uFixed = new Utterances(new MarkerDetector(), fixedClips.Add);
            var advisor = new NoiseAdaptiveAdvisor(NoiseConfig("Noise_10to13", minFrames: 10));
            var uAdapt = new Utterances(new MarkerDetector(), adaptClips.Add, pauseAdvisor: advisor);
            uFixed.Gate(true);
            uAdapt.Gate(true);

            long pos = 0;
            void FeedPackets(short[] data)
            {
                for (int off = 0; off < data.Length; off += 128)
                {
                    int n = Math.Min(128, data.Length - off);
                    var slice = data.AsSpan(off, n);
                    long arrived = (pos + n) / 16;
                    uFixed.FeedPacket(slice, arrived, 100 + pos * 3, 1_000_000 + pos * 625);
                    uAdapt.FeedPacket(slice, arrived, 100 + pos * 3, 1_000_000 + pos * 625);
                    pos += n;
                }
            }

            FeedPackets(ConstantNoiseFrames(60, 0.0005, seed: 51));
            FeedPackets(VoiceFrames(3));
            long speechEnd = pos / 16;
            FeedPackets(ConstantNoiseFrames(4, 0.0005, seed: 52));

            long fixedDeadline = speechEnd + Utterances.PauseMs + Utterances.DeliveryGraceMs;
            // 在 10 帧位置轮询，两者均不得提前切段！
            uAdapt.PollAt(speechEnd + 10 * 32 + Utterances.DeliveryGraceMs);
            uFixed.PollAt(speechEnd + 10 * 32 + Utterances.DeliveryGraceMs);
            Assert.Empty(adaptClips);
            Assert.Empty(fixedClips);

            uAdapt.PollAt(fixedDeadline - 1);
            Assert.Empty(adaptClips);
            uAdapt.PollAt(fixedDeadline);
            uFixed.PollAt(fixedDeadline);

            Assert.Single(fixedClips);
            Assert.Single(adaptClips);
            Assert.Equal(SegmentEnd.NoPackets, adaptClips[0].Boundary.End);
            Assert.Equal(GapSource.Poll, adaptClips[0].Boundary.Pause!.Value.Gap);
            Assert.Equal(416, adaptClips[0].Boundary.Pause!.Value.PauseMs);
            Assert.Equal(fixedClips[0].Wav, adaptClips[0].Wav);
        }

        // 2) 硬切后 continuing 续接态保持固定 13 帧，且单帧阳性复声仍生效
        {
            List<Clip> clips = [];
            var advisor = new FixedThresholdAdvisor(10);
            var u = new Utterances(new MarkerDetector(), clips.Add, pauseAdvisor: advisor);
            u.Gate(true);
            u.Feed(VoiceFrames(187), 5984); // 触发硬上限切分进入 continuing
            Assert.Single(clips);
            Assert.Null(clips[0].Boundary.Pause); // Limit 不输出 pause 快照
            // 送 12 帧静音：若 continuing 被误提前到 10 帧会清空 continuing 导致单帧阳性无法续接
            u.Feed(ConstantNoiseFrames(12, 0.0005, seed: 53), 5984 + 12 * 32);
            // 再送 1 帧阳性：continuing 仍在，单帧阳性即刻续接成功！
            u.Feed(VoiceFrames(1), 5984 + 13 * 32);
            u.Gate(false);
            Assert.Equal(2, clips.Count);
        }

        // 3) 上限回切调用 OnLimitSplit()，禁止将上段提前资格传给保留后缀（后缀若立即进入静音须等满 13 帧）
        {
            List<Clip> clips = [];
            var advisor = new FixedThresholdAdvisor(10);
            var u = new Utterances(new MarkerDetector(), clips.Add, pauseAdvisor: advisor);
            u.Gate(true);
            // 166 帧阳性 + 5 帧静音 + 16 帧阳性 = 187 帧(5984ms)，触发回切并保留 16 帧后缀
            short[] prefix = [.. VoiceFrames(166), .. ConstantNoiseFrames(5, 0.0005, seed: 54), .. VoiceFrames(16)];
            u.Feed(prefix, prefix.Length / 16);
            Assert.Single(clips);
            Assert.Equal(SegmentEnd.Limit, clips[0].Boundary.End);
            // 紧接着 10 帧静音：因 OnLimitSplit 清除了上段资格，后缀在未出现新阳性前不得按 10 帧提前！
            u.Feed(ConstantNoiseFrames(10, 0.0005, seed: 55), prefix.Length / 16 + 10 * 32);
            Assert.Single(clips);
            // 补足到 13 帧静音才正常交出第 2 段
            u.Feed(ConstantNoiseFrames(3, 0.0005, seed: 56), prefix.Length / 16 + 13 * 32);
            Assert.Equal(2, clips.Count);
            Assert.Equal(416, clips[1].Boundary.Pause!.Value.PauseMs);
            Assert.Equal(PauseMode.Guarded, clips[1].Boundary.Pause!.Value.Mode);
        }
    }

    [Fact]
    public void Synthetic_ShadowModePreservesFixedOutputBitForBitAndCountsEvents()
    {
        List<Clip> fixedClips = [], shadowClips = [];
        var mFixed = new MarkerDetector();
        var mShadow = new MarkerDetector();
        var inner = new NoiseAdaptiveAdvisor(NoiseConfig("Noise_10to13", minFrames: 10, resetOnReset: false));
        var shadow = new ShadowPauseAdvisor(inner);

        var uFixed = new Utterances(mFixed, fixedClips.Add);
        var uShadow = new Utterances(mShadow, shadowClips.Add, pauseAdvisor: shadow);
        uFixed.Gate(true);
        uShadow.Gate(true);

        // 预热 60 帧 -> 句1（内含 11 帧停顿后会复声：影子应记 1 次 ResumedBeforeDeadline）
        // -> 14 帧静音结句（影子应记 1 次 ConfirmedAtDeadline，潜在省 3 帧 = 1536 样本）
        // -> 句2 仅 11 帧静音后直接 Discard（影子应记 1 次 EndedByLimitOrReset）
        short[] stream = [
            .. ConstantNoiseFrames(60, 0.0005, seed: 61),
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(11, 0.0005, seed: 62),
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(14, 0.0005, seed: 63),
            .. VoiceFrames(3),
            .. ConstantNoiseFrames(11, 0.0005, seed: 64)
        ];

        for (int f = 0; f < stream.Length / Utterances.Frame; f++)
        {
            long t = (f + 1) * 32;
            var span = stream.AsSpan(f * Utterances.Frame, Utterances.Frame);
            uFixed.Feed(span, t);
            uShadow.Feed(span, t);
        }
        uFixed.Discard();
        uShadow.Discard();

        Assert.Equal(fixedClips.Count, shadowClips.Count);
        Assert.Single(fixedClips);
        Assert.Equal(fixedClips[0].Start, shadowClips[0].Start);
        Assert.Equal(fixedClips[0].LastSound, shadowClips[0].LastSound);
        Assert.Equal(fixedClips[0].Boundary.End, shadowClips[0].Boundary.End);
        Assert.Equal(fixedClips[0].Wav, shadowClips[0].Wav);
        Assert.Equal(mFixed.Calls, mShadow.Calls);
        Assert.Equal(mFixed.Resets, mShadow.Resets);

        // 影子快照中生效预算必须是 Fixed 416ms，影子建议分列为 320ms Quiet
        var snap = shadowClips[0].Boundary.Pause!.Value;
        Assert.Equal(416, snap.PauseMs);
        Assert.Equal(PauseMode.Fixed, snap.Mode);
        Assert.Equal(320, snap.ShadowMs);
        Assert.Equal(PauseMode.Quiet, snap.ShadowMode);

        Assert.Equal(3, shadow.CandidateTriggers);
        Assert.Equal(1, shadow.ResumedBeforeDeadline);
        Assert.Equal(1, shadow.ConfirmedAtDeadline);
        Assert.Equal(1, shadow.EndedByLimitOrReset);
        Assert.Equal(shadow.CandidateTriggers,
            shadow.ResumedBeforeDeadline + shadow.ConfirmedAtDeadline + shadow.EndedByLimitOrReset);
        Assert.Equal(3 * Utterances.Frame, shadow.PotentialSavedSamples);
    }

    [Fact]
    public void Synthetic_DictationReleaseIgnoresInjectedAdvisor()
    {
        List<Clip> clips = [];
        var advisor = new NoiseAdaptiveAdvisor(NoiseConfig("Noise_10to13", minFrames: 10));
        var mic = new Utterances(new MarkerDetector(), clips.Add, onRelease: true, pauseAdvisor: advisor);
        mic.Gate(true);
        mic.Feed(ConstantNoiseFrames(60, 0.0005, seed: 71), 1920);
        mic.Feed(VoiceFrames(4), 2048);
        mic.Feed(ConstantNoiseFrames(30, 0.0005, seed: 72), 3008);
        mic.Feed(VoiceFrames(4), 3136);
        mic.CheckPause(5000);
        Assert.Empty(clips);
        mic.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(SegmentEnd.Released, clip.Boundary.End);
        Assert.Null(clip.Boundary.Pause);
        Assert.Equal(0, advisor.TotalFrames);
    }

    [Fact]
    public void Synthetic_OfflinePreLimitEarlySplitFourBranchesDocumentBehavior()
    {
        // 复现设计文档 5.3 节 4 路分支：166 帧阳性 + 10 帧阴性 + 2 帧阳性（累计 5696ms，剩余 288ms <= 320ms 候选）
        // 在纯测试侧用与 Speech.cs 相同的回切公式验证 4 路行为（不修改生产 Utterances），
        // 证明停包与 Discard 分支会改变提交语义，故仅保留离线研究。
        static short[] SolidVoice(int frames) => Enumerable.Repeat((short)2100, frames * Utterances.Frame).ToArray();
        const int tailSamples = 60 * 16;
        const int preRollSamples = 10 * Utterances.Frame;
        const int maxSamples = 6000 * 16 / Utterances.Frame * Utterances.Frame; // 5984 ms

        static List<Clip> RunWithOptionalEarlySplit(bool enableEarlySplit, Action<Action<short[], long>, Action<long>, Action> driveTail)
        {
            List<Clip> clips = [];
            if (!enableEarlySplit)
            {
                var u = new Utterances(new MarkerDetector(), clips.Add);
                u.Gate(true);
                short[] p = [.. SolidVoice(166), .. ConstantNoiseFrames(10, 0, seed: 81), .. SolidVoice(2)];
                for (int f = 0; f < 178; f++) u.Feed(p.AsSpan(f * Utterances.Frame, Utterances.Frame), (f + 1) * 32);
                driveTail((s, end) => u.Feed(s, end), u.CheckPause, u.Discard);
                return clips;
            }

            // 纯测试侧离线模拟：在完整阳性帧后若 0 < R <= Split.Silence 提前执行同款回切逻辑，不重算检测器。
            var speech = new short[maxSamples];
            int length = 0, silent = 0, preRoll = 0;
            long start = 0, last = 0, received = 0;
            (int Position, int Silence, long LastSound, long Resume) split = default;
            var detector = new MarkerDetector();

            void Emit(int samples, int quiet, long lastSound, SegmentEnd reason)
            {
                if (samples == 0) return;
                int trimmed = Math.Max(0, quiet - tailSamples);
                var pcm = speech.AsSpan(0, samples - trimmed);
                if (!pcm.ContainsAnyExcept((short)0)) return;
                clips.Add(new(start, lastSound, Clip.EncodeWave(pcm))
                {
                    Boundary = new(reason, preRoll / 16, (quiet - trimmed) / 16, trimmed / 16)
                });
            }

            void DoSplit()
            {
                var s = split;
                split = default;
                int leading = Math.Min(preRollSamples, s.Silence - tailSamples);
                int cut = s.Position - leading;
                Emit(cut, s.Silence - leading, s.LastSound, SegmentEnd.Limit);
                length -= cut;
                speech.AsSpan(cut, length).CopyTo(speech);
                speech.AsSpan(length, cut).Clear();
                start = s.Resume - leading / 16;
                preRoll = leading;
            }

            void Feed(short[] samples, long endMs)
            {
                int frames = samples.Length / Utterances.Frame;
                long baseEnd = endMs - frames * 32;
                for (int f = 0; f < frames; f++)
                {
                    var span = samples.AsSpan(f * Utterances.Frame, Utterances.Frame);
                    long frameEnd = baseEnd + (f + 1) * 32;
                    received = frameEnd;
                    bool voiced = detector.Probability(span) >= 0.5f;
                    if (voiced && length >= maxSamples - 1000 * 16 && silent >= 4 * Utterances.Frame && silent >= split.Silence)
                        split = (length, silent, last, frameEnd - 32);
                    span.CopyTo(speech.AsSpan(length));
                    length += Utterances.Frame;
                    if (voiced) { silent = 0; last = frameEnd; }
                    else silent += Utterances.Frame;

                    if (silent >= Utterances.PauseMs * 16)
                    {
                        Emit(length, silent, last, SegmentEnd.Silence);
                        length = silent = preRoll = 0;
                        split = default;
                    }
                    else if (length >= maxSamples)
                    {
                        DoSplit();
                    }
                    else if (voiced && split.Position > 0 && maxSamples - length is > 0 and <= 6144
                        && maxSamples - length <= split.Silence)
                    {
                        DoSplit();
                    }
                }
            }

            void CheckPause(long now)
            {
                if (length > 0 && now - received >= Utterances.PauseMs - silent / 16)
                {
                    Emit(length, silent, last, SegmentEnd.NoPackets);
                    length = silent = preRoll = 0;
                    split = default;
                }
            }

            void Discard() { length = silent = preRoll = 0; split = default; }

            short[] prefix = [.. SolidVoice(166), .. ConstantNoiseFrames(10, 0, seed: 81), .. SolidVoice(2)];
            Feed(prefix, 178 * 32);
            // 验证已在 5696ms 提前交出首段（5372ms），而固定组尚未交付
            Assert.Single(clips);
            Assert.Equal(5372, clips[0].DurationMs);
            driveTail(Feed, CheckPause, Discard);
            return clips;
        }

        const int prefixEndMs = 178 * 32; // 5696 ms

        // 分支 1：再说 19 帧后静音 13 帧 -> 两组两段 WAV 逐字节完全一致
        {
            void Tail(Action<short[], long> feed, Action<long> _, Action __)
            {
                feed(SolidVoice(19), prefixEndMs + 19 * 32);
                feed(ConstantNoiseFrames(13, 0, seed: 83), prefixEndMs + 32 * 32);
            }
            var f = RunWithOptionalEarlySplit(false, Tail);
            var e = RunWithOptionalEarlySplit(true, Tail);
            Assert.Equal(2, f.Count);
            Assert.Equal(2, e.Count);
            Assert.Equal(f[0].Wav, e[0].Wav);
            Assert.Equal(f[1].Wav, e[1].Wav);
        }

        // 分支 2：立即送 13 帧静音 -> 两组两段 WAV 逐字节完全一致
        {
            void Tail(Action<short[], long> feed, Action<long> _, Action __) =>
                feed(ConstantNoiseFrames(13, 0, seed: 84), prefixEndMs + 13 * 32);
            var f = RunWithOptionalEarlySplit(false, Tail);
            var e = RunWithOptionalEarlySplit(true, Tail);
            Assert.Equal(2, f.Count);
            Assert.Equal(2, e.Count);
            Assert.Equal(f[0].Wav, e[0].Wav);
            Assert.Equal(f[1].Wav, e[1].Wav);
        }

        // 分支 3：不再送包，CheckPause(6112) -> 固定 1 段 5696ms，提前回切拆成 2 段（5372ms + 324ms）
        {
            void Tail(Action<short[], long> _, Action<long> checkPause, Action __) => checkPause(6112);
            var f = RunWithOptionalEarlySplit(false, Tail);
            var e = RunWithOptionalEarlySplit(true, Tail);
            Assert.Single(f);
            Assert.Equal(5696, f[0].DurationMs);
            Assert.Equal(2, e.Count);
            Assert.Equal(5372, e[0].DurationMs);
            Assert.Equal(324, e[1].DurationMs);
        }

        // 分支 4：立即 Discard -> 固定 0 段，提前回切已交出首段无法撤回
        {
            void Tail(Action<short[], long> _, Action<long> __, Action discard) => discard();
            var f = RunWithOptionalEarlySplit(false, Tail);
            var e = RunWithOptionalEarlySplit(true, Tail);
            Assert.Empty(f);
            Assert.Single(e);
        }
    }

    [Fact]
    public async Task Downstream_SimulatedLoadVerifiesSchedulerStatsOverflowAndOutOfOrderDelivery()
    {
        // 模拟下游服务负载（设计文档 8.2 节）：4 个执行槽位、慢响应诱发后发先回与排队超时，
        // 核对 session.source、session.scheduler、session.timing 与最终显示结果。
        var folder = Directory.CreateTempSubdirectory("WayuDownstreamStress-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = false };
            var log = writer.NewSession();
            int asrCount = 0, mtCount = 0;
            using var http = new HttpClient(new DelayedFakeHandler(async (req, _, ct) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("sentence_recognition"))
                {
                    int n = Interlocked.Increment(ref asrCount);
                    // 前 4 个占位慢响应（第 1 条比第 2 条更慢以制造后发先回），后到达的第 5 条在 2000ms 内等待
                    int delay = n == 1 ? 180 : n <= 4 ? 80 : 30;
                    await Task.Delay(delay, ct);
                    return JsonResp(new { output = new { text = $"two A callout {n}" }, status = "completed" });
                }
                int m = Interlocked.Increment(ref mtCount);
                await Task.Delay(20, ct);
                return JsonResp(new { choices = new[] { new { message = new { content = $"A点两个 {m}" } } } });
            }));

            List<Message> shown = [];
            var tx = new Translator(new ModelServices("demo", client: http), m => { lock (shown) shown.Add(m); }, _ => { }, default)
            {
                Log = log,
                Plan = new(new Options { TeamVoiceChineseFilter = false })
            };

            byte[] wav = Clip.EncodeWave(VoiceFrames(4));
            var tasks = Enumerable.Range(1, 6)
                .Select(i => tx.VoiceAsync(new Clip(i * 100, i * 100 + 128, wav) { Segment = i }))
                .ToArray();
            await Task.WhenAll(tasks);

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tx.Diagnostics!.Finish(log, () =>
            {
                log.Info("session.scheduler", tx.SchedulerSummary);
                done.TrySetResult();
            });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(6, shown.Count);
            Assert.Contains(shown, m => m.Original == "two A callout 2");
            Assert.Contains(shown, m => m.Original == "two A callout 1");
            var entries = writer.Recent();
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
            var sourceLog = Assert.Single(entries, e => e.Code == "session.source" && e.Matches("source=Voice"));
            Assert.True(sourceLog.Matches("messages=6") && sourceLog.Matches("asr=6") && sourceLog.Matches("ready=6"));
            var schedLog = Assert.Single(entries, e => e.Code == "session.scheduler");
            Assert.True(schedLog.Matches("modelPeak=4"));
            Assert.Contains(entries, e => e.Code == "session.timing" && e.Matches("source=Voice") && e.Matches("stage=prepare"));
            Assert.Contains(entries, e => e.Code == "session.timing" && e.Matches("source=Voice") && e.Matches("stage=asr"));
        }
        finally
        {
            foreach (var f in folder.GetFiles("wayu*.log")) f.Delete();
            folder.Delete();
        }
    }

    sealed class DelayedFakeHandler(Func<HttpRequestMessage, JsonElement, CancellationToken, Task<HttpResponseMessage>> run) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            using var data = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(token));
            return await run(req, data.RootElement, token);
        }
    }

    static HttpResponseMessage JsonResp(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };

    // =========================================================================
    // Part 2：修正判据后的真实 Silero VAD 6.3 基准、负对照与单因素消融
    // =========================================================================

    sealed record ExpectedUtterance(int RefStartMs, int RefEndMs, int AcousticStartMs);

    sealed record ExperimentCase(
        string Scenario,
        string Id,
        short[] Audio,
        IReadOnlyList<ExpectedUtterance> Expected,
        bool SimulateStarvation = false,
        int StarvationAfterMs = 0,
        bool ExpectLimitSplit = false);

    sealed record EmittedClip(Clip Clip, long EmitAtMs, int EffectivePauseMs, PauseMode EffectiveMode);

    sealed record CaseEvaluation(
        string Scenario,
        string CaseId,
        int ExpectedCount,
        int EmittedCount,
        int OverSplits,
        int Merged,
        int Missed,
        int StartTruncated,
        int EndTruncated,
        int Duplicates,
        int FalseTriggers,
        int ExceedsMaxDuration,
        IReadOnlyList<long?> LatenciesMs,
        IReadOnlyList<long?> LastSoundsMs,
        string? FailureNote)
    {
        public bool IsClean => OverSplits == 0 && Merged == 0 && Missed == 0
            && StartTruncated == 0 && EndTruncated == 0 && Duplicates == 0
            && FalseTriggers == 0 && ExceedsMaxDuration == 0;
    }

    static List<EmittedClip> ReplayStream(
        SileroModel model,
        ExperimentCase testCase,
        Func<ITeamPauseAdvisor?> createAdvisor,
        out ITeamPauseAdvisor? advisor)
    {
        advisor = createAdvisor();
        List<EmittedClip> emitted = [];
        long currentTimeMs = 0;

        var detector = model.CreateDetector();
        var utterances = new Utterances(detector, clip =>
        {
            var snap = clip.Boundary.Pause;
            emitted.Add(new(clip, currentTimeMs,
                snap?.PauseMs ?? Utterances.PauseMs,
                snap?.Mode ?? PauseMode.Fixed));
        }, onRelease: false, pauseAdvisor: advisor);

        utterances.Gate(true);

        const int packetSamples = 160; // 10ms 模拟分包
        int feedSamples = testCase.SimulateStarvation
            ? Math.Min(testCase.Audio.Length, testCase.StarvationAfterMs * 16)
            : testCase.Audio.Length;

        long sampleCursor = 0;
        for (int off = 0; off < feedSamples; off += packetSamples)
        {
            int n = Math.Min(packetSamples, feedSamples - off);
            sampleCursor += n;
            currentTimeMs = sampleCursor / 16;
            long devicePos = 100 + (sampleCursor - n) * 3;
            long qpc = 1_000_000 + (sampleCursor - n) * 625;
            utterances.FeedPacket(testCase.Audio.AsSpan(off, n), currentTimeMs, devicePos, qpc);
        }

        long pollSpan = testCase.SimulateStarvation ? 1000 : 600;
        long endPoll = currentTimeMs + pollSpan;
        while (currentTimeMs < endPoll)
        {
            currentTimeMs += 40;
            utterances.PollAt(currentTimeMs);
        }

        return emitted;
    }

    static CaseEvaluation EvaluateCase(ExperimentCase testCase, IReadOnlyList<EmittedClip> emitted)
    {
        int expectedCount = testCase.Expected.Count;
        int falseTriggers = 0, overSplits = 0, merged = 0, missed = 0;
        int startTrunc = 0, endTrunc = 0, duplicates = 0, exceedsMax = 0;
        List<string> notes = [];

        // 显式检查每段 WAV 时长上限（修复原草稿只写备注未入 IsClean 的缺陷）
        foreach (var e in emitted)
        {
            if (e.Clip.DurationMs > 5984)
            {
                exceedsMax++;
                notes.Add($"clip_exceeds_5984ms({e.Clip.DurationMs}ms)");
            }
        }

        if (expectedCount == 0)
        {
            falseTriggers = emitted.Count;
            if (falseTriggers > 0)
                notes.Add($"false_triggers={falseTriggers} dur=[{string.Join(",", emitted.Select(e => e.Clip.DurationMs))}]");
            return new(testCase.Scenario, testCase.Id, 0, emitted.Count, 0, 0, 0, 0, 0, 0, falseTriggers, exceedsMax,
                [], [], notes.Count == 0 ? null : string.Join("; ", notes));
        }

        // 精确检查相邻段实际 WAV 覆盖区间重叠（含 60ms 保留尾音区，不仅比较 LastSound）
        for (int i = 1; i < emitted.Count; i++)
        {
            long prevWavEnd = emitted[i - 1].Clip.Start + emitted[i - 1].Clip.DurationMs;
            if (emitted[i].Clip.Start < prevWavEnd)
            {
                duplicates++;
                notes.Add($"overlap clip{i} start={emitted[i].Clip.Start} < prevEnd={prevWavEnd}");
            }
        }

        if (testCase.ExpectLimitSplit)
        {
            var exp = testCase.Expected[0];
            if (emitted.Count < 2)
            {
                missed++;
                notes.Add($"expected_limit_split_got_{emitted.Count}");
            }
            else
            {
                if (emitted[0].Clip.Boundary.End != SegmentEnd.Limit) overSplits++;
                if (emitted[0].Clip.Start > exp.RefStartMs + 32) startTrunc++;
                if (emitted[^1].Clip.LastSound < exp.RefEndMs - 64) endTrunc++;
            }
            var lat = emitted.Count >= 2 && overSplits == 0 && startTrunc == 0 && endTrunc == 0 && duplicates == 0 && exceedsMax == 0
                ? new long?[] { emitted[^1].EmitAtMs - exp.RefEndMs }
                : new long?[] { null };
            var lastS = emitted.Count >= 2 ? new long?[] { emitted[^1].Clip.LastSound } : new long?[] { null };
            return new(testCase.Scenario, testCase.Id, 1, emitted.Count,
                overSplits, 0, missed, startTrunc, endTrunc, duplicates, 0, exceedsMax,
                lat, lastS, notes.Count == 0 ? null : string.Join("; ", notes));
        }

        var clipsPerExpected = Enumerable.Range(0, expectedCount).Select(_ => new List<EmittedClip>()).ToList();
        var expectedPerClip = Enumerable.Range(0, emitted.Count).Select(_ => new List<int>()).ToList();

        for (int ci = 0; ci < emitted.Count; ci++)
        {
            var c = emitted[ci].Clip;
            long cStart = c.Start;
            long cEnd = Math.Max(c.LastSound, c.Start + c.DurationMs);
            for (int ei = 0; ei < expectedCount; ei++)
            {
                var exp = testCase.Expected[ei];
                long overlap = Math.Min(cEnd, exp.RefEndMs) - Math.Max(cStart, exp.RefStartMs);
                if (overlap >= 64)
                {
                    clipsPerExpected[ei].Add(emitted[ci]);
                    expectedPerClip[ci].Add(ei);
                }
            }
            if (expectedPerClip[ci].Count == 0)
            {
                falseTriggers++;
                notes.Add($"spurious_clip[{cStart}..{cEnd}](dur={c.DurationMs}ms)");
            }
            else if (expectedPerClip[ci].Count > 1)
            {
                merged++;
                notes.Add($"merged_clip[{cStart}..{cEnd}] covers exp=[{string.Join(",", expectedPerClip[ci])}]");
            }
        }

        var latencies = new long?[expectedCount];
        var lastSounds = new long?[expectedCount];
        for (int ei = 0; ei < expectedCount; ei++)
        {
            var exp = testCase.Expected[ei];
            var matched = clipsPerExpected[ei];
            if (matched.Count == 0)
            {
                missed++;
                notes.Add($"missed_exp{ei}[{exp.RefStartMs}..{exp.RefEndMs}]");
                continue;
            }
            if (matched.Count > 1)
            {
                overSplits++;
                notes.Add($"oversplit_exp{ei}[{exp.RefStartMs}..{exp.RefEndMs}] into {matched.Count} clips");
                continue;
            }

            var single = matched[0];
            bool isMerged = expectedPerClip[emitted.ToList().IndexOf(single)].Count > 1;
            if (isMerged) continue;

            bool startCut = single.Clip.Start > exp.RefStartMs + 32;
            bool endCut = single.Clip.LastSound < exp.RefEndMs - 64;
            if (startCut) { startTrunc++; notes.Add($"start_trunc_exp{ei}"); }
            if (endCut) { endTrunc++; notes.Add($"end_trunc_exp{ei}"); }
            if (!startCut && !endCut && exceedsMax == 0 && duplicates == 0)
            {
                latencies[ei] = single.EmitAtMs - exp.RefEndMs;
                lastSounds[ei] = single.Clip.LastSound;
            }
        }

        return new(testCase.Scenario, testCase.Id, expectedCount, emitted.Count,
            overSplits, merged, missed, startTrunc, endTrunc, duplicates, falseTriggers, exceedsMax,
            latencies, lastSounds, notes.Count == 0 ? null : string.Join("; ", notes));
    }

    static double Percentile(List<long> sorted, double p)
    {
        if (sorted.Count == 0) return double.NaN;
        double idx = (sorted.Count - 1) * p;
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    static List<ExperimentCase> BuildStandardBenchmark(SileroModel model)
    {
        short[] testEn = LoadEmbeddedPcm("Wayu.TestEn.wav");
        short[] testJa = LoadEmbeddedPcm("Wayu.TestJa.wav");
        var enBounds = MeasureCleanSpeechBounds(model, testEn);
        var jaBounds = MeasureCleanSpeechBounds(model, testJa);

        short[] enShort1 = ExtractFrameSlice(testEn, 0, 16);
        short[] enShort2 = ExtractFrameSlice(testEn, 22, 29);
        short[] jaShort1 = ExtractFrameSlice(testJa, 6, 13);
        short[] jaShort2 = ExtractFrameSlice(testJa, 14, 21);

        short[] enPartA = ExtractFrameSlice(testEn, 0, 16);
        short[] enPartB = ExtractFrameSlice(testEn, 22, 60);
        short[] jaPartA = ExtractFrameSlice(testJa, 6, 21);
        short[] jaPartB = ExtractFrameSlice(testJa, 26, 44);

        var enShort1B = MeasureCleanSpeechBounds(model, enShort1);
        var enShort2B = MeasureCleanSpeechBounds(model, enShort2);
        var jaShort1B = MeasureCleanSpeechBounds(model, jaShort1);
        var jaShort2B = MeasureCleanSpeechBounds(model, jaShort2);
        var enPartAB = MeasureCleanSpeechBounds(model, enPartA);
        var enPartBB = MeasureCleanSpeechBounds(model, enPartB);
        var jaPartAB = MeasureCleanSpeechBounds(model, jaPartA);
        var jaPartBB = MeasureCleanSpeechBounds(model, jaPartB);

        int[] phases = [2016, 2024, 2032, 2040];
        List<ExperimentCase> cases = [];
        int seed = 3000;

        ExperimentCase SingleCase(string scenario, string id, short[] speech, (int First, int Last) bounds,
            int leadMs, int tailMs, double noiseRms, int localSeed, bool burst = false, bool starvation = false, int starveTailMs = 0)
        {
            int leadN = leadMs * 16, tailN = tailMs * 16;
            var clean = new short[leadN + speech.Length + tailN];
            speech.CopyTo(clean, leadN);
            short[] bg = burst ? BurstNoise(clean.Length, noiseRms, localSeed) : GaussianNoise(clean.Length, noiseRms, localSeed);
            var mixed = noiseRms > 0 ? Mix(clean, bg) : clean;
            var exp = new ExpectedUtterance(leadMs + bounds.First, leadMs + bounds.Last, leadMs);
            return new(scenario, id, mixed, [exp], starvation, leadMs + bounds.Last + starveTailMs);
        }

        // 1a/1b 安静已预热与冷启动
        foreach (var (lang, wav, b) in new[] { ("En", testEn, enBounds), ("Ja", testJa, jaBounds) })
        {
            foreach (double rms in new[] { 0.0, 0.0015 })
                foreach (int leadMs in phases)
                    cases.Add(SingleCase("1a_安静_已预热", $"{lang}_q{rms:F4}_ph{leadMs % 32}_s{seed}", wav, b,
                        leadMs, 1200, rms, seed++));
            cases.Add(SingleCase("1b_安静_冷启动", $"{lang}_cold0_s{seed}", wav, b, 160, 1200, 0.0, seed++));
            cases.Add(SingleCase("1b_安静_冷启动", $"{lang}_cold15_s{seed}", wav, b, 168, 1200, 0.0015, seed++));
        }

        // 2 极短报点
        foreach (var (tag, wav, b) in new[] {
            ("EnShort544", enShort1, enShort1B), ("EnShort256", enShort2, enShort2B),
            ("JaShort256a", jaShort1, jaShort1B), ("JaShort256b", jaShort2, jaShort2B)
        })
        {
            foreach (int leadMs in phases)
                cases.Add(SingleCase("2_极短报点", $"{tag}_ph{leadMs % 32}_s{seed}", wav, b,
                    leadMs, 1000, leadMs % 16 == 0 ? 0.0 : 0.0015, seed++));
        }

        // 3 句中停顿梯度（覆盖全 4 相位，含 0 噪声与低底噪）
        foreach (int pauseMs in new[] { 160, 224, 256, 288, 320, 352 })
        {
            string bucket = pauseMs <= 224 ? "3a_句中短停(160-224ms)"
                          : pauseMs == 256 ? "3b_句中停(256ms)"
                          : pauseMs == 288 ? "3c_句中停(288ms)"
                          : "3d_句中长停(320-352ms)";
            foreach (var (lang, partA, bA, partB, bB) in new[] {
                ("En", enPartA, enPartAB, enPartB, enPartBB),
                ("Ja", jaPartA, jaPartAB, jaPartB, jaPartBB)
            })
            {
                foreach (int leadMs in phases)
                {
                    foreach (double rms in new[] { 0.0, 0.0015 })
                    {
                        int leadN = leadMs * 16, pauseN = pauseMs * 16, tailN = 1200 * 16;
                        var clean = new short[leadN + partA.Length + pauseN + partB.Length + tailN];
                        partA.CopyTo(clean, leadN);
                        partB.CopyTo(clean, leadN + partA.Length + pauseN);
                        var mixed = rms > 0 ? Mix(clean, GaussianNoise(clean.Length, rms, seed++)) : clean;
                        int refStart = leadMs + bA.First;
                        int refEnd = leadMs + (partA.Length + pauseN) / 16 + bB.Last;
                        cases.Add(new(bucket, $"{lang}_p{pauseMs}_ph{leadMs % 32}_r{rms:F4}", mixed,
                            [new ExpectedUtterance(refStart, refEnd, leadMs)]));
                    }
                }
            }
        }

        // 4 连续双句（512 / 768 ms）
        foreach (int gapMs in new[] { 512, 768 })
        {
            foreach (double rms in new[] { 0.0, 0.0015, 0.012 })
            {
                int leadMs = 2016;
                int leadN = leadMs * 16, gapN = gapMs * 16, tailN = 1200 * 16;
                var clean = new short[leadN + testEn.Length + gapN + testJa.Length + tailN];
                testEn.CopyTo(clean, leadN);
                int s2 = leadN + testEn.Length + gapN;
                testJa.CopyTo(clean, s2);
                var mixed = rms > 0 ? Mix(clean, GaussianNoise(clean.Length, rms, seed++)) : clean;
                cases.Add(new("4_连续双句", $"EnJa_g{gapMs}_r{rms:F4}", mixed, [
                    new(leadMs + enBounds.First, leadMs + enBounds.Last, leadMs),
                    new(s2 / 16 + jaBounds.First, s2 / 16 + jaBounds.Last, s2 / 16)
                ]));
            }
        }

        // 5 持续底噪 & 6 突发噪声
        foreach (double rms in new[] { 0.008, 0.015, 0.035, 0.060 })
        {
            string bucket = rms <= 0.015 ? "5a_持续轻中噪" : "5b_持续强噪";
            foreach (var (lang, wav, b) in new[] { ("En", testEn, enBounds), ("Ja", testJa, jaBounds) })
                cases.Add(SingleCase(bucket, $"{lang}_steady{rms:F3}_s{seed}", wav, b, 2016, 1200, rms, seed++));
        }
        foreach (double rms in new[] { 0.040, 0.070 })
            foreach (var (lang, wav, b) in new[] { ("En", testEn, enBounds), ("Ja", testJa, jaBounds) })
                cases.Add(SingleCase("6_突发枪声", $"{lang}_burst{rms:F3}_s{seed}", wav, b, 2016, 1200, rms, seed++, burst: true));

        // 7 停包收尾
        foreach (int starveTailMs in new[] { 0, 96, 192 })
            foreach (var (lang, wav, b) in new[] { ("En", testEn, enBounds), ("Ja", testJa, jaBounds) })
                cases.Add(SingleCase("7_停包收尾", $"{lang}_starve{starveTailMs}_s{seed}", wav, b,
                    2016, 1200, 0.001, seed++, starvation: true, starveTailMs: starveTailMs));

        // 8 弱音量首尾音：严格沿用衰减前的同一净音独立边界（设计文档 8.1 第 2 条）
        foreach (double gain in new[] { 0.35, 0.50 })
            foreach (var (lang, wav, b) in new[] { ("En", testEn, enBounds), ("Ja", testJa, jaBounds) })
                cases.Add(SingleCase("8_弱音量(同一独立边界)", $"{lang}_gain{gain:F2}_s{seed}",
                    ScaleAudio(wav, gain), b, 2016, 1200, 0.001, seed++));

        // 9 超长连说（>5984ms 上限切分）
        {
            short[] jaCore = ExtractFrameSlice(testJa, 7, 43);
            short[] enCore = ExtractFrameSlice(testEn, 2, 60);
            short[] longVoice = [.. enCore, .. jaCore, .. enCore, .. jaCore, .. jaCore];
            var lb = MeasureCleanSpeechBounds(model, longVoice);
            int leadMs = 2016;
            int leadN = leadMs * 16, tailN = 1200 * 16;
            var clean = new short[leadN + longVoice.Length + tailN];
            longVoice.CopyTo(clean, leadN);
            cases.Add(new("9_超长连说上限", "long_clean", clean,
                [new ExpectedUtterance(leadMs + lb.First, leadMs + lb.Last, leadMs)], ExpectLimitSplit: true));
        }

        // 10 纯噪声无语音
        foreach (double rms in new[] { 0.0, 0.003, 0.015, 0.035, 0.065 })
            cases.Add(new("10_纯噪声无语音", $"steady_only{rms:F3}", GaussianNoise(6000 * 16, rms, seed++), []));
        foreach (double rms in new[] { 0.020, 0.060 })
            cases.Add(new("10_纯噪声无语音", $"burst_only{rms:F3}", BurstNoise(6000 * 16, rms, seed++), []));

        return cases;
    }

    static (List<CaseEvaluation> Evals, int OverSplits, int Merged, int Missed, int StartTrunc, int EndTrunc, int Duplicates, int FalseTriggers, int ExceedsMax)
        EvaluateSuite(SileroModel model, IReadOnlyList<ExperimentCase> cases, Func<ITeamPauseAdvisor?> createAdvisor)
    {
        var evals = new List<CaseEvaluation>(cases.Count);
        int over = 0, merged = 0, missed = 0, sTrunc = 0, eTrunc = 0, dup = 0, fTrig = 0, exMax = 0;
        foreach (var c in cases)
        {
            var emitted = ReplayStream(model, c, createAdvisor, out _);
            var ev = EvaluateCase(c, emitted);
            evals.Add(ev);
            over += ev.OverSplits; merged += ev.Merged; missed += ev.Missed;
            sTrunc += ev.StartTruncated; eTrunc += ev.EndTruncated;
            dup += ev.Duplicates; fTrig += ev.FalseTriggers; exMax += ev.ExceedsMaxDuration;
        }
        return (evals, over, merged, missed, sTrunc, eTrunc, dup, fTrig, exMax);
    }

    [Fact]
    public void RealSilero_BenchmarkRejectsKnownBadCandidatesAndShadowMatchesFixed()
    {
        using var model = new SileroModel();
        var cases = BuildStandardBenchmark(model);

        // 1. 固定 13 帧基线：严格断言硬红线全部为 0
        var baseline = EvaluateSuite(model, cases, () => null);
        Assert.Equal(0, baseline.OverSplits);
        Assert.Equal(0, baseline.Merged);
        Assert.Equal(0, baseline.Missed);
        Assert.Equal(0, baseline.StartTrunc);
        Assert.Equal(0, baseline.EndTrunc);
        Assert.Equal(0, baseline.Duplicates);
        Assert.Equal(0, baseline.FalseTriggers);
        Assert.Equal(0, baseline.ExceedsMax);

        // 2. 负对照断言：已知不合格激进阈值（7 帧与直接 12 帧）必须被基准检出误切！
        var bad7 = EvaluateSuite(model, cases, () => new FixedThresholdAdvisor(7));
        Assert.True(bad7.OverSplits > 0, "7-frame negative control must be rejected by oversplit assertion.");

        var bad12 = EvaluateSuite(model, cases, () => new FixedThresholdAdvisor(12));
        Assert.True(bad12.OverSplits > 0, "Unprotected 12-frame negative control must be rejected by oversplit assertion.");

        // 3. 零副作用影子对照：在全部真实 Silero 用例上与固定组逐段 WAV、时间戳、边界 100% 一致
        int totalShadowTriggers = 0, totalShadowResumed = 0, totalShadowConfirmed = 0;
        long totalSavedSamples = 0;
        foreach (var c in cases)
        {
            var fClips = ReplayStream(model, c, () => null, out _);
            var sClips = ReplayStream(model, c,
                () => new ShadowPauseAdvisor(new NoiseAdaptiveAdvisor(NoiseConfig("Shadow_10to13", 10))),
                out var adv);
            var shadow = (ShadowPauseAdvisor)adv!;
            Assert.Equal(fClips.Count, sClips.Count);
            for (int i = 0; i < fClips.Count; i++)
            {
                Assert.Equal(fClips[i].Clip.Start, sClips[i].Clip.Start);
                Assert.Equal(fClips[i].Clip.LastSound, sClips[i].Clip.LastSound);
                Assert.Equal(fClips[i].Clip.Boundary.End, sClips[i].Clip.Boundary.End);
                Assert.Equal(fClips[i].Clip.Wav, sClips[i].Clip.Wav);
                Assert.Equal(fClips[i].EmitAtMs, sClips[i].EmitAtMs);
            }
            Assert.Equal(shadow.CandidateTriggers,
                shadow.ResumedBeforeDeadline + shadow.ConfirmedAtDeadline + shadow.EndedByLimitOrReset);
            totalShadowTriggers += shadow.CandidateTriggers;
            totalShadowResumed += shadow.ResumedBeforeDeadline;
            totalShadowConfirmed += shadow.ConfirmedAtDeadline;
            totalSavedSamples += shadow.PotentialSavedSamples;
        }
        output.WriteLine($"影子对照通过全部 {cases.Count} 用例（WAV 100% 一致）: 候选触发={totalShadowTriggers}, 到期前复声={totalShadowResumed}, 确认到期={totalShadowConfirmed}, 潜在省样={totalSavedSamples / 16}ms");
    }

    [Fact]
    public void RealSilero_SingleFactorAblationAndSymmetricPauseReport()
    {
        using var model = new SileroModel();
        var cases = BuildStandardBenchmark(model);
        var baseline = EvaluateSuite(model, cases, () => null);

        var candidates = new (string Label, Func<ITeamPauseAdvisor?> Factory)[]
        {
            ("固定12帧对照", () => new FixedThresholdAdvisor(12)),
            ("固定10帧对照", () => new FixedThresholdAdvisor(10)),
            ("简单安静+弱音否决(12帧)", () => new GuardedQuietAdvisor(minPauseFrames: 12)),
            ("简单安静+弱音否决(10帧)", () => new GuardedQuietAdvisor(minPauseFrames: 10)),
            ("滑窗估噪+弱音否决(12帧,复位清空)", () => new NoiseAdaptiveAdvisor(NoiseConfig("N12_R", 12, resetOnReset: true))),
            ("滑窗估噪+弱音否决(10帧,复位清空)", () => new NoiseAdaptiveAdvisor(NoiseConfig("N10_R", 10, resetOnReset: true))),
            ("滑窗估噪+弱音否决(10帧,跨句保留)", () => new NoiseAdaptiveAdvisor(NoiseConfig("N10_K", 10, resetOnReset: false)))
        };

        output.WriteLine($"=== 单因素消融对照（总用例={cases.Count}, 总期待句={cases.Sum(c => c.Expected.Count)}） ===");
        output.WriteLine($"{"候选",-28} | {"配对",4} | {"误切",4} | {"硬错",4} | {"总体P50(F/C)",12} | {"逐对省时P50/P95",15} | {"提前比",7}");

        foreach (var (label, factory) in candidates)
        {
            var res = EvaluateSuite(model, cases, factory);
            // 硬红线必须为 0（漏段、首截、重复、纯噪声误触、超长段）
            Assert.Equal(0, res.Missed);
            Assert.Equal(0, res.StartTrunc);
            Assert.Equal(0, res.Duplicates);
            Assert.Equal(0, res.FalseTriggers);
            Assert.Equal(0, res.ExceedsMax);

            List<long> fLats = [], cLats = [], pairDiffs = [];
            int improved = 0;
            for (int i = 0; i < cases.Count; i++)
            {
                if (!baseline.Evals[i].IsClean || !res.Evals[i].IsClean) continue;
                for (int u = 0; u < baseline.Evals[i].ExpectedCount; u++)
                {
                    if (baseline.Evals[i].LatenciesMs[u] is long fl && res.Evals[i].LatenciesMs[u] is long cl)
                    {
                        fLats.Add(fl);
                        cLats.Add(cl);
                        long diff = fl - cl;
                        pairDiffs.Add(diff);
                        if (diff > 0) improved++;
                    }
                }
            }
            fLats.Sort(); cLats.Sort(); pairDiffs.Sort();
            int hardErr = res.Missed + res.StartTrunc + res.EndTrunc + res.Duplicates + res.FalseTriggers + res.ExceedsMax;
            string p50Str = fLats.Count > 0 ? $"{Percentile(fLats, 0.5):F0}/{Percentile(cLats, 0.5):F0}" : "-/-";
            string diffStr = pairDiffs.Count > 0 ? $"{Percentile(pairDiffs, 0.5):+0;-0;0}/{Percentile(pairDiffs, 0.95):+0;-0;0}ms" : "-";
            string ratioStr = pairDiffs.Count > 0 ? $"{100.0 * improved / pairDiffs.Count:F1}%" : "-";
            output.WriteLine($"{label,-28} | {pairDiffs.Count,4} | {res.OverSplits,4} | {hardErr,4} | {p50Str,12} | {diffStr,15} | {ratioStr,7}");
        }

        // 同间隔对称“应合(句中停顿) vs 应分(独立两句)”对照（160-448ms）
        short[] testEn = LoadEmbeddedPcm("Wayu.TestEn.wav");
        short[] testJa = LoadEmbeddedPcm("Wayu.TestJa.wav");
        short[] partA = ExtractFrameSlice(testEn, 0, 16);
        short[] partB = ExtractFrameSlice(testEn, 22, 60);
        short[] sepA = ExtractFrameSlice(testEn, 0, 16);
        short[] sepB = ExtractFrameSlice(testJa, 6, 21);
        var bA = MeasureCleanSpeechBounds(model, partA);
        var bB = MeasureCleanSpeechBounds(model, partB);
        var sbA = MeasureCleanSpeechBounds(model, sepA);
        var sbB = MeasureCleanSpeechBounds(model, sepB);

        output.WriteLine("");
        output.WriteLine("=== 对称停顿间隔对照（应合误拆 vs 应分正确拆开，每档 4 相位） ===");
        foreach (int gapMs in new[] { 160, 256, 320, 384, 416, 448 })
        {
            List<ExperimentCase> mergeCases = [], splitCases = [];
            foreach (int leadMs in new[] { 2016, 2024, 2032, 2040 })
            {
                int leadN = leadMs * 16, gapN = gapMs * 16, tailN = 1200 * 16;
                var mBuf = new short[leadN + partA.Length + gapN + partB.Length + tailN];
                partA.CopyTo(mBuf, leadN);
                partB.CopyTo(mBuf, leadN + partA.Length + gapN);
                mergeCases.Add(new("merge", $"m_{gapMs}_{leadMs}", mBuf,
                    [new(leadMs + bA.First, leadMs + (partA.Length + gapN) / 16 + bB.Last, leadMs)]));

                var sBuf = new short[leadN + sepA.Length + gapN + sepB.Length + tailN];
                sepA.CopyTo(sBuf, leadN);
                int s2 = leadN + sepA.Length + gapN;
                sepB.CopyTo(sBuf, s2);
                splitCases.Add(new("split", $"s_{gapMs}_{leadMs}", sBuf, [
                    new(leadMs + sbA.First, leadMs + sbA.Last, leadMs),
                    new(s2 / 16 + sbB.First, s2 / 16 + sbB.Last, s2 / 16)
                ]));
            }
            var fm = EvaluateSuite(model, mergeCases, () => null);
            var fs = EvaluateSuite(model, splitCases, () => null);
            var gm = EvaluateSuite(model, mergeCases, () => new GuardedQuietAdvisor(12));
            var gs = EvaluateSuite(model, splitCases, () => new GuardedQuietAdvisor(12));
            output.WriteLine($"gap={gapMs,3}ms | 固定13: 应合误拆={fm.OverSplits}/4 应分误并={fs.Merged}/4 | 保护12: 应合误拆={gm.OverSplits}/4 应分误并={gs.Merged}/4");
        }
    }
}
