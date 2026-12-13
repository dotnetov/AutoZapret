namespace AutoZapret.Core;

public sealed record WinHttpProxyStatus
{
    public bool IsSupported { get; init; } = true;
    public bool IsProxyConfigured { get; init; }
    public string? ProxyServer { get; init; }
    public string? BypassList { get; init; }
    public bool IsLoopbackProxy { get; init; }
    public bool? IsProxyReachable { get; init; }
    public bool RequiresRepair { get; init; }
    public string Summary { get; init; } = "Проверка системного прокси ещё не выполнена";
}

public sealed record DbdEacCompatibilityStatus
{
    public bool IsGameOrEacRunning { get; init; }
    public bool IsProtectionPaused { get; init; }
    public string? ResumeStrategyId { get; init; }
    public string Summary { get; init; } = "DBD/EAC не запущен";
}
