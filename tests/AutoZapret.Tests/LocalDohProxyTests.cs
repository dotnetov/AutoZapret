using System.Net;
using System.Net.Sockets;
using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class LocalDohProxyTests
{
    [Fact]
    public void DetectsWindowsResolutionErrorsWithoutFlaggingTls()
    {
        Assert.True(ProbeExecutor.IsDnsFailure(new HttpRequestException(HttpRequestError.NameResolutionError)));
        Assert.True(ProbeExecutor.IsDnsFailure(new IOException("DNS", new SocketException((int)SocketError.HostNotFound))));
        Assert.False(ProbeExecutor.IsDnsFailure(new HttpRequestException(HttpRequestError.SecureConnectionError)));
        Assert.False(ProbeExecutor.IsDnsFailure(new SocketException((int)SocketError.ConnectionReset)));
    }

    [Fact]
    public void NormalizesAddressesBeforeRestoringDns()
    {
        Assert.True(WindowsDnsManager.SameAddresses(["0:0:0:0:0:0:0:1"], ["::1"]));
        Assert.False(WindowsDnsManager.SameAddresses(["8.8.8.8"], ["127.0.0.1"]));
    }

    [Fact]
    public void RestoreSeparatesAutomaticAndStaticFamiliesAndPreservesExternalChanges()
    {
        var snapshot = new DnsAdapterSnapshot
        {
            InterfaceIndex = 5, InterfaceAlias = "Wi-Fi", WasDhcp = true, WasDhcpV6 = false,
            AppliedServers = ["127.0.0.1", "::1"],
            OriginalServers = ["192.168.1.1", "2001:db8::1"]
        };
        var commands = WindowsDnsManager.RestoreCommands(snapshot, 7, ["127.0.0.1", "::1"]).ToList();
        Assert.Equal(2, commands.Count);
        Assert.Contains("-InterfaceIndex 7 -AddressFamily IPv4", commands[0]);
        Assert.Contains("-ResetServerAddresses", commands[0]);
        Assert.Contains("2001:db8::1", commands[1]);
        var remaining = Assert.Single(WindowsDnsManager.RestoreCommands(snapshot, 7, ["9.9.9.9", "::1"]));
        Assert.Equal(commands[1], remaining);
    }

    [Fact]
    public void RejectsRecursionAndPlainHttp()
    {
        var profile = new DnsProfile { Kind = DnsProviderKind.Google };
        Assert.Throws<InvalidDataException>(() => new LocalDohProxy(profile, ["127.0.0.1"]));
        Assert.Throws<InvalidDataException>(() => new LocalDohProxy(profile, ["::1"]));
        Assert.Throws<InvalidDataException>(() => new LocalDohProxy(profile with { DohTemplate = "http://example.org" }, ["8.8.8.8"]));
    }

    [Fact]
    public void OccupiedPortFailsBeforeApplyingDns()
    {
        using var holder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var proxy = new LocalDohProxy(new DnsProfile { Kind = DnsProviderKind.Google }, ["8.8.8.8"]);
        Assert.Throws<IOException>(() => proxy.Start(((IPEndPoint)holder.Client.LocalEndPoint!).Port));
    }

    [Fact]
    public async Task InvalidPacketsIgnoredAndUnavailableEncryptedServerReturnsServfail()
    {
        using var proxy = new LocalDohProxy(new DnsProfile { DohTemplate = "https://example.org/dns-query" }, ["192.0.2.1"]);
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(await proxy.ResolveAsync([1, 2], token));
        var answer = await proxy.ResolveAsync(LocalDohProxy.TestQuery, token);
        Assert.Equal(0x82, answer[3]);
        Assert.Equal(LocalDohProxy.TestQuery[..2], answer[..2]);
        Assert.Empty(await proxy.ResolveAsync(answer, token));
    }
}
