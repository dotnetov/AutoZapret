using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class ProbeExecutor : IProbeExecutor
{
    public async Task<ProbeResult> ExecuteAsync(string serviceId, ProbeDefinition probe, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Clamp(probe.TimeoutMilliseconds, 500, 30_000));
        var watch = Stopwatch.StartNew();
        try
        {
            var statusCode = probe.Type switch
            {
                ProbeType.Dns => await ProbeDnsAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.Tcp => await ProbeTcpAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.Tls => await ProbeTlsAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.Http => await ProbeHttpAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.Icmp => await ProbeIcmpAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.Stun => await ProbeStunAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.Quic => await ProbeQuicAsync(probe, timeout.Token).ConfigureAwait(false),
                ProbeType.UdpEcho => await ProbeUdpEchoAsync(probe, timeout.Token).ConfigureAwait(false),
                _ => throw new NotSupportedException($"Probe {probe.Type} is not supported.")
            };
            watch.Stop();
            return new ProbeResult
            {
                ServiceId = serviceId,
                ProbeId = probe.Id,
                Type = probe.Type,
                Status = ProbeStatus.Success,
                LatencyMilliseconds = watch.Elapsed.TotalMilliseconds,
                HttpStatusCode = statusCode
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (probe.Type == ProbeType.Dns || await ResolutionFailedAsync(probe.Host, cancellationToken))
                return Failure(serviceId, probe, ProbeStatus.Failed, watch, "Таймаут DNS") with { DnsFailure = true };
            return Failure(serviceId, probe, ProbeStatus.TimedOut, watch, "Timeout");
        }
        catch (OperationCanceledException)
        {
            return Failure(serviceId, probe, ProbeStatus.Cancelled, watch, "Cancelled");
        }
        catch (PlatformNotSupportedException exception)
        {
            return Failure(serviceId, probe, ProbeStatus.Unsupported, watch, exception.Message);
        }
        catch (NotSupportedException exception)
        {
            return Failure(serviceId, probe, ProbeStatus.Unsupported, watch, exception.Message);
        }
        catch (Exception exception) when (IsDnsFailure(exception))
        {
            return Failure(serviceId, probe, ProbeStatus.Failed, watch, "DNS не вернул адрес") with { DnsFailure = true };
        }
        catch (HttpRequestException exception)
        {
            return Failure(serviceId, probe, ProbeStatus.Failed, watch, exception.Message) with
            {
                HttpStatusCode = (int?)exception.StatusCode
            };
        }
        catch (Exception exception)
        {
            return Failure(serviceId, probe, ProbeStatus.Failed, watch, exception.Message);
        }
    }

    private static async Task<bool> ResolutionFailedAsync(string host, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out _)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1200);
        try { return (await Dns.GetHostAddressesAsync(host, timeout.Token)).Length == 0; }
        catch (SocketException ex) { return IsDnsFailure(ex); }
        catch (OperationCanceledException) { return !token.IsCancellationRequested; }
        catch (ArgumentException) { return false; }
    }

    internal static bool IsDnsFailure(Exception exception) =>
        exception is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } ||
        exception.GetBaseException() is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or SocketError.NoRecovery };

    private static async Task<int?> ProbeDnsAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(probe.Host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        return null;
    }

    private static async Task<int?> ProbeTcpAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(probe.Host, probe.Port ?? 443, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static async Task<int?> ProbeTlsAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(probe.Host, probe.Port ?? 443, cancellationToken).ConfigureAwait(false);
        await using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = probe.Sni ?? probe.Host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.Online
        }, cancellationToken).ConfigureAwait(false);
        if (!stream.IsAuthenticated || !stream.IsEncrypted) throw new AuthenticationException("TLS connection was not authenticated.");
        return null;
    }

    private static async Task<int?> ProbeHttpAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = probe.ExpectedContentType is null,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromMilliseconds(probe.TimeoutMilliseconds),
            MaxConnectionsPerServer = 2,
            PooledConnectionLifetime = TimeSpan.Zero
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(new HttpMethod(probe.HttpMethod), new UriBuilder(Uri.UriSchemeHttps, probe.Host, probe.Port ?? 443, probe.Path ?? "/").Uri);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AutoZapret", "1.0"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        var accepted = probe.ExpectedStatusCodes.Count > 0 ? probe.ExpectedStatusCodes.Contains(code) : probe.Path == "/generate_204" ? code == 204 : response.IsSuccessStatusCode;
        if (!accepted) throw new HttpRequestException($"Unexpected HTTP status {code}.", null, response.StatusCode);
        if (probe.ExpectedContentType is { } expectedContentType)
        {
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(contentType, expectedContentType, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Сервер вернул ответ другого формата.");

            await response.Content.LoadIntoBufferAsync(256 * 1024, cancellationToken).ConfigureAwait(false);
            if ((await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)).Length == 0)
                throw new InvalidDataException("Сервер вернул пустой файл.");
        }
        return code;
    }

    private static async Task<int?> ProbeIcmpAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(probe.Host, probe.TimeoutMilliseconds).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (reply.Status != IPStatus.Success) throw new PingException(reply.Status.ToString());
        return null;
    }

    private static async Task<int?> ProbeStunAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(probe.Host, cancellationToken).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(static a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
        using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        var endpoint = new IPEndPoint(address, probe.Port ?? 3478);
        var request = new byte[20];
        request[0] = 0x00;
        request[1] = 0x01;
        request[4] = 0x21;
        request[5] = 0x12;
        request[6] = 0xA4;
        request[7] = 0x42;
        RandomNumberGenerator.Fill(request.AsSpan(8, 12));
        await socket.SendToAsync(request, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[512];
        EndPoint remote = endpoint;
        var response = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, cancellationToken).ConfigureAwait(false);
        if (response.ReceivedBytes < 20 || buffer[0] != 0x01 || buffer[1] != 0x01)
            throw new InvalidDataException("Invalid STUN binding response.");
        return null;
    }

    private static async Task<int?> ProbeUdpEchoAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        var port = probe.Port ?? throw new InvalidDataException("UDP echo probe requires a port.");
        var addresses = await Dns.GetHostAddressesAsync(probe.Host, cancellationToken).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(static candidate => candidate.AddressFamily == AddressFamily.InterNetwork)
                      ?? addresses.FirstOrDefault()
                      ?? throw new SocketException((int)SocketError.HostNotFound);
        using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken)
            .ConfigureAwait(false);

        var request = new byte[16];
        RandomNumberGenerator.Fill(request);
        await socket.SendAsync(request, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        var response = new byte[300];
        var received = await socket.ReceiveAsync(response, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        if (received <= 0)
            throw new InvalidDataException("Empty UDP echo response.");
        return null;
    }

    private static async Task<int?> ProbeQuicAsync(ProbeDefinition probe, CancellationToken cancellationToken)
    {
        if (!QuicConnection.IsSupported) throw new PlatformNotSupportedException("MsQuic is not available.");
        var addresses = await Dns.GetHostAddressesAsync(probe.Host, cancellationToken).ConfigureAwait(false);
        var endpoint = new IPEndPoint(addresses.First(), probe.Port ?? 443);
        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = 0,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = probe.Sni ?? probe.Host,
                ApplicationProtocols = [SslApplicationProtocol.Http3],
                EnabledSslProtocols = SslProtocols.Tls13
            }
        };
        await using var connection = await QuicConnection.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static ProbeResult Failure(string serviceId, ProbeDefinition probe, ProbeStatus status, Stopwatch watch, string detail) => new()
    {
        ServiceId = serviceId,
        ProbeId = probe.Id,
        Type = probe.Type,
        Status = status,
        LatencyMilliseconds = watch.Elapsed.TotalMilliseconds,
        Detail = detail.Length > 500 ? detail[..500] : detail
    };
}
