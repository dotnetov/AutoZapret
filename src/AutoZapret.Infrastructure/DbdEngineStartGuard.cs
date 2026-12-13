using System.Diagnostics;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class DbdEngineStartGuard : IDbdEngineStartGuard, IDisposable
{
    private static readonly string[] DbdProcessNames =
    [
        "DeadByDaylight",
        "DeadByDaylight-Win64-Shipping"
    ];

    private static readonly TimeSpan MaximumGracePeriod = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private readonly Func<bool> _processDetector;
    private long _blockedUntilUtcTicks;

    public DbdEngineStartGuard()
        : this(TimeProvider.System, DetectDbdProcess)
    {
    }

    public DbdEngineStartGuard(TimeProvider timeProvider, Func<bool> processDetector)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
    }

    public DbdEngineStartGuardStatus Current => CreateStatus(_timeProvider.GetUtcNow());

    public async Task ExecuteStartAsync(
        AppSettings settings,
        Func<CancellationToken, Task> startAction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(startAction);

        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var blockedUntil = GetBlockedUntilUtc();
            if (blockedUntil is { } until && until > now)
            {
                throw new InvalidOperationException(
                    $"Запуск AutoZapret временно заблокирован до {until.ToLocalTime():HH:mm:ss}: ожидается запуск Dead by Daylight/EAC.");
            }

            if (settings.DeadByDaylightServerFixEnabled && _processDetector())
            {
                throw new InvalidOperationException(
                    "Запуск AutoZapret заблокирован: Dead by Daylight уже запущен. Закройте игру или отключите безопасный режим DBD.");
            }

            await startAction(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    public async Task<DbdEngineStartGuardStatus> BeginLaunchGraceAsync(
        TimeSpan gracePeriod,
        CancellationToken cancellationToken = default)
    {
        if (gracePeriod <= TimeSpan.Zero || gracePeriod > MaximumGracePeriod)
            throw new ArgumentOutOfRangeException(nameof(gracePeriod), "Launch grace must be between zero and five minutes.");

        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var requestedUntil = now + gracePeriod;
            var currentUntil = GetBlockedUntilUtc();
            var blockedUntil = currentUntil is { } current && current > requestedUntil
                ? current
                : requestedUntil;
            Interlocked.Exchange(ref _blockedUntilUtcTicks, blockedUntil.UtcTicks);
            return CreateStatus(now);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    private DbdEngineStartGuardStatus CreateStatus(DateTimeOffset now)
    {
        var blockedUntil = GetBlockedUntilUtc();
        var graceActive = blockedUntil is { } until && until > now;
        return new DbdEngineStartGuardStatus
        {
            IsDbdRunning = _processDetector(),
            IsLaunchGraceActive = graceActive,
            StartsBlockedUntilUtc = graceActive ? blockedUntil : null
        };
    }

    private DateTimeOffset? GetBlockedUntilUtc()
    {
        var ticks = Interlocked.Read(ref _blockedUntilUtcTicks);
        return ticks <= 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    private static bool DetectDbdProcess()
    {
        foreach (var processName in DbdProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            try
            {
                if (processes.Any(static process => !process.HasExited)) return true;
            }
            catch
            {
                // A process may exit between enumeration and inspection.
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }

        // EAC starts this generic bootstrapper before the game executable. Only
        // accept it when its image lives under a Dead by Daylight directory so
        // launching another EAC-protected game does not block AutoZapret.
        Process[] launchers;
        try
        {
            launchers = Process.GetProcessesByName("start_protected_game");
        }
        catch
        {
            return false;
        }

        try
        {
            foreach (var launcher in launchers)
            {
                try
                {
                    var imagePath = launcher.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(imagePath) &&
                        (imagePath.Contains("DeadByDaylight", StringComparison.OrdinalIgnoreCase) ||
                         imagePath.Contains("Dead by Daylight", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
                catch
                {
                    // Protected/elevated launchers may deny MainModule access.
                }
            }
        }
        finally
        {
            foreach (var launcher in launchers) launcher.Dispose();
        }

        return false;
    }

    public void Dispose() => _transitionGate.Dispose();
}
