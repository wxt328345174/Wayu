namespace Wayu.Tests;

internal static class PauseFrameMath
{
    internal const float WeakVoiceThreshold = 0.35f;
    internal const float MaxNoiseFrameProb = 0.25f;

    internal static bool TryNormalizedRms(in TeamFrameObservation frame, out double rms)
    {
        if (frame.Samples <= 0 || frame.SumSquares < 0)
        {
            rms = 0;
            return false;
        }
        rms = Math.Sqrt(frame.SumSquares / (double)frame.Samples) / 32768.0;
        return true;
    }

    internal static int ToPermille(double rms) =>
        rms < 0 ? -1 : (int)Math.Clamp(Math.Round(rms * 10000.0, MidpointRounding.AwayFromZero), 0, 10000);
}

/// <summary>
/// 单因素对照组 1：同下限固定阈值（仅在普通队友段完整阴性帧满 N 帧时建议提前，不改停包与续接）。
/// </summary>
internal sealed class FixedThresholdAdvisor : ITeamPauseAdvisor
{
    readonly int targetFrames;
    bool limitSplitVetoed;
    TeamPauseAdvice current;

    public FixedThresholdAdvisor(int targetFrames)
    {
        if (targetFrames is < 4 or > Utterances.PauseFrames)
            throw new ArgumentOutOfRangeException(nameof(targetFrames));
        this.targetFrames = targetFrames;
        current = MakeAdvice();
    }

    public TeamPauseAdvice Current => current;

    public void Observe(in TeamFrameObservation frame)
    {
        if (frame.InSpeech && frame.Voiced)
            limitSplitVetoed = false;
        current = MakeAdvice();
    }

    public void OnLimitSplit()
    {
        limitSplitVetoed = true;
        current = MakeAdvice();
    }

    public void OnReset(bool discarded)
    {
        limitSplitVetoed = false;
        current = MakeAdvice();
    }

    TeamPauseAdvice MakeAdvice()
    {
        bool allow = !limitSplitVetoed && targetFrames < Utterances.PauseFrames;
        return new(allow ? targetFrames : Utterances.PauseFrames,
            allow ? PauseMode.Fixed : PauseMode.Guarded, -1, allow);
    }
}

/// <summary>
/// 单因素对照组 2：简单安静条件 + 弱音否决（0.35-0.49）+ 首帧突发拦截 + 连续两帧突发保护。
/// 每次停顿在从阳性转入阴性时锁存预算，期间仅允许向上保护。
/// </summary>
internal sealed class GuardedQuietAdvisor : ITeamPauseAdvisor
{
    readonly int minPauseFrames;
    readonly int warmupTarget;
    readonly double quietRms;
    readonly double burstRms;
    readonly int burstConsecutive;
    readonly bool resetWarmupOnReset;

    int quietWarmup;
    int consecutiveBurst;
    bool inTailPause;
    bool weakVoiceVetoed;
    bool nonQuietVetoed;
    bool burstActive;
    bool limitSplitVetoed;
    int latchedFrames;
    PauseMode latchedMode;
    double lastNoiseRms = -1;
    TeamPauseAdvice current;

    public bool WarmedUp => quietWarmup >= warmupTarget;

    public GuardedQuietAdvisor(
        int minPauseFrames = 12,
        int warmupFrames = 16,
        double quietRms = 0.003,
        double burstRms = 0.035,
        int burstConsecutive = 2,
        bool resetWarmupOnReset = true)
    {
        if (minPauseFrames is < 4 or > Utterances.PauseFrames)
            throw new ArgumentOutOfRangeException(nameof(minPauseFrames));
        if (quietRms <= 0 || burstRms <= quietRms)
            throw new ArgumentOutOfRangeException(nameof(burstRms));
        this.minPauseFrames = minPauseFrames;
        warmupTarget = warmupFrames;
        this.quietRms = quietRms;
        this.burstRms = burstRms;
        this.burstConsecutive = Math.Max(1, burstConsecutive);
        this.resetWarmupOnReset = resetWarmupOnReset;
        latchedFrames = Utterances.PauseFrames;
        latchedMode = PauseMode.Warmup;
        current = new(Utterances.PauseFrames, PauseMode.Warmup, -1, false);
    }

    public TeamPauseAdvice Current => current;

    public void Observe(in TeamFrameObservation frame)
    {
        bool complete = frame.Samples == Utterances.Frame;
        bool lowProbNeg = complete && !frame.Voiced && frame.Probability < PauseFrameMath.MaxNoiseFrameProb;
        double rms = 0;
        bool hasRms = lowProbNeg && PauseFrameMath.TryNormalizedRms(in frame, out rms);

        // 突发噪声检查优先于当帧提前判定；任一不合格帧（含边缘概率与残帧）打断连续计数。
        bool burstThisFrame = false;
        if (hasRms && rms >= burstRms)
        {
            burstThisFrame = true;
            consecutiveBurst++;
            if (consecutiveBurst >= burstConsecutive)
                burstActive = true;
        }
        else
        {
            consecutiveBurst = 0;
        }

        // 跳过句尾前两帧须严格 > 2 * Frame（Observe 在 silent += n 之后调用）。
        bool pastGuard = !frame.InSpeech || frame.SilentSamples > 2 * Utterances.Frame;
        if (hasRms && pastGuard)
        {
            lastNoiseRms = rms;
            if (!frame.InSpeech)
            {
                if (rms <= quietRms)
                {
                    if (quietWarmup < warmupTarget) quietWarmup++;
                }
                else if (resetWarmupOnReset)
                {
                    quietWarmup = 0;
                }
            }
        }

        if (!frame.InSpeech)
        {
            inTailPause = false;
            weakVoiceVetoed = false;
            nonQuietVetoed = false;
            if (!burstThisFrame && consecutiveBurst == 0) burstActive = false;
            current = new(Utterances.PauseFrames,
                burstActive ? PauseMode.Burst : WarmedUp ? PauseMode.Quiet : PauseMode.Warmup,
                PauseFrameMath.ToPermille(lastNoiseRms), false);
            return;
        }

        if (frame.Voiced)
        {
            inTailPause = false;
            weakVoiceVetoed = false;
            nonQuietVetoed = false;
            burstActive = false;
            limitSplitVetoed = false;
            current = new(Utterances.PauseFrames,
                WarmedUp ? PauseMode.Quiet : PauseMode.Warmup,
                PauseFrameMath.ToPermille(lastNoiseRms), false);
            return;
        }

        // 阳性转入阴性首帧：锁存当次停顿初始预算与原因。
        if (!inTailPause)
        {
            inTailPause = true;
            if (!WarmedUp)
            {
                latchedFrames = Utterances.PauseFrames;
                latchedMode = PauseMode.Warmup;
            }
            else if (limitSplitVetoed)
            {
                latchedFrames = Utterances.PauseFrames;
                latchedMode = PauseMode.Guarded;
            }
            else if (burstActive)
            {
                latchedFrames = Utterances.PauseFrames;
                latchedMode = PauseMode.Burst;
            }
            else
            {
                latchedFrames = minPauseFrames;
                latchedMode = minPauseFrames < Utterances.PauseFrames ? PauseMode.Quiet : PauseMode.Fixed;
            }
        }

        // 弱音（0.35 <= p < 0.50）只否决本次提前，不改写静音样本计数。
        if (!complete || frame.Probability >= PauseFrameMath.WeakVoiceThreshold)
            weakVoiceVetoed = true;
        if (pastGuard && (!hasRms || rms > quietRms))
            nonQuietVetoed = true;

        if (burstActive)
        {
            latchedFrames = Utterances.PauseFrames;
            latchedMode = PauseMode.Burst;
        }
        else if (weakVoiceVetoed || nonQuietVetoed || limitSplitVetoed)
        {
            latchedFrames = Utterances.PauseFrames;
            latchedMode = PauseMode.Guarded;
        }

        bool allow = !burstThisFrame && !burstActive && !weakVoiceVetoed && !nonQuietVetoed
            && !limitSplitVetoed && WarmedUp && latchedFrames < Utterances.PauseFrames;
        int outFrames = allow ? latchedFrames : Utterances.PauseFrames;
        PauseMode outMode = burstThisFrame ? PauseMode.Burst : latchedMode;
        current = new(outFrames, outMode, PauseFrameMath.ToPermille(lastNoiseRms), allow);
    }

    public void OnLimitSplit()
    {
        limitSplitVetoed = true;
        inTailPause = false;
        weakVoiceVetoed = false;
        nonQuietVetoed = false;
        current = new(Utterances.PauseFrames, PauseMode.Guarded, PauseFrameMath.ToPermille(lastNoiseRms), false);
    }

    public void OnReset(bool discarded)
    {
        inTailPause = false;
        weakVoiceVetoed = false;
        nonQuietVetoed = false;
        burstActive = false;
        consecutiveBurst = 0;
        limitSplitVetoed = false;
        if (resetWarmupOnReset || discarded)
        {
            quietWarmup = 0;
            lastNoiseRms = -1;
        }
        latchedFrames = Utterances.PauseFrames;
        latchedMode = WarmedUp ? PauseMode.Quiet : PauseMode.Warmup;
        current = new(Utterances.PauseFrames, latchedMode, PauseFrameMath.ToPermille(lastNoiseRms), false);
    }
}

internal sealed record NoiseAdaptiveConfig(
    string Name,
    int MinPauseFrames = 10,
    int MaxPauseFrames = Utterances.PauseFrames,
    double NoiseQuietRms = 0.003,
    double NoiseLoudRms = 0.035,
    double RiseAlpha = 0.20,
    double FallAlpha = 0.05,
    double MaxRiseStepPerUpdate = 1.0,
    double MaxFallStepPerUpdate = 0.25,
    int MinWarmupFrames = 16,
    int WindowFrames = 25,
    double WindowPercentile = 0.75,
    double BurstFastProtectRms = 0.035,
    int BurstFastProtectConsecutive = 2,
    bool WeakVoiceVeto = true,
    bool ResetEstimatorOnReset = true)
{
    internal int MinPauseMs => MinPauseFrames * 32;
    internal int MaxPauseMs => MaxPauseFrames * 32;
}

/// <summary>
/// 单因素对照组 3：滑窗高分位底噪估计 + 非对称 EMA + 弱音否决 + 首帧突发拦截 + 单次停顿锁存单调性。
/// 热路径零托管堆分配（使用固定数组与 stackalloc 栈上插入排序，不保留轨迹集合）。
/// </summary>
internal sealed class NoiseAdaptiveAdvisor : ITeamPauseAdvisor
{
    const int MaxStackWindow = 64;
    readonly NoiseAdaptiveConfig cfg;
    readonly double[] window;
    int windowHead, windowCount;
    int warmupCount;
    int consecutiveBurst;
    double noiseRms;
    double smoothFrames;
    int currentBaseFrames;
    bool inTailPause;
    bool weakVoiceVetoed;
    bool burstActive;
    bool limitSplitVetoed;
    int latchedFrames;
    PauseMode latchedMode;
    TeamPauseAdvice current;

    internal int ObservedNonVoiceFrames { get; private set; }
    internal int TotalFrames { get; private set; }
    internal double NoiseRms => noiseRms;
    internal bool WarmedUp => warmupCount >= cfg.MinWarmupFrames;

    public NoiseAdaptiveAdvisor(NoiseAdaptiveConfig config)
    {
        if (config.MinPauseFrames < 4 || config.MinPauseFrames > config.MaxPauseFrames
            || config.MaxPauseFrames > Utterances.PauseFrames)
            throw new ArgumentOutOfRangeException(nameof(config));
        if (config.NoiseQuietRms <= 0 || config.NoiseLoudRms <= config.NoiseQuietRms)
            throw new ArgumentOutOfRangeException(nameof(config));
        if (config.WindowFrames is < 1 or > MaxStackWindow)
            throw new ArgumentOutOfRangeException(nameof(config));
        cfg = config;
        window = new double[config.WindowFrames];
        ResetEstimatorState();
        current = new(cfg.MaxPauseFrames, PauseMode.Warmup, -1, false);
    }

    public TeamPauseAdvice Current => current;

    public void Observe(in TeamFrameObservation frame)
    {
        TotalFrames++;
        bool complete = frame.Samples == Utterances.Frame;
        bool lowProbNeg = complete && !frame.Voiced && frame.Probability < PauseFrameMath.MaxNoiseFrameProb;
        double frameRms = 0;
        bool hasRms = lowProbNeg && PauseFrameMath.TryNormalizedRms(in frame, out frameRms);

        // 1. 突发噪声检查优先于当帧提前判定；任一不合格帧打断连续计数。
        bool burstThisFrame = false;
        bool burstTriggered = false;
        if (hasRms && cfg.BurstFastProtectRms > 0 && frameRms >= cfg.BurstFastProtectRms)
        {
            burstThisFrame = true;
            consecutiveBurst++;
            if (consecutiveBurst >= cfg.BurstFastProtectConsecutive)
            {
                burstTriggered = true;
                burstActive = true;
            }
        }
        else
        {
            consecutiveBurst = 0;
        }

        // 2. 严格跳过句尾前两帧（silentSamples > 2 * Frame）后才更新底噪与预热。
        bool pastGuard = !frame.InSpeech || frame.SilentSamples > 2 * Utterances.Frame;
        if (hasRms)
        {
            if (pastGuard)
                UpdateNoise(frameRms, burstTriggered);
            else if (burstTriggered)
                noiseRms = Math.Max(noiseRms, frameRms);
        }

        UpdateSmoothedBase(burstTriggered);

        int noisePermille = warmupCount > 0 ? PauseFrameMath.ToPermille(noiseRms) : -1;

        if (!frame.InSpeech)
        {
            inTailPause = false;
            weakVoiceVetoed = false;
            if (!burstThisFrame && consecutiveBurst == 0) burstActive = false;
            PauseMode idleMode = !WarmedUp ? PauseMode.Warmup
                : burstActive ? PauseMode.Burst
                : currentBaseFrames < cfg.MaxPauseFrames ? PauseMode.Quiet : PauseMode.Guarded;
            current = new(currentBaseFrames, idleMode, noisePermille, false);
            return;
        }

        if (frame.Voiced)
        {
            inTailPause = false;
            weakVoiceVetoed = false;
            burstActive = false;
            limitSplitVetoed = false;
            PauseMode speechMode = !WarmedUp ? PauseMode.Warmup
                : currentBaseFrames < cfg.MaxPauseFrames ? PauseMode.Quiet : PauseMode.Guarded;
            current = new(currentBaseFrames, speechMode, noisePermille, false);
            return;
        }

        // 3. 从阳性转入阴性首帧：锁存本次停顿初始预算与原因。
        if (!inTailPause)
        {
            inTailPause = true;
            if (!WarmedUp)
            {
                latchedFrames = cfg.MaxPauseFrames;
                latchedMode = PauseMode.Warmup;
            }
            else if (limitSplitVetoed)
            {
                latchedFrames = cfg.MaxPauseFrames;
                latchedMode = PauseMode.Guarded;
            }
            else if (burstActive)
            {
                latchedFrames = cfg.MaxPauseFrames;
                latchedMode = PauseMode.Burst;
            }
            else
            {
                latchedFrames = currentBaseFrames;
                latchedMode = currentBaseFrames < cfg.MaxPauseFrames ? PauseMode.Quiet : PauseMode.Guarded;
            }
        }

        // 4. 停顿期间仅允许向上保护：弱音否决、突发抬升、底噪上升均只升不降。
        if (cfg.WeakVoiceVeto && frame.Probability >= PauseFrameMath.WeakVoiceThreshold)
            weakVoiceVetoed = true;

        if (burstActive)
        {
            latchedFrames = cfg.MaxPauseFrames;
            latchedMode = PauseMode.Burst;
        }
        else if (weakVoiceVetoed || limitSplitVetoed)
        {
            latchedFrames = cfg.MaxPauseFrames;
            latchedMode = PauseMode.Guarded;
        }
        else if (WarmedUp && currentBaseFrames > latchedFrames)
        {
            latchedFrames = currentBaseFrames;
            if (latchedFrames >= cfg.MaxPauseFrames) latchedMode = PauseMode.Guarded;
        }

        bool allow = !burstThisFrame && !burstActive && !weakVoiceVetoed && !limitSplitVetoed
            && WarmedUp && latchedFrames < cfg.MaxPauseFrames;
        int outFrames = allow ? latchedFrames : cfg.MaxPauseFrames;
        PauseMode outMode = burstThisFrame ? PauseMode.Burst : latchedMode;
        current = new(outFrames, outMode, noisePermille, allow);
    }

    public void OnLimitSplit()
    {
        limitSplitVetoed = true;
        inTailPause = false;
        weakVoiceVetoed = false;
        int noisePermille = warmupCount > 0 ? PauseFrameMath.ToPermille(noiseRms) : -1;
        current = new(cfg.MaxPauseFrames, PauseMode.Guarded, noisePermille, false);
    }

    public void OnReset(bool discarded)
    {
        inTailPause = false;
        weakVoiceVetoed = false;
        burstActive = false;
        consecutiveBurst = 0;
        limitSplitVetoed = false;
        if (cfg.ResetEstimatorOnReset || discarded)
            ResetEstimatorState();
        int noisePermille = warmupCount > 0 ? PauseFrameMath.ToPermille(noiseRms) : -1;
        PauseMode mode = !WarmedUp ? PauseMode.Warmup
            : currentBaseFrames < cfg.MaxPauseFrames ? PauseMode.Quiet : PauseMode.Guarded;
        current = new(currentBaseFrames, mode, noisePermille, false);
    }

    void ResetEstimatorState()
    {
        windowHead = windowCount = warmupCount = 0;
        Array.Clear(window);
        noiseRms = cfg.NoiseLoudRms;
        smoothFrames = cfg.MaxPauseFrames;
        currentBaseFrames = cfg.MaxPauseFrames;
        latchedFrames = cfg.MaxPauseFrames;
        latchedMode = PauseMode.Warmup;
    }

    void UpdateNoise(double frameRms, bool burstTriggered)
    {
        ObservedNonVoiceFrames++;
        warmupCount++;

        window[windowHead] = frameRms;
        windowHead = (windowHead + 1) % window.Length;
        if (windowCount < window.Length) windowCount++;

        double measured = ComputeWindowPercentile();
        if (warmupCount == cfg.MinWarmupFrames)
        {
            noiseRms = burstTriggered ? Math.Max(measured, frameRms) : measured;
            return;
        }
        if (warmupCount < cfg.MinWarmupFrames)
        {
            noiseRms = measured;
            return;
        }

        if (burstTriggered)
            measured = Math.Max(measured, frameRms);
        double alpha = measured >= noiseRms ? cfg.RiseAlpha : cfg.FallAlpha;
        if (burstTriggered) alpha = Math.Max(alpha, 0.5);
        noiseRms = (1.0 - alpha) * noiseRms + alpha * measured;
    }

    double ComputeWindowPercentile()
    {
        Span<double> sorted = stackalloc double[windowCount];
        for (int i = 0; i < windowCount; i++)
        {
            double v = window[i];
            int j = i - 1;
            while (j >= 0 && sorted[j] > v)
            {
                sorted[j + 1] = sorted[j];
                j--;
            }
            sorted[j + 1] = v;
        }
        int idx = (int)Math.Clamp(Math.Round((windowCount - 1) * cfg.WindowPercentile), 0, windowCount - 1);
        return sorted[idx];
    }

    void UpdateSmoothedBase(bool burstTriggered)
    {
        if (!WarmedUp)
        {
            smoothFrames = cfg.MaxPauseFrames;
            currentBaseFrames = cfg.MaxPauseFrames;
            return;
        }

        double target = burstTriggered ? cfg.MaxPauseFrames : MapNoiseToTargetFrames(noiseRms);
        double delta = target - smoothFrames;
        double maxRise = burstTriggered ? cfg.MaxPauseFrames : cfg.MaxRiseStepPerUpdate;
        if (delta > maxRise) delta = maxRise;
        else if (delta < -cfg.MaxFallStepPerUpdate) delta = -cfg.MaxFallStepPerUpdate;

        smoothFrames = Math.Clamp(smoothFrames + delta, cfg.MinPauseFrames, cfg.MaxPauseFrames);
        currentBaseFrames = Math.Clamp((int)Math.Round(smoothFrames, MidpointRounding.AwayFromZero),
            cfg.MinPauseFrames, cfg.MaxPauseFrames);
    }

    double MapNoiseToTargetFrames(double rms)
    {
        if (rms <= cfg.NoiseQuietRms) return cfg.MinPauseFrames;
        if (rms >= cfg.NoiseLoudRms) return cfg.MaxPauseFrames;
        double t = (Math.Log(rms) - Math.Log(cfg.NoiseQuietRms))
            / (Math.Log(cfg.NoiseLoudRms) - Math.Log(cfg.NoiseQuietRms));
        return cfg.MinPauseFrames + t * (cfg.MaxPauseFrames - cfg.MinPauseFrames);
    }
}

/// <summary>
/// 零副作用影子对照器：固定路径 13 帧提交不变，在每次停顿首次满足候选提前条件时至多记录一次，
/// 统计在 416ms 到期前复声的次数与若提前可节省的样本数；影子建议与实际生效预算严格分列。
/// </summary>
internal sealed class ShadowPauseAdvisor(ITeamPauseAdvisor inner) : ITeamPauseAdvisor
{
    bool hasPendingShadow;
    bool confirmedInCurrentPause;
    int shadowTriggerSilentSamples;
    int shadowFrames;
    PauseMode shadowMode;
    TeamPauseAdvice current = new(Utterances.PauseFrames, PauseMode.Fixed, -1, false);

    public int CandidateTriggers { get; private set; }
    public int ResumedBeforeDeadline { get; private set; }
    public int ConfirmedAtDeadline { get; private set; }
    public int EndedByLimitOrReset { get; private set; }
    public long PotentialSavedSamples { get; private set; }

    public TeamPauseAdvice Current => current;

    public void Observe(in TeamFrameObservation frame)
    {
        inner.Observe(in frame);
        var innerAdvice = inner.Current;

        if (!frame.InSpeech)
        {
            if (hasPendingShadow && !confirmedInCurrentPause)
                EndedByLimitOrReset++;
            ClearShadow();
            current = new(Utterances.PauseFrames, PauseMode.Fixed, innerAdvice.NoisePermille, false);
            return;
        }

        if (frame.Voiced)
        {
            if (hasPendingShadow && !confirmedInCurrentPause)
                ResumedBeforeDeadline++;
            ClearShadow();
            current = new(Utterances.PauseFrames, PauseMode.Fixed, innerAdvice.NoisePermille, false);
            return;
        }

        // 仅在普通段完整阴性帧首次满足候选提前门槛时记一次影子点。
        if (!hasPendingShadow && frame.Samples == Utterances.Frame
            && innerAdvice.AllowEarlyCut
            && innerAdvice.PauseFrames is >= 1 and < Utterances.PauseFrames
            && frame.SilentSamples >= innerAdvice.PauseFrames * Utterances.Frame
            && frame.SilentSamples < Utterances.PauseMs * 16)
        {
            hasPendingShadow = true;
            confirmedInCurrentPause = false;
            CandidateTriggers++;
            shadowTriggerSilentSamples = frame.SilentSamples;
            shadowFrames = innerAdvice.PauseFrames;
            shadowMode = innerAdvice.Mode;
        }

        // 固定路径正常到期（13 帧静音）时结算本次影子建议的潜在样本收益。
        if (hasPendingShadow && !confirmedInCurrentPause && frame.SilentSamples >= Utterances.PauseMs * 16)
        {
            confirmedInCurrentPause = true;
            ConfirmedAtDeadline++;
            PotentialSavedSamples += Math.Max(0, frame.SilentSamples - shadowTriggerSilentSamples);
        }

        current = new(Utterances.PauseFrames, PauseMode.Fixed, innerAdvice.NoisePermille, false,
            hasPendingShadow ? shadowFrames : 0,
            hasPendingShadow ? shadowMode : PauseMode.Fixed);
    }

    public void OnLimitSplit()
    {
        if (hasPendingShadow && !confirmedInCurrentPause)
            EndedByLimitOrReset++;
        ClearShadow();
        inner.OnLimitSplit();
        current = new(Utterances.PauseFrames, PauseMode.Fixed, inner.Current.NoisePermille, false);
    }

    public void OnReset(bool discarded)
    {
        if (hasPendingShadow && !confirmedInCurrentPause)
            EndedByLimitOrReset++;
        ClearShadow();
        inner.OnReset(discarded);
        current = new(Utterances.PauseFrames, PauseMode.Fixed, inner.Current.NoisePermille, false);
    }

    void ClearShadow()
    {
        hasPendingShadow = false;
        confirmedInCurrentPause = false;
        shadowTriggerSilentSamples = 0;
        shadowFrames = 0;
        shadowMode = PauseMode.Fixed;
    }
}
