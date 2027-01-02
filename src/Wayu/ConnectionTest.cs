using System.Diagnostics;
using System.IO;

namespace Wayu;

internal static class ConnectionTest
{
    internal static async Task<(string Text,long Ms)> RunOutboundAsync(ModelClient service,bool japan,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var timer=Stopwatch.StartNew();
        var text=await service.TranslateAsync("中路两个，小心绕后",ct,source:Source.Dictation,
            plan:new(new Options{JapanMode=japan}));
        ct.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(text))throw new HubException("出站翻译没有返回测试结果。");
        return (text,timer.ElapsedMilliseconds);
    }

    internal static byte[] VoiceSample(bool japan)
    {
        string name = japan ? "Wayu.TestJa.wav" : "Wayu.TestEn.wav";
        using var sample = typeof(ConnectionTest).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException();
        byte[] wav = new byte[sample.Length];
        sample.ReadExactly(wav);
        return wav;
    }

    internal static async Task<(string Text, long Ms)> RunAsync(ModelClient service, CancellationToken ct,
        Func<byte[]>? loadSample = null, bool japan = false)
    {
        if (!service.Configured) throw new HubException("请填写此服务的 API 密钥。");
        bool voice = service.Voice;
        ct.ThrowIfCancellationRequested();
        byte[]? wav = null;
        if (voice)
        {
            try { wav = loadSample == null ? VoiceSample(japan) : loadSample(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HubException("无法读取内置测试音频，请重新安装瓦语。未发送语音。");
            }
        }
        ct.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        string text = voice ? await service.RecognizeAsync(wav!, ct) :
            japan ? await service.TranslateAsync("A main に二人", ct, plan: new(new Options { JapanMode = true })) :
            await service.TranslateAsync("Two mid, one B", ct);
        if (string.IsNullOrWhiteSpace(text)) throw new HubException("语音接口未识别出测试短句。");
        return (text, timer.ElapsedMilliseconds);
    }
}

// One window remembers at most the last successful check of each service.
// Do not retain clients, test replies or user credentials between sessions.
internal sealed class StartupConnections(TimeSpan? timeout = null)
{
    internal sealed record Failure(string? Translation, string? Speech, string? Tts = null)
    {
        internal bool Voice => Translation == null;
        internal string Message => Tts ?? (Translation == null ? Speech! :
            Speech == null ? Translation : Translation + "\n" + Speech);
    }
    sealed record Passed(bool Japan, ModelProfile Profile, string Stamp);
    Passed? translation, outbound, speech, synthesis;

    static Passed Identity(bool japan,(ModelProfile Profile,string Stamp) key)=>new(japan,key.Profile,key.Stamp);
    internal bool IsTranslationPassed(ModelClient service,bool japan)=>translation==Identity(japan,service.ConnectionIdentity);
    internal void RecordTranslationPassed(ModelClient service,bool japan,CancellationToken ct)
    {
        var key=Identity(japan,service.ConnectionIdentity);
        ct.ThrowIfCancellationRequested();
        translation=key;
    }
    internal bool IsOutboundTranslationPassed(ModelClient service,bool japan)=>outbound==Identity(japan,service.ConnectionIdentity);
    internal void RecordOutboundTranslationPassed(ModelClient service,bool japan,CancellationToken ct)
    {
        var key=Identity(japan,service.ConnectionIdentity);
        ct.ThrowIfCancellationRequested();
        outbound=key;
    }
    internal bool IsSpeechPassed(ModelClient service,bool japan)=>speech==Identity(japan,service.ConnectionIdentity);
    internal void RecordSpeechPassed(ModelClient service,bool japan,CancellationToken ct)
    {
        var key=Identity(japan,service.ConnectionIdentity);
        ct.ThrowIfCancellationRequested();
        speech=key;
    }
    internal bool IsTtsPassed(ICloudSpeechSynthesizer service,bool japan)=>synthesis==Identity(japan,service.ConnectionIdentity);
    internal void RecordTtsPassed(ICloudSpeechSynthesizer service,bool japan,CancellationToken ct)
    {
        var key=Identity(japan,service.ConnectionIdentity);
        ct.ThrowIfCancellationRequested();
        synthesis=key;
    }
    internal bool HasPassed { get; private set; }

    internal Task<Failure?> CheckAsync(ModelServices services, bool japan,
        Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>> probe,
        ModelScheduler scheduler, LogScope log, CancellationToken ct,
        ICloudSpeechSynthesizer? tts = null, Options? config = null, VoiceSynthesisCache? cache = null) =>
        CheckAsync(services, (japan, japan, japan), probe, scheduler, log, ct, tts, config, cache);

    internal async Task<Failure?> CheckAsync(ModelServices services, (bool Speech, bool Translation, bool Tts) languages,
        Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>> probe,
        ModelScheduler scheduler, LogScope log, CancellationToken ct,
        ICloudSpeechSynthesizer? tts = null, Options? config = null, VoiceSynthesisCache? cache = null)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(21));
        var token = limit.Token;
        var results = await Task.WhenAll(CheckOne(services.Translation, translation), CheckOne(services.Speech, speech), CheckTts());
        // A canceled start must never publish a late result. A failed sibling
        // leaves the successful service ready for the user's next attempt.
        ct.ThrowIfCancellationRequested();
        (translation, var mt) = results[0];
        (speech, var asr) = results[1];
        (synthesis, var voiceError) = results[2];
        if (mt != null || asr != null || voiceError != null) return new(mt, asr, voiceError);
        HasPassed = true;
        return null;

        async Task<(Passed? Match, string? Error)> CheckTts()
        {
            if (config is not { CanVoiceOutput: true, UsesCloudVoiceOutput: true }) return (synthesis, null);
            const string stage = "stage=tts";
            try
            {
                if (tts == null) throw new HubException("未配置语音合成密钥。");
                tts.ValidateCredential();
                var (profile, stamp) = tts.ConnectionIdentity;
                var current = new Passed(languages.Tts, profile, stamp);
                if (current == synthesis)
                {
                    log.Info("connection.reused", stage);
                    return (current, null);
                }
                var key = VoiceSynthesisCache.KeyFor(config, TtsTextNormalizer.Normalize(VoiceTtsCatalog.SampleText(languages.Tts), languages.Tts));
                var timer = Stopwatch.StartNew();
                log.Info("connection.test", stage);
                var audio = await tts.SynthesizeAsync(key.NormalizedText, new(key.VoiceId, key.SpeedPercent, key.Japan), token)
                    .AsTask().WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (audio.IsEmpty) throw new HubException("没有返回测试音频。");
                cache?.Put(key, audio);
                log.Info("connection.ok", $"{stage} ms={timer.ElapsedMilliseconds}{tts.LastUsage.Fields}{tts.LastPayload.Fields}");
                return (current, null);
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                log.Error("connection.failed", ex, stage+tts?.LastPayload.Fields);
                return (null, config.VoiceOutputBackend==VoiceTtsBackends.Tencent ?
                    ExternalCloudTtsSynthesizer.TokenHubUserFailure(ex)??"语音合成检测失败，请检查模型配置和网络。" :
                    "语音合成检测失败，请检查所选厂商、密钥、模型权限和网络。");
            }
        }

        async Task<(Passed? Match, string? Error)> CheckOne(ModelClient? service, Passed? previous)
        {
            if (service == null) return (previous, null);
            string stage = service.Voice ? "stage=asr" : "stage=translation";
            try
            {
                service.ValidateCredential();
                var (profile, stamp) = service.ConnectionIdentity;
                var current = new Passed(service.Voice ? languages.Speech : languages.Translation, profile, stamp);
                // An outbound-only session already exercised its only translation direction.
                if (!service.Voice && config is { ReadsChat:false, TeamVoiceEnabled:false, DictationEnabled:true } &&
                    IsOutboundTranslationPassed(service,config.OutgoingJapanese))
                {
                    log.Info("connection.reused", stage);
                    return (previous, null);
                }
                if (previous == current)
                {
                    log.Info("connection.reused", stage);
                    return (previous, null);
                }
                var (ms, error) = await RunProbe(service, stage).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (error != null) return Failed(error);
                log.Info("connection.ok", $"{stage} ms={ms}");
                return (current, null);
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                return Failed(ex);
            }

            (Passed?, string) Failed(Exception error)
            {
                log.Error("connection.failed", error, stage);
                string kind = service.Voice ? "语音识别" : "翻译服务";
                return (null, $"{kind}检测失败，{ModelClient.Explain(error)}");
            }
        }

        // Bound the wait even for a slow cancellation. The real request owns
        // its slot until it exits, and any late exception is observed here.
        async Task<(long Ms, Exception? Error)> RunProbe(ModelClient service, string stage)
        {
            await scheduler.WaitAsync(service.Voice ? Source.Voice : Source.Chat, token);
            try
            {
                token.ThrowIfCancellationRequested();
                log.Info("connection.test", stage);
                var (text, ms) = await probe(service, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text)) throw new HubException("服务没有返回测试结果。", reason: "empty");
                return (ms, null);
            }
            catch (Exception ex) { return (0, ex); }
            finally { scheduler.Release(); }
        }
    }
}
