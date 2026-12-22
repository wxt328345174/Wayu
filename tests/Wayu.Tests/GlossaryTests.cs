using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wayu.Tests;

public class GlossaryTests
{
    static LanguagePack Pack => LanguagePack.Default;

    [Fact]
    public void NcIsDictionaryOnlyWithoutChangingNicePhrases()
    {
        foreach (var words in new[] { Pack.Chinese, Pack.HongKongVoice, Pack.JapanVoice })
            Assert.DoesNotContain(words, w => TermBook.Normalize(w) is "nc" or "nice" or "漂亮" or "ナイス" or "瑕疵");
        Assert.Contains("遐思", Pack.Chinese);
        Assert.Contains("遐思", Pack.HongKongVoice);
        foreach (var book in new[] { Pack.HongKong, Pack.Japan })
        {
            foreach (string text in new[] { "nc", "NC!", "Ｎｃ", "gg nc" })
                Assert.Contains(("nc", "漂亮"), book.Match(text, false));
            Assert.Empty(book.Match("nice sync nca", false));
            Assert.Equal(["好枪", "可惜"], book.Match("nice shot, nice try", false).Select(x => x.Target));
        }
        Assert.Equal(("ナイス", "漂亮"), Assert.Single(Pack.Japan.Match("ナイス", false)));
        Assert.Equal(["好枪", "可惜"], Pack.Japan.Match("ナイスショット ナイストライ", false).Select(x => x.Target));
    }

    [Theory]
    [InlineData("瑕疵。", "遐思。")]
    [InlineData(" 瑕疵！ ", " 遐思！ ")]
    [InlineData("瑕疵，你是一突。", "遐思，你是一突。")]
    [InlineData("瑕疵你先上", "遐思你先上")]
    [InlineData("瑕疵，帮我看一下瑕疵", "遐思，帮我看一下瑕疵")]
    [InlineData("这里有瑕疵", "这里有瑕疵")]
    [InlineData("瑕疵太明显了。", "瑕疵太明显了。")]
    [InlineData("瑕疵，你看到了吗", "瑕疵，你看到了吗")]
    [InlineData("遐思，你先走", "遐思，你先走")]
    public void OnlyCorrectClearHushCalls(string input, string expected) =>
        Assert.Equal(expected, Translator.CorrectDictation(input));

    [Fact]
    public void EmbeddedSnapshotIsTheReviewedWorkbook()
    {
        Assert.Equal(LanguageBaseline.Revision, Pack.Data.Revision);
        Assert.Equal(LanguageBaseline.Feishu, Pack.Data.Feishu);
        Assert.Equal(LanguageBaseline.Rows, Pack.Data.Rows.Length);
        Assert.Equal(LanguageBaseline.HongKongWords, Pack.HongKongVoice.Length);
        Assert.Equal(LanguageBaseline.JapanWords, Pack.JapanVoice.Length);
        Assert.Equal(LanguageBaseline.ChineseWords, Pack.Chinese.Length);
        Assert.Contains("闪", Pack.Chinese);
        Assert.Contains("OP", Pack.HongKongVoice);
        Assert.Contains("ジェット", Pack.JapanVoice);
        Assert.DoesNotContain("捷风", Pack.JapanVoice);
        Assert.All(Pack.Data.Prompts.Concat(Pack.Data.Contexts),
            p => Assert.DoesNotContain("without punctuation", p, StringComparison.OrdinalIgnoreCase));
        Assert.All(Pack.Data.Rows, row =>
        {
            foreach (string name in TermBook.Names(row, 3))
            {
                Assert.Contains(row[1], Pack.HongKong.Match(name, false).Select(h => h.Target));
                Assert.Contains(row[1], Pack.Japan.Match(name, false).Select(h => h.Target));
            }
            foreach (string name in TermBook.Names(row, 5))
                Assert.Contains(row[1], Pack.Japan.Match(name, false).Select(h => h.Target));
            foreach (string name in TermBook.Names(row, 1))
            {
                Assert.Contains(row[3], Pack.HongKong.Match(name, true).Select(h => h.Target));
                Assert.Contains(row[5], Pack.Japan.Match(name, true).Select(h => h.Target));
            }
        });
    }

    [Fact]
    public void JettChineseAliasKeepsTheCanonicalTranslationAndBothChineseSpeechHints()
    {
        foreach (bool japan in new[] { false, true })
        {
            var plan = new TranslationPlan(new Options { JapanMode = japan }, Pack);
            foreach (var name in new[] { "捷风", "捷特" })
            {
                Assert.Single(plan.Speech(true).Vocabulary!, word => word == name);
                Assert.Equal(!japan, plan.Speech(false).Vocabulary!.Contains(name));
                Assert.Equal((name, japan ? "ジェット" : "Jett"), Assert.Single(plan.Compose(name + "来了", Source.Dictation).Hits));
            }
            Assert.Equal(("Jett", "捷风"), Assert.Single(plan.Terms.Match("Jett", false)));
        }
    }

    [Fact]
    public void AllNonOverlappingMatchesFollowTheSentence()
    {
        const string text = "Jett A main with OP, Sage and Omen mid, spike down B site, smoke ct and flash market.";
        var (prompt, hits) = new TranslationPlan().Compose(text, Source.Chat);
        Assert.Equal(["捷风","A大","冥驹","贤者","幽影","中路","掉包","B包","烟","警家","闪","市场"],
            hits.Select(x => x.Target));
        Assert.EndsWith("\n" + text, prompt);
        Assert.Equal(("OP", "冥驹"), Assert.Single(Pack.HongKong.Match("stop ＯＰ Operator", false)));
        Assert.Equal(("A main", "A大"), Assert.Single(Pack.HongKong.Match("a   MAIN", false)));
        Assert.Equal(("拆包", "defuse"), Assert.Single(Pack.HongKong.Match("拆包", true)));
        Assert.Equal(("大狙", "Operator"), Assert.Single(Pack.HongKong.Match("大狙", true)));
        Assert.Empty(Pack.HongKong.Match("stop flashbang middle jetting", false));
        Assert.Empty(Pack.HongKong.Match("took 120 cover me don't swing", false));
        Assert.Empty(Pack.HongKong.Match("ジェット", false));
        Assert.Empty(Pack.HongKong.Match("捷风", false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TreeHouseAddsOnlyAChineseRecognitionHint(bool japan)
    {
        var pack = new LanguagePack(Pack.Data with { Rows = [["点位", "中路", "", "mid", "", "ミッド", ""]] });
        var plan = new TranslationPlan(new Options { JapanMode = japan }, pack);
        Assert.Equal(["中路", "树屋"], plan.Speech(true).Vocabulary!);
        Assert.Equal(japan ? new[] { "ミッド", "mid" } : ["mid", "中路", "树屋"], plan.Speech(false).Vocabulary!);
        Assert.Equal(["中路"], pack.Chinese);
        Assert.Equal(["mid", "中路"], pack.HongKongVoice);
        Assert.Empty(plan.Terms.Match("树屋", true));
    }

    [Fact]
    public void SupplementalHintNeverDuplicatesOrDisplacesPackWords()
    {
        var pack = new LanguagePack(Pack.Data with { Rows = [["测试", "甲", "树屋", "one", "", "一", ""]] });
        var plan = new TranslationPlan(resources: pack);
        Assert.Equal(["甲", "树屋"], plan.Speech(true).Vocabulary!);
        Assert.Equal(["one", "甲", "树屋"], plan.Speech(false).Vocabulary!);

        var rows = Enumerable.Range(0, LanguagePack.MaxSpeechWords / 2)
            .Select(i => new[] { "测试", $"词{i}", "", $"Term{i}", "", "テスト", "" }).ToArray();
        var full = new LanguagePack(Pack.Data with { Rows = rows });
        Assert.Equal(2000, full.HongKongVoice.Length);
        Assert.Equal(full.HongKongVoice, new TranslationPlan(resources: full).Speech(false).Vocabulary!);
        rows[0][2] = "额外别名";
        Assert.Throws<InvalidDataException>(() => new LanguagePack(Pack.Data with { Rows = rows }));
    }

    [Fact]
    public void VocabularyAndMatchesAreNotCutToOldLimits()
    {
        var many = Enumerable.Range(0, 420)
            .Select(i => new[] { "测试", $"词{i}", "", $"DistinctWord{i}", "", $"コトバ{i}", "" }).ToArray();
        var pack = new LanguagePack(Pack.Data with { Rows = many });
        Assert.Equal(840, pack.HongKongVoice.Length);
        var plan = new TranslationPlan(resources: pack);
        var (prompt, hits) = plan.Compose(string.Join(' ', many.Take(70).Select(r => r[1])), Source.Dictation);
        Assert.Equal(70, hits.Count);
        Assert.Contains("词69 -> DistinctWord69", prompt);
        Assert.True(prompt.IndexOf(plan.Instruction(Source.Dictation), StringComparison.Ordinal) > 1200);
    }

    [Fact]
    public void ConflictOrMissingDestinationDoesNotInventATranslation()
    {
        string[][] rows = [["测试","一","","One","same","",""],["测试","二","","Two","SAME","二つ",""],
                           ["测试","三","","Three","same","",""]];
        var book = new TermBook(rows, true);
        Assert.Empty(book.Match("same", false));
        Assert.Empty(book.Match("一", true));
        Assert.Equal(("二","二つ"), Assert.Single(book.Match("二", true)));
    }

    [Fact]
    public void BrokenSchemaAndIncompatibleVocabularyAreRejectedWithoutTruncation()
    {
        var data = Pack.Data;
        foreach (var invalid in new[] {
            data with { Schema = 2 }, data with { Revision = 0 }, data with { Prompts = ["missing"] },
            data with { Contexts = ["test", "test", new string('x', 401)] },
            data with { Rows = [["missing columns"]] },
            data with { Rows = [["x","甲","","a b c d e f g h","","",""]] },
            data with { Rows = [["x",new string('甲',16),"","word","","",""]] }
        }) Assert.Throws<InvalidDataException>(() => new LanguagePack(invalid));
    }

    static byte[] Sign(ECDsa key, LanguageData data)
    {
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionMode.Compress, true))
            JsonSerializer.Serialize(zip, data);
        var payload = buffer.ToArray();
        return [.. key.ExportSubjectPublicKeyInfo(), .. key.SignData(payload, HashAlgorithmName.SHA256), .. payload];
    }

    [Fact]
    public void OnlyNewerSignedSnapshotsApplyAndExistingPlansAreStable()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trusted = key.ExportSubjectPublicKeyInfo();
        var data = Pack.Data with { Revision = Pack.Data.Revision + 1, Prompts = ["new","jp","en","ja"] };
        string path = Path.GetTempFileName();
        (LanguagePack Pack, string State) Load() => LanguagePack.Load(path, Pack, trusted);
        void Fallback(byte[] raw, string state)
        {
            File.WriteAllBytes(path, raw);
            Assert.Equal((Pack, state), Load());
        }
        try
        {
            var original = new TranslationPlan(resources: Pack);
            Fallback([], "invalid");
            Fallback(Sign(other, data), "invalid");
            Fallback(Sign(key, data with { Schema = 9 }), "invalid");
            Fallback(Sign(key, Pack.Data), "older");
            var update = Sign(key, data);
            update[^1] ^= 1;
            Fallback(update, "signature");
            using (var file = File.Create(path)) file.SetLength(16 * 1024 * 1024 + 1);
            Assert.Equal((Pack, "oversize"), Load());
            File.WriteAllBytes(path, Sign(key, data));
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal((Pack, "unreadable"), Load());
            var (updated, status) = Load();
            Assert.Equal("updated", status);
            var second = new TranslationPlan(resources: updated);
            File.Delete(path);
            Assert.Equal((Pack, "builtin"), Load());
            Assert.Equal("new", second.Instruction(Source.Chat));
            Assert.NotEqual("new", original.Instruction(Source.Chat));
        }
        finally { File.Delete(path); }
    }

    internal static LanguagePack VerifyAuthoringOutput(string path)
    {
        var (pack, state) = LanguagePack.Load(path);
        if (state == "updated")
        {
            Assert.True(pack.Data.Revision > Pack.Data.Revision);
            return pack;
        }
        // Production deliberately ignores valid signatures at or below the
        // baseline. Only the very same signed artifact may pass this offline check.
        Assert.Equal("older", state);
        using var embedded = typeof(LanguagePack).Assembly.GetManifestResourceStream("Wayu.Language");
        Assert.NotNull(embedded);
        using var candidate = File.OpenRead(path);
        Assert.Equal(embedded.Length, candidate.Length);
        Assert.Equal(SHA256.HashData(embedded), SHA256.HashData(candidate));
        return pack;
    }

    [Fact]
    public void OptionalAuthoringOutputIsAcceptedByThePinnedKey()
    {
        if (Environment.GetEnvironmentVariable("WAYU_TEST_LANGUAGE_PACK") is not { Length: > 0 } path) return;
        var pack = VerifyAuthoringOutput(path);
        Assert.True(pack.Data.Feishu > 0);
        Assert.NotEmpty(pack.Data.Rows);
        Assert.Equal(pack.Data.Prompts[0], new TranslationPlan(resources: pack).Instruction(Source.Chat));
        if (Environment.GetEnvironmentVariable("WAYU_TEST_LANGUAGE_SAMPLE") == "1")
            Assert.StartsWith("Offline test ", pack.Data.Prompts[0]);
    }

    [Fact]
    public void UnicodeLineBreaksCannotCreateSpuriousLogRows()
    {
        var content = LogEntry.FormatContent("one\u0085two\u2028three\u2029four");
        Assert.Equal("original=\"one\\u0085two\\u2028three\\u2029four\"", content);
        Assert.Equal("log.invalid", LogEntry.Create("test", 1, "INFO", "language.test", "", "hello\u2028world").Code);
    }

    [Theory]
    [InlineData("pack=updated revision=2 feishu=348 japan=False terms=101", true)]
    [InlineData("source=Chat decision=Translate reason=half foreign=2 total=4", true)]
    [InlineData("source=Chat decision=ShowOriginal reason=minority foreign=1 total=4", true)]
    [InlineData("model=custom hits=12 promptChars=721 structured=False", true)]
    [InlineData("model=private-model", false)]
    [InlineData("words=secret", false)]
    [InlineData("terms=OP", false)]
    [InlineData("pack=path", false)]
    [InlineData("prompt=secret", false)]
    public void LanguageDiagnosticsOnlyAllowSafeMetadata(string fields, bool accepted)
    {
        var entry = LogEntry.Create("test", 1, "INFO", "language.test", fields);
        Assert.Equal(accepted, entry.Code == "language.test");
    }
}
