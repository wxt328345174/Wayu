using System.IO;

namespace Wayu.Tests;

public sealed class LogExportTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("WayuTests-");
    string Destination => Path.Combine(folder.FullName, "selected.log");

    public void Dispose()
    {
        foreach (var file in folder.GetFiles()) file.Delete();
        folder.Delete();
    }

    [Fact]
    public async Task ReadsRotatedFilesBeyondPreviewAndWaitsForPendingMarker()
    {
        using var writer = new LogWriter(folder.FullName, 18000);
        var other = writer.NewSession();
        var log = writer.NewSession();
        log.Info("test.before");
        writer.Mark();
        for (int i = 1; i <= 300; i++) log.Info("test.message", $"msg={i}");
        writer.Mark();
        // Allow the first burst to drain without exceeding the bounded channel.
        for (int i = 0; i < 100 && writer.FlushedMarker < 2; i++) await Task.Delay(25);
        Assert.Equal(2, writer.FlushedMarker);
        other.Info("test.unrelated", "", LogEntry.FormatContent($"run={writer.Run} session=2 event=log.marker number=3"));
        new LogScope(writer).Info("app.unrelated");
        for (int i = 301; i <= 525; i++) log.Info("test.message", $"msg={i}");
        writer.Mark();
        log.Info("test.after");
        var marks = writer.Markers();
        Assert.DoesNotContain(marks[0].Entry, writer.Recent());
        var result = await LogExport.SaveAsync(writer, marks[0], marks[2], true, Destination);
        Assert.False(result.Incomplete);
        Assert.Equal(528, result.Count);
        Assert.True(File.Exists(writer.PathFor(1)));
        string[] lines = File.ReadAllLines(Destination);
        Assert.Equal(result.Count, lines.Length);
        Assert.Equal(marks[0].Entry.ToString(), lines[0]);
        Assert.Equal(marks[2].Entry.ToString(), lines[^1]);
        Assert.All(lines, line => Assert.Contains($"run={writer.Run} session=2 ", line));
        Assert.EndsWith(" msg=1", lines[1]);
        Assert.EndsWith(" msg=525", lines[^2]);
    }

    [Fact]
    public async Task MetadataOmitsBothPayloadsAndKeepsOnlyThisRunsWriteWarnings()
    {
        var writer = new LogWriter(folder.FullName);
        using (writer)
        {
            var log = writer.NewSession();
            writer.Mark();
            log.Info("test.original", "msg=1", LogEntry.FormatContent("synthetic \"line\"\r\n", "译文"));
            log.Info("test.translation", "", LogEntry.FormatContent(translation: "示例 original=\"text\""));
            var system = new LogScope(writer);
            system.Error("log.write_failed", new IOException("private"));
            system.Warn("log.skipped", "count=1");
            writer.Mark();
        }
        var marks = writer.Markers();
        var lines = File.ReadAllLines(writer.PathFor(0)).ToList();
        lines.Insert(1, (marks[0].Entry with { Run = "another", Code = "test.other" }).ToString());
        lines.Insert(2, (marks[0].Entry with { Run = "another", Session = 0, Code = "log.skipped" }).ToString());
        lines.Insert(3, (marks[0].Entry with { Code = "test.invalid", Fields = "unknown=\"private\"" }).ToString());
        File.WriteAllLines(writer.PathFor(0), lines);
        var result = await LogExport.SaveAsync(writer, marks[0], marks[1], true, Destination);
        Assert.Equal(4, result.Count);
        Assert.True(result.Incomplete);
        string metadata = File.ReadAllText(Destination);
        Assert.StartsWith("# ", metadata);
        Assert.Contains("event=log.skipped count=1", metadata);
        Assert.Contains("event=log.write_failed", metadata);
        Assert.Contains("event=test.original msg=1", metadata);
        Assert.Contains("event=test.translation", metadata);
        foreach (string token in new[] { "original=", "translation=", "synthetic", "译文", "示例", "another", "private" })
            Assert.DoesNotContain(token, metadata);
        string full = Path.Combine(folder.FullName, "full.log");
        await LogExport.SaveAsync(writer, marks[0], marks[1], false, full);
        string content = File.ReadAllText(full);
        Assert.Contains(LogEntry.FormatContent("synthetic \"line\"\r\n", "译文"), content);
        Assert.Contains("示例", content);
        Assert.DoesNotContain("another", content);
        Assert.DoesNotContain("private", content);
    }

    [Fact]
    public async Task DetectsMissingRowsAndRefusesMissingOrMixedBoundaries()
    {
        var writer = new LogWriter(folder.FullName);
        using (writer)
        {
            var log = writer.NewSession();
            writer.Mark();
            log.Info("test.missing");
            writer.Mark();
            writer.NewSession();
            writer.Mark();
        }
        var marks = writer.Markers();
        Task Save(int start, int end) => LogExport.SaveAsync(writer, marks[start], marks[end], true, Destination);
        await Assert.ThrowsAsync<ArgumentException>(() => Save(0, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => Save(1, 0));
        string path = writer.PathFor(0);
        File.WriteAllText(path, marks[1].Entry + "\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => Save(0, 1));
        File.WriteAllText(path, marks[0].Entry + "\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => Save(0, 1));
        Assert.False(File.Exists(Destination));
        File.WriteAllLines(path, marks.Select(m => m.Entry.ToString()));
        var result = await LogExport.SaveAsync(writer, marks[0], marks[1], true, Destination);
        Assert.True(result.Incomplete);
        Assert.Equal(2, result.Count);
        await Assert.ThrowsAsync<IOException>(() => Save(0, 1));
        Assert.StartsWith("# ", File.ReadAllText(Destination));
    }
}
