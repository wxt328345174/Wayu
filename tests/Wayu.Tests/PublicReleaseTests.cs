using System.IO;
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

    const string Hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    static readonly UpdatePackage Package = new(new Version(99, 1, 0), 3, Hash);

    [Fact]
    public async Task OnlyOneUploadedVersionedInstallerWithFullDigestIsEligible()
    {
        string asset = JsonSerializer.Serialize(new
        {
            name = "Wayu-99.1.0-Setup.exe", state = "uploaded", size = 3, digest = "sha256:" + Hash,
            browser_download_url = "https://example.invalid/"
        });
        static Task<PublicRelease?> Latest(string assets) => Check(
            $$"""{"draft":false,"prerelease":false,"tag_name":"v99.1.0","assets":[{{assets}}]}""");
        Assert.Equal(Package, (await Latest(asset))!.Package);
        foreach (var invalid in new[] { "", asset + "," + asset, asset.Replace("99.1.0", "99.1.1"),
            asset.Replace("uploaded", "new"), asset.Replace(Hash, "abc"), asset.Replace(Hash, new string('z', 64)),
            asset.Replace("sha256:", "sha512:"), asset.Replace(":3,", ":0,"), asset.Replace(":3,", ":9999999999,") })
            Assert.Null((await Latest(invalid))!.Package);
    }

    sealed class DownloadHandler(string redirect, string content) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            if (++Calls == 1)
            {
                Assert.Equal("https://github.com/wxt328345174/Wayu/releases/download/v99.1.0/Wayu-99.1.0-Setup.exe",
                    request.RequestUri!.AbsoluteUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(redirect) } });
            }
            Assert.Equal(redirect, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }

    sealed class Meter : IProgress<DownloadProgress>
    {
        internal DownloadProgress Last;
        public void Report(DownloadProgress value) => Last = value;
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com.invalid/path")]
    [InlineData("http://release-assets.githubusercontent.com/path")]
    [InlineData("https://example.invalid@objects.githubusercontent.com/path")]
    [InlineData("https://objects.githubusercontent.com:8899/path")]
    [InlineData("file:///path")]
    public async Task RejectsUntrustedRedirectBeforeFollowingIt(string redirect)
    {
        var handler = new DownloadHandler(redirect, "abc");
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => Package.DownloadAsync(client, Stream.Null, new Meter(), default));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("abd")]
    [InlineData("abcd")]
    [InlineData("ab")]
    public async Task VerifyDownloadedFileBeforeLaunch(string payload)
    {
        using var client = new HttpClient(new DownloadHandler("https://release-assets.githubusercontent.com/path", payload));
        using var file = new MemoryStream();
        var meter = new Meter();
        async Task Fetch()
        {
            await Package.DownloadAsync(client, file, meter, default);
            file.Position = 0;
            await Package.VerifyAsync(file, default);
        }
        if (payload != "abc") await Assert.ThrowsAsync<InvalidDataException>(Fetch);
        else
        {
            await Fetch();
            Assert.Equal(100, meter.Last.Percent);
            Assert.True(meter.Last.BytesPerSecond > 0);
        }
    }

    [Fact]
    public void UpdateUsesTheRunningDirectoryEvenWithBothEditionsPresent()
    {
        const string installed = @"D:\Program Files\Wayu";
        const string portable = @"D:\测试 & ZIP\";
        Assert.True(UpdatePackage.Installed(installed + @"\", installed.ToLowerInvariant()));
        Assert.False(UpdatePackage.Installed(portable, installed));
        Assert.False(UpdatePackage.Installed(portable, null));
        var zip = UpdatePackage.StartInfo(@"D:\cache\setup.exe", portable, false);
        Assert.False(zip.UseShellExecute);
        Assert.Contains("/WAYUUPDATE=portable", zip.ArgumentList);
        Assert.Contains(@"/DIR=D:\测试 & ZIP", zip.ArgumentList);
        Assert.Contains("/WAYUUPDATE=installed", UpdatePackage.StartInfo(@"D:\cache\setup.exe", installed, true).ArgumentList);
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
