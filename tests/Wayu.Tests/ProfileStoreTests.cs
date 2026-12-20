using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wayu.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("WayuProfile-");
    string Home => root.FullName;
    string Backups => Path.Combine(Home, "history");
    string PathOf(string file) => Path.Combine(Home, file);
    ProfileStore Store() => new(Home, Backups);
    public void Dispose() => root.Delete(true);

    static Options Example() => new()
    {
        JapanMode = true, EnglishPrompt = "hk-custom", JapanesePrompt = "jp-custom",
        HongKongRules = new() { ChatPrompt = "chat", VoiceWords = "台词", UseHotwords = false },
        JapanRules = new() { VoicePrompt = "訳文", TranslationHistory = false, DictationWords = "台词" },
        PersonalTerms = [new("test", "地图点位", "二楼", "heaven", "ヘブン", Hotword: true)],
        Services = ModelAccounts.Defaults(), ChatNickname = "synthetic-name", Microphone = "synthetic-device"
    };
    static void Verify(Options o)
    {
        var expected = Example();
        Assert.Equal(expected.EnglishPrompt, o.EnglishPrompt);
        Assert.Equal(expected.JapanesePrompt, o.JapanesePrompt);
        Assert.Equal(expected.HongKongRules, o.HongKongRules);
        Assert.Equal(expected.JapanRules, o.JapanRules);
        Assert.Equal(expected.PersonalTerms, o.PersonalTerms);
        Assert.True(o.JapanMode);
    }

    [Fact]
    public void MigratesOnceAndOldReleaseCannotEraseNewFields()
    {
        string old = JsonSerializer.Serialize(Example());
        File.WriteAllText(PathOf("settings.json"), old);
        var migrated = Store().Open();
        Verify(migrated);
        Assert.Null(migrated.ProfileNotice);
        Assert.Equal(TranslationPlan.JapanesePrompt, migrated.PromptDefaults!["jp/out/llm"]);
        Assert.Equal(Lexicon.DefaultEnglishPrompt, migrated.PromptDefaults["hk/out/llm"]);
        var first = Assert.Single(Directory.GetDirectories(Backups));
        Assert.Equal(old, File.ReadAllText(Path.Combine(first, "settings.json")));
        Assert.Contains("jp-custom", File.ReadAllText(PathOf("prompts.json")));
        Assert.DoesNotContain("jp-custom", File.ReadAllText(PathOf("glossary.json")));
        var active = Store();
        var options = active.Open();
        Verify(options);
        options.Font = 21;
        active.Save(options);
        Assert.Single(Directory.GetDirectories(Backups));
        Assert.True(File.Exists(PathOf("settings.previous.json")));
        // A pre-Japan binary recognizes the English prompt, but no other new fields.
        File.WriteAllText(PathOf("settings.json"), """{"EnglishPrompt":"from-old","Font":20}""");
        var upgraded = Store().Open();
        Assert.Equal("from-old", upgraded.EnglishPrompt);
        Assert.Equal(20, upgraded.Font);
        Verify(upgraded with { EnglishPrompt = "hk-custom" });
        Assert.Equal("hk-custom", PersonalProfile.Parse(File.ReadAllText(Path.Combine(first, "personal.json"))).Prompts.EnglishPrompt);
    }

    [Fact]
    public void RemovedSidecarsRecoverEvenAfterOldSettingsHaveBeenSaved()
    {
        Store().Save(Example());
        File.WriteAllText(PathOf("settings.json"), "{}");
        File.WriteAllText(PathOf("prompts.json"), "{");
        File.Delete(PathOf("glossary.json"));
        var restored = Store().Open();
        Verify(restored);
        Assert.Contains("恢复", restored.ProfileNotice);
        Verify(Store().Open());
        Assert.Contains(Directory.GetDirectories(Backups), f => File.Exists(Path.Combine(f,"prompts.json")) &&
            File.ReadAllText(Path.Combine(f,"prompts.json")) == "{");
    }

    [Fact]
    public void BrokenSettingsCannotEraseSidecarsOrReviveAudioConsent()
    {
        Store().Save(Example() with { DictationEnabled = true });
        File.WriteAllText(PathOf("settings.json"), "{");
        var store = Store();
        var readable = store.Open();
        Verify(readable);
        Assert.False(readable.NeedsMicrophone);
        Assert.Throws<IOException>(() => store.Save(readable));
        Assert.Equal("{", File.ReadAllText(PathOf("settings.json")));
        File.Delete(PathOf("settings.json"));
        var restored = Store().Open();
        Verify(restored);
        Assert.False(restored.NeedsMicrophone);
    }

    [Fact]
    public void NewSchemaStaysUntouchedAndBlocksIncompatibleWrites()
    {
        Store().Save(Example());
        var path = PathOf("glossary.json");
        const string future = """{"Schema":42,"Terms":[]}""";
        File.WriteAllText(path, future);
        var store = Store();
        var options = store.Open();
        Assert.Contains("暂停保存", options.ProfileNotice);
        Assert.Throws<IOException>(() => store.Save(options));
        Assert.Equal(future, File.ReadAllText(path));
    }

    [Fact]
    public void FailedFinalWriteRollsBackBothPersonalFiles()
    {
        var store = Store();
        var options = Example();
        store.Save(options);
        using (File.Open(PathOf("settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => store.Save(options with { JapanesePrompt = "failed", PersonalTerms = [] }));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Verify(Store().Open());
        Assert.False(File.Exists(PathOf("profile.pending")));
    }

    [Fact]
    public void InterruptedWriteIsRecoveredAtNextOpen()
    {
        Store().Save(Example());
        string id = Guid.NewGuid().ToString("N");
        string folder = Directory.CreateDirectory(Path.Combine(Backups,id)).FullName;
        foreach (var name in new[] { "prompts.json", "glossary.json" })
            File.Copy(PathOf(name), Path.Combine(folder, name));
        File.WriteAllText(Path.Combine(folder, "personal.json"), PersonalProfile.From(new()).Export());
        File.WriteAllText(PathOf("profile.pending"), id);
        File.WriteAllText(PathOf("prompts.json"), JsonSerializer.Serialize(PromptFile.From(new())));
        Verify(Store().Open());
        Assert.False(File.Exists(PathOf("profile.pending")));
    }

    [Fact]
    public void AutomaticSnapshotOmitsAccountsAndPrivateDeviceMetadata()
    {
        var original = Example();
        original.PromptDefaults = new() { ["jp/out/llm"] = "previous" };
        Store().Save(original);
        string json = File.ReadAllText(Path.Combine(Assert.Single(Directory.GetDirectories(Backups)), "personal.json"));
        var updated = Store().Open();
        Verify(updated);
        Assert.Null(updated.ProfileNotice);
        Assert.Equal("previous", updated.PromptDefaults!["jp/out/llm"]);
        foreach (var forbidden in new[] { "Credential", "Services", "synthetic-name", "synthetic-device", "BillingKeyId" })
            Assert.DoesNotContain(forbidden, json);
        var restored = new Options { ChatNickname = "another" };
        PersonalProfile.Parse(json).Apply(restored);
        Verify(restored);
        Assert.Equal("previous", restored.PromptDefaults!["jp/out/llm"]);
        Assert.Equal("another", restored.ChatNickname);
        var broken = JsonNode.Parse(json)!;
        broken["Prompts"]!["JapanRules"]!["TermTemplate"] = "missing markers";
        Assert.Throws<InvalidDataException>(() => PersonalProfile.Parse(broken.ToJsonString()));
    }

    [Theory]
    [InlineData("旧版ジェット🎤", "新版ジェット🌟")]
    [InlineData("one\n{原词}", "two\n{译词}")]
    [InlineData("", "hello")]
    public void DiffPreservesBothTextsAndHighlightsChanges(string mine, string current)
    {
        var runs = PromptDifference.Compare(mine, current).ToArray();
        Assert.Equal(mine, string.Concat(runs.Where(x => x.Side <= 0).Select(x => x.Text)));
        Assert.Equal(current, string.Concat(runs.Where(x => x.Side >= 0).Select(x => x.Text)));
        Assert.Contains(runs, x => x.Side == 1);
        Assert.All(runs, x => Assert.DoesNotContain("�", x.Text));
    }
}
