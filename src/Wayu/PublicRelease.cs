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
    const string Endpoint = $"https://api.github.com/repos/{Repository}/releases/latest";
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
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd("Wayu-Update");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var data = doc.RootElement;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !data.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            !data.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
            tag.GetString() is not { Length: <= 33 } name || !name.StartsWith('v') ||
            !Version.TryParse(name.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0 ||
            name != $"v{version}")
            throw new JsonException();

        // Display only plain text. Ignore all response URLs, HTML and asset locations.
        var body = data.TryGetProperty("body", out var raw) && raw.ValueKind == JsonValueKind.String
            ? raw.GetString()!.Trim() : "";
        if (body.Length > 2000) body = body[..2000] + "…";
        string notes = Regex.Replace(body.ReplaceLineEndings("\n"), @"(?m)^#{1,6} +|[\p{Cf}\x00-\x09\x0B-\x1F]", "");
        return new(version, notes.Length > 0 ? notes : "请前往发布页查看版本说明。")
        {
            Package = UpdatePackage.Find(data, version)
        };
    }
}
