using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class NetworkProfileProvider : INetworkProfileProvider
{
    public Task<string> GetCurrentProfileIdAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(static adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(adapter => new
            {
                adapter.Id,
                Gateways = adapter.GetIPProperties().GatewayAddresses.Select(static gateway => gateway.Address.ToString()).Order().ToArray(),
                Dns = adapter.GetIPProperties().DnsAddresses.Select(static address => address.ToString()).Order().ToArray()
            })
            .Where(static adapter => adapter.Gateways.Length > 0)
            .OrderBy(static adapter => adapter.Id, StringComparer.Ordinal)
            .ToArray();
        var fingerprint = string.Join('|', active.Select(static adapter => $"{adapter.Id}:{string.Join(',', adapter.Gateways)}:{string.Join(',', adapter.Dns)}"));
        if (fingerprint.Length == 0) fingerprint = "offline";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return Task.FromResult(Convert.ToHexString(hash)[..16].ToLowerInvariant());
    }
}

