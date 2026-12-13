namespace AutoZapret.Core;

public interface IStateStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<AppSettings> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);
    Task<RuntimeSnapshot> GetRuntimeSnapshotAsync(CancellationToken cancellationToken = default);
    Task SaveRuntimeSnapshotAsync(RuntimeSnapshot snapshot, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StrategyDefinition>> GetStrategiesAsync(CancellationToken cancellationToken = default);
    Task SaveStrategiesAsync(IEnumerable<StrategyDefinition> strategies, CancellationToken cancellationToken = default);
    Task DeleteStrategyAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ServiceProfile>> GetServicesAsync(CancellationToken cancellationToken = default);
    Task SaveServicesAsync(IEnumerable<ServiceProfile> services, CancellationToken cancellationToken = default);
    Task SaveBenchmarkAsync(BenchmarkRun run, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BenchmarkRun>> GetRecentBenchmarksAsync(int count, CancellationToken cancellationToken = default);
    Task SaveEnginePackAsync(EnginePackManifest manifest, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EnginePackManifest>> GetEnginePacksAsync(CancellationToken cancellationToken = default);
    Task DeleteEnginePackAsync(string id, CancellationToken cancellationToken = default);
}

public interface IStrategyImporter
{
    Task<StrategyDefinition> ImportAsync(
        string sourcePath,
        string providerId,
        StrategyOrigin origin,
        CancellationToken cancellationToken = default);
}

public interface IRuntimeStrategyResolver
{
    Task<(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, string Version, DbdFixMode DbdFixMode)> ResolveAsync(
        StrategyDefinition strategy,
        AppSettings settings,
        CancellationToken cancellationToken = default);
}

public interface IEngineCoordinator
{
    RuntimeSnapshot Snapshot { get; }
    bool IsRunning { get; }
    Task StartAsync(StrategyDefinition strategy, AppSettings settings, CancellationToken cancellationToken = default);
    Task StopAsync(string? reason = null, CancellationToken cancellationToken = default);
    Task<bool> ValidateAsync(StrategyDefinition strategy, AppSettings settings, CancellationToken cancellationToken = default);
    Task UpdateHealthAsync(IReadOnlyList<ServiceHealthResult> services, string? reason = null, CancellationToken cancellationToken = default);
    event EventHandler<RuntimeSnapshot>? SnapshotChanged;
}

public interface IProbeExecutor
{
    Task<ProbeResult> ExecuteAsync(string serviceId, ProbeDefinition probe, CancellationToken cancellationToken = default);
}

public interface IServiceHealthChecker
{
    Task<IReadOnlyList<ServiceHealthResult>> CheckAsync(
        IReadOnlyList<ServiceProfile> services,
        int rounds = 1,
        int parallelism = 8,
        CancellationToken cancellationToken = default);
}

public interface IBenchmarkCoordinator
{
    bool IsRunning { get; }
    Task<BenchmarkRun> RunAsync(BenchmarkRequest request, CancellationToken cancellationToken = default);
    void Cancel(bool restoreInitial = true);
    event EventHandler<BenchmarkProgress>? ProgressChanged;
}

public interface IPackageUpdateService
{
    Task<IReadOnlyList<UpdateCandidate>> CheckAsync(CancellationToken cancellationToken = default);
    Task<EnginePackManifest> DownloadAndStageAsync(UpdateCandidate candidate, CancellationToken cancellationToken = default);
    Task ActivateAsync(EnginePackManifest manifest, CancellationToken cancellationToken = default);
    Task SelectAsync(string packId, CancellationToken cancellationToken = default);
    Task RemoveAsync(string packId, CancellationToken cancellationToken = default);
}

public interface IPackageFileService
{
    Task<IReadOnlyList<PackageFileEntry>> ListAsync(string packId, CancellationToken cancellationToken = default);
    Task<PackageFileContent> ReadAsync(string packId, string relativePath, CancellationToken cancellationToken = default);
    Task<PackageFileContent> SaveTextAsync(
        string packId,
        string relativePath,
        string text,
        string expectedSha256,
        CancellationToken cancellationToken = default);
    Task<PackageFileContent> ReplaceAsync(
        string packId,
        string relativePath,
        byte[] content,
        string expectedSha256,
        CancellationToken cancellationToken = default);
    Task<PackageFileContent> RestoreAsync(
        string packId,
        string relativePath,
        string expectedSha256,
        CancellationToken cancellationToken = default);
    Task ApplyOverridesAsync(EnginePackManifest manifest, CancellationToken cancellationToken = default);
}

public interface IDnsManager
{
    Task<IReadOnlyList<DnsAdapterSnapshot>> ApplyAsync(DnsProfile profile, CancellationToken cancellationToken = default);
    Task RestoreOwnedAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DnsAdapterSnapshot>> GetOwnedSnapshotsAsync(CancellationToken cancellationToken = default);
}

public interface INetworkProfileProvider
{
    Task<string> GetCurrentProfileIdAsync(CancellationToken cancellationToken = default);
}

public interface IWinHttpProxyService
{
    Task<WinHttpProxyStatus> InspectAsync(CancellationToken cancellationToken = default);
    Task<WinHttpProxyStatus> ResetDeadLoopbackProxyAsync(CancellationToken cancellationToken = default);
}

public interface IDbdEacCompatibilityService
{
    DbdEacCompatibilityStatus Current { get; }
    bool IsGameOrEacRunning { get; }
    void ArmResume(string? strategyId);
    void CancelPendingResume();
}
