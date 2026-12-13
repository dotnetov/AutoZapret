using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using AutoZapret.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AutoZapret.Infrastructure;

public sealed class WindowsDnsManager(AppPaths paths, ILogger<WindowsDnsManager> logger) : IDnsManager, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string SnapshotPath => Path.Combine(paths.StateRoot, "dns-owned.json");

    private LocalDohProxy? proxy;
    private string ProfilePath => Path.Combine(paths.StateRoot, "doh-active.json");

    public async Task ResumeAsync(CancellationToken token)
    {
        if (!File.Exists(ProfilePath) || proxy != null) return;
        var profile = JsonSerializer.Deserialize<DnsProfile>(await File.ReadAllTextAsync(ProfilePath, token));
        if (profile is { LocalDoh: true }) await ApplyAsync(profile, token);
    }

    public async Task<IReadOnlyList<DnsAdapterSnapshot>> ApplyAsync(DnsProfile profile, CancellationToken cancellationToken = default)
    {
        if (profile.Kind == DnsProviderKind.System)
        {
            await RestoreOwnedAsync(cancellationToken);
            return [];
        }
        var servers = ResolveServers(profile);
        if (servers.Count == 0) throw new InvalidDataException("Укажите IP-адрес DNS-сервера.");
        var local = profile.LocalDoh || !string.IsNullOrWhiteSpace(profile.DohTemplate);
        await _gate.WaitAsync(cancellationToken);
        LocalDohProxy? candidate = null;
        try
        {
            paths.EnsureCreated();
            if (local)
            {
                candidate = new LocalDohProxy(profile, servers);
                await candidate.VerifyAsync(cancellationToken);
                if (proxy == null) candidate.Start();
            }
            var replacing = proxy != null;
            await RestoreCoreAsync();
            if (replacing) candidate?.Start();
            var adapters = GetEligibleAdapters(profile.InterfaceIndexes);
            if (adapters.Count == 0) throw new InvalidOperationException("Нет активных сетевых адаптеров.");
            var snapshots = adapters.Select(adapter => new DnsAdapterSnapshot
            {
                InterfaceIndex = adapter.Index,
                AdapterId = adapter.Id,
                InterfaceAlias = adapter.Alias,
                OriginalServers = adapter.Dns,
                AppliedServers = local ? adapter.Loopbacks : [.. servers],
                WasDhcp = adapter.WasDhcp,
                WasDhcpV6 = adapter.WasDhcpV6
            }).ToArray();

            var pending = await ReadSnapshotsAsync(cancellationToken);
            await SaveSnapshotsAsync([.. pending, .. snapshots], cancellationToken);
            proxy = candidate;
            candidate = null;
            try
            {
                foreach (var snapshot in snapshots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await SetServersAsync(snapshot.InterfaceIndex, snapshot.AppliedServers, CancellationToken.None);
                }
                if (local)
                {
                    var updated = GetEligibleAdapters(profile.InterfaceIndexes);
                    foreach (var saved in snapshots)
                    {
                        var adapter = updated.FirstOrDefault(item => item.Id == saved.AdapterId);
                        if (adapter == null || !SameAddresses(adapter.Dns, saved.AppliedServers))
                            throw new IOException($"Windows не применила DNS для {saved.InterfaceAlias}.");
                    }
                }
                await RunPowerShellAsync("Clear-DnsClientCache", CancellationToken.None);
                if (local)
                {
                    var temp = ProfilePath + ".tmp";
                    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(profile with { LocalDoh = true }), cancellationToken);
                    File.Move(temp, ProfilePath, true);
                }
                else File.Delete(ProfilePath);
            }
            catch
            {
                await RestoreCoreAsync();
                throw;
            }
            return snapshots;
        }
        finally
        {
            candidate?.Dispose();
            _gate.Release();
        }
    }

    public Task RestoreOwnedAsync(CancellationToken cancellationToken = default) => RestoreAsync(false, cancellationToken);

    public Task PauseAsync(CancellationToken token) => RestoreAsync(true, token);

    private async Task RestoreAsync(bool pause, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!pause) File.Delete(ProfilePath);
            await RestoreCoreAsync();
        }
        finally { _gate.Release(); }
    }

    public Task<IReadOnlyList<DnsAdapterSnapshot>> GetOwnedSnapshotsAsync(CancellationToken cancellationToken = default) =>
        ReadSnapshotsAsync(cancellationToken);

    private async Task RestoreCoreAsync()
    {
        var snapshots = await ReadSnapshotsAsync(CancellationToken.None);
        var pending = new List<DnsAdapterSnapshot>();
        var errors = new List<Exception>();
        foreach (var snapshot in snapshots)
        {
            try
            {
                var adapter = GetEligibleAdapters([], true).FirstOrDefault(item =>
                    snapshot.AdapterId != null ? item.Id == snapshot.AdapterId : item.Index == snapshot.InterfaceIndex);
                if (adapter == null)
                {
                    pending.Add(snapshot);
                    continue;
                }
                foreach (var command in RestoreCommands(snapshot, adapter.Index, adapter.Dns))
                    await RunPowerShellAsync(command, CancellationToken.None);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
                pending.Add(snapshot);
            }
        }
        if (pending.Count == 0) File.Delete(SnapshotPath);
        else await SaveSnapshotsAsync(pending, CancellationToken.None);
        if (errors.Count > 0) throw new AggregateException("Не удалось восстановить DNS.", errors);
        proxy?.Dispose();
        proxy = null;
        if (snapshots.Count > 0) await RunPowerShellAsync("Clear-DnsClientCache", CancellationToken.None);
    }

    internal static IEnumerable<string> RestoreCommands(DnsAdapterSnapshot snapshot, int index, IReadOnlyList<string> currentServers)
    {
        foreach (var family in new[] { "IPv4", "IPv6" })
        {
            var v6 = family == "IPv6";
            bool Match(string address) => IPAddress.Parse(address).AddressFamily ==
                (v6 ? System.Net.Sockets.AddressFamily.InterNetworkV6 : System.Net.Sockets.AddressFamily.InterNetwork);
            var applied = snapshot.AppliedServers.Where(Match).ToList();
            var current = currentServers.Where(Match).ToList();
            if (applied.Count == 0 || !SameAddresses(current, applied)) continue;
            var original = snapshot.OriginalServers.Where(Match).Select(ip => IPAddress.Parse(ip).ToString()).ToArray();
            var automatic = v6 ? snapshot.WasDhcpV6 ?? snapshot.WasDhcp : snapshot.WasDhcp;
            var option = automatic || original.Length == 0 ? "-ResetServerAddresses"
                : "-ServerAddresses @('" + string.Join("','", original) + "')";
            yield return $"Get-DnsClientServerAddress -InterfaceIndex {index} -AddressFamily {family} | Set-DnsClientServerAddress {option}";
        }
    }

    public void Dispose() => proxy?.Dispose();

    private static IReadOnlyList<string> ResolveServers(DnsProfile profile)
    {
        var values = profile.Kind switch
        {
            DnsProviderKind.Cloudflare => new[] { "1.1.1.1", "1.0.0.1", "2606:4700:4700::1111", "2606:4700:4700::1001" },
            DnsProviderKind.Google => new[] { "8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844" },
            DnsProviderKind.Quad9 => new[] { "9.9.9.9", "149.112.112.112", "2620:fe::fe", "2620:fe::9" },
            _ => profile.ServerAddresses.ToArray()
        };
        if (values.Any(value => !IPAddress.TryParse(value, out _)))
            throw new InvalidDataException("Проверьте IP-адреса DNS-серверов.");
        return values.Select(value => IPAddress.Parse(value).ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static List<AdapterInfo> GetEligibleAdapters(IReadOnlyCollection<int> selected, bool includeDown = false)
    {
        var result = new List<AdapterInfo>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if ((!includeDown && adapter.OperationalStatus != OperationalStatus.Up) || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var properties = adapter.GetIPProperties();
            int index;
            try
            {
                index = adapter.Supports(NetworkInterfaceComponent.IPv4)
                    ? properties.GetIPv4Properties()?.Index ?? 0
                    : properties.GetIPv6Properties()?.Index ?? 0;
            }
            catch (NetworkInformationException) { continue; }
            if (index <= 0 || selected.Count > 0 && !selected.Contains(index)) continue;
            using var registry = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{adapter.Id}");
            var staticNameServers = registry?.GetValue("NameServer") as string;
            using var registryV6 = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{adapter.Id}");
            var loopbacks = new List<string>();
            if (adapter.Supports(NetworkInterfaceComponent.IPv4)) loopbacks.Add("127.0.0.1");
            if (adapter.Supports(NetworkInterfaceComponent.IPv6)) loopbacks.Add("::1");
            if (loopbacks.Count == 0) continue;
            result.Add(new AdapterInfo(index, adapter.Id, adapter.Name, properties.DnsAddresses.Select(a => a.ToString()).ToList(),
                string.IsNullOrWhiteSpace(staticNameServers), string.IsNullOrWhiteSpace(registryV6?.GetValue("NameServer") as string), loopbacks));
        }
        return result;
    }

    private static Task SetServersAsync(int interfaceIndex, IReadOnlyList<string> servers, CancellationToken cancellationToken)
    {
        var quoted = string.Join(',', servers.Select(static server => "'" + server.Replace("'", "''", StringComparison.Ordinal) + "'"));
        return RunPowerShellAsync($"Set-DnsClientServerAddress -InterfaceIndex {interfaceIndex} -ServerAddresses @({quoted})", cancellationToken);
    }

    private static Task RunPowerShellAsync(string command, CancellationToken cancellationToken) =>
        RunProcessAsync("powershell.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-Command", "$ErrorActionPreference = 'Stop'; " + command], cancellationToken);

    private static async Task RunProcessAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = fileName, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var output = (await outputTask.ConfigureAwait(false)) + (await errorTask.ConfigureAwait(false));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Не удалось изменить DNS (код {process.ExitCode}): {output.Trim()}");
    }

    private async Task SaveSnapshotsAsync(IReadOnlyList<DnsAdapterSnapshot> snapshots, CancellationToken cancellationToken)
    {
        var temp = SnapshotPath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(snapshots), cancellationToken).ConfigureAwait(false);
        File.Move(temp, SnapshotPath, overwrite: true);
    }

    private async Task<IReadOnlyList<DnsAdapterSnapshot>> ReadSnapshotsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(SnapshotPath)) return [];
        try
        {
            await using var stream = File.OpenRead(SnapshotPath);
            return await JsonSerializer.DeserializeAsync<List<DnsAdapterSnapshot>>(stream, cancellationToken: cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            logger.LogError(exception, "Unable to read owned DNS snapshot");
            throw;
        }
    }

    internal static bool SameAddresses(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.Select(IPAddress.Parse).ToHashSet().SetEquals(right.Select(IPAddress.Parse));

    private sealed record AdapterInfo(int Index, string Id, string Alias, List<string> Dns, bool WasDhcp, bool WasDhcpV6, List<string> Loopbacks);
}
