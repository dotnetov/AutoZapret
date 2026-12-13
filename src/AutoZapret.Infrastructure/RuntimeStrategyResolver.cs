using System.Globalization;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class RuntimeStrategyResolver(AppPaths paths, IStateStore store) : IRuntimeStrategyResolver
{
    public async Task<(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, string Version, DbdFixMode DbdFixMode)> ResolveAsync(
        StrategyDefinition strategy,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var gameFilter = settings.GameFilter?.Normalize()
            ?? throw new InvalidDataException("Настройки игровых TCP/UDP-фильтров отсутствуют.");
        var packs = await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false);
        var preferredProvider = EnginePackSelection.GetProvider(strategy);
        var candidates = packs
            .Where(pack => pack.Engine == strategy.Engine && pack.IsEnabled && pack.IsValidated && Directory.Exists(pack.PackageRoot))
            .OrderByDescending(pack => preferredProvider is not null && pack.Provider == preferredProvider)
            .ThenByDescending(static pack => pack.IsPreferred)
            .ThenByDescending(static pack => pack.SelectedAt)
            .ThenByDescending(static pack => pack.Version, ReleaseVersionComparer.Instance)
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException($"Не установлен совместимый движок {strategy.Engine}.");

        var pack = candidates.FirstOrDefault(candidate => candidate.IsPreferred &&
                       (preferredProvider is null || candidate.Provider == preferredProvider))
                   ?? candidates.FirstOrDefault(candidate =>
                       strategy.CompatibleEngineVersion is null ||
                       ReleaseVersionComparer.Instance.Compare(candidate.Version, strategy.CompatibleEngineVersion) >= 0)
                   ?? candidates[0];

        var executable = Path.GetFullPath(Path.Combine(pack.PackageRoot, pack.ExecutableRelativePath));
        EnsureInside(pack.PackageRoot, executable);
        if (!File.Exists(executable)) throw new FileNotFoundException("Исполняемый файл движка отсутствует.", executable);

        var contentRoot = EnginePackLayout.ResolveContentRoot(pack);
        var overlays = await MaterializeOverlaysAsync(settings, cancellationToken).ConfigureAwait(false);
        var packBin = strategy.Engine == EngineKind.Zapret1 || pack.Provider == PackageProviderKind.Flowseal
            ? FindDirectory(contentRoot, "bin", "binaries\\windows-x86_64")
            : FindDirectory(contentRoot, "binaries\\windows-x86_64", string.Empty);
        var packLists = FindDirectory(contentRoot, "lists", "files");

        var applyEacSafeDbdFix =
            settings.DeadByDaylightServerFixEnabled &&
            strategy.Engine == EngineKind.Zapret1 &&
            pack.Provider == PackageProviderKind.Flowseal;
        var (tcpPorts, udpPorts, legacyPorts) = await GetGamePortsAsync(settings, gameFilter, cancellationToken).ConfigureAwait(false);
        var source = pack.Provider == PackageProviderKind.Flowseal && strategy.Engine == EngineKind.Zapret2
            ? StrategyImporter.YoutubeArguments(strategy.Arguments, contentRoot) : strategy.Arguments;
        var arguments = source.Select(argument => ResolveArgument(
            argument,
            contentRoot,
            packBin,
            packLists,
            overlays,
            tcpPorts,
            udpPorts,
            legacyPorts,
            gameFilter.Mode, settings.PackageIpSet && pack.Provider == PackageProviderKind.Flowseal)).ToList();

        if (arguments.Sum(static argument => argument.Length + 3) + executable.Length + 3 > 30_000)
            throw new InvalidDataException("Команда стратегии с выбранными портами превышает безопасный лимит Windows.");

        foreach (var argument in arguments) ValidateResolvedPathArguments(argument, pack.PackageRoot, overlays);
        var dbdFixMode = !settings.DeadByDaylightServerFixEnabled
            ? DbdFixMode.Disabled
            : applyEacSafeDbdFix
                ? DbdFixMode.EacSafeFlowseal
                : DbdFixMode.ExclusionsOnly;
        return (executable, arguments, Path.GetDirectoryName(executable)!, pack.Version, dbdFixMode);
    }

    private async Task<string> MaterializeOverlaysAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        paths.EnsureCreated();
        var services = await store.GetServicesAsync(cancellationToken).ConfigureAwait(false);
        var selected = services.Where(service => settings.EnabledServiceIds.Contains(service.Id, StringComparer.OrdinalIgnoreCase) || service.IsEnabledForBypass).ToArray();

        var domains = selected.SelectMany(static s => s.Rules.Domains)
            .Where(IsSafeDomain)
            .Where(domain =>
                !settings.DeadByDaylightServerFixEnabled ||
                !DbdServerFixCatalog.ExcludedDomains.Contains(domain, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var ipRanges = selected.SelectMany(static s => s.Rules.IpRanges)
            .Where(static value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        await AtomicWriteAsync(Path.Combine(paths.OverlaysRoot, "domains.txt"), domains.Length == 0 ? ["domain.example.invalid"] : domains, cancellationToken);
        await AtomicWriteAsync(
            Path.Combine(paths.OverlaysRoot, "domains-exclude.txt"),
            settings.DeadByDaylightServerFixEnabled
                ? DbdServerFixCatalog.ExcludedDomains
                : ["domain.example.invalid"],
            cancellationToken);
        await AtomicWriteAsync(
            Path.Combine(paths.OverlaysRoot, DbdServerFixCatalog.EacControlPlaneOverlayFileName),
            settings.DeadByDaylightServerFixEnabled
                ? DbdServerFixCatalog.EacControlPlaneDomains
                : ["domain.example.invalid"],
            cancellationToken);
        await AtomicWriteAsync(Path.Combine(paths.OverlaysRoot, "ipset-all.txt"), ipRanges.Length == 0 ? ["203.0.113.113/32"] : ipRanges, cancellationToken);
        await AtomicWriteAsync(Path.Combine(paths.OverlaysRoot, "ipset-exclude.txt"), ["203.0.113.113/32"], cancellationToken);
        return paths.OverlaysRoot;
    }

    private async Task<(string Tcp, string Udp, string Legacy)> GetGamePortsAsync(
        AppSettings settings,
        GameFilterSettings gameFilter,
        CancellationToken cancellationToken)
    {
        if (gameFilter.Mode != GameFilterMode.SelectedServices)
        {
            var tcp = gameFilter.Mode is GameFilterMode.Tcp or GameFilterMode.TcpAndUdp ? gameFilter.TcpPorts : "12";
            var udp = gameFilter.Mode is GameFilterMode.Udp or GameFilterMode.TcpAndUdp ? gameFilter.UdpPorts : "12";
            return (tcp, udp, gameFilter.Mode == GameFilterMode.Udp ? udp : tcp);
        }

        var services = await store.GetServicesAsync(cancellationToken).ConfigureAwait(false);
        var selected = services
            .Where(service => settings.EnabledServiceIds.Contains(service.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
        var tcpPorts = FormatPorts(selected.SelectMany(static service => service.Rules.TcpPorts));
        var udpPorts = FormatPorts(selected.SelectMany(static service => service.Rules.UdpPorts));
        return (tcpPorts, udpPorts, MergePorts(tcpPorts, udpPorts));
    }

    private static string FormatPorts(IEnumerable<int> values)
    {
        var ports = values
            .Where(static port => port is > 0 and <= 65535)
            .Distinct().Order().Select(static port => port.ToString(CultureInfo.InvariantCulture)).ToArray();
        return ports.Length == 0 ? "12" : string.Join(',', ports);
    }

    private static string ResolveArgument(
        string argument,
        string packRoot,
        string packBin,
        string packLists,
        string overlays,
        string tcpPorts,
        string udpPorts,
        string legacyPorts,
        GameFilterMode gameFilterMode, bool packageIpSet)
    {
        if (gameFilterMode != GameFilterMode.SelectedServices)
        {
            if (argument.StartsWith("--wf-tcp", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase))
                legacyPorts = tcpPorts;
            else if (argument.StartsWith("--wf-udp", StringComparison.OrdinalIgnoreCase) ||
                     argument.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase))
                legacyPorts = udpPorts;
        }

        argument = argument
            .Replace("${PACK_ROOT}", packRoot, StringComparison.Ordinal)
            .Replace("${PACK_BIN}", packBin, StringComparison.Ordinal)
            .Replace("${PACK_LISTS}", packLists, StringComparison.Ordinal)
            .Replace("${OVERLAYS}", overlays, StringComparison.Ordinal)
            .Replace("${GAME_TCP}", tcpPorts, StringComparison.Ordinal)
            .Replace("${GAME_UDP}", udpPorts, StringComparison.Ordinal)
            .Replace("${GAME_ALL}", legacyPorts, StringComparison.Ordinal);

        argument = ReplaceKnownUserList(argument, packLists, "list-general-user.txt", Path.Combine(overlays, "domains.txt"));
        argument = ReplaceKnownUserList(argument, packLists, "list-exclude-user.txt", Path.Combine(overlays, "domains-exclude.txt"));
        argument = ReplaceKnownUserList(argument, packLists, "ipset-exclude-user.txt", Path.Combine(overlays, "ipset-exclude.txt"));
        if (!packageIpSet && argument.Contains(Path.Combine(packLists, "ipset-all.txt"), StringComparison.OrdinalIgnoreCase))
            argument = argument.Replace(Path.Combine(packLists, "ipset-all.txt"), Path.Combine(overlays, "ipset-all.txt"), StringComparison.OrdinalIgnoreCase);
        return argument;
    }

    private static string ReplaceKnownUserList(string argument, string packLists, string fileName, string replacement) =>
        argument.Replace(Path.Combine(packLists, fileName), replacement, StringComparison.OrdinalIgnoreCase);

    private static string MergePorts(string tcp, string udp) => string.Join(',', tcp.Split(',').Concat(udp.Split(',')).Distinct());

    private static string FindDirectory(string root, params string[] relativeCandidates)
    {
        foreach (var candidate in relativeCandidates)
        {
            var path = Path.GetFullPath(Path.Combine(root, candidate));
            if (Directory.Exists(path)) return path;
        }
        return root;
    }

    private static void ValidateResolvedPathArguments(string argument, string packRoot, string overlays)
    {
        if (argument.Contains("${", StringComparison.Ordinal))
            throw new InvalidDataException($"Не удалось разрешить placeholder: {argument}");
        if (argument.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException("Parent traversal в аргументе стратегии запрещён.");

        var separator = argument.IndexOf('=');
        if (separator < 0) return;
        var option = argument[..separator];
        if (!(option.Contains("hostlist", StringComparison.OrdinalIgnoreCase) ||
              option.Contains("ipset", StringComparison.OrdinalIgnoreCase) ||
              option.Contains("fake", StringComparison.OrdinalIgnoreCase) ||
              option.Contains("pattern", StringComparison.OrdinalIgnoreCase) ||
              option.Equals("--lua-init", StringComparison.OrdinalIgnoreCase) ||
              option.Equals("--wf-raw-part", StringComparison.OrdinalIgnoreCase) ||
              option.StartsWith("--blob", StringComparison.OrdinalIgnoreCase))) return;

        var value = argument[(separator + 1)..].TrimStart('@');
        if (option.StartsWith("--blob", StringComparison.OrdinalIgnoreCase) && value.Contains(':'))
            value = value[(value.IndexOf(':') + 1)..];
        if (!Path.IsPathFullyQualified(value)) return;
        var full = Path.GetFullPath(value);
        if (!IsInside(packRoot, full) && !IsInside(overlays, full))
            throw new InvalidDataException($"Стратегия ссылается на файл вне управляемых каталогов: {full}");
    }

    private static void EnsureInside(string root, string path)
    {
        if (!IsInside(root, path)) throw new InvalidDataException("Путь движка выходит за пределы пакета.");
    }

    private static bool IsInside(string root, string path)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedPath = Path.GetFullPath(path);
        return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeDomain(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 253) return false;
        return value.Split('.').All(label => label.Length is > 0 and <= 63 && label.All(c => char.IsLetterOrDigit(c) || c == '-'));
    }

    private static async Task AtomicWriteAsync(string path, IEnumerable<string> lines, CancellationToken cancellationToken)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllLinesAsync(temp, lines, cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}
