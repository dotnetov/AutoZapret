using System.Globalization;
using System.Text.Json.Serialization;

namespace AutoZapret.Core;

[JsonConverter(typeof(JsonStringEnumConverter<GameFilterMode>))]
public enum GameFilterMode { SelectedServices, Disabled, Tcp, Udp, TcpAndUdp }

public sealed record GameFilterSettings
{
    public GameFilterMode Mode { get; init; } = GameFilterMode.SelectedServices;
    public string TcpPorts { get; init; } = "1024-65535";
    public string UdpPorts { get; init; } = "1024-65535";

    public GameFilterSettings Normalize()
    {
        if (!Enum.IsDefined(Mode))
            throw new InvalidDataException("Неизвестный режим игровых TCP/UDP-фильтров.");

        return this with
        {
            TcpPorts = NormalizePorts(TcpPorts, "TCP"),
            UdpPorts = NormalizePorts(UdpPorts, "UDP")
        };
    }

    private static string NormalizePorts(string? value, string protocol)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024)
            throw new InvalidDataException($"Порты {protocol}: укажите список портов или диапазонов длиной до 1024 символов.");

        var ports = new List<string>();
        foreach (var item in value.Split(','))
        {
            var bounds = item.Trim().Split('-');
            if (bounds.Length is < 1 or > 2 || !TryParsePort(bounds[0], out var start))
                throw InvalidPorts(protocol);

            var end = start;
            if (bounds.Length == 2 && (!TryParsePort(bounds[1], out end) || end < start))
                throw InvalidPorts(protocol);

            ports.Add(start == end
                ? start.ToString(CultureInfo.InvariantCulture)
                : $"{start.ToString(CultureInfo.InvariantCulture)}-{end.ToString(CultureInfo.InvariantCulture)}");
        }

        return string.Join(',', ports.Distinct(StringComparer.Ordinal));
    }

    private static bool TryParsePort(string value, out int port) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;

    private static InvalidDataException InvalidPorts(string protocol) =>
        new($"Порты {protocol}: допустимы числа 1–65535 и диапазоны по возрастанию через запятую, например 443,1024-65535.");
}
