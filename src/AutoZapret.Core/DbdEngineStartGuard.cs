namespace AutoZapret.Core;

/// <summary>
/// Serializes engine starts with the DBD launch hand-off and performs the final
/// process preflight immediately before winws is created.
/// </summary>
public interface IDbdEngineStartGuard
{
    DbdEngineStartGuardStatus Current { get; }

    Task ExecuteStartAsync(
        AppSettings settings,
        Func<CancellationToken, Task> startAction,
        CancellationToken cancellationToken = default);

    Task<DbdEngineStartGuardStatus> BeginLaunchGraceAsync(
        TimeSpan gracePeriod,
        CancellationToken cancellationToken = default);
}

public sealed record DbdEngineStartGuardStatus
{
    public bool IsDbdRunning { get; init; }
    public bool IsLaunchGraceActive { get; init; }
    public DateTimeOffset? StartsBlockedUntilUtc { get; init; }
}
