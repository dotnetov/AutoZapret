using System.Text.Json.Serialization;

namespace AutoZapret.Core;

[JsonConverter(typeof(JsonStringEnumConverter<EngineKind>))]
public enum EngineKind { Zapret1, Zapret2 }

[JsonConverter(typeof(JsonStringEnumConverter<StrategyOrigin>))]
public enum StrategyOrigin { Official, Curated, Custom, Legacy }

[JsonConverter(typeof(JsonStringEnumConverter<EngineStatus>))]
public enum EngineStatus { Unavailable, Stopped, Starting, Running, Switching, Testing, Degraded, Faulted }

[JsonConverter(typeof(JsonStringEnumConverter<DbdFixMode>))]
public enum DbdFixMode { Disabled, ExclusionsOnly, FullFlowseal, EacSafeFlowseal }

[JsonConverter(typeof(JsonStringEnumConverter<ProbeType>))]
public enum ProbeType { Dns, Tcp, Tls, Http, Icmp, Stun, Quic, UdpEcho }

[JsonConverter(typeof(JsonStringEnumConverter<ProbeStatus>))]
public enum ProbeStatus { Success, Failed, TimedOut, Unsupported, Cancelled }

[JsonConverter(typeof(JsonStringEnumConverter<BenchmarkMode>))]
public enum BenchmarkMode { Quick, Standard, Deep }

[JsonConverter(typeof(JsonStringEnumConverter<PackageProviderKind>))]
public enum PackageProviderKind { Flowseal, Zapret1, Zapret2, AutoZapretCatalog }

[JsonConverter(typeof(JsonStringEnumConverter<UpdateTransport>))]
public enum UpdateTransport { GitHub, SourceForge, Bundled }

[JsonConverter(typeof(JsonStringEnumConverter<DnsProviderKind>))]
public enum DnsProviderKind { System, Cloudflare, Google, Quad9, Custom }

[JsonConverter(typeof(JsonStringEnumConverter<ThemePreference>))]
public enum ThemePreference { System, Light, Dark }

[JsonConverter(typeof(JsonStringEnumConverter<PackageFileEditKind>))]
public enum PackageFileEditKind { Text, BinaryPayload, Protected }

public sealed record AssetReference
{
    public required string LogicalName { get; init; }
    public required string RelativePath { get; init; }
    public string? Sha256 { get; init; }
}

public sealed record EnginePackManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required PackageProviderKind Provider { get; init; }
    public required EngineKind Engine { get; init; }
    public required string Version { get; init; }
    public string Architecture { get; init; } = "x64";
    public required string ExecutableRelativePath { get; init; }
    public required string PackageRoot { get; init; }
    public string? SourceUrl { get; init; }
    public string? ArchiveSha256 { get; init; }
    public List<AssetReference> Assets { get; init; } = [];
    public DateTimeOffset InstalledAt { get; init; } = DateTimeOffset.UtcNow;
    public bool IsValidated { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool IsPreferred { get; init; }
    public DateTimeOffset? SelectedAt { get; init; }
}

public sealed record StrategyDefinition
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required EngineKind Engine { get; init; }
    public required StrategyOrigin Origin { get; init; }
    public required string ProviderId { get; init; }
    public required string Revision { get; init; }
    public string? CompatibleEngineVersion { get; init; }
    public List<string> Arguments { get; init; } = [];
    public List<AssetReference> Assets { get; init; } = [];
    public bool IsEnabled { get; init; } = true;
    public bool IncludeInAutoSwitch { get; init; } = true;
    public string? OriginalSourcePath { get; init; }
    public string? ValidationError { get; init; }
}

public sealed record ServiceRuleSet
{
    public List<string> Domains { get; init; } = [];
    public List<string> IpRanges { get; init; } = [];
    public List<int> TcpPorts { get; init; } = [];
    public List<int> UdpPorts { get; init; } = [];
}

public sealed record ProbeDefinition
{
    public required string Id { get; init; }
    public required ProbeType Type { get; init; }
    public required string Host { get; init; }
    public int? Port { get; init; }
    public string? Path { get; init; }
    public string? Sni { get; init; }
    public string HttpMethod { get; init; } = "GET";
    public List<int> ExpectedStatusCodes { get; init; } = [];
    public string? ExpectedContentType { get; init; }
    public int TimeoutMilliseconds { get; init; } = 5_000;
    public bool Required { get; init; } = true;
}

public sealed record ServiceProfile
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public string? Description { get; init; }
    public bool IsBuiltIn { get; init; } = true;
    public bool IsEnabledForBypass { get; init; }
    public bool IsEnabledForTests { get; init; }
    public bool IsCritical { get; init; }
    public int RequiredSuccessCount { get; init; } = 1;
    public bool RequiredForBenchmark { get; init; }
    public ServiceRuleSet Rules { get; init; } = new();
    public List<ProbeDefinition> Probes { get; init; } = [];
}

public sealed record ProbeResult
{
    public bool DnsFailure { get; init; }
    public required string ServiceId { get; init; }
    public required string ProbeId { get; init; }
    public required ProbeType Type { get; init; }
    public required ProbeStatus Status { get; init; }
    public double? LatencyMilliseconds { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? Detail { get; init; }
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ServiceHealthResult
{
    public required string ServiceId { get; init; }
    public required string DisplayName { get; init; }
    public bool IsCritical { get; init; }
    public bool IsReachable { get; init; }
    public double? MedianLatencyMilliseconds { get; init; }
    public List<ProbeResult> Probes { get; init; } = [];
}

public sealed record StrategyBenchmarkResult
{
    public required string StrategyId { get; init; }
    public required string StrategyName { get; init; }
    public required EngineKind Engine { get; init; }
    public int CriticalServicesPassed { get; init; }
    public int CriticalServicesTotal { get; init; }
    public double SuccessRatio { get; init; }
    public double StabilityRatio { get; init; }
    public double? MedianLatencyMilliseconds { get; init; }
    public double? P95LatencyMilliseconds { get; init; }
    public double? JitterMilliseconds { get; init; }
    public List<ServiceHealthResult> Services { get; init; } = [];
    public string? Error { get; init; }
}

public sealed record BenchmarkRequest
{
    public Guid LiveId { get; init; }
    public BenchmarkMode Mode { get; init; } = BenchmarkMode.Standard;
    public List<string> StrategyIds { get; init; } = [];
    public List<string> ServiceIds { get; init; } = [];
    public bool ApplyBestWhenFinished { get; init; } = true;
    public string? NetworkProfileId { get; init; }
}

public sealed record BenchmarkRun
{
    public required string Id { get; init; }
    public required BenchmarkRequest Request { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public bool WasCancelled { get; init; }
    public string? ActivationError { get; init; }
    public string? BestStrategyId { get; init; }
    public List<StrategyBenchmarkResult> Results { get; init; } = [];
}

public sealed record AutoSwitchSettings
{
    public bool Enabled { get; init; }
    public int CheckIntervalSeconds { get; init; } = 120;
    public int ConsecutiveFailures { get; init; } = 3;
    public int CooldownMinutes { get; init; } = 15;
    public int MaxSwitchesPerHour { get; init; } = 3;
    public int MaxCandidatesPerIncident { get; init; } = 3;
    public bool ReturnToPreferred { get; init; }
}

public sealed record DnsProfile
{
    public DnsProviderKind Kind { get; init; } = DnsProviderKind.System;
    public List<string> ServerAddresses { get; init; } = [];
    public bool LocalDoh { get; init; }
    public string? DohTemplate { get; init; }
    public bool AllowUnencryptedFallback { get; init; }
    public List<int> InterfaceIndexes { get; init; } = [];
}

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public ThemePreference Theme { get; init; } = ThemePreference.System;
    public bool StartUiWithWindows { get; init; } = true;
    public bool StartUiMinimized { get; init; } = true;
    public bool RestoreProtectionAtBoot { get; init; } = true;
    public bool NotificationsEnabled { get; init; } = true;
    public bool CheckUpdatesAutomatically { get; init; } = true;
    public int UpdateCheckHours { get; init; } = 24;
    public int BenchmarkParallelism { get; init; } = 8;
    public int BenchmarkWarmupSeconds { get; init; } = 4;
    public bool DeadByDaylightServerFixEnabled { get; init; }
    public string? PreferredStrategyId { get; init; }
    public List<string> EnabledServiceIds { get; init; } = ["discord", "youtube", "dead-by-daylight"];
    public List<string> CriticalServiceIds { get; init; } = ["discord", "youtube"];
    public bool PackageIpSet { get; init; }
    public GameFilterSettings GameFilter { get; init; } = new();
    public AutoSwitchSettings AutoSwitch { get; init; } = new();
    public DnsProfile Dns { get; init; } = new();
}

public sealed record RuntimeSnapshot
{
    public EngineStatus Status { get; init; } = EngineStatus.Unavailable;
    public bool IsProtectionEnabled { get; init; }
    public string? ActiveStrategyId { get; init; }
    public string? ActiveStrategyName { get; init; }
    public EngineKind? ActiveEngine { get; init; }
    public string? EngineVersion { get; init; }
    public DbdFixMode DbdFixMode { get; init; }
    public string? NetworkProfileId { get; init; }
    public DateTimeOffset? LastHealthCheck { get; init; }
    public List<ServiceHealthResult> Services { get; init; } = [];
    public string? LastSwitchReason { get; init; }
    public string? Fault { get; init; }
}

public sealed record UpdateCandidate
{
    public required PackageProviderKind Provider { get; init; }
    public required string Version { get; init; }
    public required Uri DownloadUri { get; init; }
    public required UpdateTransport Transport { get; init; }
    public string? Sha256 { get; init; }
    public long? Size { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public bool RequiresMirrorWarning { get; init; }
}

public sealed record DnsAdapterSnapshot
{
    public required int InterfaceIndex { get; init; }
    public required string InterfaceAlias { get; init; }
    public List<string> OriginalServers { get; init; } = [];
    public List<string> AppliedServers { get; init; } = [];
    public bool WasDhcp { get; init; }
    public string? AdapterId { get; init; }
    public bool? WasDhcpV6 { get; init; }
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record BenchmarkProgress
{
    public required string RunId { get; init; }
    public int CurrentStrategy { get; init; }
    public int TotalStrategies { get; init; }
    public string? StrategyName { get; init; }
    public string? Stage { get; init; }
    public double Percent { get; init; }
}

public sealed record PackageFileEntry
{
    public required string PackId { get; init; }
    public required string RelativePath { get; init; }
    public required string FileName { get; init; }
    public string DirectoryName { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
    public PackageFileEditKind EditKind { get; init; }
    public bool IsEditable => EditKind != PackageFileEditKind.Protected;
    public bool IsOverridden { get; init; }
}

public sealed record PackageFileContent
{
    public required PackageFileEntry Entry { get; init; }
    public string? Text { get; init; }
    public string? EncodingName { get; init; }
    public required string Sha256 { get; init; }
}
