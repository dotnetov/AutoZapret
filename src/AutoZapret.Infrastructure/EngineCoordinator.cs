using System.Collections.Concurrent;
using System.Diagnostics;
using AutoZapret.Core;
using Microsoft.Extensions.Logging;

namespace AutoZapret.Infrastructure;

public sealed class EngineCoordinator(
    IRuntimeStrategyResolver resolver,
    IStateStore store,
    IDbdEngineStartGuard dbdStartGuard,
    ILogger<EngineCoordinator> logger) : IEngineCoordinator, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<string> _recentOutput = new();
    private Process? _process;
    private WindowsJobObject? _job;
    private StrategyDefinition? _activeStrategy;
    private bool _intentionalStop;

    public RuntimeSnapshot Snapshot { get; private set; } = new();
    public bool IsRunning => _process is { HasExited: false };
    public event EventHandler<RuntimeSnapshot>? SnapshotChanged;

    public async Task StartAsync(StrategyDefinition strategy, AppSettings settings, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopLockedAsync("Переключение стратегии", cancellationToken).ConfigureAwait(false);
            EnsureNoForeignEngineProcesses();
            var resolved = await resolver.ResolveAsync(strategy, settings, cancellationToken).ConfigureAwait(false);
            await SetSnapshotAsync(Snapshot with
            {
                Status = EngineStatus.Starting,
                IsProtectionEnabled = true,
                ActiveStrategyId = strategy.Id,
                ActiveStrategyName = strategy.DisplayName,
                ActiveEngine = strategy.Engine,
                EngineVersion = resolved.Version,
                DbdFixMode = resolved.DbdFixMode,
                Fault = null
            }, cancellationToken).ConfigureAwait(false);

            _recentOutput.Clear();
            _intentionalStop = false;
            Process? process = null;
            await dbdStartGuard.ExecuteStartAsync(settings, _ =>
            {
                var startInfo = CreateStartInfo(resolved.Executable, resolved.WorkingDirectory, resolved.Arguments);
                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                process.OutputDataReceived += OnOutput;
                process.ErrorDataReceived += OnOutput;
                process.Exited += OnProcessExited;
                if (!process.Start()) throw new InvalidOperationException("Не удалось запустить движок.");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var job = new WindowsJobObject();
                job.Assign(process);
                _process = process;
                _job = job;
                _activeStrategy = strategy;
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);

            if (process is null) throw new InvalidOperationException("Не удалось создать процесс движка.");

            await Task.Delay(TimeSpan.FromMilliseconds(900), cancellationToken).ConfigureAwait(false);
            if (process.HasExited)
                throw new InvalidOperationException("Движок завершился при запуске: " + string.Join(" | ", _recentOutput.TakeLast(8)));

            await SetSnapshotAsync(Snapshot with { Status = EngineStatus.Running, IsProtectionEnabled = true }, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Started {Engine} strategy {StrategyId}", strategy.Engine, strategy.Id);
        }
        catch (Exception exception)
        {
            await StopProcessOnlyAsync().ConfigureAwait(false);
            await SetSnapshotAsync(Snapshot with
            {
                Status = EngineStatus.Faulted,
                IsProtectionEnabled = false,
                DbdFixMode = DbdFixMode.Disabled,
                Fault = exception.Message
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(string? reason = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopLockedAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ValidateAsync(StrategyDefinition strategy, AppSettings settings, CancellationToken cancellationToken = default)
    {
        var resolved = await resolver.ResolveAsync(strategy, settings, cancellationToken).ConfigureAwait(false);
        var dryRunArguments = resolved.Arguments.Concat(["--dry-run"]).ToArray();
        if (!await RunValidationProcessAsync(resolved.Executable, resolved.WorkingDirectory, dryRunArguments, cancellationToken).ConfigureAwait(false))
            return false;

        if (strategy.Engine == EngineKind.Zapret2)
        {
            var luaArguments = resolved.Arguments.Concat(["--intercept=0"]).ToArray();
            return await RunValidationProcessAsync(resolved.Executable, resolved.WorkingDirectory, luaArguments, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    public Task UpdateHealthAsync(IReadOnlyList<ServiceHealthResult> services, string? reason = null, CancellationToken cancellationToken = default) =>
        SetSnapshotAsync(Snapshot with
        {
            Services = [.. services],
            LastHealthCheck = DateTimeOffset.UtcNow,
            LastSwitchReason = reason ?? Snapshot.LastSwitchReason
        }, cancellationToken);

    private async Task StopLockedAsync(string? reason, CancellationToken cancellationToken)
    {
        _intentionalStop = true;
        await StopProcessOnlyAsync().ConfigureAwait(false);
        _activeStrategy = null;
        await SetSnapshotAsync(Snapshot with
        {
            Status = EngineStatus.Stopped,
            IsProtectionEnabled = false,
            ActiveStrategyId = null,
            ActiveStrategyName = null,
            ActiveEngine = null,
            EngineVersion = null,
            DbdFixMode = DbdFixMode.Disabled,
            LastSwitchReason = reason,
            Fault = null
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task StopProcessOnlyAsync()
    {
        var process = _process;
        _process = null;
        _job?.Dispose();
        _job = null;
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Unable to stop engine process cleanly");
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private async Task<bool> RunValidationProcessAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(executable, workingDirectory, arguments) };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            return false;
        }
        var output = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
        if (process.ExitCode != 0) logger.LogWarning("Strategy validation failed: {Output}", output.Trim());
        return process.ExitCode == 0;
    }

    private static ProcessStartInfo CreateStartInfo(string executable, string workingDirectory, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private void EnsureNoForeignEngineProcesses()
    {
        var ownId = _process?.Id;
        var foreign = Process.GetProcessesByName("winws").Concat(Process.GetProcessesByName("winws2"))
            .FirstOrDefault(process => process.Id != ownId);
        if (foreign is not null)
        {
            var id = foreign.Id;
            foreign.Dispose();
            throw new InvalidOperationException($"Обнаружен сторонний winws-процесс PID {id}. Остановите конфликтующий DPI-инструмент вручную.");
        }
    }

    private void OnOutput(object sender, DataReceivedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Data)) return;
        _recentOutput.Enqueue(args.Data);
        while (_recentOutput.Count > 100) _recentOutput.TryDequeue(out _);
        logger.LogDebug("engine: {Line}", args.Data);
    }

    private async void OnProcessExited(object? sender, EventArgs args)
    {
        if (_intentionalStop || sender != _process) return;
        try
        {
            await SetSnapshotAsync(Snapshot with
            {
                Status = EngineStatus.Faulted,
                IsProtectionEnabled = false,
                DbdFixMode = DbdFixMode.Disabled,
                Fault = "Движок неожиданно завершился: " + string.Join(" | ", _recentOutput.TakeLast(5))
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to persist unexpected engine exit");
        }
    }

    private async Task SetSnapshotAsync(RuntimeSnapshot snapshot, CancellationToken cancellationToken)
    {
        Snapshot = snapshot;
        await store.SaveRuntimeSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        SnapshotChanged?.Invoke(this, snapshot);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync("Остановка службы", CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }
}
