using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AutoZapret.App;

namespace AutoZapret.Tests;

public sealed class ApplicationUpdaterTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N"));
    private static readonly byte[] Payload = RandomNumberGenerator.GetBytes(90000);
    private static readonly AppRelease Release = new(new Version(1, 10, 0),
        new Uri("https://github.com/dotnetov/AutoZapret/releases/download/v1.10.0/AutoZapret-x64.msi"),
        Payload.Length, Convert.ToHexString(SHA256.HashData(Payload)));

    [Theory]
    [InlineData("1.9.9", false, true)]
    [InlineData("1.10.0", false, false)]
    [InlineData("2.0.0", false, false)]
    [InlineData("1.9.9", true, false)]
    public async Task OnlyNewerStableVersions(string installed, bool prerelease, bool expected)
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = "v1.10.0", draft = false, prerelease,
                assets = new[] { new { name = "AutoZapret-x64.msi", browser_download_url = Release.Url,
                    size = Release.Size, digest = "sha256:" + Release.Sha256 } }
            }))
        }));
        var updater = new ApplicationUpdater(http, root, Version.Parse(installed));
        Assert.Equal(expected ? Release : null, await updater.LatestAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RestartResumesAndReusesVerifiedMsi()
    {
        var requests = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            requests++;
            if (requests == 1) return new HttpResponseMessage { Content = new ByteArrayContent(Payload[..512]) };
            Assert.Equal(512L, request.Headers.Range!.Ranges.Single().From);
            var content = new ByteArrayContent(Payload[512..]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(512, Payload.Length - 1, Payload.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }));
        var token = TestContext.Current.CancellationToken;
        var progress = new Progress<int>();
        var updater = new ApplicationUpdater(http, root, new Version(1, 7, 0));
        await Assert.ThrowsAsync<IOException>(() => updater.DownloadAsync(Release, progress, token));
        Assert.False(File.Exists(updater.Installer));
        var restarted = new ApplicationUpdater(http, root, new Version(1, 7, 0));
        Assert.Equal(Release, await restarted.CachedAsync(token));
        await restarted.DownloadAsync(Release, progress, token);
        await restarted.DownloadAsync(Release, progress, token);
        Assert.Equal(2, requests);
        Assert.True(await restarted.VerifyAsync(Release, restarted.Installer, token));
    }

    [Fact]
    public async Task WrongHashOrForeignRepositoryCannotBecomeReady()
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage { Content = new ByteArrayContent(new byte[Payload.Length]) }));
        var updater = new ApplicationUpdater(http, root, new Version(1, 7, 0));
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(Release, new Progress<int>(), token));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(Release with
            { Url = new Uri("https://github.com/other/AutoZapret/releases/download/v1.10.0/AutoZapret-x64.msi") }, new Progress<int>(), token));
        Assert.False(File.Exists(updater.Installer));
    }

    [Fact]
    public async Task ChangelogUsesInstalledTagAndOnlyItsChanges()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal("/repos/dotnetov/AutoZapret/releases/tags/v1.7.1", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = "v1.7.1", draft = false, prerelease = false,
                body = "Intro\r\n## Changelog\r\n- **Первое**\n### Ещё\n* Второе\n## Установка\nСкачать"
            })) };
        }));
        var updater = new ApplicationUpdater(http, root, new Version(1, 7, 1));
        Assert.Equal(new[] { "Первое", "Второе" }, await updater.ChangelogAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("1.7.1", false, false, 1)]
    [InlineData("1.7.2", false, false, 0)]
    [InlineData("1.7.1", true, false, 0)]
    [InlineData("1.7.1", false, true, 0)]
    public async Task ChangelogChecksUnprefixedRelease(string tag, bool draft, bool prerelease, int count)
    {
        using var http = new HttpClient(new Handler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/v1.7.1")
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(new
                    { tag_name = tag, draft, prerelease, body = "Описание" })) }));
        var updater = new ApplicationUpdater(http, root, new Version(1, 7, 1));
        Assert.Equal(count, (await updater.ChangelogAsync(TestContext.Current.CancellationToken)).Length);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
