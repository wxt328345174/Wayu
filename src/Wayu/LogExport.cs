using System.Globalization;
using System.IO;
using System.Text;

namespace Wayu;

internal sealed record LogMarker(int Number, LogEntry Entry, int Position)
{
    public override string ToString() => $"会话 {Entry.Session} · 标记 {Number} · {Entry.Time:HH:mm:ss}";
}

internal static class LogExport
{
    internal static bool IsLoss(string code) => code is "log.skipped" or "log.write_failed";

    internal static async Task<(int Count, bool Incomplete)> SaveAsync(LogWriter writer, LogMarker first,
        LogMarker last, bool metadataOnly, string destination)
    {
        var markers = writer.Markers();
        if (!markers.Contains(first) || !markers.Contains(last) ||
            first.Entry.Session != last.Entry.Session || first.Number >= last.Number)
            throw new ArgumentException("请选择同一会话中先后两个标记。");

        // A marker can already appear in the preview while its batch is still buffered.
        for (int i = 0; i < 50 && writer.FlushedMarker < last.Number && !writer.Blocked; i++)
            await Task.Delay(40).ConfigureAwait(false);
        if (writer.FlushedMarker < last.Number) throw new TimeoutException();
        return await Task.Run(() => Save(writer, first, last, metadataOnly, destination)).ConfigureAwait(false);
    }

    static (int, bool) Save(LogWriter writer, LogMarker first, LogMarker last, bool metadataOnly, string destination)
    {
        var files = new List<FileStream>();
        using var content = new MemoryStream();
        int count = 0;
        bool inside = false, complete = false, loss = false;
        string begin = first.Entry.ToString(), end = last.Entry.ToString();
        string run = $"run={writer.Run}", session = $"session={first.Entry.Session}";
        try
        {
            // Pin the generations during open only. The writer can rotate and append
            // while the selected interval is read on a background thread.
            lock (writer.Rotation)
            {
                for (int i = LogWriter.FileCount - 1; i >= 0; i--)
                {
                    string path = writer.PathFor(i);
                    if (Path.GetFullPath(path).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                        throw new IOException();
                    if (File.Exists(path))
                        files.Add(new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                }
            }
            using var selected = new StreamWriter(content, new UTF8Encoding(false), leaveOpen: true);
            foreach (var file in files)
            {
                using var reader = new StreamReader(file, Encoding.UTF8, leaveOpen: true);
                while (reader.ReadLine() is { } line)
                {
                    if (!inside && line != begin) continue;
                    inside = true;
                    // Match only the structural header. A message may itself contain
                    // a run/session label, an event name or a marker number.
                    var parts = line.Split(' ', 6);
                    if (parts.Length < 5 || parts[2] != run || !parts[4].StartsWith("event=", StringComparison.Ordinal)) continue;
                    string code = parts[4][6..];
                    bool warning = parts[3] == "session=0" && IsLoss(code);
                    if (!warning && parts[3] != session) continue;
                    string fields = parts.Length == 6 ? parts[5] : "";
                    int quote = fields.IndexOf('"');
                    int body = quote < 0 ? -1 : fields.LastIndexOf(' ', quote) + 1;
                    string payload = body < 0 ? "" : fields[body..];
                    if (body >= 0) fields = fields[..body].TrimEnd();
                    var validated = LogEntry.Create(writer.Run, first.Entry.Session, parts[1], code, fields, payload);
                    if (validated.Level != parts[1] || validated.Code != code || validated.Fields != fields ||
                        validated.Content != payload ||
                        (body >= 0 && parts[5][body..quote] is not ("original=" or "translation=")) ||
                        !DateTimeOffset.TryParseExact(parts[0], "yyyy-MM-ddTHH:mm:ss.fffzzz",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        loss = true;
                        continue;
                    }
                    if (warning) loss = true;
                    else count++;
                    complete = line == end;
                    if ((metadataOnly || warning) && body >= 0)
                        line = line[..(line.Length - parts[5].Length + body)].TrimEnd();
                    selected.WriteLine(line);
                    if (complete) break;
                }
                if (complete) break;
            }
        }
        finally { foreach (var file in files) file.Dispose(); }

        // Never silently widen the interval when a boundary has rotated away.
        if (!complete) throw new InvalidDataException();
        loss |= count != last.Position - first.Position + 1;
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(Encoding.UTF8.GetPreamble());
        if (loss) output.Write("# 此区间有写入异常或条数不符，记录可能不完整。\r\n"u8);
        content.Position = 0;
        content.CopyTo(output);
        return (count, loss);
    }
}
