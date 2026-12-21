using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public class PublicReleaseTests
{
    const string Root = "https://github.com/wxt328345174/Wayu/releases/";
    const string Hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    static readonly UpdatePackage Package = new(new Version(99, 1, 0), 3, Hash);
    static readonly string Manifest = JsonSerializer.Serialize(new
        { version = "99.1.0", notes = "### 本次更新\n优化字幕\u202e", size = 3, sha256 = Hash, url = "https://example.invalid/" });

    sealed class FakeGitHub(string body, string location, HttpStatusCode status, string? assetRedirect) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("Wayu-Update", request.Headers.UserAgent.ToString());
            Assert.False(request.Headers.Contains("Cookie"));
            if (++Calls == 1)
            {
                Assert.Equal(HttpMethod.Head, request.Method);
                Assert.Equal(Root + "latest", request.RequestUri!.AbsoluteUri);
                var response = new HttpResponseMessage(status);
                if (location.Length > 0) response.Headers.Location = new Uri(location);
                return Task.FromResult(response);
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (Calls == 2)
            {
                Assert.Equal(Root + "download/v99.1.0/update.json", request.RequestUri!.AbsoluteUri);
                if (assetRedirect != null)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(assetRedirect) } });
            }
            else
            {
                Assert.Equal(3, Calls);
                Assert.Equal("https://release-assets.githubusercontent.com/manifest", request.RequestUri!.AbsoluteUri);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    static async Task<PublicRelease?> Check(string body, string location = Root + "tag/v99.1.0",
        HttpStatusCode status = HttpStatusCode.Found, string? assetRedirect = null)
    {
        using var client = new HttpClient(new FakeGitHub(body, location, status, assetRedirect));
        return await PublicRelease.FetchAsync(client, default);
    }

    [Fact]
    public async Task InvalidManifestOnlyAllowsManualDownload()
    {
        foreach (var invalid in new[] { "", "{}", "<html>", new string('x', 270000),
            Manifest.Replace("99.1.0", "99.1.1"), Manifest.Replace(Hash, "abc"), Manifest.Replace(Hash, new string('z', 64)),
            Manifest.Replace(":3,", ":0,"), Manifest.Replace(":3,", ":9999999999,"), "{\"size\":1," + Manifest[1..] })
            Assert.Null((await Check(invalid))!.Package);
        Assert.Null((await Check(Manifest, assetRedirect: "https://example.invalid/"))!.Package);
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
        var result = await Check(Manifest, assetRedirect: "https://release-assets.githubusercontent.com/manifest");
        Assert.Equal(Package, result!.Package);
        Assert.Equal("本次更新\n优化字幕", result.Notes);
        Assert.Equal(Root + "tag/v99.1.0", result.Page);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://example.invalid/releases/tag/v1.2.3")]
    [InlineData("https://github.com/wxt328345174/Other/releases/tag/v1.2.3")]
    [InlineData(Root + "tag/v1.2.3?x")]
    [InlineData(Root + "tag/v1.2.3-preview.1")]
    [InlineData(Root + "tag/v1.2.3/other")]
    [InlineData(Root + "tag/v1.2.3.4")]
    [InlineData(Root + "tag/1.2.3")]
    [InlineData(Root + "tag/v01.0.3")]
    [InlineData(Root + "tag/v1.0")]
    public async Task RejectsNonReleaseTags(string location) =>
        await Assert.ThrowsAsync<HttpRequestException>(() => Check(Manifest, location));

    [Fact]
    public async Task CurrentVersionSkipsManifest()
    {
        var handler = new FakeGitHub("", Root + "tag/v" + App.DisplayVersion, HttpStatusCode.Found, null);
        using var client = new HttpClient(handler);
        Assert.False((await PublicRelease.FetchAsync(client, default))!.IsNewer);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AnEmptyRepositoryIsDistinctFromAnUnavailableService()
    {
        Assert.Null(await Check("", status: HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<HttpRequestException>(() => Check("", status: HttpStatusCode.TooManyRequests));
        await Assert.ThrowsAsync<HttpRequestException>(() => Check("", status: HttpStatusCode.OK));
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
