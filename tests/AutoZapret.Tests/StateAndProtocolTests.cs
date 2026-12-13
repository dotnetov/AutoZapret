using AutoZapret.Core;
using AutoZapret.Infrastructure;
using AutoZapret.Protocol;
using System.Text.Json;

namespace AutoZapret.Tests;

public sealed class StateAndProtocolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void LegacySettings_WithoutGameFilters_PreserveAutomaticServiceMode()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(
            """{"enabledServiceIds":["youtube"],"benchmarkParallelism":4}""", ControlProtocol.JsonOptions)!;

        Assert.Equal(GameFilterMode.SelectedServices, settings.GameFilter.Mode);
        Assert.Equal("1024-65535", settings.GameFilter.TcpPorts);
        Assert.Equal("1024-65535", settings.GameFilter.UdpPorts);
        Assert.Equal(["youtube"], settings.EnabledServiceIds);
    }

    [Fact]
    public async Task GameFilterSettings_SurviveDatabaseReopenAndProtocolRoundTrip()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var store = new SqliteStateStore(paths);
        await store.InitializeAsync(cancellationToken);
        var filters = new GameFilterSettings
        {
            Mode = GameFilterMode.TcpAndUdp,
            TcpPorts = "27015,27036-27037",
            UdpPorts = "7777,50000-50100"
        };
        await store.SaveSettingsAsync(new AppSettings { GameFilter = filters }, cancellationToken);

        var reopened = new SqliteStateStore(paths);
        await reopened.InitializeAsync(cancellationToken);
        var loaded = await reopened.GetSettingsAsync(cancellationToken);
        var envelope = ControlEnvelope.Request(ControlCommands.SaveSettings, loaded);
        await using var stream = new MemoryStream();
        await ControlMessageFraming.WriteAsync(stream, envelope, cancellationToken);
        stream.Position = 0;
        var received = await ControlMessageFraming.ReadAsync(stream, cancellationToken);

        Assert.Equal(filters, received!.ReadPayload<AppSettings>()!.GameFilter);
    }

    [Fact]
    public async Task SqliteStore_SeedsCatalogAndPreservesCustomStrategy()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new SqliteStateStore(new AppPaths(_root));
        await store.InitializeAsync(cancellationToken);
        Assert.True((await store.GetServicesAsync(cancellationToken)).Count >= 20);
        var custom = new StrategyDefinition { Id = "custom:one", DisplayName = "One", Engine = EngineKind.Zapret1, Origin = StrategyOrigin.Custom, ProviderId = "custom", Revision = "1", Arguments = ["--wf-tcp=443"] };
        await store.SaveStrategiesAsync([custom], cancellationToken);
        Assert.Equal("One", Assert.Single(await store.GetStrategiesAsync(cancellationToken)).DisplayName);
    }

    [Fact]
    public void DbdCatalog_ContainsPublishedExclusionsAndAllRegionalGameLiftHosts()
    {
        Assert.Equal(
        [
            "steamcommunity.com",
            "steampowered.com",
            "steam-api.com",
            "valve.net",
            "steamcontent.com",
            "steamstatic.com",
            "api.steampowered.com",
            "bhvrdbd.com",
            "api.bhvrdbd.com",
            "latest.live.dbd.bhvronline.com",
            "cdn.live.dbd.bhvronline.com",
            "steam.live.bhvronline.com",
            "uploads.bhvrdbd.com",
            "api.epicgames.dev",
            "api.epicgames.com",
            "epicgames.dev",
            "ol.epicgames.com",
            "easy.ac",
            "eac.com",
            "anticheat.online",
            "module.eac.com",
            "modules-cdn.eac-prod.on.epicgames.com",
            "download-alt.easyanticheat.net",
            "download.eac-cdn.com",
            "cdn.bhvrdbd.com",
            "dbd.bhvronline.com",
            "dbd.live.bhvrdbd.com",
            "steam.live.bhvrdbd.com",
            "epic.live.bhvrdbd.com",
            "ps4.live.bhvrdbd.com",
            "ps5.live.bhvrdbd.com",
            "switch.live.bhvrdbd.com",
            "xsx.live.bhvrdbd.com",
            "patchnote.bhvrdbd.com",
            "bhvronline.com",
            "bhvr.com",
            "easyanticheat.com"
        ], DbdServerFixCatalog.ExcludedDomains);
        Assert.Equal(
        [
            "api.epicgames.dev",
            "api.epicgames.com",
            "epicgames.dev",
            "ol.epicgames.com",
            "easy.ac",
            "eac.com",
            "anticheat.online",
            "module.eac.com",
            "modules-cdn.eac-prod.on.epicgames.com",
            "download-alt.easyanticheat.net",
            "download.eac-cdn.com",
            "easyanticheat.com"
        ], DbdServerFixCatalog.EacControlPlaneDomains);
        Assert.Equal(
            DbdServerFixCatalog.ExcludedDomains.Count,
            DbdServerFixCatalog.ExcludedDomains.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(
            DbdServerFixCatalog.EacControlPlaneDomains.Count,
            DbdServerFixCatalog.EacControlPlaneDomains.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(
            DbdServerFixCatalog.EacControlPlaneDomains,
            domain => Assert.Contains(domain, DbdServerFixCatalog.ExcludedDomains));
        Assert.Equal(
        [
            "gamelift-ping.us-east-1.api.aws",
            "gamelift-ping.us-east-2.api.aws",
            "gamelift-ping.us-west-1.api.aws",
            "gamelift-ping.us-west-2.api.aws",
            "gamelift-ping.eu-west-1.api.aws",
            "gamelift-ping.eu-central-1.api.aws",
            "gamelift-ping.eu-west-2.api.aws",
            "gamelift-ping.ap-south-1.api.aws",
            "gamelift-ping.ap-northeast-2.api.aws",
            "gamelift-ping.ap-northeast-1.api.aws",
            "gamelift-ping.ap-southeast-1.api.aws",
            "gamelift-ping.ap-southeast-2.api.aws",
            "gamelift-ping.sa-east-1.api.aws"
        ], DbdServerFixCatalog.GameLiftRegionalHosts);
        Assert.Equal(
            DbdServerFixCatalog.GameLiftRegionalHosts.Count,
            DbdServerFixCatalog.GameLiftRegionalHosts.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var dbd = Assert.Single(BuiltInServiceCatalog.Create(), profile => profile.Id == DbdServerFixCatalog.ServiceId);
        Assert.Equal(["deadbydaylight.com", "bhvr.com", "bhvrdbd.com"], dbd.Rules.Domains);
        var regionalProbes = dbd.Probes.Where(probe => probe.Id.StartsWith("gamelift-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(13, regionalProbes.Length);
        Assert.All(regionalProbes, probe =>
        {
            Assert.Equal(ProbeType.UdpEcho, probe.Type);
            Assert.Equal(DbdServerFixCatalog.GameLiftPingPort, probe.Port);
            Assert.False(probe.Required);
            Assert.Contains(probe.Host, DbdServerFixCatalog.GameLiftRegionalHosts);
        });

        var primaryCdn = Assert.Single(dbd.Probes, probe => probe.Id == "eac-primary-cdn");
        Assert.Equal(ProbeType.Http, primaryCdn.Type);
        Assert.Equal("download.eac-cdn.com", primaryCdn.Host);
        Assert.Equal([200], primaryCdn.ExpectedStatusCodes);
        Assert.True(primaryCdn.Required);
        var alternateCdn = Assert.Single(dbd.Probes, probe => probe.Id == "eac-alternate-cdn");
        Assert.Equal(ProbeType.Http, alternateCdn.Type);
        Assert.Equal("download-alt.easyanticheat.net", alternateCdn.Host);
        Assert.Equal([200], alternateCdn.ExpectedStatusCodes);
        Assert.False(alternateCdn.Required);
        var modulesCdn = Assert.Single(dbd.Probes, probe => probe.Id == "eac-modules-cdn");
        Assert.Equal(ProbeType.Tls, modulesCdn.Type);
        Assert.Equal("modules-cdn.eac-prod.on.epicgames.com", modulesCdn.Host);
    }

    [Fact]
    public async Task SqliteStore_MigratesBuiltInDbdProfileButDoesNotOverwriteCustomCollision()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new SqliteStateStore(new AppPaths(Path.Combine(_root, "dbd-migration")));
        await store.InitializeAsync(cancellationToken);
        var seeded = Assert.Single(
            await store.GetServicesAsync(cancellationToken),
            profile => profile.Id == DbdServerFixCatalog.ServiceId);
        await store.SaveServicesAsync(
        [
            seeded with
            {
                IsEnabledForTests = false,
                Probes = [new ProbeDefinition { Id = "legacy", Type = ProbeType.Tls, Host = "legacy.invalid" }]
            }
        ], cancellationToken);

        await store.InitializeAsync(cancellationToken);
        var migrated = Assert.Single(
            await store.GetServicesAsync(cancellationToken),
            profile => profile.Id == DbdServerFixCatalog.ServiceId);
        Assert.False(migrated.IsEnabledForTests);
        Assert.DoesNotContain(migrated.Probes, probe => probe.Id == "legacy");
        Assert.Equal(13, migrated.Probes.Count(probe => probe.Id.StartsWith("gamelift-", StringComparison.Ordinal)));
        Assert.Contains(migrated.Probes, probe => probe.Id == "eac-primary-cdn");
        Assert.Contains(migrated.Probes, probe => probe.Id == "eac-modules-cdn");

        var customCollision = new ServiceProfile
        {
            Id = DbdServerFixCatalog.ServiceId,
            DisplayName = "Custom DBD",
            Category = "Custom",
            IsBuiltIn = false,
            Rules = new ServiceRuleSet { Domains = ["custom.example"] },
            Probes = [new ProbeDefinition { Id = "custom", Type = ProbeType.Tls, Host = "custom.example" }]
        };
        await store.SaveServicesAsync([customCollision], cancellationToken);
        await store.InitializeAsync(cancellationToken);

        var preserved = Assert.Single(
            await store.GetServicesAsync(cancellationToken),
            profile => profile.Id == DbdServerFixCatalog.ServiceId);
        Assert.False(preserved.IsBuiltIn);
        Assert.Equal("Custom DBD", preserved.DisplayName);
        Assert.Equal(["custom.example"], preserved.Rules.Domains);
    }

    [Fact]
    public void CuratedZapret2Profiles_ApplyDomainExclusionsToEveryDomainSegment()
    {
        var profiles = CuratedStrategyCatalog.CreateZapret2Profiles();

        Assert.NotEmpty(profiles);
        Assert.All(profiles, profile =>
            Assert.Equal(
                3,
                profile.Arguments.Count(argument =>
                    argument == "--hostlist-exclude=${OVERLAYS}\\domains-exclude.txt")));
    }

    [Fact]
    public async Task ProtocolFraming_RoundTripsEnvelope()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stream = new MemoryStream();
        var request = ControlEnvelope.Request(ControlCommands.StartProtection, new StartProtectionRequest("abc"));
        await ControlMessageFraming.WriteAsync(stream, request, cancellationToken);
        stream.Position = 0;
        var result = await ControlMessageFraming.ReadAsync(stream, cancellationToken);
        Assert.Equal(ControlProtocol.Version, result!.ProtocolVersion);
        Assert.Equal("abc", result!.ReadPayload<StartProtectionRequest>()!.StrategyId);
    }

    [Fact]
    public void VersionComparer_HandlesPrefixesAndSuffixes()
    {
        Assert.True(ReleaseVersionComparer.Instance.Compare("v72.12", "72.9") > 0);
        Assert.True(ReleaseVersionComparer.Instance.Compare("1.9.9d", "1.9.9c") > 0);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
