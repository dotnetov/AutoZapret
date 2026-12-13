using AutoZapret.Core;

namespace AutoZapret.Tests;

public sealed class BenchmarkScorerTests
{
    [Fact]
    public void ClosestPartialRanksFirstButIsNotApplied()
    {
        ServiceHealthResult Pass(string id) => new() { ServiceId = id, DisplayName = id, IsReachable = true };
        var fast = Result("fast", 1, 1, 10) with { Services = [Pass("a")] };
        var close = Result("close", 0, 1, 100) with { Services = [Pass("b"), Pass("c")] };
        var ranked = BenchmarkScorer.Rank([fast, close]);
        Assert.Equal("close", ranked[0].StrategyId);
        Assert.Null(BenchmarkScorer.SelectBestStrategy(ranked, ["a", "b", "c"]));
    }

    [Fact]
    public void Rank_PrefersCriticalCoverageBeforeLatency()
    {
        var fastButBroken = Result("fast", 1, 2, 10);
        var slowButWorking = Result("working", 2, 2, 100);
        var ranked = BenchmarkScorer.Rank([fastButBroken, slowButWorking]);
        Assert.Equal("working", ranked[0].StrategyId);
    }

    [Fact]
    public void AutoSwitch_RequiresConfiguredConsecutiveFailuresAndCooldown()
    {
        var policy = new AutoSwitchPolicy();
        var settings = new AutoSwitchSettings { Enabled = true, ConsecutiveFailures = 3, CooldownMinutes = 15, MaxSwitchesPerHour = 2 };
        var now = DateTimeOffset.UtcNow;
        Assert.False(policy.RegisterHealth(true, false, settings, now));
        Assert.False(policy.RegisterHealth(true, false, settings, now.AddSeconds(1)));
        Assert.True(policy.RegisterHealth(true, false, settings, now.AddSeconds(2)));
        policy.MarkSwitched(now.AddSeconds(2));
        Assert.False(policy.RegisterHealth(true, false, settings, now.AddMinutes(1)));
    }

    private static StrategyBenchmarkResult Result(string id, int passed, int total, double latency) => new()
    {
        StrategyId = id, StrategyName = id, Engine = EngineKind.Zapret1,
        CriticalServicesPassed = passed, CriticalServicesTotal = total,
        SuccessRatio = passed / (double)total, StabilityRatio = passed / (double)total,
        MedianLatencyMilliseconds = latency
    };
}
