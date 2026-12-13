namespace AutoZapret.Core;

public static class BenchmarkScorer
{
    public static IReadOnlyList<StrategyBenchmarkResult> Rank(IEnumerable<StrategyBenchmarkResult> results) =>
        results
            .OrderByDescending(static r => r.Error is null)
            .ThenByDescending(static r => r.Services.Count(s => s.IsReachable))
            .ThenByDescending(static r => r.CriticalServicesPassed)
            .ThenByDescending(static r => r.CriticalServicesTotal == 0 || r.CriticalServicesPassed == r.CriticalServicesTotal)
            .ThenByDescending(static r => r.SuccessRatio)
            .ThenByDescending(static r => r.StabilityRatio)
            .ThenBy(static r => r.MedianLatencyMilliseconds ?? double.MaxValue)
            .ThenBy(static r => r.P95LatencyMilliseconds ?? double.MaxValue)
            .ThenBy(static r => r.JitterMilliseconds ?? double.MaxValue)
            .ThenBy(static r => r.StrategyName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static string? SelectBestStrategy(
        IReadOnlyList<StrategyBenchmarkResult> ranked,
        IReadOnlyList<string> requiredServiceIds) =>
        ranked.FirstOrDefault(result => result.Error is null && requiredServiceIds.All(id =>
            result.Services.Any(service => service.IsReachable &&
                service.ServiceId.Equals(id, StringComparison.OrdinalIgnoreCase))))?.StrategyId;

    public static StrategyBenchmarkResult Create(
        StrategyDefinition strategy,
        IReadOnlyList<ServiceHealthResult> services,
        int rounds,
        string? error = null)
    {
        var critical = services.Where(static s => s.IsCritical).ToArray();
        var probes = services.SelectMany(static s => s.Probes).ToArray();
        var successful = probes.Count(static p => p.Status == ProbeStatus.Success);
        var latencies = probes
            .Where(static p => p.Status == ProbeStatus.Success && p.LatencyMilliseconds is not null)
            .Select(static p => p.LatencyMilliseconds!.Value)
            .Order()
            .ToArray();

        var serviceStability = services.Count == 0
            ? 0
            : services.Count(static s => s.IsReachable) / (double)services.Count;

        return new StrategyBenchmarkResult
        {
            StrategyId = strategy.Id,
            StrategyName = strategy.DisplayName,
            Engine = strategy.Engine,
            CriticalServicesPassed = critical.Count(static s => s.IsReachable),
            CriticalServicesTotal = critical.Length,
            SuccessRatio = probes.Length == 0 ? 0 : successful / (double)probes.Length,
            StabilityRatio = Math.Clamp(serviceStability / Math.Max(1, rounds) * rounds, 0, 1),
            MedianLatencyMilliseconds = Percentile(latencies, 0.50),
            P95LatencyMilliseconds = Percentile(latencies, 0.95),
            JitterMilliseconds = StandardDeviation(latencies),
            Services = [.. services],
            Error = error
        };
    }

    private static double? Percentile(double[] ordered, double percentile)
    {
        if (ordered.Length == 0) return null;
        var index = (ordered.Length - 1) * percentile;
        var lower = (int)Math.Floor(index);
        var upper = (int)Math.Ceiling(index);
        if (lower == upper) return ordered[lower];
        return ordered[lower] + ((ordered[upper] - ordered[lower]) * (index - lower));
    }

    private static double? StandardDeviation(double[] values)
    {
        if (values.Length < 2) return values.Length == 0 ? null : 0;
        var average = values.Average();
        return Math.Sqrt(values.Sum(value => Math.Pow(value - average, 2)) / values.Length);
    }
}

public sealed class AutoSwitchPolicy
{
    private readonly Queue<DateTimeOffset> _recentSwitches = new();
    private int _consecutiveFailures;
    private DateTimeOffset? _lastSwitch;

    public bool RegisterHealth(bool internetReachable, bool criticalServicesReachable, AutoSwitchSettings settings, DateTimeOffset now)
    {
        if (!settings.Enabled || !internetReachable)
        {
            _consecutiveFailures = 0;
            return false;
        }

        if (criticalServicesReachable)
        {
            _consecutiveFailures = 0;
            return false;
        }

        _consecutiveFailures++;
        if (_consecutiveFailures < Math.Max(1, settings.ConsecutiveFailures)) return false;
        if (_lastSwitch is { } last && now - last < TimeSpan.FromMinutes(settings.CooldownMinutes)) return false;

        while (_recentSwitches.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromHours(1))
            _recentSwitches.Dequeue();

        return _recentSwitches.Count < settings.MaxSwitchesPerHour;
    }

    public void MarkSwitched(DateTimeOffset now)
    {
        _consecutiveFailures = 0;
        _lastSwitch = now;
        _recentSwitches.Enqueue(now);
    }
}

