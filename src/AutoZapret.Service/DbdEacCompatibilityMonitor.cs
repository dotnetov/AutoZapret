using AutoZapret.Core;

namespace AutoZapret.Service;

public sealed class DbdEacCompatibilityMonitor(
    IStateStore store,
    IEngineCoordinator engine,
    IBenchmarkCoordinator benchmark,
    IDbdEngineStartGuard dbdStartGuard,
    ProtectionOperationGate protectionGate,
    ILogger<DbdEacCompatibilityMonitor> logger) : BackgroundService, IDbdEacCompatibilityService
{
    private static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan ResumeRetryDelay = TimeSpan.FromSeconds(3);

    private readonly object _stateGate = new();
    private string? _resumeStrategyId;
    private DateTimeOffset? _lastGameSeenAt;
    private DateTimeOffset? _nextResumeAttemptAt;

    public DbdEacCompatibilityStatus Current { get; private set; } = new();
    public bool IsGameOrEacRunning => DetectGameOrEacProcess();

    public void ArmResume(string? strategyId)
    {
        if (string.IsNullOrWhiteSpace(strategyId)) return;
        lock (_stateGate)
        {
            _resumeStrategyId ??= strategyId;
            _lastGameSeenAt = DateTimeOffset.UtcNow;
            _nextResumeAttemptAt = null;
        }
    }

    public void CancelPendingResume()
    {
        lock (_stateGate)
        {
            _resumeStrategyId = null;
            _lastGameSeenAt = null;
            _nextResumeAttemptAt = null;
            Current = Current with
            {
                IsProtectionPaused = false,
                ResumeStrategyId = null
            };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var settings = await store.GetSettingsAsync(stoppingToken).ConfigureAwait(false);
                var gameRunning = DetectGameOrEacProcess();
                if (settings.DeadByDaylightServerFixEnabled && gameRunning)
                {
                    MarkGameSeen();
                    await PauseProtectionAsync(stoppingToken).ConfigureAwait(false);
                }
                else if (ShouldAttemptResume(settings, gameRunning))
                {
                    await ResumeProtectionAsync(stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    UpdateIdleStatus(settings, gameRunning);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "DBD/EAC compatibility monitor failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task PauseProtectionAsync(CancellationToken cancellationToken)
    {
        // A benchmark owns the same protection gate when started through IPC. Cancelling it
        // without restoration lets it release the gate before we make the final stop below.
        if (benchmark.IsRunning) benchmark.Cancel(restoreInitial: false);

        var paused = await protectionGate.RunAsync(async token =>
        {
            // Settings and process state can change while the monitor waits for another engine
            // operation. Always decide from fresh state while holding the operation gate.
            var freshSettings = await store.GetSettingsAsync(token).ConfigureAwait(false);
            var gameStillRunning = DetectGameOrEacProcess();
            if (!freshSettings.DeadByDaylightServerFixEnabled || !gameStillRunning)
                return false;

            MarkGameSeen();
            if (benchmark.IsRunning) benchmark.Cancel(restoreInitial: false);

            if (engine.IsRunning ||
                engine.Snapshot.Status is EngineStatus.Running or EngineStatus.Starting or EngineStatus.Faulted)
            {
                ArmResume(engine.Snapshot.ActiveStrategyId);
                await engine.StopAsync(
                    "Защита приостановлена: EAC 10.0.3 несовместим с WinDivert",
                    token).ConfigureAwait(false);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);

        if (!paused) return;
        var resumeStrategyId = GetResumeStrategyId();
        SetCurrent(new DbdEacCompatibilityStatus
        {
            IsGameOrEacRunning = true,
            IsProtectionPaused = resumeStrategyId is not null,
            ResumeStrategyId = resumeStrategyId,
            Summary = resumeStrategyId is null
                ? "DBD/EAC запущен · AutoZapret уже был выключен"
                : "DBD/EAC запущен · WinDivert приостановлен до выхода из игры"
        });
    }

    private async Task ResumeProtectionAsync(CancellationToken cancellationToken)
    {
        var deferredForGame = false;
        var alreadyRestored = false;
        var unavailable = false;
        var engineBusy = false;
        Exception? startFailure = null;

        await protectionGate.RunAsync(async token =>
        {
            var strategyId = GetResumeStrategyId();
            if (strategyId is null) return;

            var freshSettings = await store.GetSettingsAsync(token).ConfigureAwait(false);
            if (freshSettings.DeadByDaylightServerFixEnabled && DetectGameOrEacProcess())
            {
                MarkGameSeen();
                deferredForGame = true;
                return;
            }

            if (engine.IsRunning ||
                engine.Snapshot.Status is EngineStatus.Running or EngineStatus.Starting)
            {
                if (strategyId.Equals(engine.Snapshot.ActiveStrategyId, StringComparison.OrdinalIgnoreCase))
                {
                    ClearPendingResumeAfterSuccess();
                    alreadyRestored = true;
                }
                else
                {
                    engineBusy = true;
                    DeferResumeRetry();
                }
                return;
            }

            var strategy = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                .FirstOrDefault(candidate =>
                    candidate.IsEnabled &&
                    candidate.Id.Equals(strategyId, StringComparison.OrdinalIgnoreCase));
            if (strategy is null)
            {
                unavailable = true;
                DeferResumeRetry();
                return;
            }

            // The game can restart while strategy/settings are being loaded. Do one last process
            // check immediately before starting WinDivert.
            if (freshSettings.DeadByDaylightServerFixEnabled && DetectGameOrEacProcess())
            {
                MarkGameSeen();
                deferredForGame = true;
                return;
            }

            try
            {
                await engine.StartAsync(strategy, freshSettings, token).ConfigureAwait(false);
                ClearPendingResumeAfterSuccess();
            }
            catch (Exception exception)
            {
                startFailure = exception;
                DeferResumeRetry();
            }
        }, cancellationToken).ConfigureAwait(false);

        if (deferredForGame)
        {
            UpdateIdleStatus(await store.GetSettingsAsync(cancellationToken).ConfigureAwait(false), gameRunning: true);
            return;
        }

        if (startFailure is not null)
        {
            logger.LogWarning(startFailure, "Unable to resume protection after DBD exit; retry is scheduled");
            SetPendingStatus("DBD завершён · не удалось восстановить защиту, повторяем попытку");
            return;
        }

        if (unavailable)
        {
            SetPendingStatus("DBD завершён · сохранённая конфигурация пока недоступна");
            return;
        }

        if (engineBusy)
        {
            SetPendingStatus("DBD завершён · восстановление ожидает остановки другого конфига");
            return;
        }

        SetCurrent(new DbdEacCompatibilityStatus
        {
            IsGameOrEacRunning = false,
            IsProtectionPaused = false,
            ResumeStrategyId = null,
            Summary = engine.IsRunning || alreadyRestored
                ? "DBD завершён · защита AutoZapret восстановлена"
                : "DBD/EAC не запущен"
        });
    }

    private bool ShouldAttemptResume(AppSettings settings, bool gameRunning)
    {
        lock (_stateGate)
        {
            if (_resumeStrategyId is null) return false;
            if (_nextResumeAttemptAt is { } nextAttempt && DateTimeOffset.UtcNow < nextAttempt)
                return false;
            if (!settings.DeadByDaylightServerFixEnabled) return true;
            if (gameRunning) return false;
            return _lastGameSeenAt is null || DateTimeOffset.UtcNow - _lastGameSeenAt >= ResumeDelay;
        }
    }

    private void UpdateIdleStatus(AppSettings settings, bool gameRunning)
    {
        var resumeStrategyId = GetResumeStrategyId();
        SetCurrent(new DbdEacCompatibilityStatus
        {
            IsGameOrEacRunning = gameRunning,
            IsProtectionPaused = resumeStrategyId is not null,
            ResumeStrategyId = resumeStrategyId,
            Summary = gameRunning
                ? settings.DeadByDaylightServerFixEnabled
                    ? "DBD/EAC запущен · AutoZapret готовит безопасную паузу"
                    : "DBD/EAC запущен · режим совместимости выключен"
                : resumeStrategyId is not null
                    ? "DBD завершён · защита скоро восстановится"
                    : "DBD/EAC не запущен"
        });
    }

    private void SetPendingStatus(string summary)
    {
        var resumeStrategyId = GetResumeStrategyId();
        SetCurrent(new DbdEacCompatibilityStatus
        {
            IsGameOrEacRunning = false,
            IsProtectionPaused = resumeStrategyId is not null,
            ResumeStrategyId = resumeStrategyId,
            Summary = summary
        });
    }

    private void MarkGameSeen()
    {
        lock (_stateGate) _lastGameSeenAt = DateTimeOffset.UtcNow;
    }

    private void DeferResumeRetry()
    {
        lock (_stateGate) _nextResumeAttemptAt = DateTimeOffset.UtcNow + ResumeRetryDelay;
    }

    private string? GetResumeStrategyId()
    {
        lock (_stateGate) return _resumeStrategyId;
    }

    private void ClearPendingResumeAfterSuccess()
    {
        lock (_stateGate)
        {
            _resumeStrategyId = null;
            _lastGameSeenAt = null;
            _nextResumeAttemptAt = null;
        }
    }

    private void SetCurrent(DbdEacCompatibilityStatus value)
    {
        lock (_stateGate) Current = value;
    }

    private bool DetectGameOrEacProcess() => dbdStartGuard.Current.IsDbdRunning;
}
