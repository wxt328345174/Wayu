using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wayu;

internal static class ConnectionTest
{
    // SAPI renders a fixed phrase straight to RAM, with no capture or playback device.
    internal static byte[] VoiceSample()
    {
        static dynamic Create(string name) => Activator.CreateInstance(Type.GetTypeFromProgID(name, true)!)!;
        dynamic? voice = null, stream = null, format = null, voices = null, selected = null;
        try
        {
            stream = Create("SAPI.SpMemoryStream");
            format = Create("SAPI.SpAudioFormat");
            format.Type = 18; // SAFT16kHz16BitMono
            stream.Format = format;
            voice = Create("SAPI.SpVoice");
            voices = voice.GetVoices("Vendor=Microsoft", "Language=409");
            if (voices.Count == 0) throw new InvalidOperationException();
            selected = voices.Item(0);
            voice.Voice = selected;
            voice.AllowAudioOutputFormatChangesOnNextSet = false;
            voice.AudioOutputStream = stream;
            voice.Speak("Hello, welcome to the team.", 0);
            byte[] pcm = stream.GetData();
            if (pcm.Length is < 3200 or > 320000 || pcm.Length % 2 != 0 || !pcm.AsSpan().ContainsAnyExcept((byte)0))
                throw new InvalidOperationException();
            return Clip.EncodeWave(MemoryMarshal.Cast<byte, short>(pcm));
        }
        finally
        {
            if (voice != null) Marshal.ReleaseComObject((object)voice);
            if (selected != null) Marshal.ReleaseComObject((object)selected);
            if (voices != null) Marshal.ReleaseComObject((object)voices);
            if (stream != null) Marshal.ReleaseComObject((object)stream);
            if (format != null) Marshal.ReleaseComObject((object)format);
        }
    }

    internal static async Task<(string Text, long Ms)> RunAsync(ModelClient service, CancellationToken ct,
        Func<byte[]>? synthesize = null)
    {
        if (!service.Configured) throw new HubException("请填写此服务的 API 密钥。");
        bool voice = service.Voice;
        ct.ThrowIfCancellationRequested();
        byte[]? wav = null;
        if (voice)
        {
            try { wav = await Task.Run(synthesize ?? VoiceSample, ct).WaitAsync(TimeSpan.FromSeconds(8), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HubException("无法合成测试音频，请检查 Windows 语音包。未发送语音。");
            }
        }
        ct.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        string text = voice ? await service.RecognizeAsync(wav!, ct) : await service.TranslateAsync("Two mid, one B", ct);
        if (string.IsNullOrWhiteSpace(text)) throw new HubException("语音接口未识别出测试短句。");
        return (text, timer.ElapsedMilliseconds);
    }
}
