using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoZapret.Core;

namespace AutoZapret.Protocol;

public static class ControlProtocol
{
    // The pipe name stays stable so mixed UI/service installations receive a
    // protocol_mismatch response instead of looking like a missing service.
    public const string PipeName = "AutoZapret.Control.v1";
    public const int Version = 5;
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };
}

public static class ControlCommands
{
    public const string Handshake = "handshake";
    public const string GetSnapshot = "snapshot.get";
    public const string GetSettings = "settings.get";
    public const string SaveSettings = "settings.save";
    public const string ListStrategies = "strategies.list";
    public const string ImportStrategy = "strategies.import";
    public const string DeleteStrategy = "strategies.delete";
    public const string SetStrategyEnabled = "strategies.set-enabled";
    public const string ListServices = "services.list";
    public const string SaveService = "services.save";
    public const string RunHealthCheck = "health.check";
    public const string SetDeadByDaylightFix = "dbd-fix.set";
    public const string GetWinHttpProxyStatus = "eac.proxy.get";
    public const string RepairDeadWinHttpProxy = "eac.proxy.repair";
    public const string GetDbdEacCompatibility = "dbd.eac-status.get";
    public const string PrepareDbdLaunch = "dbd.launch.prepare";
    public const string ListEnginePacks = "engines.list";
    public const string SetEngineEnabled = "engines.set-enabled";
    public const string SelectEnginePack = "engines.select";
    public const string RemoveEnginePack = "engines.remove";
    public const string ListPackageFiles = "packages.files.list";
    public const string ReadPackageFile = "packages.files.read";
    public const string SavePackageText = "packages.files.save-text";
    public const string ReplacePackageFile = "packages.files.replace";
    public const string RestorePackageFile = "packages.files.restore";
    public const string StartProtection = "protection.start";
    public const string StopProtection = "protection.stop";
    public const string RunBenchmark = "benchmark.run";
    public const string CancelBenchmark = "benchmark.cancel";
    public const string RecentBenchmarks = "benchmark.recent";
    public const string CheckUpdates = "updates.check";
    public const string StageUpdate = "updates.stage";
    public const string ActivateUpdate = "updates.activate";
    public const string ApplyDns = "dns.apply";
    public const string RestoreDns = "dns.restore";
    public const string ExitAndStop = "application.exit";

    public const string SnapshotChangedEvent = "event.snapshot";
    public const string BenchmarkProgressEvent = "event.benchmark.progress";
}

[JsonConverter(typeof(JsonStringEnumConverter<EnvelopeKind>))]
public enum EnvelopeKind { Request, Response, Event }

public sealed record ControlEnvelope
{
    public int ProtocolVersion { get; init; } = ControlProtocol.Version;
    public required EnvelopeKind Kind { get; init; }
    public required string Command { get; init; }
    public string CorrelationId { get; init; } = Guid.NewGuid().ToString("N");
    public JsonElement? Payload { get; init; }
    public bool Success { get; init; } = true;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    public static ControlEnvelope Request<T>(string command, T payload) => new()
    {
        Kind = EnvelopeKind.Request,
        Command = command,
        Payload = JsonSerializer.SerializeToElement(payload, ControlProtocol.JsonOptions)
    };

    public static ControlEnvelope Request(string command) => new()
    {
        Kind = EnvelopeKind.Request,
        Command = command
    };

    public static ControlEnvelope Response<T>(ControlEnvelope request, T payload) => new()
    {
        Kind = EnvelopeKind.Response,
        Command = request.Command,
        CorrelationId = request.CorrelationId,
        Payload = JsonSerializer.SerializeToElement(payload, ControlProtocol.JsonOptions)
    };

    public static ControlEnvelope Ok(ControlEnvelope request) => new()
    {
        Kind = EnvelopeKind.Response,
        Command = request.Command,
        CorrelationId = request.CorrelationId
    };

    public static ControlEnvelope Failure(ControlEnvelope request, string code, string message) => new()
    {
        Kind = EnvelopeKind.Response,
        Command = request.Command,
        CorrelationId = request.CorrelationId,
        Success = false,
        ErrorCode = code,
        ErrorMessage = message
    };

    public T? ReadPayload<T>() => Payload is { } payload
        ? payload.Deserialize<T>(ControlProtocol.JsonOptions)
        : default;
}

public sealed record HandshakeRequest(int ProtocolVersion, string ClientVersion);
public sealed record HandshakeResponse(int ProtocolVersion, string ServiceVersion);
public sealed record StartProtectionRequest(string? StrategyId);
public sealed record StopProtectionRequest(string? Reason = null, bool RestoreDns = false);
public sealed record ImportStrategyRequest(string FileName, byte[] Content, EngineKind? ExpectedEngine = null);
public sealed record DeleteByIdRequest(string Id);
public sealed record SetStrategyEnabledRequest(string Id, bool IsEnabled, bool? IncludeInAutoSwitch = null);
public sealed record SaveServiceRequest(ServiceProfile Service);
public sealed record HealthCheckRequest(List<string> ServiceIds, bool CriticalOnly = true);
public sealed record SetDeadByDaylightFixRequest(bool IsEnabled);
public sealed record PrepareDbdLaunchRequest(int GraceSeconds = 60);
public sealed record SetEngineEnabledRequest(EngineKind Engine, bool IsEnabled);
public sealed record PackageFilesRequest(string PackId);
public sealed record PackageFileRequest(string PackId, string RelativePath);
public sealed record SavePackageTextRequest(string PackId, string RelativePath, string Text, string ExpectedSha256);
public sealed record ReplacePackageFileRequest(string PackId, string RelativePath, byte[] Content, string ExpectedSha256);
public sealed record RestorePackageFileRequest(string PackId, string RelativePath, string ExpectedSha256);
public sealed record StageUpdateRequest(UpdateCandidate Candidate);
public sealed record ActivateUpdateRequest(string PackId);
public sealed record LiveRequest(Guid Id, int Offset);
public sealed record RecentBenchmarksRequest(int Count = 10);

public static class ControlMessageFraming
{
    public static async Task WriteAsync(Stream stream, ControlEnvelope message, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, ControlProtocol.JsonOptions);
        if (payload.Length > ControlProtocol.MaxMessageBytes)
            throw new InvalidDataException($"IPC message is larger than {ControlProtocol.MaxMessageBytes} bytes.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ControlEnvelope?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        var headerRead = await ReadAtMostAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0) return null;
        if (headerRead != header.Length) throw new EndOfStreamException("Incomplete IPC frame header.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > ControlProtocol.MaxMessageBytes)
            throw new InvalidDataException("Invalid IPC frame length.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ControlEnvelope>(payload, ControlProtocol.JsonOptions)
               ?? throw new InvalidDataException("Invalid IPC JSON envelope.");
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
