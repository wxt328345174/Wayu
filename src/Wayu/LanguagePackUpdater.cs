using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wayu;

internal readonly record struct LanguageOffer(int Revision, int Size, string Sha256);
internal enum LanguageUpdateIssue { NotDeployed, Missing, Manifest, Network, Timeout, Integrity, NotNewer, Busy, Storage, Rollback }
internal sealed class LanguageUpdateException(LanguageUpdateIssue issue) : Exception(issue.ToString())
{
    internal LanguageUpdateIssue Issue => issue;
}

// The manifest can advertise a revision, never a URL or a signing identity.
// Reuse a dedicated transport, independent of model requests and program updates.
internal sealed class LanguagePackUpdater(string destination, HttpClient? feed = null, TimeSpan? timeout = null,
    (LanguagePack Baseline, byte[] PublicKey)? testTrust = null)
{
    internal const string FeedRoot = "https://raw.githubusercontent.com/wxt328345174/Wayu/language-packs/";
    const int ManifestLimit = 4096;
    readonly string destination = Path.GetFullPath(destination);
    internal bool IsConfigured => feed != null;
    static readonly HttpClient ProductionClient = CreateIsolatedClient();
    internal static LanguagePackUpdater Production() => new(LanguagePack.LocalPath, ProductionClient);
    internal static HttpClient CreateIsolatedClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false, Credentials = null
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal LanguageSnapshot ReadLocal() => Read(destination);
    LanguageSnapshot Read(string path)
    {
        if (testTrust is not { } trust) return LanguagePack.ReadLocal(path);
        var (pack, state) = LanguagePack.Load(path, trust.Baseline, trust.PublicKey);
        return new(pack, state);
    }

    // Optional observation seam for verifying rollback with a production loader and an isolated test directory.
    internal Func<string, LanguageSnapshot>? ReadAfterInstall { get; init; }
    internal static bool Due(Options options, DateTimeOffset now) => options.AutoCheckUpdates &&
        (options.LastLanguageUpdateCheck is not { } last || last > now || now - last >= TimeSpan.FromDays(1));

    internal async Task<LanguageOffer> CheckAsync(CancellationToken token)
    {
        using var limit = Limit(token, TimeSpan.FromSeconds(8));
        try
        {
            using var response = await OpenAsync("manifest.json", limit.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is > ManifestLimit) throw Error(LanguageUpdateIssue.Manifest);
            using var memory = new MemoryStream();
            await CopyAsync(response.Content, memory, ManifestLimit, LanguageUpdateIssue.Manifest, null, limit.Token).ConfigureAwait(false);
            using var data = JsonDocument.Parse(memory.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
            var root = data.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
                !Int(root, "schema", out int schema) || schema != 1 || !Int(root, "revision", out int revision) ||
                !Int(root, "size", out int size) || !root.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String ||
                hash.GetString() is not { } sha || !ValidOffer(new(revision, size, sha))) throw Error(LanguageUpdateIssue.Manifest);
            return new(revision, size, sha);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Error(LanguageUpdateIssue.Timeout); }
        catch (JsonException) { throw Error(LanguageUpdateIssue.Manifest); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { throw Error(LanguageUpdateIssue.Network); }

        static bool Int(JsonElement root, string name, out int value)
        {
            value = 0;
            return root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value);
        }
    }

    internal async Task<LanguageSnapshot> InstallAsync(LanguageOffer offer, Func<int> activeRevision,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        if (!ValidOffer(offer)) throw Error(LanguageUpdateIssue.Manifest);
        if (!IsConfigured) throw Error(LanguageUpdateIssue.NotDeployed);
        token.ThrowIfCancellationRequested();
        string temp = destination + $".download-{Guid.NewGuid():N}.tmp";
        string backup = destination + $".rollback-{Guid.NewGuid():N}.tmp";
        bool commit = false, preserveBackup = false, hadFile = false;
        try
        {
            // Serializes independent callers as well as multiple services. The file disappears on close/crash.
            using var lease = Lock(destination + ".update.lock");
            RequireNewer(offer, ReadLocal(), activeRevision());
            await DownloadAsync(offer, temp, progress, token).ConfigureAwait(false);
            var bytes = new byte[offer.Size];
            using (var staged = File.OpenRead(temp))
            {
                if (staged.Length != bytes.Length) throw Error(LanguageUpdateIssue.Integrity);
                await staged.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            }
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase) ||
                Verify(bytes).Data.Revision != offer.Revision) throw Error(LanguageUpdateIssue.Integrity);

            RequireNewer(offer, ReadLocal(), activeRevision());
            token.ThrowIfCancellationRequested();
            hadFile = File.Exists(destination);
            if (hadFile && File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint)) throw Error(LanguageUpdateIssue.Storage);
            try
            {
                if (hadFile) File.Replace(temp, destination, backup);
                else File.Move(temp, destination); // No overwrite if an external file appeared after the recheck.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // ReplaceFile can report failure after moving the original to backup.
                if (hadFile && File.Exists(backup))
                {
                    try { Restore(backup, destination); }
                    catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                    { preserveBackup = true; throw Error(LanguageUpdateIssue.Rollback); }
                }
                throw;
            }
            commit = true;
            try
            {
                // The backup also detects a newer manual install that raced the last preflight.
                var replaced = hadFile ? Read(backup) : default;
                if (hadFile && replaced.External && replaced.Revision >= offer.Revision) throw Error(LanguageUpdateIssue.NotNewer);
                var actual = ReadAfterInstall?.Invoke(destination) ?? Read(destination);
                if (!actual.External || actual.Revision != offer.Revision) throw Error(LanguageUpdateIssue.Integrity);
                using (var file = File.OpenRead(destination))
                    if (file.Length != offer.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw Error(LanguageUpdateIssue.Integrity);
                if (hadFile && replaced.External) File.Move(backup, destination + ".previous", true);
                return actual;
            }
            catch
            {
                // Once replacement starts, rollback/verification runs to completion even when the caller cancels.
                try
                {
                    if (hadFile) Restore(backup, destination);
                    else File.Delete(destination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    preserveBackup = true;
                    throw Error(LanguageUpdateIssue.Rollback);
                }
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw Error(LanguageUpdateIssue.Storage); }
        finally
        {
            Delete(temp);
            if (commit && !preserveBackup) Delete(backup);
            // If the OS failed mid-replace before acknowledging commit, leave its backup intact.
        }
    }

    async Task DownloadAsync(LanguageOffer offer, string temp, IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        using var limit = Limit(token, TimeSpan.FromSeconds(45));
        try
        {
            using var response = await OpenAsync($"Wayu-r{offer.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}.lang", limit.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != offer.Size) throw Error(LanguageUpdateIssue.Integrity);
            using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
            var timer = Stopwatch.StartNew();
            long written = await CopyAsync(response.Content, file, offer.Size, LanguageUpdateIssue.Integrity,
                n => progress?.Report(new(n, offer.Size, n / Math.Max(0.001, timer.Elapsed.TotalSeconds))), limit.Token).ConfigureAwait(false);
            if (written != offer.Size) throw Error(LanguageUpdateIssue.Integrity);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Error(LanguageUpdateIssue.Timeout); }
        catch (HttpRequestException) { throw Error(LanguageUpdateIssue.Network); }
    }

    async Task<HttpResponseMessage> OpenAsync(string asset, CancellationToken ct)
    {
        var client = feed ?? throw Error(LanguageUpdateIssue.NotDeployed);
        using var request = new HttpRequestMessage(HttpMethod.Get, FeedRoot + asset);
        request.Headers.UserAgent.ParseAdd("Wayu-LanguageUpdate");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK && response.RequestMessage?.RequestUri == request.RequestUri) return response;
        var issue = asset == "manifest.json" && response.StatusCode == HttpStatusCode.NotFound ? LanguageUpdateIssue.Missing : LanguageUpdateIssue.Network;
        response.Dispose();
        throw Error(issue);
    }

    static async Task<long> CopyAsync(HttpContent content, Stream target, int bound, LanguageUpdateIssue overflow,
        Action<long>? progress, CancellationToken ct)
    {
        Stream stream;
        try { stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
        catch (IOException) { throw Error(LanguageUpdateIssue.Network); }
        await using var input = stream;
        byte[] buffer = new byte[Math.Min(bound + 1, 65536)];
        long total = 0;
        for (;;)
        {
            int wanted = (int)Math.Min(buffer.Length, bound - total + 1);
            int got;
            try { got = await input.ReadAsync(buffer.AsMemory(0, wanted), ct).ConfigureAwait(false); }
            catch (IOException) { throw Error(LanguageUpdateIssue.Network); }
            if (got == 0) return total;
            total += got;
            if (total > bound) throw Error(overflow);
            await target.WriteAsync(buffer.AsMemory(0, got), ct).ConfigureAwait(false);
            progress?.Invoke(total);
        }
    }

    LanguagePack Verify(byte[] bytes)
    {
        try { return testTrust is { } trust ? LanguagePack.Decode(bytes, trust.PublicKey) : LanguagePack.VerifyUpdate(bytes); }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or JsonException or ArgumentException)
        { throw Error(LanguageUpdateIssue.Integrity); }
    }
    static bool ValidOffer(LanguageOffer offer) => offer.Revision > 0 && offer.Size is > 155 and <= LanguagePack.MaxUpdateBytes &&
        offer.Sha256 is { Length: 64 } && offer.Sha256.All(char.IsAsciiHexDigit);
    static void RequireNewer(LanguageOffer candidate, LanguageSnapshot local, int active) // valid local snapshot includes the built-in minimum
    {
        if (candidate.Revision <= Math.Max(local.Revision, active)) throw Error(LanguageUpdateIssue.NotNewer);
    }
    CancellationTokenSource Limit(CancellationToken token, TimeSpan fallback)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout ?? fallback);
        return cts;
    }
    static FileStream Lock(string path)
    {
        try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { throw Error(LanguageUpdateIssue.Busy); }
    }
    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    static void Restore(string backup, string target)
    {
        if (File.Exists(target)) File.Replace(backup, target, null);
        else File.Move(backup, target);
    }
    static LanguageUpdateException Error(LanguageUpdateIssue issue) => new(issue);
}
