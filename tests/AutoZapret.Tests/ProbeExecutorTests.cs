using System.Net;
using System.Net.Sockets;
using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class ProbeExecutorTests
{
    [Fact]
    public async Task Execute_UdpEcho_MeasuresRoundTripToEchoEndpoint()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEndpoint = Assert.IsType<IPEndPoint>(server.LocalEndPoint);
        var echoTask = EchoOnceAsync(server, cancellationToken);
        var probe = new ProbeDefinition
        {
            Id = "gamelift-local",
            Type = ProbeType.UdpEcho,
            Host = IPAddress.Loopback.ToString(),
            Port = serverEndpoint.Port,
            TimeoutMilliseconds = 2_000,
            Required = false
        };

        var result = await new ProbeExecutor().ExecuteAsync("dead-by-daylight", probe, cancellationToken);
        await echoTask;

        Assert.Equal(ProbeStatus.Success, result.Status);
        Assert.Equal(ProbeType.UdpEcho, result.Type);
        Assert.NotNull(result.LatencyMilliseconds);
        Assert.True(result.LatencyMilliseconds >= 0);
    }

    [Fact]
    public async Task Execute_UdpEcho_RequiresExplicitPort()
    {
        var probe = new ProbeDefinition
        {
            Id = "udp-without-port",
            Type = ProbeType.UdpEcho,
            Host = IPAddress.Loopback.ToString(),
            TimeoutMilliseconds = 500
        };

        var result = await new ProbeExecutor().ExecuteAsync(
            "dead-by-daylight",
            probe,
            TestContext.Current.CancellationToken);

        Assert.Equal(ProbeStatus.Failed, result.Status);
        Assert.Contains("requires a port", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task EchoOnceAsync(Socket server, CancellationToken cancellationToken)
    {
        var buffer = new byte[300];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        var received = await server.ReceiveFromAsync(
            buffer,
            SocketFlags.None,
            remote,
            cancellationToken);
        await server.SendToAsync(
            buffer.AsMemory(0, received.ReceivedBytes),
            SocketFlags.None,
            received.RemoteEndPoint,
            cancellationToken);
    }
}
