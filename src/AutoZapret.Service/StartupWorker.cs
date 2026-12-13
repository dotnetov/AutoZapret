using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Service;

public sealed class StartupWorker(
    IStateStore store,
    IEngineCoordinator engine,
    IDnsManager dns,
    ILogger<StartupWorker> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (dns is WindowsDnsManager manager)
        {
            try { await manager.PauseAsync(cancellationToken); }
            catch (Exception ex) { logger.LogError(ex, "DNS recovery failed"); }
        }
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var packs = await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false);
        var zapret2 = packs.Where(pack => pack.Engine == EngineKind.Zapret2 && pack.IsValidated && Directory.Exists(pack.PackageRoot))
            .OrderByDescending(static pack => pack.IsPreferred)
            .ThenByDescending(static pack => pack.Version, ReleaseVersionComparer.Instance).FirstOrDefault();
        var existing = (await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(static strategy => strategy.Id, StringComparer.OrdinalIgnoreCase);
        var curated = (zapret2 is null ? [] : CuratedStrategyCatalog.CreateZapret2Profiles(zapret2.Version))
            .Select(strategy => existing.TryGetValue(strategy.Id, out var current)
                ? strategy with
                {
                    IsEnabled = current.IsEnabled,
                    IncludeInAutoSwitch = current.IncludeInAutoSwitch
                }
                : strategy)
            .ToArray();
        await store.SaveStrategiesAsync(curated, cancellationToken).ConfigureAwait(false);

        var settings = await store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings.RestoreProtectionAtBoot && dns is WindowsDnsManager local)
        {
            try { await local.ResumeAsync(cancellationToken); }
            catch (Exception ex) { logger.LogWarning(ex, "DoH startup failed"); }
        }
        if (!settings.RestoreProtectionAtBoot || string.IsNullOrWhiteSpace(settings.PreferredStrategyId)) return;
        var strategy = (await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item =>
                item.IsEnabled &&
                item.Id.Equals(settings.PreferredStrategyId, StringComparison.OrdinalIgnoreCase));
        if (strategy is null || !EnginePackSelection.IsAvailable(strategy, packs)) return;
        try { await engine.StartAsync(strategy, settings, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) { logger.LogWarning(exception, "Unable to restore protection at service start"); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (dns is WindowsDnsManager local) await local.PauseAsync(CancellationToken.None);
            else await dns.RestoreOwnedAsync(cancellationToken);
        }
        catch (Exception exception) { logger.LogWarning(exception, "Unable to restore owned DNS while stopping service"); }
    }
}
