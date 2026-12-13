using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class WinHttpProxyServiceTests
{
    [Theory]
    [InlineData("127.0.0.1:10801", "127.0.0.1", 10801)]
    [InlineData("http=127.0.0.1:8080", "127.0.0.1", 8080)]
    [InlineData("https=http://localhost:3128", "localhost", 3128)]
    [InlineData("http://[::1]:9090", "[::1]", 9090)]
    public void ParseProxyEndpoints_ParsesCommonWinHttpFormats(string value, string host, int port)
    {
        var endpoint = Assert.Single(WinHttpProxyService.ParseProxyEndpoints(value));

        Assert.Equal(host.Trim('[', ']'), endpoint.Host);
        Assert.Equal(port, endpoint.Port);
    }

    [Fact]
    public void ParseProxyEndpoints_ParsesMultipleSchemeMappings()
    {
        var endpoints = WinHttpProxyService.ParseProxyEndpoints(
            "http=127.0.0.1:10801;https=127.0.0.1:10802");

        Assert.Collection(
            endpoints,
            first => Assert.Equal(10801, first.Port),
            second => Assert.Equal(10802, second.Port));
    }

    [Fact]
    public void ParseProxyEndpoints_RejectsEmptyValues()
    {
        Assert.Empty(WinHttpProxyService.ParseProxyEndpoints("  \t "));
    }
}
