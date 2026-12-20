using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace Wayu;

internal readonly record struct DownloadProgress(long Bytes, long Size, double BytesPerSecond)
{
    internal double Percent => 100.0 * Bytes / Size;
    public override string ToString() =>
        $"{Percent:F0}%    {Bytes / 1048576d:F1} / {Size / 1048576d:F1} MB    ·    {BytesPerSecond / 1048576d:F2} MB/s";
}

// Both editions use the same payload. The installer also supports a files-only update.
internal sealed record UpdatePackage(Version Version, long Size, string Digest)
{
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static string Name(Version version) => $"Wayu-{version}-Setup.exe";
    internal static UpdatePackage? Find(JsonElement release, Version version)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        UpdatePackage? match = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var name) ||
                name.ValueKind != JsonValueKind.String || name.GetString() != Name(version)) continue;
            if (match != null || !asset.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String || state.GetString() != "uploaded" ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out long bytes) || bytes is <= 0 or > 512 * 1024 * 1024 ||
                !asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String ||
                digest.GetString() is not { Length: 71 } hash || !hash.StartsWith("sha256:", StringComparison.Ordinal) ||
                hash.AsSpan(7).ContainsAnyExcept("0123456789abcdefABCDEF")) return null;
            match = new(version, bytes, hash[7..]);
        }
        return match;
    }

    async Task<HttpResponseMessage> OpenAsync(HttpClient client, CancellationToken token)
    {
        Uri url = new($"https://github.com/{PublicRelease.Repository}/releases/download/v{Version}/{Name(Version)}");
        for (int hop = 0; hop < 4; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Wayu-Update");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                    response.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
                        UserInfo: "", Host: "release-assets.githubusercontent.com" or "objects.githubusercontent.com" } next)
                    throw new HttpRequestException();
                url = next;
            }
        }
        throw new HttpRequestException();
    }

    internal async Task DownloadAsync(HttpClient client, Stream output, IProgress<DownloadProgress> progress, CancellationToken token)
    {
        using var response = await OpenAsync(client, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != Size) throw new InvalidDataException();
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[81920];
        long total = 0, last = 0;
        var timer = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            int count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (count == 0) break;
            total += count;
            if (total > Size) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (timer.ElapsedMilliseconds - last >= 150 || total == Size)
            {
                last = timer.ElapsedMilliseconds;
                progress.Report(new(total, Size, total * 1000d / Math.Max(last, 1)));
            }
        }
        if (total != Size) throw new InvalidDataException();
    }

    internal async Task VerifyAsync(Stream file, CancellationToken token)
    {
        var hash = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
        if (file.Length != Size || !Convert.ToHexString(hash).Equals(Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    internal static bool Installed(string directory, string? registered) =>
        !string.IsNullOrEmpty(registered) && Path.TrimEndingDirectorySeparator(directory)
            .Equals(Path.TrimEndingDirectorySeparator(registered), StringComparison.OrdinalIgnoreCase);

    internal static ProcessStartInfo StartInfo(string file, string directory, bool installed) => new(file)
    {
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(file)!,
        ArgumentList = { "/SILENT", "/NORESTART", "/NOCANCEL", installed ? "/WAYUUPDATE=installed" : "/WAYUUPDATE=portable",
            "/DIR=" + Path.TrimEndingDirectorySeparator(directory) }
    };

    internal async Task InstallAsync(IProgress<DownloadProgress> progress, CancellationToken token)
    {
        if (Version <= Version.Parse(App.DisplayVersion)) throw new InvalidDataException();
        var directory = AppContext.BaseDirectory;
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Wayu_is1";
        bool installed = Installed(directory, Registry.GetValue(key, "InstallLocation", null) as string);
        var cache = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Wayu", "Updates"));
        string part = Path.Combine(cache.FullName, Path.GetRandomFileName());
        string file = Path.Combine(cache.FullName, "Wayu-Update.exe");
        string cleanup = part;
        try
        {
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await DownloadAsync(Client, output, progress, token);
            File.Move(part, file, true);
            cleanup = file;
            // Deny writes and replacement from verification through process creation.
            using var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            await VerifyAsync(locked, token);
            if (FileVersionInfo.GetVersionInfo(file).ProductVersion?.Trim() != Version.ToString())
                throw new InvalidDataException();
            // Final cancellation check and launch share the UI thread with the Cancel button.
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(StartInfo(file, directory, installed)) ?? throw new IOException();
            cleanup = "";
        }
        finally
        {
            try { if (cleanup.Length > 0) File.Delete(cleanup); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
