using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

internal sealed class LocalDohProxy : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly List<Socket> listeners = [];
    private readonly SemaphoreSlim capacity = new(96);
    private readonly HttpClient http;
    private readonly IPAddress[] addresses;
    private readonly Uri endpoint;
    private readonly bool fallback;
    private int preferred;

    internal LocalDohProxy(DnsProfile profile, IReadOnlyList<string> servers)
    {
        var url = profile.DohTemplate;
        if (string.IsNullOrWhiteSpace(url))
            url = profile.Kind switch
            {
                DnsProviderKind.Google => "https://dns.google/dns-query",
                DnsProviderKind.Cloudflare => "https://cloudflare-dns.com/dns-query",
                DnsProviderKind.Quad9 => "https://dns.quad9.net/dns-query",
                _ => null
            };
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Укажите HTTPS-адрес DoH.");
        endpoint = uri;
        addresses = servers.Select(IPAddress.Parse).ToArray();
        if (addresses.Length == 0 || addresses.Any(ip => IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)))
            throw new InvalidDataException("Укажите IP-адреса внешнего DNS-сервера.");
        fallback = profile.AllowUnencryptedFallback;
        http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16
        }) { MaxResponseContentBufferSize = 65535, Timeout = TimeSpan.FromSeconds(5) };
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var index = Volatile.Read(ref preferred);
        for (var i = 0; i < addresses.Length; i++)
        {
            var next = (index + i) % addresses.Length;
            var socket = new Socket(addresses[next].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1400);
            try
            {
                await socket.ConnectAsync(addresses[next], context.DnsEndPoint.Port, timeout.Token);
                Volatile.Write(ref preferred, next);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                token.ThrowIfCancellationRequested();
                if (i == addresses.Length - 1) throw;
            }
        }
        throw new IOException("Сервер DoH недоступен.");
    }

    internal static readonly byte[] TestQuery = Convert.FromHexString("172301000001000000000000076578616D706C6503636F6D0000010001");

    internal async Task VerifyAsync(CancellationToken token)
    {
        byte[] response;
        try { response = await EncryptedAsync(TestQuery, token); }
        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !token.IsCancellationRequested)
        {
            throw new IOException($"Сервер DoH {endpoint.Host} недоступен. Проверьте подключение или выберите другого провайдера.", ex);
        }
        if ((response[3] & 15) != 0 || BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6)) == 0)
            throw new IOException("DoH не вернул адрес для example.com.");
    }

    internal void Start(int port = 53)
    {
        try
        {
            Listen(IPAddress.Loopback, port);
            if (Socket.OSSupportsIPv6) Listen(IPAddress.IPv6Loopback, port);
        }
        catch (SocketException ex)
        {
            Dispose();
            throw new IOException($"Не удалось открыть локальный порт DNS {port}. {ex.Message}", ex);
        }
    }

    private void Listen(IPAddress ip, int port)
    {
        foreach (var protocol in new[] { ProtocolType.Udp, ProtocolType.Tcp })
        {
            var tcp = protocol == ProtocolType.Tcp;
            var socket = new Socket(ip.AddressFamily, tcp ? SocketType.Stream : SocketType.Dgram, protocol);
            listeners.Add(socket);
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(ip, port));
            if (tcp) socket.Listen(64);
            else if (OperatingSystem.IsWindows()) socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
            _ = ReceiveAsync(socket, tcp, stop.Token);
        }
    }

    private async Task ReceiveAsync(Socket socket, bool tcp, CancellationToken token)
    {
        var buffer = new byte[65535];
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (tcp)
                {
                    var client = await socket.AcceptAsync(token);
                    if (capacity.Wait(0)) _ = ServeAsync(client, null, null, token);
                    else client.Dispose();
                }
                else
                {
                    var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, socket.LocalEndPoint!, token);
                    if (capacity.Wait(0)) _ = ServeAsync(socket, result.RemoteEndPoint, buffer[..result.ReceivedBytes], token);
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            catch (SocketException) { await Task.Delay(50); }
        }
    }

    private async Task ServeAsync(Socket socket, EndPoint? remote, byte[]? packet, CancellationToken token)
    {
        try
        {
            if (remote != null)
            {
                var response = await ResolveAsync(packet!, token);
                if (response.Length > 0) await socket.SendToAsync(response, SocketFlags.None, remote, token);
                return;
            }
            using var stream = new NetworkStream(socket, ownsSocket: true);
            var length = new byte[2];
            while (!token.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                await stream.ReadExactlyAsync(length, timeout.Token);
                var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
                await stream.ReadExactlyAsync(query, timeout.Token);
                var response = await ResolveAsync(query, timeout.Token);
                if (response.Length == 0) return;
                BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)response.Length);
                await stream.WriteAsync(length, timeout.Token);
                await stream.WriteAsync(response, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (remote == null) socket.Dispose();
            capacity.Release();
        }
    }

    internal async Task<byte[]> ResolveAsync(byte[] query, CancellationToken token)
    {
        if (query.Length < 17 || (query[2] & 0xF8) != 0 || query[4] != 0 || query[5] != 1) return [];
        try { return await EncryptedAsync(query, token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            token.ThrowIfCancellationRequested();
            if (fallback)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(1500);
                try
                {
                    var ip = addresses[Volatile.Read(ref preferred)];
                    using var udp = new UdpClient(ip.AddressFamily);
                    udp.Connect(ip, 53);
                    await udp.SendAsync(query, timeout.Token);
                    var reply = await udp.ReceiveAsync(timeout.Token);
                    if (Matches(query, reply.Buffer)) return reply.Buffer;
                }
                catch (Exception error) when (error is SocketException or OperationCanceledException) { }
            }
            var fail = query.ToArray();
            fail[2] |= 128;
            fail[3] = 0x82;
            return fail;
        }
    }

    private async Task<byte[]> EncryptedAsync(byte[] query, CancellationToken token)
    {
        if (addresses.Length > 1)
        {
            var first = Volatile.Read(ref preferred);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(2000);
            try { return await SendAsync(query, timeout.Token); }
            catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !token.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref preferred, (first + 1) % addresses.Length, first);
            }
        }
        using var last = CancellationTokenSource.CreateLinkedTokenSource(token);
        last.CancelAfter(2200);
        return await SendAsync(query, last.Token);
    }

    private async Task<byte[]> SendAsync(byte[] query, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent(query)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadAsByteArrayAsync(token);
        if (response.Content.Headers.ContentType?.MediaType != "application/dns-message" || !Matches(query, reply))
            throw new InvalidDataException("Сервер DoH вернул некорректный ответ.");
        return reply;
    }

    private static bool Matches(byte[] query, byte[] reply) =>
        reply.Length >= 12 && (reply[2] & 128) != 0 && query[0] == reply[0] && query[1] == reply[1];

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        foreach (var socket in listeners) socket.Dispose();
        http.Dispose();
        stop.Dispose();
    }
}
