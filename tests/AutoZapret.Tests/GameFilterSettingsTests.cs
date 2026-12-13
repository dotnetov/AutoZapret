using AutoZapret.Core;

namespace AutoZapret.Tests;

public sealed class GameFilterSettingsTests
{
    [Theory]
    [InlineData(" 443, 1024 - 1934,1936-65535,443 ", "443,1024-1934,1936-65535")]
    [InlineData("1,65535", "1,65535")]
    [InlineData("00443,443-443", "443")]
    public void Normalize_AcceptsValidPortsAndRanges(string input, string expected)
    {
        var result = new GameFilterSettings { TcpPorts = input, UdpPorts = input }.Normalize();

        Assert.Equal(expected, result.TcpPorts);
        Assert.Equal(expected, result.UdpPorts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("2000-1000")]
    [InlineData("1-65536")]
    [InlineData("-1")]
    [InlineData("+443")]
    [InlineData("443,")]
    [InlineData("443,,80")]
    [InlineData("443-80-90")]
    [InlineData("443;80")]
    [InlineData("443 --wf-tcp=1-65535")]
    [InlineData("443&calc.exe")]
    public void Normalize_RejectsInvalidPortsForEitherProtocol(string input)
    {
        Assert.Throws<InvalidDataException>(() => new GameFilterSettings { TcpPorts = input }.Normalize());
        Assert.Throws<InvalidDataException>(() => new GameFilterSettings { UdpPorts = input }.Normalize());
    }

    [Fact]
    public void Normalize_RejectsUnknownModeAndOversizedInput()
    {
        Assert.Throws<InvalidDataException>(() => new GameFilterSettings { Mode = (GameFilterMode)999 }.Normalize());
        Assert.Throws<InvalidDataException>(() => new GameFilterSettings { TcpPorts = new string('1', 1025) }.Normalize());
    }
}
