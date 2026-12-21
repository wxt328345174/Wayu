using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wayu;

// Update checks never share a handler, credentials or headers with the translation services.
internal sealed record PublicRelease(Version Version, string Notes)
{
    internal const string Repository = "wxt328345174/Wayu";
    internal UpdatePackage? Package { get; init; }
    const string Endpoint = $"https://github.com/{Repository}/releases/latest";
    internal string Page => $"https://github.com/{Repository}/releases/tag/v{Version}";
    internal bool IsNewer => Version > Version.Parse(App.DisplayVersion);

    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 256 * 1024
    };

    internal static bool Due(Options options, DateTimeOffset now) =>
        options.AutoCheckUpdates && (options.LastUpdateCheck is not { } last ||
            last > now || now - last >= TimeSpan.FromDays(1));

    internal static Task<PublicRelease?> LatestAsync(CancellationToken token) => FetchAsync(Client, token);

    internal static async Task<PublicRelease?> FetchAsync(HttpClient client, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Head, Endpoint);
        request.Headers.UserAgent.ParseAdd("Wayu-Update");
        using var redirect = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        if (redirect.StatusCode == HttpStatusCode.NotFound) return null;
        const string prefix = $"https://github.com/{Repository}/releases/tag/v";
        if (redirect.StatusCode != HttpStatusCode.Found ||
            redirect.Headers.Location?.OriginalString is not { } location ||
            !location.StartsWith(prefix, StringComparison.Ordinal) || location.Length > prefix.Length + 32 ||
            !Version.TryParse(location[prefix.Length..], out var version) || version.Build < 0 ||
            version.Revision >= 0 || location != prefix + version)
            throw new HttpRequestException();

        var latest = new PublicRelease(version, "请前往发布页查看版本说明。");
        if (!latest.IsNewer) return latest;
        try
        {
            using var response = await UpdatePackage.OpenAssetAsync(client, version, true, limit.Token).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync(256 * 1024, limit.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("version", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() != version.ToString()) return latest;
            return ParseManifest(data, version);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException or System.IO.IOException)
        {
            // A missing or invalid manifest allows manual download only.
            return latest;
        }
    }

    static PublicRelease ParseManifest(JsonElement data, Version version)
    {
        // Display only plain text. Ignore all response URLs, HTML and asset locations.
        var body = data.TryGetProperty("notes", out var raw) && raw.ValueKind == JsonValueKind.String
            ? raw.GetString()!.Trim() : "";
        if (body.Length > 2000) body = body[..2000] + "…";
        string notes = Regex.Replace(body.ReplaceLineEndings("\n"), @"(?m)^#{1,6} +|[\p{Cf}\x00-\x09\x0B-\x1F]", "");
        return new(version, notes.Length > 0 ? notes : "请前往发布页查看版本说明。")
        {
            Package = UpdatePackage.Find(data, version)
        };
    }
}
