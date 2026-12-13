using System.IO;
using System.IO.Pipes;
using AutoZapret.Protocol;

namespace AutoZapret.App;

public sealed class ControlPipeClient
{
    public async Task<T> SendAsync<T>(ControlEnvelope request, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        await using var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeoutSource.Token).ConfigureAwait(false);
        await ControlMessageFraming.WriteAsync(pipe, request, timeoutSource.Token).ConfigureAwait(false);
        var response = await ControlMessageFraming.ReadAsync(pipe, timeoutSource.Token).ConfigureAwait(false) ?? throw new IOException("Служба AutoZapret закрыла соединение.");
        if (!response.Success) throw new InvalidOperationException(response.ErrorMessage ?? response.ErrorCode ?? "Ошибка службы AutoZapret.");
        if (typeof(T) == typeof(bool) && response.Payload is null) return (T)(object)true;
        return response.ReadPayload<T>() ?? throw new InvalidDataException("Служба вернула пустой ответ.");
    }

    public Task SendAsync(ControlEnvelope request, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(request, timeout, cancellationToken);
}
