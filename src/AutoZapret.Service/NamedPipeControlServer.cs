using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AutoZapret.Protocol;

namespace AutoZapret.Service;

public sealed class NamedPipeControlServer(ControlRequestDispatcher dispatcher, ILogger<NamedPipeControlServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                _ = HandleClientAsync(pipe, stoppingToken);
                pipe = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogError(exception, "Named pipe accept failed");
                await Task.Delay(1000, stoppingToken).ConfigureAwait(false);
            }
            finally { pipe?.Dispose(); }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        await using (pipe)
        {
            try
            {
                while (pipe.IsConnected && !stoppingToken.IsCancellationRequested)
                {
                    var request = await ControlMessageFraming.ReadAsync(pipe, stoppingToken).ConfigureAwait(false);
                    if (request is null) break;
                    var response = await dispatcher.DispatchAsync(request, stoppingToken).ConfigureAwait(false);
                    await ControlMessageFraming.WriteAsync(pipe, response, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or InvalidDataException)
            {
                logger.LogDebug(exception, "IPC client disconnected");
            }
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(ControlProtocol.PipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough, 0, 0, security);
    }
}
