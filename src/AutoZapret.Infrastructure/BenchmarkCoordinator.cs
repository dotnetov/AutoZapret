using AutoZapret.Core;
using Microsoft.Extensions.Logging;

namespace AutoZapret.Infrastructure;

public sealed class BenchmarkCoordinator(
    IStateStore store,
    IEngineCoordinator engine,
    IServiceHealthChecker healthChecker,
    INetworkProfileProvider networkProfiles,
    ILogger<BenchmarkCoordinator> logger) : IBenchmarkCoordinator
{
    private readonly object _sync = new();
    private CancellationTokenSource? _activeCancellation;
    private bool _suppressRestoreOnCancel;

    private Guid liveId;
    private readonly List<StrategyBenchmarkResult> completed = [];
    public StrategyBenchmarkResult[] ReadLive(Guid id, int offset)
    {
        lock (_sync) return liveId == id ? completed.Skip(offset).Take(4).ToArray() : [];
    }

    public bool IsRunning { get; private set; }
    public event EventHandler<BenchmarkProgress>? ProgressChanged;

    public async Task<BenchmarkRun> RunAsync(BenchmarkRequest request, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource linked;
        lock (_sync)
        {
            if (IsRunning) throw new InvalidOperationException("Benchmark уже выполняется.");
            IsRunning = true;
            completed.Clear();
            liveId = request.LiveId;
            _suppressRestoreOnCancel = false;
            _activeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked = _activeCancellation;
        }

        try
        {

        var runId = Guid.NewGuid().ToString("N");
        var started = DateTimeOffset.UtcNow;
        var initialStrategyId = engine.Snapshot.ActiveStrategyId;
        var settings = await store.GetSettingsAsync(linked.Token).ConfigureAwait(false);
        var allStrategies = await store.GetStrategiesAsync(linked.Token).ConfigureAwait(false);
        var packs = await store.GetEnginePacksAsync(linked.Token).ConfigureAwait(false);
        var strategies = allStrategies
            .Where(static strategy => strategy.IsEnabled)
            .Where(strategy => EnginePackSelection.IsAvailable(strategy, packs))
            .Where(strategy => request.StrategyIds.Count == 0 || request.StrategyIds.Contains(strategy.Id, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var allServices = await store.GetServicesAsync(linked.Token).ConfigureAwait(false);
        var services = allServices
            .Where(service => request.ServiceIds.Count == 0
                ? settings.EnabledServiceIds.Contains(service.Id, StringComparer.OrdinalIgnoreCase)
                : request.ServiceIds.Contains(service.Id, StringComparer.OrdinalIgnoreCase))
            .Select(service => service with { IsCritical = settings.CriticalServiceIds.Contains(service.Id, StringComparer.OrdinalIgnoreCase) })
            .ToArray();
        if ((request.ServiceIds.Count == 0 ? settings.EnabledServiceIds.AsEnumerable() : request.ServiceIds)
            .Except(services.Select(s => s.Id), StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidOperationException("Выбранный сервис не найден.");
        if (strategies.Length == 0) throw new InvalidOperationException("Не выбраны конфигурации для тестирования.");
        if (services.Length == 0) throw new InvalidOperationException("Не выбраны сервисы для тестирования.");

        var (rounds, warmup) = request.Mode switch
        {
            BenchmarkMode.Quick => (1, TimeSpan.FromSeconds(2)),
            BenchmarkMode.Deep => (5, TimeSpan.FromSeconds(5)),
            _ => (3, TimeSpan.FromSeconds(Math.Clamp(settings.BenchmarkWarmupSeconds, 2, 10)))
        };
        var results = new List<StrategyBenchmarkResult>();
        var cancelled = false;

        try
        {
            for (var index = 0; index < strategies.Length; index++)
            {
                linked.Token.ThrowIfCancellationRequested();
                var strategy = strategies[index];
                RaiseProgress(runId, index + 1, strategies.Length, strategy.DisplayName, "Запуск", index / (double)strategies.Length);
                try
                {
                    await engine.StartAsync(strategy, settings, linked.Token).ConfigureAwait(false);
                    await Task.Delay(warmup, linked.Token).ConfigureAwait(false);
                    var health = await healthChecker.CheckAsync(services, rounds, Math.Clamp(settings.BenchmarkParallelism, 1, 16), linked.Token).ConfigureAwait(false);
                    results.Add(BenchmarkScorer.Create(strategy, health, rounds));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Benchmark strategy {StrategyId} failed", strategy.Id);
                    results.Add(BenchmarkScorer.Create(strategy, [], rounds, exception.Message));
                }
                finally
                {
                    await engine.StopAsync("Следующая конфигурация benchmark", CancellationToken.None).ConfigureAwait(false);
                }
                lock (_sync) completed.Add(results[^1]);
                RaiseProgress(runId, index + 1, strategies.Length, strategy.DisplayName, "Готово", (index + 1d) / strategies.Length);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        {
            var ranked = BenchmarkScorer.Rank(results);
            var requiredServiceIds = services
                .Select(static service => service.Id).ToArray();
            var bestId = BenchmarkScorer.SelectBestStrategy(ranked, requiredServiceIds);
            bool suppressRestore;
            lock (_sync) suppressRestore = cancelled && _suppressRestoreOnCancel;
            var restoreId = suppressRestore
                ? null
                : !cancelled && request.ApplyBestWhenFinished && bestId is not null
                    ? bestId
                    : initialStrategyId;
            string? activationError = null;
            if (restoreId is not null)
            {
                var restore = allStrategies.FirstOrDefault(strategy => strategy.Id.Equals(restoreId, StringComparison.OrdinalIgnoreCase));
                if (restore is null) activationError = "Конфигурация отсутствует.";
                else
                {
                    try { await engine.StartAsync(restore, settings, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception exception) { activationError = exception.Message; logger.LogError(exception, "Unable to restore/apply strategy after benchmark"); }
                }
            }

            var run = new BenchmarkRun
            {
                Id = runId,
                Request = request with { NetworkProfileId = request.NetworkProfileId ?? await networkProfiles.GetCurrentProfileIdAsync(CancellationToken.None).ConfigureAwait(false) },
                StartedAt = started,
                FinishedAt = DateTimeOffset.UtcNow,
                WasCancelled = cancelled,
                BestStrategyId = bestId,
                ActivationError = activationError,
                Results = [.. ranked]
            };
            await store.SaveBenchmarkAsync(run, CancellationToken.None).ConfigureAwait(false);
            return run;
        }
        }
        finally
        {
            lock (_sync)
            {
                IsRunning = false;
                _suppressRestoreOnCancel = false;
                _activeCancellation?.Dispose();
                _activeCancellation = null;
            }
        }
    }

    public void Cancel(bool restoreInitial = true)
    {
        lock (_sync)
        {
            if (_activeCancellation is null) return;
            if (!restoreInitial) _suppressRestoreOnCancel = true;
            _activeCancellation.Cancel();
        }
    }

    private void RaiseProgress(string runId, int current, int total, string strategy, string stage, double percent) =>
        ProgressChanged?.Invoke(this, new BenchmarkProgress
        {
            RunId = runId,
            CurrentStrategy = current,
            TotalStrategies = total,
            StrategyName = strategy,
            Stage = stage,
            Percent = percent * 100
        });
}
