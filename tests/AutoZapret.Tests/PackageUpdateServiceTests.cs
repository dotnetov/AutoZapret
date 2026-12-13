using System.Net;
using AutoZapret.Core;
using AutoZapret.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutoZapret.Tests;

public sealed class PackageUpdateServiceTests
{
    private sealed class FlowsealArchive : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var bytes = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(bytes, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                foreach (var file in new[] { "bin/winws2.exe", "lua/blobs.lua", "lua/wssize-compensate.lua", "lua/wssize-retry.lua", "lists/list-general.txt" })
                    zip.CreateEntry("package/" + file);
                using var writer = new StreamWriter(zip.CreateEntry("package/general.bat").Open());
                writer.Write("%BIN%winws2.exe --wf-tcp-out=443 %YoutubeWSOptions% --lua-init=@%LUA%blobs.lua --blob=zero4:0x00000000 %YoutubeWSProfile% --hostlist=%LISTS%list-general.txt");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) });
        }
    }
    [Fact]
    public async Task Flowseal2ImportsAndResolvesBundledProfiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new HttpClient(new FlowsealArchive());
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(ct);
        var updates = new PackageUpdateService(paths, store, new StrategyImporter(), new PackageFileService(paths, store), client, NullLogger<PackageUpdateService>.Instance);
        var pack = await updates.DownloadAndStageAsync(new UpdateCandidate {
            Provider = PackageProviderKind.Flowseal, Version = "2.0.0", Transport = UpdateTransport.GitHub,
            DownloadUri = new Uri("https://github.com/Flowseal/zapret-discord-youtube/releases/download/2.0.0/zapret-discord-youtube-2.0.0.zip")
        }, ct);
        Assert.Equal(EngineKind.Zapret2, pack.Engine);
        await updates.ActivateAsync(pack, ct);
        var profiles = (await store.GetStrategiesAsync(ct)).Where(p => p.ProviderId == "flowseal").ToArray();
        Assert.Single(profiles);
        foreach (var profile in profiles)
        {
            var launch = await new RuntimeStrategyResolver(paths, store).ResolveAsync(profile, new AppSettings(), ct);
            Assert.Contains("--name=GooglevideoWS", launch.Arguments);
            var utils = Directory.CreateDirectory(Path.Combine(launch.WorkingDirectory, "..", "utils"));
            foreach (var mode in new[] { "disabled", "ws-fake", "ws-disorder2" })
            {
                await File.WriteAllTextAsync(Path.Combine(utils.FullName, "youtube_ws.enabled"), "mode=" + mode, ct);
                var changed = await new RuntimeStrategyResolver(paths, store).ResolveAsync(profile, new AppSettings(), ct);
                Assert.Equal(mode != "disabled", changed.Arguments.Contains("--name=GooglevideoWS"));
                Assert.Equal(mode == "ws-fake", changed.Arguments.Contains("--blob=gz:0x00000000"));
                Assert.Equal(mode == "ws-disorder2", changed.Arguments.Any(a => a.Contains("endhost-3")));
            }
        }
    }

    [Fact]
    public async Task Check_CanBeCalledMoreThanOnceWithSharedHttpClient()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var client = new HttpClient(new NotFoundHandler());
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N")));
        var store = new SqliteStateStore(paths);
        var packageFiles = new PackageFileService(paths, store);
        var updates = new PackageUpdateService(paths, store, new StrategyImporter(), packageFiles, client, NullLogger<PackageUpdateService>.Instance);

        var first = await updates.CheckAsync(cancellationToken);
        var second = await updates.CheckAsync(cancellationToken);

        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        var flowseal = Assert.Single(first, candidate => candidate.Provider == AutoZapret.Core.PackageProviderKind.Flowseal);
        Assert.EndsWith("/1.9.9d/zapret-discord-youtube-1.9.9d.zip/download", flowseal.DownloadUri.AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
    }
}
