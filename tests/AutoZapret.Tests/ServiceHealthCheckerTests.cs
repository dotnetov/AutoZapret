using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class ServiceHealthCheckerTests
{
    [Theory]
    [InlineData("cdn-image")]
    [InlineData("media-image")]
    public async Task DiscordImages_FailureOnEitherHostDisqualifiesConfiguration(string failingProbeId)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var discordImages = Assert.Single(BuiltInServiceCatalog.Create(),
            profile => profile.Id == "discord-media");
        var results = discordImages.Probes.Select(probe => new ProbeResult
        {
            ServiceId = discordImages.Id,
            ProbeId = probe.Id,
            Type = probe.Type,
            Status = probe.Id == failingProbeId ? ProbeStatus.Failed : ProbeStatus.Success
        }).ToArray();
        var checker = new ServiceHealthChecker(new StubProbeExecutor(results));
        var failed = Assert.Single(await checker.CheckAsync([discordImages], rounds: 3, cancellationToken: cancellationToken));
        var healthyChecker = new ServiceHealthChecker(new StubProbeExecutor(
            results.Select(result => result with { Status = ProbeStatus.Success }).ToArray()));
        var healthy = Assert.Single(await healthyChecker.CheckAsync([discordImages], rounds: 3, cancellationToken: cancellationToken));
        var brokenStrategy = BenchmarkResult("broken", failed);
        var workingStrategy = BenchmarkResult("working", healthy);
        var required = new[] { discordImages }.Where(profile => profile.RequiredForBenchmark).Select(profile => profile.Id).ToArray();

        Assert.False(failed.IsReachable);
        Assert.True(healthy.IsReachable);
        Assert.Null(BenchmarkScorer.SelectBestStrategy([brokenStrategy], required));
        Assert.Equal("working", BenchmarkScorer.SelectBestStrategy([brokenStrategy, workingStrategy], required));
        Assert.Equal("broken", BenchmarkScorer.SelectBestStrategy([brokenStrategy], []));
    }

    private static StrategyBenchmarkResult BenchmarkResult(string strategyId, ServiceHealthResult health) => new()
    {
        StrategyId = strategyId,
        StrategyName = strategyId,
        Engine = EngineKind.Zapret1,
        Services = [health]
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_SuccessCannotHideRequiredFailure(bool required)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var checker = new ServiceHealthChecker(new StubProbeExecutor(
            new ProbeResult
            {
                ServiceId = "game",
                ProbeId = "required",
                Type = ProbeType.Tls,
                Status = ProbeStatus.Failed,
                LatencyMilliseconds = 250
            },
            new ProbeResult
            {
                ServiceId = "game",
                ProbeId = "optional",
                Type = ProbeType.Icmp,
                Status = ProbeStatus.Success,
                LatencyMilliseconds = 18
            }));
        var service = new ServiceProfile
        {
            Id = "game",
            DisplayName = "Game",
            Category = "Games",
            IsCritical = true,
            RequiredSuccessCount = 1,
            Probes =
            [
                new ProbeDefinition { Id = "required", Type = ProbeType.Tls, Host = "game.example", Required = true },
                new ProbeDefinition { Id = "optional", Type = ProbeType.Icmp, Host = "game.example", Required = required }
            ]
        };

        var result = Assert.Single(await checker.CheckAsync([service], cancellationToken: cancellationToken));

        Assert.False(result.IsReachable);
        Assert.Equal(18, result.MedianLatencyMilliseconds);
    }

    [Fact]
    public async Task Check_DoesNotIncludeFailedProbeDurationInPing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var checker = new ServiceHealthChecker(new StubProbeExecutor(
            new ProbeResult
            {
                ServiceId = "video",
                ProbeId = "required",
                Type = ProbeType.Http,
                Status = ProbeStatus.TimedOut,
                LatencyMilliseconds = 5_000
            }));
        var service = new ServiceProfile
        {
            Id = "video",
            DisplayName = "Video",
            Category = "Media",
            Probes = [new ProbeDefinition { Id = "required", Type = ProbeType.Http, Host = "video.example" }]
        };

        var result = Assert.Single(await checker.CheckAsync([service], cancellationToken: cancellationToken));

        Assert.False(result.IsReachable);
        Assert.Null(result.MedianLatencyMilliseconds);
    }

    private sealed class StubProbeExecutor(params ProbeResult[] results) : IProbeExecutor
    {
        public Task<ProbeResult> ExecuteAsync(
            string serviceId,
            ProbeDefinition probe,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(results.Single(result => result.ProbeId == probe.Id) with { ServiceId = serviceId });
    }
}
