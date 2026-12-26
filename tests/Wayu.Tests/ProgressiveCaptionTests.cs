using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wayu.Tests;

public sealed class ProgressiveCaptionTests
{
    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            respond(request, ct);
    }

    sealed class StubClipboard : IReplyClipboard
    {
        public uint Sequence => 1;
        public CopyResult TryWrite(string text, uint expected, Action checkCurrent) => CopyResult.Copied;
    }

    static HttpResponseMessage AsrOk(string text) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { output = new { status = "completed", text } })
    };

    static HttpResponseMessage MtOk(string text) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { choices = new[] { new { finish_reason = "stop", message = new { content = text } } } })
    };

    [Fact]
    public async Task TeamVoicePublishesOriginalImmediatelyAndCompletesTranslationInPlace()
    {
        var releaseMt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mtEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("asr", StringComparison.OrdinalIgnoreCase))
                return AsrOk("Two pushing A main.");
            mtEntered.TrySetResult();
            await releaseMt.Task.WaitAsync(ct);
            return MtOk("两个压A大");
        });
        using var http = new HttpClient(handler);
        List<Message> pending = [], final = [];
        var tx = new Translator(new("demo", client: http), final.Add, Assert.Fail, default)
        {
            ShowPending = pending.Add
        };

        var task = tx.VoiceAsync(new(100, 200, new byte[3244]));
        await mtEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var preview = Assert.Single(pending);
        Assert.Empty(final);
        Assert.True(preview.PendingTranslation);
        Assert.Equal(Source.Voice, preview.Source);
        Assert.Equal("Two pushing A main", preview.Original);
        Assert.Equal("", preview.Translation);

        releaseMt.SetResult();
        await task;

        var ready = Assert.Single(final);
        Assert.Equal(preview.Id, ready.Id);
        Assert.Equal(preview.At, ready.At);
        Assert.False(ready.PendingTranslation);
        Assert.Equal("Two pushing A main", ready.Original);
        Assert.Equal("两个压A大", ready.Translation);

        // Second identical utterance hits cache and skips pending preview.
        pending.Clear();
        final.Clear();
        await tx.VoiceAsync(new(300, 400, new byte[3244]));
        Assert.Empty(pending);
        Assert.Equal("两个压A大", Assert.Single(final).Translation);
    }

    [Fact]
    public async Task TeamVoiceKeepsOriginalWhenTranslationFails()
    {
        using var handler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("asr", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AsrOk("One mid."));
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout"));
        });
        using var http = new HttpClient(handler);
        List<Message> pending = [], final = [];
        List<string> warnings = [];
        var tx = new Translator(new("demo", client: http), final.Add, warnings.Add, default)
        {
            ShowPending = pending.Add
        };

        await tx.VoiceAsync(new(100, 200, new byte[3244]));

        Assert.Empty(final);
        Assert.Single(warnings);
        Assert.Equal(2, pending.Count);
        Assert.True(pending[0].PendingTranslation);
        Assert.Equal("One mid", pending[0].Original);
        Assert.Equal("", pending[0].Translation);

        Assert.Equal(pending[0].Id, pending[1].Id);
        Assert.False(pending[1].PendingTranslation);
        Assert.True(pending[1].OriginalOnly);
        Assert.Equal("One mid", pending[1].Original);
        Assert.Equal("One mid", pending[1].Translation);
    }

    [Fact]
    public async Task DictationPublishesOriginalBeforeTranslationCompletes()
    {
        var releaseMt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mtEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("asr", StringComparison.OrdinalIgnoreCase))
                return AsrOk("帮我架一下中路。");
            mtEntered.TrySetResult();
            await releaseMt.Task.WaitAsync(ct);
            return MtOk("Hold mid for me");
        });
        using var http = new HttpClient(handler);
        List<Message> pending = [], final = [];
        var tx = new Translator(new("demo", client: http), final.Add, Assert.Fail, default)
        {
            ShowPending = pending.Add
        };
        using var presses = new DictationPresses(new StubClipboard(), default);
        var request = presses.Begin(1);

        var task = tx.DictateAsync(new(100, 200, new byte[3244]) { Press = 1 }, request);
        await mtEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var preview = Assert.Single(pending);
        Assert.Empty(final);
        Assert.True(preview.PendingTranslation);
        Assert.Equal(Source.Dictation, preview.Source);
        Assert.Equal("帮我架一下中路", preview.Original);
        Assert.Equal("", preview.Translation);

        releaseMt.SetResult();
        await task;

        var ready = Assert.Single(final);
        Assert.Equal(preview.Id, ready.Id);
        Assert.False(ready.PendingTranslation);
        Assert.Equal("帮我架一下中路", ready.Original);
        Assert.Equal("Hold mid for me", ready.Translation);
        Assert.Equal(CopyResult.Copied, ready.Copy);
    }

    [Fact]
    public void PendingTimelineRowFallsBackToOriginalWhenSupersededAndReplacesInPlace()
    {
        var timeline = new Timeline(Timeline.HistoryCapacity);
        var pendingVoice = new Message(1, 100, Source.Voice, "队友", "Push A now", "")
        {
            PendingTranslation = true,
            OriginalLanguage = CaptionLanguage.Neutral,
            TranslationLanguage = CaptionLanguage.Chinese
        };

        var rows = timeline.Add(pendingVoice, Timeline.DefaultCapacity);
        var latest = Assert.Single(rows);
        Assert.True(latest.Latest);
        Assert.Equal("", latest.Primary);
        Assert.Equal("Push A now", latest.Secondary);
        Assert.True(timeline.IsPending(1));

        // A newer caption pushes the pending voice row above the latest slot.
        rows = timeline.Add(new Message(2, 200, Source.Chat, "队友", "ok", "好的"), Timeline.DefaultCapacity);
        Assert.Equal(2, rows.Length);
        Assert.False(rows[0].Latest);
        Assert.Equal("Push A now", rows[0].Primary);
        Assert.Null(rows[0].Secondary);
        Assert.Equal(CaptionLanguage.Neutral, rows[0].PrimaryLanguage);

        // Translation arrives and updates id=1 in place without creating duplicates.
        rows = timeline.Add(pendingVoice with { PendingTranslation = false, Translation = "现在进A" }, Timeline.DefaultCapacity);
        Assert.Equal(2, rows.Length);
        Assert.Equal(1, rows[0].Message.Id);
        Assert.Equal("现在进A", rows[0].Primary);
        Assert.Equal(CaptionLanguage.Chinese, rows[0].PrimaryLanguage);
        Assert.False(timeline.IsPending(1));
    }
}

public partial class WindowsTests
{
    [Fact]
    public Task ProgressiveCaptionsShowOriginalFirstForBothTeamVoiceAndDictation() => ui.RunAsync(_ =>
    {
        var options = new Options { Services = ModelAccounts.Defaults(), DictationEnabled = true, TeamVoiceEnabled = true };
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: new SupportFiles("empty", _ => { }));
        var dir = Path.Combine(Path.GetTempPath(), "wayu-progressive-ui-" + Guid.NewGuid().ToString("N"));
        using var writer = new LogWriter(dir);
        static IEnumerable<TextBlock> TextNodes(DependencyObject node)
        {
            if (node is TextBlock text) yield return text;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in TextNodes(VisualTreeHelper.GetChild(node, i))) yield return child;
        }
        try
        {
            // 1. Team voice: blank placeholder above + original text below, then translation fills in place.
            var pendingVoice = new Message(1, 100, Source.Voice, "队友", "Watch flank", "")
            {
                PendingTranslation = true,
                OriginalLanguage = CaptionLanguage.Neutral,
                TranslationLanguage = CaptionLanguage.Chinese
            };
            Assert.Equal(0, window.DisplayMessage(pendingVoice, preview: true));
            var voiceNodes = TextNodes(window.Preview).ToArray();
            var originalNode = Assert.Single(voiceNodes, t => t.Text == "Watch flank");
            var pair = Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(originalNode));
            var primaryNode = Assert.IsType<TextBlock>(pair.Children[0]);
            Assert.Equal("", primaryNode.Text);
            Assert.True(primaryNode.MinHeight > 0);

            Assert.Equal(0, window.DisplayMessage(pendingVoice with { PendingTranslation = false, Translation = "小心绕后" }));
            voiceNodes = TextNodes(window.Preview).ToArray();
            Assert.Single(voiceNodes, t => t.Text == "小心绕后");
            Assert.Single(voiceNodes, t => t.Text == "Watch flank");

            // 2. Dictation: original appears during Translating phase while upper line stays blank.
            window.ReserveReplyArea(true);
            window.SetReplyPhase(ReplyPhase.Translating);
            var pendingReply = new Message(2, 200, Source.Dictation, "我", "我来下包", "")
            {
                PendingTranslation = true,
                OriginalLanguage = CaptionLanguage.Chinese,
                TranslationLanguage = CaptionLanguage.Neutral
            };
            Assert.Equal(0, window.DisplayMessage(pendingReply, preview: true));
            Assert.Equal(new[] { "转译", "", "我来下包", "翻译中" }, ReplyTexts(window.Preview).Select(t => t.Text));

            // Translation completes: upper line fills in and status updates.
            var finalReply = pendingReply with { PendingTranslation = false, Translation = "I'm planting", Copy = CopyResult.Copied };
            Assert.Equal(0, window.DisplayMessage(finalReply));
            Assert.Equal(new[] { "转译", "I'm planting", "我来下包", "英文已复制" }, ReplyTexts(window.Preview).Select(t => t.Text));

            // 3. Dictation failure returns to Idle and clears an unfinished pending original.
            window.SetReplyPhase(ReplyPhase.Recording);
            window.SetReplyPhase(ReplyPhase.Translating);
            var failedReply = new Message(3, 300, Source.Dictation, "我", "中路两个", "")
            {
                PendingTranslation = true,
                OriginalLanguage = CaptionLanguage.Chinese,
                TranslationLanguage = CaptionLanguage.Neutral
            };
            Assert.Equal(0, window.DisplayMessage(failedReply, preview: true));
            Assert.Equal(new[] { "转译", "", "中路两个", "翻译中" }, ReplyTexts(window.Preview).Select(t => t.Text));
            window.SetReplyPhase(ReplyPhase.Idle);
            Assert.Null(window.Preview.Reply);
            Assert.Null(window.Preview.ReplyLine);

            // 4. Stale pending dictation arriving after phase left Translating is ignored.
            Assert.Equal(-1, window.DisplayMessage(failedReply, preview: true));
            Assert.Null(window.Preview.Reply);

            // 5. Partial render logging passes metadata validation without log.invalid.
            var session = new LiveSession(options, new ModelServices("demo"), _ => { }, _ => { }, _ => { }, default)
            {
                Log = writer.NewSession()
            };
            session.CaptionRendered(pendingVoice, 0, overlay: true, previewVisible: true, partial: true);
            session.CaptionRendered(pendingVoice with { PendingTranslation = false, Translation = "小心绕后" }, 0, overlay: true, previewVisible: true);
            var entries = writer.Recent();
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
            Assert.Single(entries, e => e.Code == "caption.render" && e.Matches("partial=True") && e.Matches("duplicate=False"));
            Assert.Single(entries, e => e.Code == "caption.render" && !e.Matches("partial=True") && e.Matches("duplicate=False"));
        }
        finally
        {
            window.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }, 20);
}
