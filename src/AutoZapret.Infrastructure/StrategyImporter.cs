using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed partial class StrategyImporter : IStrategyImporter
{
    private const int MaxScriptBytes = 512 * 1024;
    private static readonly HashSet<string> PathOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--hostlist", "--hostlist-exclude", "--ipset", "--ipset-exclude", "--hostlist-auto",
        "--dpi-desync-fake-http", "--dpi-desync-fake-tls", "--dpi-desync-fake-quic",
        "--dpi-desync-fake-unknown", "--dpi-desync-fake-unknown-udp", "--dpi-desync-split-seqovl-pattern",
        "--lua-init", "--wf-raw-part"
    };

    static StrategyImporter() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public async Task<StrategyDefinition> ImportAsync(
        string sourcePath,
        string providerId,
        StrategyOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(sourcePath);
        if (!file.Exists) throw new FileNotFoundException("Файл стратегии не найден.", sourcePath);
        if (file.Length <= 0 || file.Length > MaxScriptBytes) throw new InvalidDataException("Недопустимый размер файла стратегии.");
        if (!string.Equals(file.Extension, ".bat", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(file.Extension, ".cmd", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Поддерживаются только .bat и .cmd стратегии.");

        var bytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        var text = Decode(bytes);
        var command = ExtractEngineCommand(text);
        RejectShellContent(command);

        var tokens = WindowsCommandLineTokenizer.Tokenize(command);
        var executableIndex = FindExecutable(tokens, out var engine);
        var arguments = tokens.Skip(executableIndex + 1).SelectMany(token => ExpandYoutube(token, engine)).Select(NormalizeToken).ToList();
        ValidateArguments(engine, arguments);

        var normalizedName = Path.GetFileNameWithoutExtension(sourcePath).Trim();
        var slug = SlugRegex().Replace(normalizedName.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length == 0) slug = "strategy";
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var id = origin == StrategyOrigin.Custom
            ? $"custom:{Guid.NewGuid():N}"
            : engine == EngineKind.Zapret2 && providerId == "flowseal" ? $"official:flowseal:zapret2:{slug}" : $"official:{providerId}:{slug}";

        return new StrategyDefinition
        {
            Id = id,
            DisplayName = normalizedName,
            Engine = engine,
            Origin = origin,
            ProviderId = providerId,
            Revision = hash[..16],
            Arguments = arguments,
            OriginalSourcePath = Path.GetFileName(sourcePath)
        };
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
            return Encoding.UTF8.GetString(bytes.AsSpan(Encoding.UTF8.Preamble.Length));

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
        }
    }

    private static string ExtractEngineCommand(string text)
    {
        var physicalLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var logicalLines = new List<string>();
        var current = new StringBuilder();

        foreach (var physical in physicalLines)
        {
            var line = physical.Trim();
            if (line.Length == 0 || line.StartsWith("::", StringComparison.Ordinal) || line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase))
                continue;

            var continues = EndsWithUnescapedCaret(line);
            if (continues) line = line[..^1].TrimEnd();
            if (current.Length > 0) current.Append(' ');
            current.Append(line);
            if (!continues)
            {
                logicalLines.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0) logicalLines.Add(current.ToString());
        var matches = logicalLines.Where(static l =>
            l.Contains("winws.exe", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase)).ToArray();

        if (matches.Length != 1)
            throw new InvalidDataException($"Ожидался ровно один вызов winws/winws2, найдено: {matches.Length}.");
        return matches[0];
    }

    private static bool EndsWithUnescapedCaret(string value)
    {
        var count = 0;
        for (var i = value.Length - 1; i >= 0 && value[i] == '^'; i--) count++;
        return count % 2 == 1;
    }

    private static void RejectShellContent(string command)
    {
        if (command.IndexOfAny(['&', '|', '<', '>', '`', '\n', '\r']) >= 0 ||
            command.Contains("$(", StringComparison.Ordinal) ||
            command.Contains('!'))
            throw new InvalidDataException("Стратегия содержит запрещённые shell-конструкции.");
    }

    private static int FindExecutable(IReadOnlyList<string> tokens, out EngineKind engine)
    {
        var indexes = tokens
            .Select((token, index) => (token, index))
            .Where(static x => x.token.EndsWith("winws.exe", StringComparison.OrdinalIgnoreCase) || x.token.EndsWith("winws2.exe", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (indexes.Length != 1) throw new InvalidDataException("Не удалось однозначно определить движок стратегии.");
        engine = indexes[0].token.EndsWith("winws2.exe", StringComparison.OrdinalIgnoreCase) ? EngineKind.Zapret2 : EngineKind.Zapret1;
        return indexes[0].index;
    }

    internal static IEnumerable<string> YoutubeArguments(IEnumerable<string> source, string root)
    {
        var args = source.ToList();
        var file = Path.Combine(root, "utils", "youtube_ws.enabled");
        if (!File.Exists(file) || !args.Contains("--name=GooglevideoWS")) return args;
        var mode = File.ReadLines(file).FirstOrDefault(line => line.StartsWith("mode=", StringComparison.OrdinalIgnoreCase))?[5..].Trim().ToLowerInvariant();
        if (mode == "ws-disorder") return args;
        var profile = ExpandYoutube("%YoutubeWSProfile%", EngineKind.Zapret2).ToList();
        var options = ExpandYoutube("%YoutubeWSOptions%", EngineKind.Zapret2).Select(NormalizeToken).ToList();
        var p = args.IndexOf(profile[0]);
        var o = args.IndexOf(options[0]);
        if (o < 0 || o >= p || !args.Skip(p).Take(profile.Count).SequenceEqual(profile) ||
            !args.Skip(o).Take(options.Count).SequenceEqual(options)) return args;
        var action = p + profile.Count - 2;
        switch (mode)
        {
            case "disabled":
                args.RemoveRange(p, profile.Count);
                args.RemoveRange(o, options.Count);
                break;
            case "ws-disorder2":
                args[action] = "--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero";
                break;
            case "ws-fake":
                args[action] = "--lua-desync=multidisorder:pos=1,midsld:ip_id=zero";
                args.Insert(action, "--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5");
                args.Insert(o, "--blob=gz:0x00000000");
                break;
            default: throw new InvalidDataException("Неизвестный режим YouTube WS.");
        }
        return args;
    }

    private static string[] ExpandYoutube(string token, EngineKind engine) => (engine, token.ToUpperInvariant()) switch
    {
        (EngineKind.Zapret2, "%YOUTUBEWSOPTIONS%") =>
            ["--wf-tcp-empty=1", "--ipcache-hostname=1", "--lua-init=@%LUA%wssize-compensate.lua", "--lua-init=@%LUA%wssize-retry.lua"],
        (EngineKind.Zapret2, "%YOUTUBEWSPROFILE%") =>
            ["--name=GooglevideoWS", "--filter-tcp=443", "--hostlist-domains=googlevideo.com", "--payload=all",
             "--in-range=-s1", "--lua-desync=wssize_first_retry", "--lua-desync=wssize_compensate", "--in-range=x",
             "--lua-desync=wssize:wsize=1:scale=1", "--payload=tls_client_hello",
             "--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero", "--new"],
        _ when engine == EngineKind.Zapret2 && token == "--lua-init=zero256=string.rep(string.char(0),256)" =>
            ["--blob=zero256:0x" + new string('0', 512)],
        _ => [token]
    };

    private static string NormalizeToken(string token)
    {
        token = token
            .Replace("%~dp0bin\\", "${PACK_BIN}\\", StringComparison.OrdinalIgnoreCase)
            .Replace("%~dp0lists\\", "${PACK_LISTS}\\", StringComparison.OrdinalIgnoreCase)
            .Replace("%~dp0", "${PACK_ROOT}\\", StringComparison.OrdinalIgnoreCase)
            .Replace("%BIN%", "${PACK_BIN}\\", StringComparison.OrdinalIgnoreCase)
            .Replace("%LUA%", @"${PACK_ROOT}\lua\", StringComparison.OrdinalIgnoreCase)
            .Replace("%LISTS%", "${PACK_LISTS}\\", StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterTCP%", "${GAME_TCP}", StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilterUDP%", "${GAME_UDP}", StringComparison.OrdinalIgnoreCase)
            .Replace("%GameFilter%", "${GAME_ALL}", StringComparison.OrdinalIgnoreCase);

        if (EnvironmentVariableRegex().IsMatch(token) || token.Contains('%'))
            throw new InvalidDataException($"Неизвестная переменная в аргументе: {token}");
        return token;
    }

    private static void ValidateArguments(EngineKind engine, IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) throw new InvalidDataException("Стратегия не содержит аргументов.");
        var serializedLength = arguments.Sum(static a => a.Length + 3);
        if (serializedLength > 30_000) throw new InvalidDataException("Команда стратегии превышает безопасный лимит Windows.");

        foreach (var argument in arguments)
        {
            if (!argument.StartsWith("--", StringComparison.Ordinal))
                throw new InvalidDataException($"Позиционный аргумент не разрешён: {argument}");
            if (argument.Contains("..", StringComparison.Ordinal) || argument.Contains("luaexec", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Небезопасный аргумент: {argument}");

            var separator = argument.IndexOf('=');
            var option = separator < 0 ? argument : argument[..separator];
            var value = separator < 0 ? string.Empty : argument[(separator + 1)..];
            if (PathOptions.Contains(option) || option.StartsWith("--blob", StringComparison.OrdinalIgnoreCase))
                ValidatePathValue(engine, option, value);
        }
    }

    private static void ValidatePathValue(EngineKind engine, string option, string value)
    {
        if (option.Equals("--lua-init", StringComparison.OrdinalIgnoreCase))
        {
            if (engine != EngineKind.Zapret2)
                throw new InvalidDataException("Lua разрешён только для zapret2 и только из штатного пакета.");
            if (!value.StartsWith('@'))
                throw new InvalidDataException("Пользовательский inline Lua запрещён. Разрешены только штатные Lua-файлы.");
            value = value[1..];
        }

        var pathPart = option.StartsWith("--blob", StringComparison.OrdinalIgnoreCase) && value.Contains(':')
            ? value[(value.IndexOf(':') + 1)..]
            : value.TrimStart('@');

        if (pathPart.Length == 0) return;
        if (option == "--blob" && pathPart.StartsWith("0x", StringComparison.Ordinal) &&
            pathPart.Length > 2 && pathPart[2..].All(char.IsAsciiHexDigit)) return;
        if (!(pathPart.StartsWith("${PACK_", StringComparison.Ordinal) || pathPart.StartsWith("${OVERLAYS}", StringComparison.Ordinal)))
            throw new InvalidDataException($"Путь должен находиться внутри пакета или overlay: {pathPart}");
    }

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    [GeneratedRegex("%[^%]+%", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableRegex();
}
