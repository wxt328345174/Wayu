using System.Net.Http;
using System.Runtime.InteropServices;
using KeyInput = Wayu.DirectSender.KeyInput;

namespace Wayu.Tests;

public partial class VoiceTests
{
    static string KeyBatch(KeyInput[] keys) =>
        string.Join(' ', keys.Select(key => $"{key.Key:X2}/{key.Flags}"));

    [Theory]
    [InlineData("等我", "Wait for me", false)]
    [InlineData("117。", "117", true)]
    [InlineData("Go B", "Go B", true)]
    public async Task DirectSendStartsAfterCopyAndDisplayAndNormalPressStillOnlyCopies(string input, string output, bool originalOnly)
    {
        Assert.Equal(40, Marshal.SizeOf<KeyInput>());
        Assert.Equal(8, Marshal.OffsetOf<KeyInput>(nameof(KeyInput.Key)));
        Assert.Equal(12, Marshal.OffsetOf<KeyInput>(nameof(KeyInput.Flags)));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript(input) : Translated("Wait for me."))));
        List<string> trace = [];
        List<Message> messages = [];
        var options = new Options { TextEnabled = false, DictationEnabled = true, DirectSendEnabled = true };
        var session = new LiveSession(options, new("test", client: http), m =>
        {
            messages.Add(m);
            trace.Add($"display {m.Id} {clipboard.Writes.Count}");
        }, _ => { }, Assert.Fail, default)
        {
            ReplySender = new(keys =>
            {
                trace.Add(KeyBatch(keys));
                return (uint)keys.Length;
            }, (ms, _) => { trace.Add($"wait {ms}"); return Task.CompletedTask; }),
            ReplyKeysFinished = (id, ok) => trace.Add($"done {id} {ok}")
        };
        Assert.False(session.ReadsChat);
        await session.TranslateReplyAsync(Spoken(), presses.Begin());
        await session.TranslateReplyAsync(Spoken(), presses.Begin(directSend: true));
        await session.TranslateReplyAsync(Spoken(), presses.Begin());
        Assert.Equal(new[] {
            "display 1 1", "display 2 2", "0D/0 0D/2", "wait 30",
            "11/0 56/0 56/2 11/2", "wait 20", "0D/0 0D/2", "done 2 True", "display 3 3"
        }, trace);
        Assert.All(messages, m =>
        {
            Assert.Equal(CopyResult.Copied, m.Copy);
            Assert.Equal(originalOnly, m.OriginalOnly);
            Assert.Equal(originalOnly ? output : input, m.Original);
            Assert.Equal(output, m.Translation);
        });
        Assert.All(clipboard.Writes, text => Assert.Equal(output, text));
        Assert.Equal(originalOnly ? 3 : 4, session.Translator.Stats.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedKeyRespectsTheSessionToggleWithoutUpgradingAnEarlierPress(bool startEnabled)
    {
        var config = new Options
        {
            DictationEnabled = true, DictationKey = 'G', DirectSendKey = 'G', DirectSendEnabled = startEnabled
        };
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        bool down = false;
        var keys = new MicrophoneKeys(config, key => key == 'G' && down);
        DictationRequest Press(LiveSession current)
        {
            var token = current.DirectSendToken;
            Assert.Null(keys.Next(token));
            down = true;
            Assert.Equal(Source.Dictation, keys.Next(token));
            var result = presses.Begin(keys.Number, keys.DirectSend, token);
            down = false;
            Assert.Equal(Permit.Released, keys.Check());
            return result;
        }
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript("等我") : Translated("Wait for me."))));
        List<Message> messages = [];
        List<string> batches = [];
        var session = new LiveSession(config, new("test", client: http), messages.Add, _ => { }, Assert.Fail, default)
        {
            ReplySender = new(batch => { batches.Add(KeyBatch(batch)); return (uint)batch.Length; },
                (_, _) => Task.CompletedTask)
        };
        var pending = Press(session);
        Assert.Equal(startEnabled, pending.DirectSend);
        session.DirectSendEnabled = false;
        session.DirectSendEnabled = true;
        await session.TranslateReplyAsync(Spoken(), pending);
        Assert.Empty(batches);
        await session.TranslateReplyAsync(Spoken(), Press(session));
        session.DirectSendEnabled = false;
        await session.TranslateReplyAsync(Spoken(), Press(session));
        Assert.Equal(new[] { "0D/0 0D/2", "11/0 56/0 56/2 11/2", "0D/0 0D/2" }, batches);
        Assert.Equal(3, clipboard.Writes.Count);
        Assert.Equal(3, messages.Count);
        Assert.All(messages, m => Assert.Equal(CopyResult.Copied, m.Copy));
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(20, 2)]
    public async Task SwitchingDirectSendOffAndOnCancelsOnlyRemainingKeys(int toggleAt, int expected)
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript("等我") : Translated("Wait for me."))));
        int batches = 0;
        List<Message> messages = [];
        List<bool> results = [];
        LiveSession session = null!;
        session = new LiveSession(new() { DictationEnabled = true, DirectSendEnabled = true },
            new("test", client: http), messages.Add, _ => { }, Assert.Fail, default)
        {
            ReplySender = new(batch => { batches++; return (uint)batch.Length; }, (ms, _) =>
            {
                if (toggleAt == ms)
                {
                    session.DirectSendEnabled = false;
                    session.DirectSendEnabled = true;
                }
                return Task.CompletedTask;
            }),
            ReplyKeysFinished = (_, complete) => results.Add(complete)
        };
        var request = presses.Begin(directSend: true, sendToken: session.DirectSendToken);
        await session.TranslateReplyAsync(Spoken(), request);
        Assert.True(request.Current);
        Assert.Equal(expected, batches);
        Assert.False(Assert.Single(results));
        Assert.Equal(Assert.Single(clipboard.Writes), Assert.Single(messages).Translation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputFailureReportsIncompleteWithoutRetryingOrRemovingTheTranslation(bool throws)
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript("等我") : Translated("Wait for me."))));
        List<Message> messages = [];
        List<(long, bool)> results = [];
        int attempts = 0;
        var session = new LiveSession(new() { DictationEnabled = true, DirectSendEnabled = true },
            new("test", client: http), messages.Add, _ => { }, Assert.Fail, default)
        {
            ReplySender = new(_ =>
            {
                attempts++;
                if (throws) throw new InvalidOperationException();
                return 0;
            }, (_, _) => Task.CompletedTask),
            ReplyKeysFinished = (id, ok) => results.Add((id, ok))
        };
        await session.TranslateReplyAsync(Spoken(), presses.Begin(directSend: true));
        Assert.Equal(1, attempts);
        var reply = Assert.Single(messages);
        Assert.Equal(CopyResult.Copied, reply.Copy);
        Assert.Equal(Assert.Single(clipboard.Writes), reply.Translation);
        Assert.Equal((reply.Id, false), Assert.Single(results));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("japan")]
    [InlineData("changed")]
    [InlineData("busy")]
    [InlineData("disabled", "hello")]
    [InlineData("japan", "117")]
    [InlineData("changed", "117")]
    [InlineData("busy", "hello")]
    [InlineData("command", "／all wait")]
    [InlineData("error")]
    public async Task NoKeysUnlessDirectCopySucceeds(string scenario, string input = "等等")
    {
        var clipboard = new MemoryClipboard { Busy = scenario == "busy" ? 5 : 0 };
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript(input) :
            scenario == "error" ? new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests) :
            Translated(scenario == "japan" ? "待って" : "Wait."))));
        var options = new Options
        {
            DictationEnabled = true, DirectSendEnabled = scenario != "disabled", JapanMode = scenario == "japan"
        };
        int batches = 0, results = 0;
        List<Message> messages = [];
        var session = new LiveSession(options, new("test", client: http), messages.Add, _ => { }, _ => { }, default)
        {
            ReplySender = new(_ => { batches++; return 0; }, Task.Delay),
            ReplyKeysFinished = (_, _) => results++
        };
        var request = presses.Begin(directSend: true);
        if (scenario == "changed") clipboard.Sequence++;
        await session.TranslateReplyAsync(Spoken(), request);
        Assert.Equal((0, 0), (batches, results));
        if (scenario == "error") Assert.Empty(messages);
        else Assert.Equal(scenario switch
        {
            "command" => CopyResult.Command,
            "busy" => CopyResult.Busy,
            "changed" => CopyResult.Changed,
            _ => CopyResult.Copied
        }, Assert.Single(messages).Copy);
        if (scenario is "busy" or "changed" or "command") Assert.Empty(clipboard.Writes);
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(30, false)]
    [InlineData(20, true)]
    [InlineData(20, false)]
    public async Task NewPressOrPauseStopsRemainingBatchesWithoutClearingTheReply(int atMs, bool pause)
    {
        using var stop = new CancellationTokenSource();
        using var presses = new DictationPresses(new MemoryClipboard(), stop.Token);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript("等一下") : Translated("Wait."))));
        List<Message> messages = [];
        List<string> batches = [];
        var session = new LiveSession(new() { DictationEnabled = true, DirectSendEnabled = true },
            new("test", client: http), messages.Add, _ => { }, Assert.Fail, stop.Token)
        {
            ReplySender = new(keys =>
            {
                batches.Add(KeyBatch(keys));
                return (uint)keys.Length;
            }, (ms, _) =>
            {
                if (ms == atMs)
                {
                    if (pause) stop.Cancel();
                    else presses.Begin();
                }
                return Task.CompletedTask;
            }),
            ReplyKeysFinished = (_, _) => Assert.Fail("Canceled sequence cannot update the reply")
        };
        await session.TranslateReplyAsync(Spoken(), presses.Begin(directSend: true));
        Assert.Equal("Wait", Assert.Single(messages).Translation);
        Assert.Equal(atMs == 30 ? 1 : 2, batches.Count);
    }

    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(0, 1, "0D/2")]
    [InlineData(1, 0, "")]
    [InlineData(1, 1, "11/2")]
    [InlineData(1, 2, "56/2 11/2")]
    [InlineData(1, 3, "11/2")]
    [InlineData(2, 0, "")]
    [InlineData(2, 1, "0D/2")]
    public async Task IncompleteBatchOnlyReleasesKeysAlreadyPressed(int index, uint inserted, string releases)
    {
        List<KeyInput[]> batches = [];
        var sender = new DirectSender(keys =>
        {
            batches.Add(keys);
            return batches.Count == index + 1 ? inserted : (uint)keys.Length;
        }, (_, _) => Task.CompletedTask);
        Assert.False(await sender.SendAsync(default));
        Assert.Equal(index + (inserted == 0 ? 1 : 2), batches.Count);
        Assert.All(batches.SelectMany(x => x), input => Assert.Equal(1u, input.Type));
        if (inserted != 0) Assert.Equal(releases, KeyBatch(batches[^1]));
    }
}
