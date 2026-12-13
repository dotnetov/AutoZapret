using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class WinHttpProxyService : IWinHttpProxyService
{
    private const int NoProxy = 1;
    private const int NamedProxy = 3;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(900);

    public async Task<WinHttpProxyStatus> InspectAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new WinHttpProxyStatus
            {
                IsSupported = false,
                Summary = "Проверка WinHTTP доступна только в Windows"
            };
        }

        var configuration = ReadConfiguration();
        if (configuration.AccessType != NamedProxy || string.IsNullOrWhiteSpace(configuration.Proxy))
        {
            return new WinHttpProxyStatus
            {
                IsProxyConfigured = false,
                BypassList = configuration.Bypass,
                Summary = "WinHTTP: прямое подключение"
            };
        }

        var endpoints = ParseProxyEndpoints(configuration.Proxy);
        var loopbackOnly = endpoints.Count > 0 && endpoints.All(static endpoint => IsLoopbackHost(endpoint.Host));
        bool? reachable = null;
        if (loopbackOnly)
        {
            reachable = false;
            foreach (var endpoint in endpoints.Distinct())
            {
                if (await CanConnectAsync(endpoint, cancellationToken).ConfigureAwait(false))
                {
                    reachable = true;
                    break;
                }
            }
        }

        var requiresRepair = loopbackOnly && reachable == false;
        return new WinHttpProxyStatus
        {
            IsProxyConfigured = true,
            ProxyServer = configuration.Proxy,
            BypassList = configuration.Bypass,
            IsLoopbackProxy = loopbackOnly,
            IsProxyReachable = reachable,
            RequiresRepair = requiresRepair,
            Summary = requiresRepair
                ? $"Legacy WinHTTP-прокси {configuration.Proxy} не отвечает и может блокировать EAC"
                : loopbackOnly
                    ? $"Legacy WinHTTP-прокси {configuration.Proxy} доступен"
                    : $"Legacy WinHTTP использует прокси {configuration.Proxy}"
        };
    }

    public async Task<WinHttpProxyStatus> ResetDeadLoopbackProxyAsync(CancellationToken cancellationToken = default)
    {
        var current = await InspectAsync(cancellationToken).ConfigureAwait(false);
        if (!current.RequiresRepair)
            throw new InvalidOperationException("Сброс разрешён только для неработающего локального WinHTTP-прокси.");

        var direct = new NativeProxyInfo { AccessType = NoProxy };
        if (!WinHttpSetDefaultProxyConfiguration(ref direct))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось сбросить системный WinHTTP-прокси.");

        var updated = await InspectAsync(cancellationToken).ConfigureAwait(false);
        if (updated.IsProxyConfigured)
            throw new InvalidOperationException("WinHTTP-прокси остался активен после сброса.");
        return updated with { Summary = "Неработающая legacy-запись WinHTTP сброшена" };
    }

    public static IReadOnlyList<ProxyEndpoint> ParseProxyEndpoints(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var result = new List<ProxyEndpoint>();
        foreach (var rawToken in value.Split([';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = rawToken;
            var scheme = "http";
            var equals = token.IndexOf('=');
            if (equals > 0)
            {
                scheme = token[..equals];
                token = token[(equals + 1)..];
            }

            if (!token.Contains("://", StringComparison.Ordinal)) token = $"{scheme}://{token}";
            if (!Uri.TryCreate(token, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host)) continue;
            var port = uri.IsDefaultPort
                ? uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80
                : uri.Port;
            if (port is > 0 and <= 65535) result.Add(new ProxyEndpoint(uri.Host.Trim('[', ']'), port));
        }
        return result;
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);

    private static async Task<bool> CanConnectAsync(ProxyEndpoint endpoint, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static ProxyConfiguration ReadConfiguration()
    {
        var native = new NativeProxyInfo();
        if (!WinHttpGetDefaultProxyConfiguration(ref native))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось прочитать системный WinHTTP-прокси.");
        try
        {
            return new ProxyConfiguration(
                native.AccessType,
                Marshal.PtrToStringUni(native.Proxy),
                Marshal.PtrToStringUni(native.ProxyBypass));
        }
        finally
        {
            if (native.Proxy != IntPtr.Zero) GlobalFree(native.Proxy);
            if (native.ProxyBypass != IntPtr.Zero) GlobalFree(native.ProxyBypass);
        }
    }

    public readonly record struct ProxyEndpoint(string Host, int Port);
    private readonly record struct ProxyConfiguration(int AccessType, string? Proxy, string? Bypass);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeProxyInfo
    {
        public int AccessType;
        public IntPtr Proxy;
        public IntPtr ProxyBypass;
    }

    [DllImport("winhttp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetDefaultProxyConfiguration(ref NativeProxyInfo proxyInfo);

    [DllImport("winhttp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpSetDefaultProxyConfiguration(ref NativeProxyInfo proxyInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
