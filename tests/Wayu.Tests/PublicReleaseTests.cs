using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public class PublicReleaseTests
{
    sealed class FakeGitHub(string body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com/repos/wxt328345174/Wayu/releases/latest", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("Wayu-Update", request.Headers.UserAgent.ToString());
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    static async Task<PublicRelease?> Check(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var client = new HttpClient(new FakeGitHub(body, status));
        return await PublicRelease.FetchAsync(client, default);
    }

    [Fact]
    public async Task UntrustedReleaseUrlsCannotChangeTheDownloadDestination()
    {
        var result = await Check("""
            {"draft":false,"prerelease":false,"tag_name":"v12.10.3","html_url":"https://example.invalid/",
             "body":"### 本次更新\n优化字幕\u202e","assets":[{"browser_download_url":"file:///test"}]}
            """);
        Assert.Equal(new Version(12, 10, 3), result!.Version);
        Assert.Equal("本次更新\n优化字幕", result.Notes);
        Assert.Equal("https://github.com/wxt328345174/Wayu/releases/tag/v12.10.3", result.Page);
        Assert.False(new PublicRelease(Version.Parse(App.DisplayVersion), "").IsNewer);
        Assert.False(new PublicRelease(new Version(0, 0, 0), "").IsNewer);
    }

    [Theory]
    [InlineData("v1.2.3", true, false)]
    [InlineData("v1.2.3", false, true)]
    [InlineData("v1.2.3-preview.1")]
    [InlineData("v1.2.3/other")]
    [InlineData("v1.2.3.4")]
    [InlineData("1.2.3")]
    [InlineData("v01.0.3")]
    [InlineData("v1.0")]
    [InlineData(null)]
    public async Task RejectsNonReleaseTags(string? tag, bool draft = false, bool prerelease = false)
    {
        var json = JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease });
        await Assert.ThrowsAsync<JsonException>(() => Check(json));
    }

    [Fact]
    public async Task AnEmptyRepositoryIsDistinctFromAnUnavailableService()
    {
        Assert.Null(await Check("", HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<HttpRequestException>(() => Check("", HttpStatusCode.TooManyRequests));
        await Assert.ThrowsAsync<HttpRequestException>(() => Check("", HttpStatusCode.Redirect));
        await Assert.ThrowsAsync<JsonException>(() => Check("{}"));
        await Assert.ThrowsAnyAsync<JsonException>(() => Check("<html>"));
    }

    [Fact]
    public void StartupOnlyChecksOncePerDayAndHonorsOptOutAcrossRestarts()
    {
        var now = DateTimeOffset.UtcNow;
        var options = JsonSerializer.Deserialize<Options>("{}")!;
        Assert.True(PublicRelease.Due(options, now));
        options.LastUpdateCheck = now;
        var reloaded = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(options))!;
        Assert.False(PublicRelease.Due(reloaded, now.AddHours(24).AddTicks(-1)));
        Assert.True(PublicRelease.Due(reloaded, now.AddHours(24)));
        reloaded.AutoCheckUpdates = false;
        Assert.False(PublicRelease.Due(JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(reloaded))!, now.AddDays(5)));
    }
}
