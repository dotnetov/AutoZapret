using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class RuntimeStrategyResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(GameFilterMode.Disabled, "12", "12")]
    [InlineData(GameFilterMode.Tcp, "27015,27036-27037", "12")]
    [InlineData(GameFilterMode.Udp, "12", "7777,50000-50100")]
    [InlineData(GameFilterMode.TcpAndUdp, "27015,27036-27037", "7777,50000-50100")]
    [InlineData(GameFilterMode.SelectedServices, "80,443", "443")]
    public async Task Resolve_ImportedGameFilters_UseSavedModeAndPreserveBasePorts(
        GameFilterMode mode,
        string tcp,
        string udp)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync("filters", PackageProviderKind.Flowseal, cancellationToken);
        var source = Path.Combine(_root, "game-filter.bat");
        await File.WriteAllTextAsync(source,
            "winws.exe --wf-tcp=80,443,%GameFilterTCP% --wf-udp=443,%GameFilterUDP% " +
            "--filter-tcp=%GameFilterTCP% --new --filter-udp=%GameFilterUDP% --new --filter-tcp=%GameFilter% " +
            "--new --filter-udp=%GameFilter% --wf-tcp-out=443,%GameFilter% --wf-udp-out=443,%GameFilter%",
            cancellationToken);
        var strategy = await new StrategyImporter().ImportAsync(source, "flowseal", StrategyOrigin.Custom, cancellationToken);
        await store.SaveSettingsAsync(new AppSettings
        {
            EnabledServiceIds = ["dead-by-daylight"],
            DeadByDaylightServerFixEnabled = true,
            GameFilter = new GameFilterSettings
            {
                Mode = mode,
                TcpPorts = "27015, 27036-27037",
                UdpPorts = "7777,50000-50100"
            }
        }, cancellationToken);

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            strategy, await store.GetSettingsAsync(cancellationToken), cancellationToken);

        Assert.Equal(
        [
            $"--wf-tcp=80,443,{tcp}",
            $"--wf-udp=443,{udp}",
            $"--filter-tcp={tcp}",
            "--new",
            $"--filter-udp={udp}",
            "--new",
            $"--filter-tcp={tcp}",
            "--new",
            $"--filter-udp={(mode == GameFilterMode.SelectedServices ? tcp : udp)}",
            $"--wf-tcp-out=443,{tcp}",
            $"--wf-udp-out=443,{(mode == GameFilterMode.SelectedServices ? tcp : udp)}"
        ], resolved.Arguments);
        Assert.Equal(DbdFixMode.EacSafeFlowseal, resolved.DbdFixMode);
    }

    [Fact]
    public async Task Resolve_AutomaticGameFiltersWithoutServices_UseDisabledPort()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync("empty-filters", PackageProviderKind.Flowseal, cancellationToken);
        var strategy = CreateZapret1Strategy() with
        {
            Arguments = ["--wf-tcp=80,443,${GAME_TCP}", "--wf-udp=443,${GAME_UDP}", "--filter-tcp=${GAME_ALL}"]
        };

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            strategy, new AppSettings { EnabledServiceIds = [] }, cancellationToken);

        Assert.Equal(["--wf-tcp=80,443,12", "--wf-udp=443,12", "--filter-tcp=12"], resolved.Arguments);
    }

    [Fact]
    public async Task Resolve_Zapret2GameFilters_AppliesPortsToCaptureAndProfileFilters()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_root, "z2-filters-data"));
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(cancellationToken);
        var packageRoot = Path.Combine(_root, "z2-filters-package");
        Directory.CreateDirectory(packageRoot);
        await File.WriteAllBytesAsync(Path.Combine(packageRoot, "winws2.exe"), [0], cancellationToken);
        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = "Zapret2:filters",
            Provider = PackageProviderKind.Zapret2,
            Engine = EngineKind.Zapret2,
            Version = "1.0.2",
            ExecutableRelativePath = "winws2.exe",
            PackageRoot = packageRoot,
            IsValidated = true
        }, cancellationToken);
        var source = Path.Combine(_root, "z2-filter.bat");
        await File.WriteAllTextAsync(source,
            "winws2.exe --wf-tcp-out=80,443,%GameFilterTCP% --wf-udp-out=443,%GameFilterUDP% " +
            "--filter-tcp=%GameFilterTCP% --new=game-udp --filter-udp=%GameFilterUDP%", cancellationToken);
        var strategy = await new StrategyImporter().ImportAsync(source, "zapret2", StrategyOrigin.Custom, cancellationToken);

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(strategy,
            new AppSettings
            {
                GameFilter = new GameFilterSettings { Mode = GameFilterMode.Udp, UdpPorts = "7777,50000-50100" }
            }, cancellationToken);

        Assert.Equal(
        [
            "--wf-tcp-out=80,443,12",
            "--wf-udp-out=443,7777,50000-50100",
            "--filter-tcp=12",
            "--new=game-udp",
            "--filter-udp=7777,50000-50100"
        ], resolved.Arguments);
    }

    [Fact]
    public async Task Resolve_RejectsInvalidGameFilterBeforeCreatingOverlays()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync("invalid-filters", PackageProviderKind.Flowseal, cancellationToken);

        await Assert.ThrowsAsync<InvalidDataException>(() => new RuntimeStrategyResolver(paths, store).ResolveAsync(
            CreateZapret1Strategy(),
            new AppSettings { GameFilter = new GameFilterSettings { UdpPorts = "65536" } },
            cancellationToken));

        Assert.False(File.Exists(Path.Combine(paths.OverlaysRoot, "domains.txt")));
    }

    [Fact]
    public async Task Resolve_UsesNestedZapret2ContentRootForLuaAndFakeFiles()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(cancellationToken);

        var packageRoot = Path.Combine(_root, "package");
        var contentRoot = Path.Combine(packageRoot, "zapret2-v1.0.2");
        var binaryDirectory = Path.Combine(contentRoot, "binaries", "windows-x86_64");
        var luaDirectory = Path.Combine(contentRoot, "lua");
        var fakeDirectory = Path.Combine(contentRoot, "files", "fake");
        Directory.CreateDirectory(binaryDirectory);
        Directory.CreateDirectory(luaDirectory);
        Directory.CreateDirectory(fakeDirectory);
        var executable = Path.Combine(binaryDirectory, "winws2.exe");
        await File.WriteAllBytesAsync(executable, [0], cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(luaDirectory, "zapret-lib.lua"), "-- test", cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(fakeDirectory, "quic_initial_www_google_com.bin"), [0], cancellationToken);

        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = "Zapret2:1.0.2:test", Provider = PackageProviderKind.Zapret2, Engine = EngineKind.Zapret2,
            Version = "1.0.2", ExecutableRelativePath = Path.GetRelativePath(packageRoot, executable),
            PackageRoot = packageRoot, IsValidated = true
        }, cancellationToken);
        var strategy = new StrategyDefinition
        {
            Id = "test:z2", DisplayName = "test", Engine = EngineKind.Zapret2, Origin = StrategyOrigin.Curated,
            ProviderId = "test", Revision = "1",
            Arguments = ["--lua-init=@${PACK_ROOT}\\lua\\zapret-lib.lua", "--blob=quic_google:${PACK_ROOT}\\files\\fake\\quic_initial_www_google_com.bin"]
        };

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(strategy, new AppSettings(), cancellationToken);

        Assert.Contains(resolved.Arguments, argument => argument.Contains(Path.Combine(contentRoot, "lua", "zapret-lib.lua"), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(resolved.Arguments, argument => argument.Contains(Path.Combine(contentRoot, "files", "fake"), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Resolve_DoesNotUseDisabledEnginePack()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_root, "disabled-data"));
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(cancellationToken);
        var packageRoot = Path.Combine(_root, "disabled-package");
        Directory.CreateDirectory(Path.Combine(packageRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(packageRoot, "lists"));
        await File.WriteAllBytesAsync(Path.Combine(packageRoot, "bin", "winws.exe"), [0], cancellationToken);
        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = "Flowseal:disabled",
            Provider = PackageProviderKind.Flowseal,
            Engine = EngineKind.Zapret1,
            Version = "1.0",
            ExecutableRelativePath = Path.Combine("bin", "winws.exe"),
            PackageRoot = packageRoot,
            IsValidated = true,
            IsEnabled = false
        }, cancellationToken);
        var strategy = new StrategyDefinition
        {
            Id = "test:disabled",
            DisplayName = "Disabled",
            Engine = EngineKind.Zapret1,
            Origin = StrategyOrigin.Official,
            ProviderId = "test",
            Revision = "1",
            Arguments = ["--wf-tcp-out=443"]
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RuntimeStrategyResolver(paths, store).ResolveAsync(strategy, new AppSettings(), cancellationToken));

        Assert.Contains("Не установлен", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resolve_Zapret1DbdFix_AddsExactExclusionsWithoutTransformingEacTraffic()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync(
            "dbd-preferred",
            PackageProviderKind.Flowseal,
            cancellationToken);

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            CreateZapret1Strategy(),
            new AppSettings { DeadByDaylightServerFixEnabled = true },
            cancellationToken);

        Assert.Equal(DbdFixMode.EacSafeFlowseal, resolved.DbdFixMode);
        Assert.Contains("--filter-tcp=80,443", resolved.Arguments);
        Assert.Contains("--filter-udp=443", resolved.Arguments);
        Assert.Equal(
            "--wf-udp=443",
            Assert.Single(resolved.Arguments, argument =>
                argument.StartsWith("--wf-udp=", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(resolved.Arguments, argument => argument.Contains("1024-65535", StringComparison.Ordinal));
        Assert.DoesNotContain(resolved.Arguments, argument => argument.Contains("fake-unknown-udp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolved.Arguments, argument => argument.Equals("--dpi-desync-any-protocol=1", StringComparison.OrdinalIgnoreCase));

        Assert.DoesNotContain(
            resolved.Arguments,
            argument => argument.Contains(DbdServerFixCatalog.EacControlPlaneOverlayFileName, StringComparison.OrdinalIgnoreCase));

        var exclusions = await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, "domains-exclude.txt"),
            cancellationToken);
        Assert.Equal(DbdServerFixCatalog.ExcludedDomains, exclusions);
        var generalDomains = await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, "domains.txt"),
            cancellationToken);
        Assert.DoesNotContain(
            generalDomains,
            domain => DbdServerFixCatalog.ExcludedDomains.Contains(domain, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(
            DbdServerFixCatalog.EacControlPlaneDomains,
            await File.ReadAllLinesAsync(
                Path.Combine(paths.OverlaysRoot, DbdServerFixCatalog.EacControlPlaneOverlayFileName),
                cancellationToken));
    }

    [Fact]
    public async Task Resolve_Zapret1DbdFix_DoesNotRequireFakePayloadFiles()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync(
            "dbd-fallback",
            PackageProviderKind.Flowseal,
            cancellationToken);

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            CreateZapret1Strategy(),
            new AppSettings { DeadByDaylightServerFixEnabled = true },
            cancellationToken);

        Assert.Equal(DbdFixMode.EacSafeFlowseal, resolved.DbdFixMode);
        Assert.DoesNotContain(
            resolved.Arguments,
            argument => argument.Contains(DbdServerFixCatalog.EacControlPlaneOverlayFileName, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolved.Arguments, argument => argument.Contains("fake-unknown-udp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Resolve_Zapret1DbdFix_PreservesSelectedGamePortsWithoutBroadeningWorkflow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync(
            "dbd-game-ports",
            PackageProviderKind.Flowseal,
            cancellationToken);
        await store.SaveServicesAsync(
        [
            new ServiceProfile
            {
                Id = "custom-game",
                DisplayName = "Custom game",
                Category = "Tests",
                IsBuiltIn = false,
                Rules = new ServiceRuleSet
                {
                    Domains = ["game.example"],
                    TcpPorts = [27036],
                    UdpPorts = [7777]
                }
            }
        ], cancellationToken);
        var strategy = CreateZapret1Strategy() with
        {
            Arguments =
            [
                "--wf-tcp=80",
                "--wf-udp=53",
                "--filter-tcp=${GAME_TCP}",
                "--new",
                "--filter-udp=${GAME_UDP}"
            ]
        };

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            strategy,
            new AppSettings
            {
                DeadByDaylightServerFixEnabled = true,
                EnabledServiceIds = ["custom-game"]
            },
            cancellationToken);

        Assert.Contains("--wf-tcp=80", resolved.Arguments);
        Assert.Contains("--filter-tcp=27036", resolved.Arguments);
        Assert.Contains("--filter-udp=7777", resolved.Arguments);
        Assert.DoesNotContain(resolved.Arguments, argument => argument.Contains("=12", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resolve_DbdFixDisabled_UsesDummyExclusionAndDoesNotAddUdpSegment()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync(
            "dbd-disabled",
            PackageProviderKind.Flowseal,
            cancellationToken);

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            CreateZapret1Strategy(),
            new AppSettings { DeadByDaylightServerFixEnabled = false },
            cancellationToken);

        Assert.Equal(DbdFixMode.Disabled, resolved.DbdFixMode);
        Assert.Equal(["domain.example.invalid"], await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, "domains-exclude.txt"),
            cancellationToken));
        Assert.Equal(["domain.example.invalid"], await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, DbdServerFixCatalog.EacControlPlaneOverlayFileName),
            cancellationToken));
        Assert.DoesNotContain("--filter-udp=1024-65535", resolved.Arguments);
        Assert.Equal("--wf-udp=443", Assert.Single(resolved.Arguments, argument => argument.StartsWith("--wf-udp=", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Resolve_NonFlowsealZapret1DbdFix_OnlyMaterializesExclusions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, _) = await CreateZapret1PackAsync(
            "dbd-generic-zapret1",
            PackageProviderKind.Zapret1,
            cancellationToken);

        var strategy = CreateZapret1Strategy();
        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            strategy,
            new AppSettings { DeadByDaylightServerFixEnabled = true },
            cancellationToken);

        Assert.Equal(DbdFixMode.ExclusionsOnly, resolved.DbdFixMode);
        Assert.DoesNotContain("--filter-udp=1024-65535", resolved.Arguments);
        Assert.DoesNotContain(
            resolved.Arguments,
            argument => argument.Contains(DbdServerFixCatalog.EacControlPlaneOverlayFileName, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(DbdServerFixCatalog.ExcludedDomains, await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, "domains-exclude.txt"),
            cancellationToken));
    }

    [Fact]
    public async Task Resolve_FlowsealStrategy_PrefersFlowsealPackOverNewerGenericZapret1Pack()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (paths, store, flowsealBin) = await CreateZapret1PackAsync(
            "provider-affinity",
            PackageProviderKind.Flowseal,
            cancellationToken);
        var genericRoot = Path.Combine(_root, "provider-affinity-generic");
        var genericBin = Path.Combine(genericRoot, "bin");
        Directory.CreateDirectory(genericBin);
        Directory.CreateDirectory(Path.Combine(genericRoot, "lists"));
        await File.WriteAllBytesAsync(Path.Combine(genericBin, "winws.exe"), [0], cancellationToken);
        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = "Zapret1:99.0",
            Provider = PackageProviderKind.Zapret1,
            Engine = EngineKind.Zapret1,
            Version = "99.0",
            ExecutableRelativePath = Path.Combine("bin", "winws.exe"),
            PackageRoot = genericRoot,
            IsValidated = true
        }, cancellationToken);

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            CreateZapret1Strategy() with { ProviderId = "flowseal" },
            new AppSettings { DeadByDaylightServerFixEnabled = true },
            cancellationToken);

        Assert.Equal("1.0", resolved.Version);
        Assert.StartsWith(flowsealBin, resolved.Executable, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            resolved.Arguments,
            argument => argument.Contains(DbdServerFixCatalog.EacControlPlaneOverlayFileName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Resolve_Zapret2DbdFix_OnlyMaterializesExclusions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_root, "dbd-zapret2-data"));
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(cancellationToken);
        var packageRoot = Path.Combine(_root, "dbd-zapret2-package");
        Directory.CreateDirectory(packageRoot);
        var executable = Path.Combine(packageRoot, "winws2.exe");
        await File.WriteAllBytesAsync(executable, [0], cancellationToken);
        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = "Zapret2:dbd",
            Provider = PackageProviderKind.Zapret2,
            Engine = EngineKind.Zapret2,
            Version = "1.0.2",
            ExecutableRelativePath = Path.GetFileName(executable),
            PackageRoot = packageRoot,
            IsValidated = true
        }, cancellationToken);
        var strategy = new StrategyDefinition
        {
            Id = "test:z2-dbd",
            DisplayName = "Z2 DBD",
            Engine = EngineKind.Zapret2,
            Origin = StrategyOrigin.Curated,
            ProviderId = "test",
            Revision = "1",
            Arguments = ["--wf-udp-out=443", "--filter-udp=443"]
        };

        var resolved = await new RuntimeStrategyResolver(paths, store).ResolveAsync(
            strategy,
            new AppSettings
            {
                DeadByDaylightServerFixEnabled = true,
                GameFilter = new GameFilterSettings { Mode = GameFilterMode.TcpAndUdp }
            },
            cancellationToken);

        Assert.Equal(DbdFixMode.ExclusionsOnly, resolved.DbdFixMode);
        Assert.Equal(strategy.Arguments, resolved.Arguments);
        Assert.Equal(DbdServerFixCatalog.ExcludedDomains, await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, "domains-exclude.txt"),
            cancellationToken));
        Assert.Equal(DbdServerFixCatalog.EacControlPlaneDomains, await File.ReadAllLinesAsync(
            Path.Combine(paths.OverlaysRoot, DbdServerFixCatalog.EacControlPlaneOverlayFileName),
            cancellationToken));
    }

    private async Task<(AppPaths Paths, SqliteStateStore Store, string PackBin)> CreateZapret1PackAsync(
        string name,
        PackageProviderKind provider,
        CancellationToken cancellationToken)
    {
        var paths = new AppPaths(Path.Combine(_root, $"{name}-data"));
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(cancellationToken);
        var packageRoot = Path.Combine(_root, $"{name}-package");
        var packBin = Path.Combine(packageRoot, "bin");
        Directory.CreateDirectory(packBin);
        Directory.CreateDirectory(Path.Combine(packageRoot, "lists"));
        var executable = Path.Combine(packBin, "winws.exe");
        await File.WriteAllBytesAsync(executable, [0], cancellationToken);

        await store.SaveEnginePackAsync(new EnginePackManifest
        {
            Id = $"{provider}:{name}",
            Provider = provider,
            Engine = EngineKind.Zapret1,
            Version = "1.0",
            ExecutableRelativePath = Path.Combine("bin", "winws.exe"),
            PackageRoot = packageRoot,
            IsValidated = true
        }, cancellationToken);
        return (paths, store, packBin);
    }

    private static StrategyDefinition CreateZapret1Strategy() => new()
    {
        Id = "test:z1-dbd",
        DisplayName = "Z1 DBD",
        Engine = EngineKind.Zapret1,
        Origin = StrategyOrigin.Official,
        ProviderId = "test",
        Revision = "1",
        Arguments =
        [
            "--wf-tcp=443,${GAME_TCP}",
            "--wf-udp=443",
            "--filter-tcp=${GAME_TCP}",
            "--ipset=${PACK_LISTS}\\ipset-all.txt",
            "--new",
            "--filter-udp=${GAME_UDP}",
            "--ipset=${PACK_LISTS}\\ipset-all.txt",
            "--dpi-desync=fake"
        ]
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
