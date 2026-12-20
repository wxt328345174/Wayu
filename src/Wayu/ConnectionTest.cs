using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wayu;

internal static class ConnectionTest
{
    internal const string EnglishPhrase = "Hello, welcome to the team.";
    internal const string ChinesePhrase = "你好，欢迎加入队伍。";

    static bool HasLang(string language, params string[] codes)
    {
        if (string.IsNullOrEmpty(language)) return false;
        foreach (var part in language.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var code in codes)
                if (part.Equals(code, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool IsMicrosoft(string vendor) =>
        vendor.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);

    internal static (int Index, string Phrase)? SelectVoice(IReadOnlyList<(string Vendor, string Language)> voices, bool japan = false)
    {
        if (voices.Count == 0) return null;
        if (japan)
            for (int i = 0; i < voices.Count; i++)
                if (HasLang(voices[i].Language, "411", "0411")) return (i, "ミッドに二人います。");
        for (int i = 0; i < voices.Count; i++)
            if (IsMicrosoft(voices[i].Vendor) && HasLang(voices[i].Language, "409"))
                return (i, EnglishPhrase);
        for (int i = 0; i < voices.Count; i++)
            if ((IsMicrosoft(voices[i].Vendor) && HasLang(voices[i].Language, "809", "C09", "1009")) ||
                HasLang(voices[i].Language, "409"))
                return (i, EnglishPhrase);
        for (int i = 0; i < voices.Count; i++)
            if (IsMicrosoft(voices[i].Vendor) && HasLang(voices[i].Language, "804", "404", "C04"))
                return (i, ChinesePhrase);
        for (int i = 0; i < voices.Count; i++)
            if (HasLang(voices[i].Language, "804", "404", "C04"))
                return (i, ChinesePhrase);
        return (0, EnglishPhrase);
    }

    // SAPI renders a fixed phrase straight to RAM, with no capture or playback device.
    static byte[] VoiceSample(bool japan)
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
            voices = voice.GetVoices("", "");
            int count = voices.Count;
            if (count == 0) throw new InvalidOperationException();
            List<(string Vendor, string Language)> list = new(count);
            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try
                {
                    item = voices.Item(i);
                    string vendor = item.GetAttribute("Vendor") as string ?? "";
                    string language = item.GetAttribute("Language") as string ?? "";
                    list.Add((vendor, language));
                }
                finally
                {
                    if (item != null) Marshal.ReleaseComObject((object)item);
                }
            }
            var pick = SelectVoice(list, japan) ?? throw new InvalidOperationException();
            selected = voices.Item(pick.Index);
            voice.Voice = selected;
            voice.AllowAudioOutputFormatChangesOnNextSet = false;
            voice.AudioOutputStream = stream;
            voice.Speak(pick.Phrase, 0);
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
        Func<byte[]>? synthesize = null, bool japan = false)
    {
        if (!service.Configured) throw new HubException("请填写此服务的 API 密钥。");
        bool voice = service.Voice;
        ct.ThrowIfCancellationRequested();
        byte[]? wav = null;
        if (voice)
        {
            try { wav = await Task.Run(synthesize ?? (() => VoiceSample(japan)), ct).WaitAsync(TimeSpan.FromSeconds(8), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HubException("未找到可用的 Windows 语音包，请在「Windows 设置 → 时间和语言 → 语音」添加中文或英文语音包后重试。未发送语音。");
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
