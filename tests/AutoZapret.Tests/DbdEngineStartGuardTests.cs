using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class DbdEngineStartGuardTests
{
    [Fact]
    public async Task ExecuteStart_BlocksWhenDbdIsRunningAndFixIsEnabled()
    {
        using var guard = new DbdEngineStartGuard(TimeProvider.System, static () => true);
        var executed = false;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.ExecuteStartAsync(
                new AppSettings { DeadByDaylightServerFixEnabled = true },
                _ =>
                {
                    executed = true;
                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken));

        Assert.Contains("Dead by Daylight", exception.Message);
        Assert.False(executed);
    }

    [Fact]
    public async Task ExecuteStart_AllowsRunningDbdWhenFixIsDisabled()
    {
        using var guard = new DbdEngineStartGuard(TimeProvider.System, static () => true);
        var executed = false;

        await guard.ExecuteStartAsync(
            new AppSettings { DeadByDaylightServerFixEnabled = false },
            _ =>
            {
                executed = true;
                return Task.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.True(executed);
    }

    [Fact]
    public async Task LaunchGrace_BlocksStartsUntilItExpires()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        using var guard = new DbdEngineStartGuard(clock, static () => false);

        var prepared = await guard.BeginLaunchGraceAsync(
            TimeSpan.FromSeconds(60),
            TestContext.Current.CancellationToken);

        Assert.True(prepared.IsLaunchGraceActive);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.ExecuteStartAsync(new AppSettings(), _ => Task.CompletedTask, TestContext.Current.CancellationToken));

        clock.Advance(TimeSpan.FromSeconds(61));
        var executed = false;
        await guard.ExecuteStartAsync(
            new AppSettings(),
            _ =>
            {
                executed = true;
                return Task.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.True(executed);
        Assert.False(guard.Current.IsLaunchGraceActive);
    }

    [Fact]
    public async Task BeginLaunchGrace_WaitsForAnInFlightStartAndBlocksTheNextOne()
    {
        using var guard = new DbdEngineStartGuard(TimeProvider.System, static () => false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = guard.ExecuteStartAsync(
            new AppSettings(),
            async _ =>
            {
                entered.SetResult();
                await release.Task;
            },
            TestContext.Current.CancellationToken);
        await entered.Task;

        var prepare = guard.BeginLaunchGraceAsync(
            TimeSpan.FromSeconds(60),
            TestContext.Current.CancellationToken);
        Assert.False(prepare.IsCompleted);

        release.SetResult();
        await start;
        await prepare;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.ExecuteStartAsync(new AppSettings(), _ => Task.CompletedTask, TestContext.Current.CancellationToken));
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan value) => _now += value;
    }
}
