namespace AutoZapret.Core;

public static class EnginePackSelection
{
    public static PackageProviderKind? GetProvider(StrategyDefinition strategy) =>
        strategy.ProviderId.ToLowerInvariant() switch
        {
            "flowseal" => PackageProviderKind.Flowseal,
            "zapret1" => PackageProviderKind.Zapret1,
            "zapret2" or "autozapret-zapret2" => PackageProviderKind.Zapret2,
            _ => null
        };

    public static bool IsAvailable(StrategyDefinition strategy, IEnumerable<EnginePackManifest> packs)
    {
        var provider = GetProvider(strategy);
        return packs.Any(pack => pack.Engine == strategy.Engine && pack.IsEnabled && pack.IsValidated &&
            (provider is null || pack.Provider == provider));
    }
}
