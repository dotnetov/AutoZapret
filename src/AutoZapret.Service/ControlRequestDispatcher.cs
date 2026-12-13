using System.Collections.Concurrent;
using System.Text.Json;
using AutoZapret.Core;
using AutoZapret.Infrastructure;
using AutoZapret.Protocol;

namespace AutoZapret.Service;

public sealed class ControlRequestDispatcher(
    AppPaths paths,
    IStateStore store,
    IStrategyImporter importer,
    IEngineCoordinator engine,
    IServiceHealthChecker healthChecker,
    IBenchmarkCoordinator benchmark,
    IPackageUpdateService updates,
    IPackageFileService packageFiles,
    IDnsManager dns,
    IWinHttpProxyService winHttpProxy,
    IDbdEacCompatibilityService dbdEacCompatibility,
    IDbdEngineStartGuard dbdStartGuard,
    ProtectionOperationGate protectionGate,
    ILogger<ControlRequestDispatcher> logger)
{
    private readonly ConcurrentDictionary<string, EnginePackManifest> _staged = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ControlEnvelope> DispatchAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        if (request.Kind != EnvelopeKind.Request) return ControlEnvelope.Failure(request, "bad_envelope", "Ожидался IPC-запрос.");
        if (request.ProtocolVersion != ControlProtocol.Version)
            return ControlEnvelope.Failure(request, "protocol_mismatch", "Версии приложения и службы не совпадают. Перезапустите службу AutoZapret.");
        try
        {
            return request.Command switch
            {
                ControlCommands.Handshake => ControlEnvelope.Response(request, new HandshakeResponse(ControlProtocol.Version, typeof(ControlRequestDispatcher).Assembly.GetName().Version?.ToString() ?? "1.0")),
                ControlCommands.GetSnapshot => ControlEnvelope.Response(request, engine.Snapshot),
                ControlCommands.GetSettings => ControlEnvelope.Response(request, await store.GetSettingsAsync(cancellationToken).ConfigureAwait(false)),
                ControlCommands.SaveSettings => await SaveSettingsAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ListStrategies => await ListStrategiesAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ImportStrategy => await ImportStrategyAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.DeleteStrategy => await DeleteStrategyAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.SetStrategyEnabled => await SetStrategyEnabledAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ListServices => ControlEnvelope.Response(request, await store.GetServicesAsync(cancellationToken).ConfigureAwait(false)),
                ControlCommands.SaveService => await SaveServiceAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.RunHealthCheck => await RunHealthCheckAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.SetDeadByDaylightFix => await SetDeadByDaylightFixAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.GetWinHttpProxyStatus => ControlEnvelope.Response(request, await winHttpProxy.InspectAsync(cancellationToken).ConfigureAwait(false)),
                ControlCommands.RepairDeadWinHttpProxy => ControlEnvelope.Response(request, await winHttpProxy.ResetDeadLoopbackProxyAsync(cancellationToken).ConfigureAwait(false)),
                ControlCommands.GetDbdEacCompatibility => ControlEnvelope.Response(request, dbdEacCompatibility.Current),
                ControlCommands.PrepareDbdLaunch => await PrepareDbdLaunchAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ListEnginePacks => await ListEnginePacksAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.SetEngineEnabled => await SetEngineEnabledAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.SelectEnginePack => await SelectEnginePackAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.RemoveEnginePack => await RemoveEnginePackAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ListPackageFiles => await ListPackageFilesAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ReadPackageFile => await ReadPackageFileAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.SavePackageText => await SavePackageTextAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ReplacePackageFile => await ReplacePackageFileAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.RestorePackageFile => await RestorePackageFileAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.StartProtection => await StartProtectionAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.StopProtection => await StopProtectionAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.RunBenchmark => await RunBenchmarkAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.CancelBenchmark => CancelBenchmark(request),
                "benchmark.live" when benchmark is BenchmarkCoordinator live && request.ReadPayload<LiveRequest>() is { } cursor
                    => ControlEnvelope.Response(request, live.ReadLive(cursor.Id, cursor.Offset)),
                ControlCommands.RecentBenchmarks => await RecentBenchmarksAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.CheckUpdates => ControlEnvelope.Response(request, await updates.CheckAsync(cancellationToken).ConfigureAwait(false)),
                ControlCommands.StageUpdate => await StageUpdateAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ActivateUpdate => await ActivateUpdateAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ApplyDns => await ApplyDnsAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.RestoreDns => await RestoreDnsAsync(request, cancellationToken).ConfigureAwait(false),
                ControlCommands.ExitAndStop => await ExitAndStopAsync(request, cancellationToken).ConfigureAwait(false),
                _ => ControlEnvelope.Failure(request, "unknown_command", "Неизвестная IPC-команда.")
            };
        }
        catch (OperationCanceledException) { return ControlEnvelope.Failure(request, "cancelled", "Операция отменена."); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "IPC command {Command} failed", request.Command);
            return ControlEnvelope.Failure(request, "operation_failed", exception.Message);
        }
    }

    private async Task<ControlEnvelope> SaveSettingsAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var requested = RequirePayload<AppSettings>(request);
        return await protectionGate.RunAsync(async token =>
        {
            var current = await store.GetSettingsAsync(token).ConfigureAwait(false);
            var settings = requested with
            {
                Dns = current.Dns,
                DeadByDaylightServerFixEnabled = current.DeadByDaylightServerFixEnabled,
                GameFilter = requested.GameFilter?.Normalize()
                    ?? throw new InvalidDataException("Настройки игровых TCP/UDP-фильтров отсутствуют."),
                BenchmarkParallelism = Math.Clamp(requested.BenchmarkParallelism, 1, 16),
                BenchmarkWarmupSeconds = Math.Clamp(requested.BenchmarkWarmupSeconds, 2, 10),
                UpdateCheckHours = Math.Clamp(requested.UpdateCheckHours, 1, 168),
                AutoSwitch = requested.AutoSwitch with
                {
                    CheckIntervalSeconds = Math.Clamp(requested.AutoSwitch.CheckIntervalSeconds, 15, 3600),
                    ConsecutiveFailures = Math.Clamp(requested.AutoSwitch.ConsecutiveFailures, 1, 10),
                    CooldownMinutes = Math.Clamp(requested.AutoSwitch.CooldownMinutes, 1, 180),
                    MaxSwitchesPerHour = Math.Clamp(requested.AutoSwitch.MaxSwitchesPerHour, 1, 12),
                    MaxCandidatesPerIncident = Math.Clamp(requested.AutoSwitch.MaxCandidatesPerIncident, 1, 10)
                }
            };
            if (!string.IsNullOrWhiteSpace(settings.PreferredStrategyId))
            {
                var preferred = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                    .FirstOrDefault(strategy => strategy.Id.Equals(settings.PreferredStrategyId, StringComparison.OrdinalIgnoreCase));
                if (preferred is not { IsEnabled: true })
                    settings = settings with { PreferredStrategyId = null };
            }
            await store.SaveSettingsAsync(settings, token).ConfigureAwait(false);
            return ControlEnvelope.Response(request, settings);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> ImportStrategyAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<ImportStrategyRequest>(request);
        if (payload.Content.Length is 0 or > 524288) throw new InvalidDataException("Недопустимый размер файла стратегии.");
        var extension = Path.GetExtension(payload.FileName);
        if (!extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Разрешены только .bat и .cmd.");
        paths.EnsureCreated();
        var temp = Path.Combine(paths.CustomRoot, Guid.NewGuid().ToString("N") + extension);
        await File.WriteAllBytesAsync(temp, payload.Content, cancellationToken).ConfigureAwait(false);
        try
        {
            var imported = await importer.ImportAsync(temp, "custom", StrategyOrigin.Custom, cancellationToken).ConfigureAwait(false);
            if (payload.ExpectedEngine is not null && imported.Engine != payload.ExpectedEngine) throw new InvalidDataException("Движок импортированного конфига не совпадает с выбранным.");
            imported = imported with { DisplayName = Path.GetFileNameWithoutExtension(payload.FileName), OriginalSourcePath = payload.FileName };
            await store.SaveStrategiesAsync([imported], cancellationToken).ConfigureAwait(false);
            return ControlEnvelope.Response(request, imported);
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    private async Task<ControlEnvelope> DeleteStrategyAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<DeleteByIdRequest>(request);
        var strategy = (await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => item.Id == payload.Id);
        if (strategy?.Origin != StrategyOrigin.Custom) throw new InvalidOperationException("Удалять можно только пользовательские конфигурации.");
        if (engine.Snapshot.ActiveStrategyId == payload.Id) await engine.StopAsync("Удалена активная конфигурация", cancellationToken).ConfigureAwait(false);
        await store.DeleteStrategyAsync(payload.Id, cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Ok(request);
    }

    private async Task<ControlEnvelope> SetStrategyEnabledAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<SetStrategyEnabledRequest>(request);
        return await protectionGate.RunAsync(async token =>
        {
            var strategy = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                .FirstOrDefault(item => item.Id.Equals(payload.Id, StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException("Конфигурация не найдена.");
            var updated = strategy with
            {
                IsEnabled = payload.IsEnabled,
                IncludeInAutoSwitch = payload.IncludeInAutoSwitch ?? strategy.IncludeInAutoSwitch
            };
            await store.SaveStrategiesAsync([updated], token).ConfigureAwait(false);
            if (!updated.IsEnabled && engine.Snapshot.ActiveStrategyId?.Equals(updated.Id, StringComparison.OrdinalIgnoreCase) == true)
                await engine.StopAsync("Активная конфигурация отключена", token).ConfigureAwait(false);
            if (!updated.IsEnabled)
            {
                var settings = await store.GetSettingsAsync(token).ConfigureAwait(false);
                if (settings.PreferredStrategyId?.Equals(updated.Id, StringComparison.OrdinalIgnoreCase) == true)
                    await store.SaveSettingsAsync(settings with { PreferredStrategyId = null }, token).ConfigureAwait(false);
            }
            return ControlEnvelope.Response(request, updated);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> SaveServiceAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var service = RequirePayload<SaveServiceRequest>(request).Service;
        if (service.IsBuiltIn) throw new InvalidOperationException("Встроенный сервис нельзя перезаписать как пользовательский.");
        ValidateService(service);
        await store.SaveServicesAsync([service], cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Response(request, service);
    }

    private async Task<ControlEnvelope> RunHealthCheckAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        if (benchmark.IsRunning) throw new InvalidOperationException("Дождитесь завершения тестирования конфигураций.");
        var payload = request.ReadPayload<HealthCheckRequest>() ?? new HealthCheckRequest([]);
        var settings = await store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var requested = new HashSet<string>(payload.ServiceIds ?? [], StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0)
        {
            requested.UnionWith(payload.CriticalOnly
                ? settings.CriticalServiceIds
                : settings.EnabledServiceIds);
        }
        var critical = new HashSet<string>(settings.CriticalServiceIds, StringComparer.OrdinalIgnoreCase);
        var services = (await store.GetServicesAsync(cancellationToken).ConfigureAwait(false))
            .Where(service => requested.Contains(service.Id))
            .Select(service => service with { IsCritical = critical.Contains(service.Id) })
            .ToArray();
        if (services.Length != requested.Count) throw new InvalidOperationException("Выбранный сервис не найден.");
        if (services.Length == 0)
            throw new InvalidOperationException(payload.CriticalOnly
                ? "Не выбраны критические сервисы."
                : "Не выбраны сервисы для проверки.");
        var result = await healthChecker.CheckAsync(
            services,
            parallelism: settings.BenchmarkParallelism,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await engine.UpdateHealthAsync(result, "Ручная проверка сервисов", cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Response(request, result);
    }

    private async Task<ControlEnvelope> SetDeadByDaylightFixAsync(
        ControlEnvelope request,
        CancellationToken cancellationToken)
    {
        var payload = RequirePayload<SetDeadByDaylightFixRequest>(request);
        return await protectionGate.RunAsync(async token =>
        {
            if (benchmark.IsRunning)
                throw new InvalidOperationException("Дождитесь завершения тестирования конфигураций.");
            var previous = await store.GetSettingsAsync(token).ConfigureAwait(false);
            if (previous.DeadByDaylightServerFixEnabled == payload.IsEnabled)
                return ControlEnvelope.Response(request, previous);

            var updated = previous with { DeadByDaylightServerFixEnabled = payload.IsEnabled };
            if (!payload.IsEnabled)
                dbdEacCompatibility.CancelPendingResume();
            StrategyDefinition? activeStrategy = null;
            var engineWasActive = engine.IsRunning ||
                engine.Snapshot.Status is EngineStatus.Running or EngineStatus.Starting or EngineStatus.Faulted;
            if (engineWasActive && engine.Snapshot.ActiveStrategyId is { Length: > 0 } activeId)
            {
                activeStrategy = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                    .FirstOrDefault(strategy =>
                        strategy.IsEnabled &&
                        strategy.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase));
            }

            if (payload.IsEnabled && dbdEacCompatibility.IsGameOrEacRunning)
            {
                if (activeStrategy is not null)
                    dbdEacCompatibility.ArmResume(activeStrategy.Id);

                try
                {
                    if (engineWasActive)
                        await engine.StopAsync(
                            "Защита приостановлена: DBD/EAC уже запущен",
                            token).ConfigureAwait(false);
                    await store.SaveSettingsAsync(updated, token).ConfigureAwait(false);
                    return ControlEnvelope.Response(request, updated);
                }
                catch (Exception exception)
                {
                    dbdEacCompatibility.CancelPendingResume();
                    Exception? rollbackFailure = null;
                    if (activeStrategy is not null && !engine.IsRunning)
                    {
                        try
                        {
                            await engine.StartAsync(activeStrategy, previous, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception rollbackException)
                        {
                            rollbackFailure = rollbackException;
                            logger.LogError(
                                rollbackException,
                                "Unable to restore active strategy after failed DBD compatibility pause");
                        }
                    }

                    var recoveryMessage = rollbackFailure is null
                        ? string.Empty
                        : $" Внимание: прежний запуск защиты восстановить не удалось: {rollbackFailure.Message}";
                    throw new InvalidOperationException(
                        $"Не удалось включить безопасный режим DBD; настройка не изменена. {exception.Message}{recoveryMessage}",
                        rollbackFailure is null
                            ? exception
                            : new AggregateException(exception, rollbackFailure));
                }
            }

            try
            {
                if (activeStrategy is not null)
                    await engine.StartAsync(activeStrategy, updated, token).ConfigureAwait(false);
                await store.SaveSettingsAsync(updated, token).ConfigureAwait(false);
                return ControlEnvelope.Response(request, updated);
            }
            catch (Exception exception) when (activeStrategy is not null)
            {
                Exception? rollbackFailure = null;
                try
                {
                    await engine.StartAsync(activeStrategy, previous, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    rollbackFailure = rollbackException;
                    logger.LogError(
                        rollbackException,
                        "Unable to restore active strategy after failed DBD fix toggle");
                }

                var recoveryMessage = rollbackFailure is null
                    ? string.Empty
                    : $" Внимание: прежний запуск защиты восстановить не удалось: {rollbackFailure.Message}";
                throw new InvalidOperationException(
                    $"Не удалось применить фикс серверов DBD; настройка не изменена. {exception.Message}{recoveryMessage}",
                    rollbackFailure is null
                        ? exception
                        : new AggregateException(exception, rollbackFailure));
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> PrepareDbdLaunchAsync(
        ControlEnvelope request,
        CancellationToken cancellationToken)
    {
        var payload = request.ReadPayload<PrepareDbdLaunchRequest>() ?? new PrepareDbdLaunchRequest();
        if (benchmark.IsRunning) benchmark.Cancel(restoreInitial: false);

        return await protectionGate.RunAsync(async token =>
        {
            var settings = await store.GetSettingsAsync(token).ConfigureAwait(false);
            if (!settings.DeadByDaylightServerFixEnabled)
                throw new InvalidOperationException("Сначала включите безопасный режим Dead by Daylight.");

            var grace = TimeSpan.FromSeconds(Math.Clamp(payload.GraceSeconds, 10, 300));
            var status = await dbdStartGuard.BeginLaunchGraceAsync(grace, token).ConfigureAwait(false);
            var resumeStrategyId = engine.Snapshot.ActiveStrategyId ??
                                   dbdEacCompatibility.Current.ResumeStrategyId;
            dbdEacCompatibility.CancelPendingResume();
            dbdEacCompatibility.ArmResume(resumeStrategyId);

            if (engine.IsRunning ||
                engine.Snapshot.Status is EngineStatus.Running or EngineStatus.Starting or EngineStatus.Faulted)
            {
                await engine.StopAsync(
                    "Подготовка DBD/EAC: движок AutoZapret приостановлен до запуска игры",
                    token).ConfigureAwait(false);
            }

            return ControlEnvelope.Response(request, status);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> ListEnginePacksAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var packs = (await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false))
            .Where(pack => Directory.Exists(pack.PackageRoot))
            .GroupBy(pack => $"{pack.Provider}|{pack.Version}|{Path.GetFullPath(pack.PackageRoot)}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(static pack => pack.InstalledAt).First())
            .OrderBy(static pack => pack.Engine)
            .ThenByDescending(static pack => pack.Version, ReleaseVersionComparer.Instance)
            .ToArray();
        return ControlEnvelope.Response(request, packs);
    }

    private async Task<ControlEnvelope> ListStrategiesAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var packs = (await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false))
            .Where(pack => Directory.Exists(pack.PackageRoot)).ToArray();
        var strategies = await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Response(request, strategies.Where(strategy => EnginePackSelection.IsAvailable(strategy, packs)).ToArray());
    }

    private async Task<ControlEnvelope> SelectEnginePackAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var id = RequirePayload<DeleteByIdRequest>(request).Id;
        return await protectionGate.RunAsync(async token =>
        {
            var packs = await store.GetEnginePacksAsync(token).ConfigureAwait(false);
            var selected = packs.FirstOrDefault(pack => pack.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException("Пакет не найден.");
            var snapshot = engine.Snapshot;
            var active = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                .FirstOrDefault(strategy => strategy.Id.Equals(snapshot.ActiveStrategyId, StringComparison.OrdinalIgnoreCase));
            var restart = engine.IsRunning && active?.Engine == selected.Engine &&
                (EnginePackSelection.GetProvider(active) is not { } provider || provider == selected.Provider);
            var previous = packs.Where(pack => pack.Provider == selected.Provider)
                .OrderByDescending(pack => restart && pack.Version.Equals(snapshot.EngineVersion, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(static pack => pack.IsPreferred)
                .ThenByDescending(static pack => pack.Version, ReleaseVersionComparer.Instance).FirstOrDefault();
            if (restart) await engine.StopAsync("Смена версии пакета", token).ConfigureAwait(false);
            var selectionApplied = false;
            try
            {
                await updates.SelectAsync(id, token).ConfigureAwait(false);
                selectionApplied = true;
                if (restart)
                {
                    var strategy = (await store.GetStrategiesAsync(token).ConfigureAwait(false))
                        .First(item => item.Id.Equals(active!.Id, StringComparison.OrdinalIgnoreCase));
                    await engine.StartAsync(strategy, await store.GetSettingsAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);
                }
            }
            catch
            {
                if (previous is not null && (selectionApplied || restart))
                {
                    try
                    {
                        await updates.SelectAsync(previous.Id, CancellationToken.None).ConfigureAwait(false);
                        if (restart)
                            await engine.StartAsync(active!, await store.GetSettingsAsync(CancellationToken.None).ConfigureAwait(false), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) { logger.LogWarning(exception, "Unable to restore package selection"); }
                }
                throw;
            }
            return await ListEnginePacksAsync(request, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> RemoveEnginePackAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var id = RequirePayload<DeleteByIdRequest>(request).Id;
        return await protectionGate.RunAsync(async token =>
        {
            var pack = (await store.GetEnginePacksAsync(token).ConfigureAwait(false))
                .FirstOrDefault(pack => pack.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException("Пакет не найден.");
            if (engine.IsRunning && engine.Snapshot.ActiveEngine == pack.Engine &&
                (engine.Snapshot.EngineVersion is null || pack.Version.Equals(engine.Snapshot.EngineVersion, StringComparison.OrdinalIgnoreCase)))
            {
                dbdEacCompatibility.CancelPendingResume();
                await engine.StopAsync("Удаление активного пакета", token).ConfigureAwait(false);
            }
            await updates.RemoveAsync(id, token).ConfigureAwait(false);
            var remaining = await store.GetEnginePacksAsync(token).ConfigureAwait(false);
            var strategies = await store.GetStrategiesAsync(token).ConfigureAwait(false);
            var resume = strategies.FirstOrDefault(strategy => strategy.Id.Equals(dbdEacCompatibility.Current.ResumeStrategyId, StringComparison.OrdinalIgnoreCase));
            if (resume is not null && !EnginePackSelection.IsAvailable(resume, remaining))
                dbdEacCompatibility.CancelPendingResume();
            var settings = await store.GetSettingsAsync(token).ConfigureAwait(false);
            var preferred = strategies.FirstOrDefault(strategy => strategy.Id.Equals(settings.PreferredStrategyId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null && !EnginePackSelection.IsAvailable(preferred, remaining))
                await store.SaveSettingsAsync(settings with { PreferredStrategyId = null }, token).ConfigureAwait(false);
            return await ListEnginePacksAsync(request, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> SetEngineEnabledAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<SetEngineEnabledRequest>(request);
        return await protectionGate.RunAsync(async token =>
        {
            var packs = (await store.GetEnginePacksAsync(token).ConfigureAwait(false))
                .Where(pack => pack.Engine == payload.Engine)
                .ToArray();
            if (packs.Length == 0) throw new InvalidOperationException($"Движок {payload.Engine} не установлен.");
            foreach (var pack in packs)
                await store.SaveEnginePackAsync(pack with { IsEnabled = payload.IsEnabled }, token).ConfigureAwait(false);
            if (!payload.IsEnabled && engine.Snapshot.ActiveEngine == payload.Engine)
                await engine.StopAsync("Активный движок отключён", token).ConfigureAwait(false);
            return await ListEnginePacksAsync(request, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> ListPackageFilesAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<PackageFilesRequest>(request);
        return ControlEnvelope.Response(request, await packageFiles.ListAsync(payload.PackId, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ControlEnvelope> ReadPackageFileAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<PackageFileRequest>(request);
        return ControlEnvelope.Response(request, await packageFiles.ReadAsync(payload.PackId, payload.RelativePath, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ControlEnvelope> SavePackageTextAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<SavePackageTextRequest>(request);
        var strategy = await ValidateEditedStrategyAsync(
            payload.PackId,
            payload.RelativePath,
            System.Text.Encoding.UTF8.GetBytes(payload.Text),
            cancellationToken).ConfigureAwait(false);
        var content = await MutatePackageAsync(
            payload.PackId,
            async () =>
            {
                var saved = await packageFiles.SaveTextAsync(
                    payload.PackId,
                    payload.RelativePath,
                    payload.Text,
                    payload.ExpectedSha256,
                    cancellationToken).ConfigureAwait(false);
                if (strategy is not null)
                    await ReimportEditedStrategyAsync(payload.PackId, saved.Entry.RelativePath, strategy, cancellationToken).ConfigureAwait(false);
                return saved;
            },
            cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Response(request, content);
    }

    private async Task<ControlEnvelope> ReplacePackageFileAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<ReplacePackageFileRequest>(request);
        var strategy = await ValidateEditedStrategyAsync(
            payload.PackId,
            payload.RelativePath,
            payload.Content,
            cancellationToken).ConfigureAwait(false);
        var content = await MutatePackageAsync(
            payload.PackId,
            async () =>
            {
                var saved = await packageFiles.ReplaceAsync(
                    payload.PackId,
                    payload.RelativePath,
                    payload.Content,
                    payload.ExpectedSha256,
                    cancellationToken).ConfigureAwait(false);
                if (strategy is not null)
                    await ReimportEditedStrategyAsync(payload.PackId, saved.Entry.RelativePath, strategy, cancellationToken).ConfigureAwait(false);
                return saved;
            },
            cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Response(request, content);
    }

    private async Task<ControlEnvelope> RestorePackageFileAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<RestorePackageFileRequest>(request);
        var strategy = await FindEditedStrategyAsync(
            payload.PackId,
            payload.RelativePath,
            cancellationToken).ConfigureAwait(false);
        var content = await MutatePackageAsync(
            payload.PackId,
            async () =>
            {
                var restored = await packageFiles.RestoreAsync(
                    payload.PackId,
                    payload.RelativePath,
                    payload.ExpectedSha256,
                    cancellationToken).ConfigureAwait(false);
                if (strategy is not null)
                    await ReimportEditedStrategyAsync(payload.PackId, restored.Entry.RelativePath, strategy, cancellationToken).ConfigureAwait(false);
                return restored;
            },
            cancellationToken).ConfigureAwait(false);
        return ControlEnvelope.Response(request, content);
    }

    private async Task<StrategyDefinition?> ValidateEditedStrategyAsync(
        string packId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var existing = await FindEditedStrategyAsync(packId, relativePath, cancellationToken).ConfigureAwait(false);
        if (existing is null) return null;
        var extension = Path.GetExtension(relativePath);
        paths.EnsureCreated();
        var validationRoot = Path.Combine(paths.RuntimeRoot, "strategy-edit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(validationRoot);
        var validationFile = Path.Combine(validationRoot, Path.GetFileNameWithoutExtension(relativePath) + extension);
        try
        {
            await File.WriteAllBytesAsync(validationFile, content, cancellationToken).ConfigureAwait(false);
            var parsed = await importer.ImportAsync(
                validationFile,
                existing.ProviderId,
                StrategyOrigin.Official,
                cancellationToken).ConfigureAwait(false);
            if (parsed.Engine != existing.Engine)
                throw new InvalidDataException("Изменённая конфигурация ссылается на другой движок.");
            return existing;
        }
        finally
        {
            try { Directory.Delete(validationRoot, recursive: true); } catch { }
        }
    }

    private async Task<StrategyDefinition?> FindEditedStrategyAsync(
        string packId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(relativePath);
        if (!extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            return null;
        var pack = (await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Id.Equals(packId, StringComparison.OrdinalIgnoreCase));
        if (pack is null) return null;
        var providerId = pack.Provider.ToString().ToLowerInvariant();
        var fileName = Path.GetFileName(relativePath);
        return (await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(strategy =>
                strategy.Origin == StrategyOrigin.Official &&
                strategy.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase) &&
                strategy.OriginalSourcePath?.Equals(fileName, StringComparison.OrdinalIgnoreCase) == true);
    }

    private async Task ReimportEditedStrategyAsync(
        string packId,
        string relativePath,
        StrategyDefinition existing,
        CancellationToken cancellationToken)
    {
        var pack = (await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Id.Equals(packId, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Пакет конфигурации не найден.");
        var contentRoot = EnginePackLayout.ResolveContentRoot(pack);
        var target = Path.GetFullPath(Path.Combine(
            contentRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        EnginePackLayout.EnsureInside(contentRoot, target);
        var imported = await importer.ImportAsync(
            target,
            pack.Provider.ToString().ToLowerInvariant(),
            StrategyOrigin.Official,
            cancellationToken).ConfigureAwait(false);
        await store.SaveStrategiesAsync(
            [
                imported with
                {
                    CompatibleEngineVersion = pack.Version,
                    IsEnabled = existing.IsEnabled,
                    IncludeInAutoSwitch = existing.IncludeInAutoSwitch
                }
            ],
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PackageFileContent> MutatePackageAsync(
        string packId,
        Func<Task<PackageFileContent>> mutation,
        CancellationToken cancellationToken)
    {
        var pack = (await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Id.Equals(packId, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Пакет не найден.");
        var activeStrategyId = engine.Snapshot.ActiveEngine == pack.Engine
            ? engine.Snapshot.ActiveStrategyId
            : null;
        var settings = await store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (activeStrategyId is not null)
            await engine.StopAsync("Изменение файлов активного пакета", cancellationToken).ConfigureAwait(false);
        try
        {
            return await mutation().ConfigureAwait(false);
        }
        finally
        {
            if (activeStrategyId is not null)
            {
                try
                {
                    var strategy = (await store.GetStrategiesAsync(CancellationToken.None).ConfigureAwait(false))
                        .FirstOrDefault(item => item.Id.Equals(activeStrategyId, StringComparison.OrdinalIgnoreCase));
                    if (strategy is { IsEnabled: true })
                        await engine.StartAsync(strategy, settings, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Unable to restart engine after package edit");
                }
            }
        }
    }

    private async Task<ControlEnvelope> StartProtectionAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = request.ReadPayload<StartProtectionRequest>() ?? new StartProtectionRequest(null);
        return await protectionGate.RunAsync(async token =>
        {
            var settings = await store.GetSettingsAsync(token).ConfigureAwait(false);
            if (settings.DeadByDaylightServerFixEnabled && dbdEacCompatibility.IsGameOrEacRunning)
                throw new InvalidOperationException("DBD/EAC уже запущен. AutoZapret останется на паузе до выхода из игры.");
            var strategies = await store.GetStrategiesAsync(token).ConfigureAwait(false);
            var id = payload.StrategyId ?? settings.PreferredStrategyId;
            var strategy = id is null ? strategies.FirstOrDefault(static item => item.IsEnabled) : strategies.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (strategy is not { IsEnabled: true }) throw new InvalidOperationException("Конфигурация отключена или недоступна для запуска.");
            dbdEacCompatibility.CancelPendingResume();
            await engine.StartAsync(strategy, settings, token).ConfigureAwait(false);
            if (dns is WindowsDnsManager local) await local.ResumeAsync(token);
            if (settings.PreferredStrategyId is null)
                await store.SaveSettingsAsync(settings with { PreferredStrategyId = strategy.Id }, token).ConfigureAwait(false);
            return ControlEnvelope.Response(request, engine.Snapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> StopProtectionAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = request.ReadPayload<StopProtectionRequest>() ?? new StopProtectionRequest();
        return await protectionGate.RunAsync(async token =>
        {
            dbdEacCompatibility.CancelPendingResume();
            await engine.StopAsync(payload.Reason ?? "Остановлено пользователем", token).ConfigureAwait(false);
            if (payload.RestoreDns) await dns.RestoreOwnedAsync(token);
            else if (dns is WindowsDnsManager local) await local.PauseAsync(token);
            return ControlEnvelope.Response(request, engine.Snapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlEnvelope> RunBenchmarkAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var payload = RequirePayload<BenchmarkRequest>(request);
        return await protectionGate.RunAsync(async token =>
        {
            var settings = await store.GetSettingsAsync(token).ConfigureAwait(false);
            if (settings.DeadByDaylightServerFixEnabled && dbdEacCompatibility.IsGameOrEacRunning)
                throw new InvalidOperationException("DBD/EAC уже запущен. Тест конфигураций доступен после выхода из игры.");
            var result = await benchmark.RunAsync(payload, token).ConfigureAwait(false);
            return ControlEnvelope.Response(request, result);
        }, cancellationToken).ConfigureAwait(false);
    }

    private ControlEnvelope CancelBenchmark(ControlEnvelope request) { benchmark.Cancel(); return ControlEnvelope.Ok(request); }

    private async Task<ControlEnvelope> RecentBenchmarksAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var count = request.ReadPayload<RecentBenchmarksRequest>()?.Count ?? 10;
        return ControlEnvelope.Response(request, await store.GetRecentBenchmarksAsync(count, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ControlEnvelope> StageUpdateAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var manifest = await updates.DownloadAndStageAsync(RequirePayload<StageUpdateRequest>(request).Candidate, cancellationToken).ConfigureAwait(false);
        _staged[manifest.Id] = manifest;
        return ControlEnvelope.Response(request, manifest);
    }

    private async Task<ControlEnvelope> ActivateUpdateAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        return await protectionGate.RunAsync(async token =>
        {
            var id = RequirePayload<ActivateUpdateRequest>(request).PackId;
            if (!_staged.TryRemove(id, out var manifest)) manifest = await FindStagedManifestAsync(id, token).ConfigureAwait(false);
            if (manifest is null) throw new FileNotFoundException("Подготовленный пакет обновления не найден.");
            if (engine.IsRunning) await engine.StopAsync("Активация обновления движка", token).ConfigureAwait(false);
            await updates.ActivateAsync(manifest, token).ConfigureAwait(false);
            return ControlEnvelope.Ok(request);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<EnginePackManifest?> FindStagedManifestAsync(string id, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(paths.StagingRoot)) return null;
        foreach (var file in Directory.EnumerateFiles(paths.StagingRoot, "manifest.json", SearchOption.AllDirectories))
        {
            await using var stream = File.OpenRead(file);
            var manifest = await JsonSerializer.DeserializeAsync<EnginePackManifest>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (manifest?.Id == id) return manifest;
        }
        return null;
    }

    private async Task<ControlEnvelope> ApplyDnsAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        var profile = RequirePayload<DnsProfile>(request);
        return await protectionGate.RunAsync(async token =>
        {
            var settings = await store.GetSettingsAsync(token);
            var snapshots = await dns.ApplyAsync(profile, token);
            try
            {
                await store.SaveSettingsAsync(settings with { Dns = profile }, CancellationToken.None);
            }
            catch
            {
                await dns.RestoreOwnedAsync(CancellationToken.None);
                throw;
            }
            return ControlEnvelope.Response(request, snapshots);
        }, cancellationToken);
    }

    private async Task<ControlEnvelope> RestoreDnsAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        await protectionGate.RunAsync(async token =>
        {
            await dns.RestoreOwnedAsync(token);
            var settings = await store.GetSettingsAsync(CancellationToken.None);
            await store.SaveSettingsAsync(settings with { Dns = new DnsProfile() }, CancellationToken.None);
        }, cancellationToken);
        return ControlEnvelope.Ok(request);
    }

    private async Task<ControlEnvelope> ExitAndStopAsync(ControlEnvelope request, CancellationToken cancellationToken)
    {
        return await protectionGate.RunAsync(async token =>
        {
            dbdEacCompatibility.CancelPendingResume();
            await engine.StopAsync("Выход из AutoZapret", token).ConfigureAwait(false);
            if (dns is WindowsDnsManager local) await local.PauseAsync(token);
            else await dns.RestoreOwnedAsync(token);
            return ControlEnvelope.Ok(request);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static T RequirePayload<T>(ControlEnvelope request) => request.ReadPayload<T>() ?? throw new InvalidDataException("IPC-запрос не содержит обязательных данных.");

    private static void ValidateService(ServiceProfile service)
    {
        if (string.IsNullOrWhiteSpace(service.Id) || string.IsNullOrWhiteSpace(service.DisplayName) || service.Probes.Count == 0)
            throw new InvalidDataException("Укажите ID, название и хотя бы одну проверку сервиса.");
        if (service.Probes.Any(probe => string.IsNullOrWhiteSpace(probe.Host) || probe.TimeoutMilliseconds is < 250 or > 30000))
            throw new InvalidDataException("Проверка сервиса содержит недопустимый адрес или timeout.");
    }
}
