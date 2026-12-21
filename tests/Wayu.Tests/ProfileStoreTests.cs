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
    string Read(string file) => File.ReadAllText(PathOf(file));
    void Write(string file, string text) => File.WriteAllText(PathOf(file), text);
    ProfileStore Store() => new(Home, Backups);
    public void Dispose() => root.Delete(true);

    const string Prompts = """{"Schema":1,"JapanMode":true,"EnglishPrompt":"legacy-only","Defaults":{"x":"old"}}""";
    const string Glossary = """{"Schema":1,"Terms":[{"Id":"custom"}]}""";

    [Fact]
    public void NewInstallSavesOnlyGeneralSettings()
    {
        var store = Store();
        var options = store.Open();
        Assert.True(options.TextEnabled && options.TeamVoiceEnabled && options.DictationEnabled);
        Assert.Equal(ModelAccounts.Defaults(), options.Services);
        Assert.Empty(root.GetFileSystemInfos());
        store.Save(options);
        store.Save(options);
        Assert.Equal("settings.json", Assert.Single(root.GetFileSystemInfos()).Name);
        Assert.Equal(options, Store().Open());
        AssertNoLanguageOverrides(Read("settings.json"));
    }

    static void AssertNoLanguageOverrides(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("SettingsSchema").GetInt32());
        foreach (string prop in new[] { "EnglishPrompt", "JapanesePrompt", "HongKongRules", "JapanRules",
            "PersonalTerms", "PromptDefaults", "TeamVoiceLanguage", "TermStyle", "ProfileRevision" })
            Assert.False(doc.RootElement.TryGetProperty(prop, out _), prop);
        Assert.DoesNotContain("legacy-only", json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MigratesOnlyModeOnceAndPreservesGeneralSettingsAndRollbackFiles(bool japan)
    {
        var services = ModelAccounts.Defaults();
        var translation = services.Translation with { Credential = Guid.NewGuid() };
        services = services with { Translation = translation };
        var old = new Options
        {
            Services = services, SavedModels = new() { ["mt:deepseek"] = translation },
            Font = 21, PauseKey = 118, Chat = new(10, 20, 320, 160), ChatDisplay = "display-test",
            JapanMode = !japan, TextEnabled = false, TeamVoiceEnabled = true, DictationEnabled = false,
            ChatNickname = "test-name", TeamInput = "test-cable", Microphone = "test-mic"
        };
        var settings = JsonSerializer.SerializeToNode(old)!.AsObject();
        settings["ProfileRevision"] = Guid.NewGuid().ToString("N");
        settings["EnglishPrompt"] = "legacy-only";
        settings["JapanesePrompt"] = "legacy-only";
        settings["HongKongRules"] = new JsonObject { ["VoiceWords"] = "legacy-only" };
        settings["JapanRules"] = new JsonObject { ["UseTerms"] = false };
        settings["PersonalTerms"] = new JsonArray("legacy-only");
        settings["TermStyle"] = "english";
        settings["TeamVoiceLanguage"] = "en";
        var prompts = JsonNode.Parse(Prompts)!;
        prompts["JapanMode"] = japan;
        Write("prompts.json", prompts.ToJsonString());
        Write("glossary.json", Glossary);
        Write("settings.json", settings.ToJsonString());
        Write("settings.previous.json", "older-build");

        var store = Store();
        var current = store.Open();
        Assert.Null(current.ProfileNotice);
        Assert.Equal(japan, current.JapanMode);
        Assert.False(current.ReadsChat);
        Assert.Equal(translation, current.SavedModels!["mt:deepseek"]);
        Assert.Equal(old with { JapanMode = japan, SavedModels = current.SavedModels }, current);
        AssertNoLanguageOverrides(Read("settings.json"));
        string backup = Assert.Single(Directory.GetDirectories(Backups));
        Assert.Equal(settings.ToJsonString(), File.ReadAllText(Path.Combine(backup, "settings.json")));
        Assert.Equal("older-build", Read("settings.previous.json"));

        store.Save(current with { JapanMode = !japan, TextEnabled = true });
        var reopened = Store().Open();
        Assert.Equal(!japan, reopened.JapanMode);
        Assert.Equal(japan, reopened.ReadsChat);
        Assert.Equal(services, reopened.Services);
        AssertNoLanguageOverrides(Read("settings.previous.json"));
        AssertNoLanguageOverrides(Read("settings.json"));
        Assert.Equal(prompts.ToJsonString(), Read("prompts.json"));
        Assert.Equal(Glossary, Read("glossary.json"));
        Assert.Single(Directory.GetDirectories(Backups));
        Assert.Equal("settings.json", Path.GetFileName(Assert.Single(Directory.GetFiles(backup))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("""{"Schema":1,"JapanMode":"false"}""")]
    [InlineData("""{"Schema":42,"JapanMode":false}""")]
    public void MissingOrUnreadablePersonalFilesCannotBlockGeneralSettings(string? prompts)
    {
        Write("settings.json", """{"JapanMode":true,"Model":"hy-mt3-plus","EnglishPrompt":"legacy-only"}""");
        if (prompts != null) Write("prompts.json", prompts);
        Write("glossary.json", "{");
        var store = Store();
        var options = store.Open();
        Assert.Null(options.ProfileNotice);
        Assert.True(options.JapanMode);
        Assert.False(options.NeedsMicrophone || options.TeamVoiceEnabled);
        Assert.Null(options.Services); // Preserve the existing legacy credential migration path.
        Assert.Equal("hy-mt3-plus", options.Model);
        store.Save(options with { Font = 24 });
        Assert.Equal(24, Store().Open().Font);
        AssertNoLanguageOverrides(Read("settings.json"));
        if (prompts == null) Assert.False(File.Exists(PathOf("prompts.json")));
        else Assert.Equal(prompts, Read("prompts.json"));
        Assert.Equal("{", Read("glossary.json"));
    }

    [Fact]
    public void MissingSettingsDoNotRestoreCredentialsOrAudioConsentFromOldBackups()
    {
        Write("prompts.json", Prompts);
        Write("settings.previous.json", """{"CableVoiceEnabled":true,"DictationEnabled":true,"Model":"hy-mt3-lite"}""");
        var options = Store().Open();
        Assert.True(options.JapanMode);
        Assert.False(options.TeamVoiceEnabled || options.DictationEnabled);
        Assert.Equal(ModelAccounts.Defaults(), options.Services);
        Assert.Equal(Prompts, Read("prompts.json"));
        AssertNoLanguageOverrides(Read("settings.json"));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"SettingsSchema":2,"DictationEnabled":true}""")]
    [InlineData("""{"SettingsSchema":{},"CableVoiceEnabled":true}""")]
    public void BrokenOrFutureSettingsStayReadOnly(string json)
    {
        Write("settings.json", json);
        Write("prompts.json", Prompts);
        var store = Store();
        var settings = store.Open();
        Assert.Contains("暂停保存", settings.ProfileNotice);
        Assert.False(settings.NeedsMicrophone || settings.TeamVoiceEnabled);
        Assert.Throws<IOException>(() => store.Save(settings));
        Assert.Equal(json, Read("settings.json"));
        Assert.Equal(Prompts, Read("prompts.json"));
        Assert.False(Directory.Exists(Backups));
    }

    [Fact]
    public void AStaleWindowCannotOverwriteAnotherSave()
    {
        var first = Store();
        var second = Store();
        var original = first.Open();
        second.Save(second.Open() with { JapanMode = true });
        Assert.Throws<IOException>(() => first.Save(original));
        Assert.True(Store().Open().JapanMode);
    }

    [Fact]
    public void FailedFinalWriteLeavesPreviousSettingsInPlace()
    {
        var store = Store();
        var original = new Options { JapanMode = true, Services = ModelAccounts.Defaults() };
        store.Save(original);
        using (File.Open(PathOf("settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => store.Save(original with { JapanMode = false }));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(original, Store().Open());
        Assert.Empty(root.GetFiles("*.tmp"));
        store.Save(original with { JapanMode = false });
        Assert.False(Store().Open().JapanMode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolvesPendingLegacyTransactionBeforeImportingTheMode(bool committed)
    {
        string id = $"20261220-123456-{Guid.NewGuid():N}";
        string folder = Directory.CreateDirectory(Path.Combine(Backups, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "prompts.json"), Prompts);
        File.WriteAllText(Path.Combine(folder, "glossary.json.absent"), "");
        File.WriteAllText(Path.Combine(folder, "personal.json"), "{}");
        Write("profile.pending", id);
        Write("settings.json", committed ? JsonSerializer.Serialize(new { ProfileRevision = id }) : "{}");
        Write("prompts.json", """{"Schema":1,"JapanMode":false}""");
        Write("glossary.json", Glossary);
        var options = Store().Open();
        Assert.Null(options.ProfileNotice);
        Assert.Equal(!committed, options.JapanMode);
        Assert.False(File.Exists(PathOf("profile.pending")));
        Assert.Equal(committed, File.Exists(PathOf("glossary.json")));
        Assert.Equal(committed, File.Exists(Path.Combine(folder, "personal.json")));
        Assert.Equal(!committed, File.Exists(Path.Combine(folder, "uncommitted.json")));
        Assert.Equal(options.JapanMode, Store().Open().JapanMode);
    }

    [Fact]
    public void IncompleteRollbackIsNotAppliedPartially()
    {
        string id = Guid.NewGuid().ToString("N");
        string folder = Directory.CreateDirectory(Path.Combine(Backups, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "prompts.json"), Prompts);
        File.WriteAllText(Path.Combine(folder, "personal.json"), "{}");
        Write("profile.pending", id);
        Write("settings.json", "{}");
        Write("prompts.json", "in-progress");
        var store = Store();
        var options = store.Open();
        Assert.Throws<IOException>(() => store.Save(options));
        Assert.Equal("in-progress", Read("prompts.json"));
        Assert.Equal(id, Read("profile.pending"));
        Assert.Equal("{}", Read("settings.json"));
    }
}
