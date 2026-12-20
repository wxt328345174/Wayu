using System.Diagnostics;
using System.IO;

namespace Wayu;

internal static class ConnectionTest
{
    static byte[] VoiceSample(bool japan)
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
