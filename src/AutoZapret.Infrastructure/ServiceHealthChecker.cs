using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class ServiceHealthChecker(IProbeExecutor probes) : IServiceHealthChecker
{
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public async Task<IReadOnlyList<ServiceHealthResult>> CheckAsync(
        IReadOnlyList<ServiceProfile> services,
        int rounds = 1,
        int parallelism = 8,
        CancellationToken cancellationToken = default)
    {
        rounds = Math.Clamp(rounds, 1, 10);
        parallelism = Math.Clamp(parallelism, 1, 32);
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var probeGate = new SemaphoreSlim(parallelism, parallelism);
            var tasks = new List<Task<ProbeResult>>();
            foreach (var service in services)
            foreach (var probe in service.Probes)
            for (var round = 0; round < rounds; round++)
                tasks.Add(RunProbeAsync(service.Id, probe, probeGate, cancellationToken));

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            return services.Select(service => Aggregate(service, results, rounds)).ToArray();
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<ProbeResult> RunProbeAsync(
        string serviceId,
        ProbeDefinition probe,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await probes.ExecuteAsync(serviceId, probe, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static ServiceHealthResult Aggregate(ServiceProfile service, IReadOnlyList<ProbeResult> allResults, int rounds)
    {
        var serviceResults = allResults.Where(result =>
            result.ServiceId.Equals(service.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var requiredProbeIds = service.Probes.Where(static probe => probe.Required)
            .Select(static probe => probe.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requiredProbeIds.Count == 0)
            requiredProbeIds.UnionWith(service.Probes.Select(static probe => probe.Id));

        var requiredSuccesses = serviceResults.Count(result =>
            requiredProbeIds.Contains(result.ProbeId) && result.Status == ProbeStatus.Success);
        var threshold = Math.Max(1, service.RequiredSuccessCount) * rounds;
        var latencies = serviceResults
            .Where(static result => result.Status == ProbeStatus.Success && result.LatencyMilliseconds is not null)
            .Select(static result => result.LatencyMilliseconds!.Value)
            .Order()
            .ToArray();

        return new ServiceHealthResult
        {
            ServiceId = service.Id,
            DisplayName = service.DisplayName,
            IsCritical = service.IsCritical,
            IsReachable = requiredSuccesses >= threshold && requiredProbeIds.All(id =>
                serviceResults.Count(r => r.ProbeId.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                    r.Status == ProbeStatus.Success) == rounds),
            MedianLatencyMilliseconds = latencies.Length == 0 ? null : latencies[latencies.Length / 2],
            Probes = serviceResults
        };
    }
}
