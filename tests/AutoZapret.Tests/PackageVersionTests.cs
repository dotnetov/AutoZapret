using System.Net;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AutoZapret.Core;
using AutoZapret.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutoZapret.Tests;

public sealed class PackageVersionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SelectOlderVersion_UsesItWithoutInstallingOtherEngines()
    {
        var token = TestContext.Current.CancellationToken;
        var (paths, store, updates, client) = await CreateAsync(token);
        using var ownedClient = client;
        await InstallAsync(paths, updates, "1.0", 443, token);
        await InstallAsync(paths, updates, "2.0", 80, token);

        await updates.SelectAsync("Flowseal:1.0", token);

        var packs = await store.GetEnginePacksAsync(token);
        Assert.Equal("1.0", Assert.Single(packs, static pack => pack.IsPreferred).Version);
        Assert.All(packs, static pack => Assert.Equal(EngineKind.Zapret1, pack.Engine));
        var strategy = Assert.Single(await store.GetStrategiesAsync(token));
        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(strategy, new AppSettings(), token);
        Assert.Equal("1.0", resolved.Version);
        Assert.Contains("--wf-tcp=443", resolved.Arguments);
    }

    [Fact]
    public async Task Stage_PrefersWindowsX64ExecutableFromMultiPlatformArchive()
    {
        var token = TestContext.Current.CancellationToken;
        using var archiveBytes = new MemoryStream();
        using (var archive = new ZipArchive(archiveBytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in new[] { "binaries/windows-x86/winws2.exe", "binaries/windows-x86_64/winws2.exe" })
            {
                await using var file = archive.CreateEntry(path).Open();
                await file.WriteAsync(new byte[] { 0 }, token);
            }
        }
        using var client = new HttpClient(new ResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(archiveBytes.ToArray())
        }));
        var paths = new AppPaths(_root);
        var store = new SqliteStateStore(paths);
        var updates = new PackageUpdateService(paths, store, new StrategyImporter(), new PackageFileService(paths, store), client,
            NullLogger<PackageUpdateService>.Instance);

        var staged = await updates.DownloadAndStageAsync(new UpdateCandidate
        {
            Provider = PackageProviderKind.Zapret2,
            Version = "1.0.6",
            Transport = UpdateTransport.GitHub,
            DownloadUri = new Uri("https://example.invalid/package.zip")
        }, token);

        Assert.Contains("windows-x86_64", staged.ExecutableRelativePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CustomStrategy_UsesMostRecentlySelectedPackage()
    {
        var token = TestContext.Current.CancellationToken;
        var (paths, store, updates, client) = await CreateAsync(token);
        using var ownedClient = client;
        await InstallAsync(paths, updates, "1.0", 443, token);
        var raw = (await store.GetEnginePacksAsync(token))[0] with
        {
            Id = "Zapret1:72",
            Provider = PackageProviderKind.Zapret1,
            Version = "72",
            SelectedAt = DateTimeOffset.UtcNow
        };
        await store.SaveEnginePackAsync(raw, token);
        await updates.SelectAsync("Flowseal:1.0", token);
        var strategy = (await store.GetStrategiesAsync(token))[0] with { ProviderId = "custom" };

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(strategy, new AppSettings(), token);

        Assert.Equal("1.0", resolved.Version);
    }

    [Fact]
    public async Task RemoveLastPackage_AllowsEmptyInstallationAndPreservesOverrides()
    {
        var token = TestContext.Current.CancellationToken;
        var (paths, store, updates, client) = await CreateAsync(token);
        using var ownedClient = client;
        await InstallAsync(paths, updates, "1.0", 443, token);
        var marker = Path.Combine(paths.PackageOverridesRoot, "keep.txt");
        await File.WriteAllTextAsync(marker, "user data", token);

        await updates.RemoveAsync("Flowseal:1.0", token);

        Assert.Empty(await store.GetEnginePacksAsync(token));
        Assert.False(Directory.Exists(Path.Combine(paths.PacksRoot, "Flowseal", "1.0")));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task RemovePreferredVersion_SelectsRemainingVersionAndRestoresItsStrategies()
    {
        var token = TestContext.Current.CancellationToken;
        var (paths, store, updates, client) = await CreateAsync(token);
        using var ownedClient = client;
        await InstallAsync(paths, updates, "1.0", 443, token);
        await InstallAsync(paths, updates, "2.0", 80, token);
        await updates.SelectAsync("Flowseal:1.0", token);

        await updates.RemoveAsync("Flowseal:1.0", token);

        var remaining = Assert.Single(await store.GetEnginePacksAsync(token));
        Assert.True(remaining.IsPreferred);
        Assert.Equal("2.0", remaining.Version);
        var strategy = Assert.Single(await store.GetStrategiesAsync(token));
        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(strategy, new AppSettings(), token);
        Assert.Equal("2.0", resolved.Version);
        Assert.Contains("--wf-tcp=80", resolved.Arguments);
    }

    [Fact]
    public async Task RemovePackageOutsideManagedDirectory_LeavesItsFilesAndRegistrationUntouched()
    {
        var token = TestContext.Current.CancellationToken;
        var (paths, store, updates, client) = await CreateAsync(token);
        using var ownedClient = client;
        var external = Path.Combine(_root, "external");
        Directory.CreateDirectory(external);
        var marker = Path.Combine(external, "keep.txt");
        await File.WriteAllTextAsync(marker, "user data", token);
        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = "Flowseal:1.0",
            Provider = PackageProviderKind.Flowseal,
            Engine = EngineKind.Zapret1,
            Version = "1.0",
            ExecutableRelativePath = "winws.exe",
            PackageRoot = external,
            IsValidated = true
        }, token);

        await Assert.ThrowsAsync<InvalidDataException>(() => updates.RemoveAsync("Flowseal:1.0", token));

        Assert.True(File.Exists(marker));
        Assert.Single(await store.GetEnginePacksAsync(token));
    }

    [Fact]
    public async Task CheckVersions_FollowsPagesAndKeepsStableReleasesWithArchiveHashes()
    {
        var token = TestContext.Current.CancellationToken;
        var requests = new List<Uri>();
        var first = Enumerable.Range(0, 100).Select(index => Release(
            index == 0 ? "1.10" : "1.9", draft: index > 1)).ToArray();
        using var client = new HttpClient(new ResponseHandler(request =>
        {
            requests.Add(request.RequestUri!);
            var releases = request.RequestUri!.AbsolutePath.Contains("Flowseal/", StringComparison.Ordinal)
                ? request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                    ? new[] { Release("1.8"), Release("2.0-beta", prerelease: true), Release("1.9") }
                    : first
                : [];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(releases), Encoding.UTF8, "application/json")
            };
        }));
        var paths = new AppPaths(_root);
        var store = new SqliteStateStore(paths);
        var updates = new PackageUpdateService(paths, store, new StrategyImporter(), new PackageFileService(paths, store), client,
            NullLogger<PackageUpdateService>.Instance);

        var result = await updates.CheckAsync(token);

        Assert.Equal(["1.10", "1.9", "1.8"], result.Select(static item => item.Version));
        Assert.All(result, candidate => Assert.Equal(new string('a', 64), candidate.Sha256));
        Assert.Contains(requests, uri => uri.AbsolutePath.Contains("Flowseal/", StringComparison.Ordinal) && uri.Query.Contains("page=2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(EngineKind.Zapret1, "flowseal", true)]
    [InlineData(EngineKind.Zapret1, "custom", true)]
    [InlineData(EngineKind.Zapret2, "autozapret-zapret2", false)]
    [InlineData(EngineKind.Zapret1, "zapret1", false)]
    public void Availability_OnlyUsesInstalledPackage(EngineKind engine, string provider, bool expected)
    {
        var strategy = new StrategyDefinition
        {
            Id = "test",
            DisplayName = "Test",
            Engine = engine,
            ProviderId = provider,
            Origin = StrategyOrigin.Official,
            Revision = "1"
        };
        var pack = new EnginePackManifest
        {
            Id = "Flowseal:1",
            Engine = EngineKind.Zapret1,
            Provider = PackageProviderKind.Flowseal,
            Version = "1",
            ExecutableRelativePath = "winws.exe",
            PackageRoot = _root,
            IsValidated = true
        };

        Assert.Equal(expected, EnginePackSelection.IsAvailable(strategy, [pack]));
        Assert.False(EnginePackSelection.IsAvailable(strategy, [pack with { IsEnabled = false }]));
        Assert.False(EnginePackSelection.IsAvailable(strategy, []));
    }

    private async Task<(AppPaths Paths, SqliteStateStore Store, PackageUpdateService Updates, HttpClient Client)> CreateAsync(CancellationToken token)
    {
        var paths = new AppPaths(_root);
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(token);
        var client = new HttpClient(new ResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var updates = new PackageUpdateService(paths, store, new StrategyImporter(), new PackageFileService(paths, store), client,
            NullLogger<PackageUpdateService>.Instance);
        return (paths, store, updates, client);
    }

    private static async Task InstallAsync(AppPaths paths, PackageUpdateService updates, string version, int port, CancellationToken token)
    {
        var stage = Path.Combine(paths.StagingRoot, Guid.NewGuid().ToString("N"), "content");
        Directory.CreateDirectory(Path.Combine(stage, "bin"));
        await File.WriteAllBytesAsync(Path.Combine(stage, "bin", "winws.exe"), [0], token);
        await File.WriteAllTextAsync(Path.Combine(stage, "general.bat"), $"winws.exe --wf-tcp={port} --filter-tcp={port}", token);
        await updates.ActivateAsync(new EnginePackManifest
        {
            Id = "Flowseal:" + version,
            Provider = PackageProviderKind.Flowseal,
            Engine = EngineKind.Zapret1,
            Version = version,
            ExecutableRelativePath = Path.Combine("bin", "winws.exe"),
            PackageRoot = stage,
            IsValidated = true
        }, token);
    }

    private static object Release(string version, bool draft = false, bool prerelease = false) => new
    {
        tag_name = "v" + version,
        draft,
        prerelease,
        assets = new[]
        {
            new { name = "windows-x64.zip", browser_download_url = "https://example.invalid/" + version + ".zip", digest = "sha256:" + new string('a', 64), size = 123 }
        }
    };

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
