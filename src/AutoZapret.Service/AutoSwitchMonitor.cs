using AutoZapret.Core;

namespace AutoZapret.Service;

public sealed class AutoSwitchMonitor(
    IStateStore store,
    IEngineCoordinator engine,
    IServiceHealthChecker healthChecker,
    IBenchmarkCoordinator benchmark,
    ProtectionOperationGate protectionGate,
    ILogger<AutoSwitchMonitor> logger) : BackgroundService
{
    private int _consecutiveFailures;
    private DateTimeOffset _lastSwitch = DateTimeOffset.MinValue;
    private readonly Queue<DateTimeOffset> _switches = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(15);
            try
            {
                var settings = await store.GetSettingsAsync(stoppingToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Clamp(settings.AutoSwitch.CheckIntervalSeconds, 15, 3600));
                if (!engine.IsRunning || !settings.AutoSwitch.Enabled || benchmark.IsRunning)
                {
                    _consecutiveFailures = 0;
                }
                else
                {
                    var services = await GetMonitoredServicesAsync(settings, stoppingToken).ConfigureAwait(false);
                    var health = await healthChecker.CheckAsync(services, parallelism: settings.BenchmarkParallelism, cancellationToken: stoppingToken).ConfigureAwait(false);
                    await engine.UpdateHealthAsync(health, cancellationToken: stoppingToken).ConfigureAwait(false);
                    if (health.Count > 0 && health.Any(static item => !item.IsReachable)) _consecutiveFailures++;
                    else _consecutiveFailures = 0;

                    if (_consecutiveFailures >= settings.AutoSwitch.ConsecutiveFailures && CanSwitch(settings.AutoSwitch))
                    {
                        await TrySwitchAsync(settings, health.Where(static item => !item.IsReachable).Select(static item => item.DisplayName).ToArray(), stoppingToken).ConfigureAwait(false);
                        _consecutiveFailures = 0;
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning(exception, "Automatic health check failed"); }
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
        }
    }

    private bool CanSwitch(AutoSwitchSettings settings)
    {
        var now = DateTimeOffset.UtcNow;
        while (_switches.TryPeek(out var value) && now - value > TimeSpan.FromHours(1)) _switches.Dequeue();
        return now - _lastSwitch >= TimeSpan.FromMinutes(settings.CooldownMinutes) && _switches.Count < settings.MaxSwitchesPerHour;
    }

    private async Task TrySwitchAsync(AppSettings settings, IReadOnlyList<string> unavailable, CancellationToken cancellationToken)
    {
        var packs = await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false);
        var strategies = (await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false))
            .Where(strategy => EnginePackSelection.IsAvailable(strategy, packs)).ToArray();
        var activeId = engine.Snapshot.ActiveStrategyId;
        var active = strategies.FirstOrDefault(item => item.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase));
        var benchmarkRuns = await store.GetRecentBenchmarksAsync(20, cancellationToken).ConfigureAwait(false);
        var rankedIds = benchmarkRuns.SelectMany(static run => BenchmarkScorer.Rank(run.Results)).Select(static result => result.StrategyId).Distinct(StringComparer.OrdinalIgnoreCase);
        var candidates = rankedIds.Select(id => strategies.FirstOrDefault(strategy => strategy.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            .Where(static strategy => strategy is { IsEnabled: true, IncludeInAutoSwitch: true })
            .Cast<StrategyDefinition>()
            .Where(strategy => !strategy.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase))
            .Concat(strategies.Where(strategy => strategy.IsEnabled && strategy.IncludeInAutoSwitch && !strategy.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(static strategy => strategy.Id, StringComparer.OrdinalIgnoreCase)
            .Take(settings.AutoSwitch.MaxCandidatesPerIncident)
            .ToArray();

        string? lastAttemptedCandidateId = null;
        foreach (var candidate in candidates)
        {
            try
            {
                var candidateSettings = await protectionGate.RunAsync<AppSettings?>(async token =>
                {
                    var currentCandidate = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                        .FirstOrDefault(strategy =>
                            strategy.IsEnabled &&
                            strategy.IncludeInAutoSwitch &&
                            strategy.Id.Equals(candidate.Id, StringComparison.OrdinalIgnoreCase));
                    if (currentCandidate is null) return null;
                    var freshSettings = await store.GetSettingsAsync(token).ConfigureAwait(false);
                    if (!freshSettings.AutoSwitch.Enabled || benchmark.IsRunning) return null;
                    lastAttemptedCandidateId = currentCandidate.Id;
                    await engine.StartAsync(currentCandidate, freshSettings, token).ConfigureAwait(false);
                    return freshSettings;
                }, cancellationToken).ConfigureAwait(false);
                if (candidateSettings is null) continue;
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                if (!candidate.Id.Equals(engine.Snapshot.ActiveStrategyId, StringComparison.OrdinalIgnoreCase))
                    return;
                var critical = await GetMonitoredServicesAsync(candidateSettings, cancellationToken).ConfigureAwait(false);
                var health = await healthChecker.CheckAsync(critical, parallelism: candidateSettings.BenchmarkParallelism, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (health.Count > 0 && health.All(static item => item.IsReachable))
                {
                    var reason = "Авто-смена: недоступны " + string.Join(", ", unavailable);
                    await engine.UpdateHealthAsync(health, reason, cancellationToken).ConfigureAwait(false);
                    _lastSwitch = DateTimeOffset.UtcNow;
                    _switches.Enqueue(_lastSwitch);
                    logger.LogInformation("Auto-switched to {StrategyId}", candidate.Id);
                    return;
                }
            }
            catch (Exception exception) { logger.LogWarning(exception, "Auto-switch candidate {StrategyId} failed", candidate.Id); }
        }

        if (active is not null)
        {
            try
            {
                await protectionGate.RunAsync(async token =>
                {
                    if (lastAttemptedCandidateId is null ||
                        !lastAttemptedCandidateId.Equals(engine.Snapshot.ActiveStrategyId, StringComparison.OrdinalIgnoreCase))
                        return;
                    var currentActive = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                        .FirstOrDefault(strategy =>
                            strategy.IsEnabled &&
                            strategy.Id.Equals(active.Id, StringComparison.OrdinalIgnoreCase));
                    if (currentActive is null) return;
                    var freshSettings = await store.GetSettingsAsync(token).ConfigureAwait(false);
                    if (!freshSettings.AutoSwitch.Enabled || benchmark.IsRunning) return;
                    await engine.StartAsync(currentActive, freshSettings, token).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) { logger.LogError(exception, "Unable to restore strategy after auto-switch incident"); }
        }
    }

    private async Task<IReadOnlyList<ServiceProfile>> GetMonitoredServicesAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var critical = new HashSet<string>(settings.CriticalServiceIds, StringComparer.OrdinalIgnoreCase);
        return (await store.GetServicesAsync(cancellationToken).ConfigureAwait(false))
            .Where(service => critical.Contains(service.Id) || settings.EnabledServiceIds.Contains(service.Id, StringComparer.OrdinalIgnoreCase))
            .Select(service => service with { IsCritical = critical.Contains(service.Id) })
            .ToArray();
    }
}
