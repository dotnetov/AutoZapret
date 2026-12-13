using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using AutoZapret.Core;
using AutoZapret.Protocol;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace AutoZapret.App;

public partial class MainViewModel : ObservableObject
{
    private readonly ControlPipeClient _client = new();
    private readonly CancellationTokenSource _pollCancellation = new();
    private readonly UserProxyLeaseManager _userProxyLease = new();
    private Task? _userProxyLeaseMonitorTask;
    private readonly List<StrategyRowViewModel> _allStrategies = [];
    private readonly List<PackageFileRowViewModel> _allPackageFiles = [];
    private AppSettings _settings = new();
    private PackageFileContent? _currentPackageContent;
    private ServiceHealthResult? _latestDeadByDaylightHealth;
    private bool _loadingPackageEditor;

    [ObservableProperty] private bool showComparison;
    [ObservableProperty] private System.Data.DataView? comparison;
    [RelayCommand] private void ToggleComparison() => ShowComparison = !ShowComparison;

    public MainViewModel()
    {
        EnginePacks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(SelectedEnginePacks));
    }

    public ObservableCollection<StrategyRowViewModel> Strategies { get; } = [];
    public ObservableCollection<ServiceSelection> Services { get; } = [];
    public ObservableCollection<ServiceSelection> CriticalHealthRows { get; } = [];
    public ObservableCollection<UpdateCandidate> Updates { get; } = [];
    public ObservableCollection<UpdateCandidate> AvailableVersions { get; } = [];
    public IReadOnlyList<PackageProviderKind> PackageProviders { get; } =
        [PackageProviderKind.Flowseal, PackageProviderKind.Zapret1, PackageProviderKind.Zapret2];
    public ObservableCollection<EnginePackRowViewModel> EnginePacks { get; } = [];
    public ObservableCollection<PackageFileRowViewModel> PackageFiles { get; } = [];

    [ObservableProperty] private RuntimeSnapshot snapshot = new();
    [ObservableProperty] private StrategyRowViewModel? selectedStrategy;
    [ObservableProperty] private UpdateCandidate? selectedUpdate;
    [ObservableProperty] private PackageProviderKind selectedPackageProvider = PackageProviderKind.Flowseal;
    [ObservableProperty] private EnginePackRowViewModel? selectedEnginePack;
    [ObservableProperty] private PackageFileRowViewModel? selectedPackageFile;
    [ObservableProperty] private int selectedPageIndex;
    [ObservableProperty] private bool isConnected;
    [ObservableProperty] private bool isCommandBusy;
    [ObservableProperty] private bool isHealthChecking;
    [ObservableProperty] private bool isBenchmarkRunning;
    [ObservableProperty] private bool isUpdating;
    [ObservableProperty] private bool isPackageBusy;
    [ObservableProperty] private string activity = "Подключение к службе…";
    [ObservableProperty] private string strategySearch = string.Empty;
    [ObservableProperty] private string packageFileSearch = string.Empty;
    [ObservableProperty] private string packageEditorText = string.Empty;
    [ObservableProperty] private bool isPackageEditorDirty;
    [ObservableProperty] private WinHttpProxyStatus winHttpProxyStatus = new();
    [ObservableProperty] private DbdEacCompatibilityStatus dbdEacCompatibilityStatus = new();

    [ObservableProperty] private bool autoSwitchEnabled;
    [ObservableProperty] private bool deadByDaylightServerFixEnabled;
    [ObservableProperty] private int checkIntervalSeconds = 120;
    [ObservableProperty] private int consecutiveFailures = 3;
    [ObservableProperty] private int cooldownMinutes = 15;
    [ObservableProperty] private int maxSwitchesPerHour = 3;
    [ObservableProperty] private int maxCandidatesPerIncident = 3;
    [ObservableProperty] private bool returnToPreferred;
    [ObservableProperty] private bool startUiWithWindows = true;
    [ObservableProperty] private bool startUiMinimized = true;
    [ObservableProperty] private bool restoreAtBoot = true;
    [ObservableProperty] private bool notificationsEnabled = true;
    [ObservableProperty] private bool checkUpdatesAutomatically = true;
    [ObservableProperty] private int updateCheckHours = 24;
    [ObservableProperty] private int benchmarkParallelism = 8;
    [ObservableProperty] private int benchmarkWarmupSeconds = 4;
    [ObservableProperty] private bool packageIpSet;
    [ObservableProperty] private GameFilterMode selectedGameFilterMode;

    [RelayCommand]
    private void OpenFlowseal()
    {
        try
        {
            if (SelectedEnginePack?.Model is not { Provider: PackageProviderKind.Flowseal, IsValidated: true } pack)
                throw new InvalidOperationException("Выберите проверенный пакет Flowseal.");
            var root = Path.GetFullPath(pack.PackageRoot);
            var menu = Directory.EnumerateFiles(root, "service.bat", SearchOption.AllDirectories).Single();
            if (System.Windows.MessageBox.Show(
                $"Запустить service.bat Flowseal {pack.Version} от администратора? Скрипт может изменить hosts и остановить движок. Не устанавливайте вторую службу одновременно с AutoZapret.",
                "Flowseal", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(menu)
            {
                WorkingDirectory = Path.GetDirectoryName(menu)!, UseShellExecute = true, Verb = "runas"
            })?.Dispose();
        }
        catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "Flowseal"); }
    }
    [ObservableProperty] private string gameFilterTcpPorts = "1024-65535";
    [ObservableProperty] private string gameFilterUdpPorts = "1024-65535";
    [ObservableProperty] private DnsProviderKind selectedDnsProvider;
    [ObservableProperty] private string customDnsServers = string.Empty;
    [ObservableProperty] private string customDohTemplate = string.Empty;
    [ObservableProperty] private bool allowUnencryptedDnsFallback;
    [ObservableProperty] private bool localDoh;

    partial void OnLocalDohChanged(bool value)
    {
        if (value && SelectedDnsProvider == DnsProviderKind.System) SelectedDnsProvider = DnsProviderKind.Google;
        if (!value) SelectedDnsProvider = DnsProviderKind.System;
    }

    partial void OnSelectedDnsProviderChanged(DnsProviderKind value)
    {
        if (value == DnsProviderKind.System) LocalDoh = false;
    }
    [ObservableProperty] private string customServiceName = string.Empty;
    [ObservableProperty] private string customServiceHost = string.Empty;

    public IReadOnlyList<DnsProviderKind> DnsProviders { get; } = Enum.GetValues<DnsProviderKind>();
    public IReadOnlyList<KeyValuePair<GameFilterMode, string>> GameFilterModes { get; } =
    [
        new(GameFilterMode.SelectedServices, "Автоматически по выбранным сервисам"),
        new(GameFilterMode.Disabled, "Выключено"),
        new(GameFilterMode.TcpAndUdp, "TCP и UDP"),
        new(GameFilterMode.Tcp, "Только TCP"),
        new(GameFilterMode.Udp, "Только UDP")
    ];
    public bool CanEditGameFilterTcpPorts => SelectedGameFilterMode is GameFilterMode.Tcp or GameFilterMode.TcpAndUdp;
    public bool CanEditGameFilterUdpPorts => SelectedGameFilterMode is GameFilterMode.Udp or GameFilterMode.TcpAndUdp;
    public string GameFilterStrategyLabel => SelectedStrategy is { } strategy &&
        !strategy.Model.Arguments.Any(static argument => argument.Contains("${GAME_", StringComparison.Ordinal))
        ? "Эта конфигурация не поддерживает настройку игровых портов."
        : string.Empty;
    public bool IsBusy => IsCommandBusy || IsHealthChecking || IsBenchmarkRunning || IsUpdating || IsPackageBusy;
    public string ProtectionLabel => Snapshot.IsProtectionEnabled ? "Защита включена" : "Защита выключена";
    public string ProtectionAction => Snapshot.IsProtectionEnabled ? "Выключить" : "Включить";
    public string ServiceConnectionLabel => IsConnected ? "Служба подключена" : "Служба недоступна";

    public string SnapshotStatusLabel => Snapshot.Status switch
    {
        EngineStatus.Running => "Работает",
        EngineStatus.Starting => "Запуск",
        EngineStatus.Switching => "Переключение",
        EngineStatus.Testing => "Тестирование",
        EngineStatus.Degraded => "Есть сбои",
        EngineStatus.Faulted => "Ошибка",
        EngineStatus.Stopped => "Остановлено",
        _ => "Движок не установлен"
    };
    public string ActiveStrategyLabel => Snapshot.ActiveStrategyName ?? "Конфигурация не активна";
    public string ActiveEngineLabel => Snapshot.ActiveEngine is null
        ? "—"
        : $"{Snapshot.ActiveEngine} · {Snapshot.EngineVersion ?? "версия неизвестна"}";
    public string LastHealthCheckLabel => Snapshot.LastHealthCheck is { } checkedAt
        ? checkedAt.ToLocalTime().ToString("dd.MM.yyyy · HH:mm:ss")
        : "Ещё не выполнялась";
    public string PageTitle => SelectedPageIndex switch
    {
        1 => "Конфигурации",
        2 => "Сервисы и тесты",
        3 => "Пакеты и файлы",
        4 => "Настройки",
        _ => "Обзор"
    };
    public string Zapret1Status => GetEngineStatus(EngineKind.Zapret1);
    public string Zapret2Status => GetEngineStatus(EngineKind.Zapret2);
    public string DeadByDaylightFixStateLabel => DeadByDaylightServerFixEnabled ? "Фикс включён" : "Фикс выключен";
    public string DeadByDaylightFixActionLabel => DeadByDaylightServerFixEnabled ? "Выключить фикс" : "Включить фикс";
    public string EacNetworkLabel => WinHttpProxyStatus.Summary;
    public string EacCompatibilityLabel => $"{DbdEacCompatibilityStatus.Summary} · {_userProxyLease.Summary}";
    public bool CanRepairEacProxy => WinHttpProxyStatus.RequiresRepair && !IsBusy;
    public string DeadByDaylightFixModeLabel
    {
        get
        {
            if (!DeadByDaylightServerFixEnabled)
                return string.Empty;

            return Snapshot.DbdFixMode switch
            {
                DbdFixMode.EacSafeFlowseal =>
                    "Фикс применён",
                DbdFixMode.FullFlowseal =>
                    "Перезапустите защиту, чтобы обновить фикс.",
                DbdFixMode.ExclusionsOnly =>
                    "Фикс применён",
                _ when Snapshot.IsProtectionEnabled =>
                    "Перезапустите защиту, чтобы применить фикс.",
                _ =>
                    "Применится при включении защиты."
            };
        }
    }
    public string DeadByDaylightPingLabel
    {
        get
        {
            if (_latestDeadByDaylightHealth is null)
                return "Регионы ещё не проверялись";

            var successfulProbes = _latestDeadByDaylightHealth.Probes
                .Where(static probe =>
                    probe.ProbeId.StartsWith("gamelift-", StringComparison.OrdinalIgnoreCase) &&
                    probe.Status == ProbeStatus.Success)
                .ToList();
            var totalRegions = DbdServerFixCatalog.GameLiftRegionalHosts.Count;
            if (successfulProbes.Count == 0)
                return $"0/{totalRegions} регионов · недоступны";

            var latencies = successfulProbes
                .Where(static probe => probe.LatencyMilliseconds.HasValue)
                .Select(static probe => probe.LatencyMilliseconds!.Value)
                .OrderBy(static latency => latency)
                .ToList();
            if (latencies.Count == 0)
                return $"{successfulProbes.Count}/{totalRegions} регионов · пинг —";

            var middle = latencies.Count / 2;
            var median = latencies.Count % 2 == 0
                ? (latencies[middle - 1] + latencies[middle]) / 2
                : latencies[middle];
            return $"{successfulProbes.Count}/{totalRegions} регионов · медиана {median:F0} мс";
        }
    }
    public string EacPingLabel
    {
        get
        {
            if (_latestDeadByDaylightHealth is null)
                return "Сеть EAC ещё не проверялась";

            var probes = _latestDeadByDaylightHealth.Probes
                .Where(static probe => probe.ProbeId.StartsWith("eac-", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (probes.Count == 0) return "Сеть EAC ещё не проверялась";

            var successful = probes.Where(static probe => probe.Status == ProbeStatus.Success).ToList();
            var latencies = successful
                .Where(static probe => probe.LatencyMilliseconds.HasValue)
                .Select(static probe => probe.LatencyMilliseconds!.Value)
                .OrderBy(static latency => latency)
                .ToList();
            var latencyLabel = latencies.Count == 0
                ? "пинг —"
                : $"медиана {latencies[latencies.Count / 2]:F0} мс";
            return $"EAC: {successful.Count}/{probes.Count} · {latencyLabel}";
        }
    }
    public string PackageEditorTitle => SelectedPackageFile?.Entry.FileName ?? "Выберите файл";
    public string PackageEditorPath => SelectedPackageFile?.Entry.RelativePath ?? string.Empty;
    public string PackageEditorMetadata => _currentPackageContent is null
        ? string.Empty
        : FormatBytes(_currentPackageContent.Entry.SizeBytes) + (_currentPackageContent.Entry.EditKind switch
        {
            PackageFileEditKind.BinaryPayload => " · Бинарный файл",
            PackageFileEditKind.Protected => " · Только чтение",
            _ => string.Empty
        });
    public bool IsPackageTextReadOnly => SelectedPackageFile?.Entry.EditKind != PackageFileEditKind.Text;
    public bool CanSavePackageText => SelectedPackageFile?.Entry.EditKind == PackageFileEditKind.Text && IsPackageEditorDirty && !IsPackageBusy;
    public bool CanReplacePackageFile => SelectedPackageFile?.Entry.IsEditable == true && !IsPackageBusy;
    public bool CanRestorePackageFile => SelectedPackageFile?.Entry.IsOverridden == true && !IsPackageBusy;
    public bool CanApplySelectedStrategy => SelectedStrategy?.Model.IsEnabled == true && !IsBusy;
    public bool CanDeleteSelectedStrategy => SelectedStrategy?.Model.Origin == StrategyOrigin.Custom && !IsBusy;
    public bool CanManageSelectedPackage => IsConnected && SelectedEnginePack is not null && !IsBusy;
    public bool CanInstallSelectedVersion => IsConnected && SelectedUpdate is not null && !IsBusy;
    public IReadOnlyList<EnginePackRowViewModel> SelectedEnginePacks => EnginePacks
        .GroupBy(static pack => pack.Model.Provider)
        .Select(group => group.OrderByDescending(static pack => pack.Model.IsPreferred)
            .ThenByDescending(static pack => pack.Model.Version, ReleaseVersionComparer.Instance).First()).ToArray();

    public async Task InitializeAsync()
    {
        try
        {
            await RefreshAllAsync();
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            _ = WatchApplicationUpdatesAsync(_pollCancellation.Token);
            _ = PollAsync(_pollCancellation.Token);
            _userProxyLeaseMonitorTask = MonitorUserProxyLeaseAsync(_pollCancellation.Token);
        }
    }

    partial void OnSnapshotChanged(RuntimeSnapshot value)
    {
        OnPropertyChanged(nameof(ProtectionLabel));
        OnPropertyChanged(nameof(ProtectionAction));
        OnPropertyChanged(nameof(SnapshotStatusLabel));
        OnPropertyChanged(nameof(ActiveStrategyLabel));
        OnPropertyChanged(nameof(ActiveEngineLabel));
        OnPropertyChanged(nameof(LastHealthCheckLabel));
        OnPropertyChanged(nameof(DeadByDaylightFixModeLabel));
        ApplyHealthResults(value.Services, value.LastHealthCheck);
    }

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ServiceConnectionLabel));

        OnPropertyChanged(nameof(CanManageSelectedPackage));
        OnPropertyChanged(nameof(CanInstallSelectedVersion));
    }

    partial void OnSelectedPageIndexChanged(int value)
    {
        OnPropertyChanged(nameof(PageTitle));
        if (value == 3 && Updates.Count == 0 && IsConnected && !IsBusy)
            _ = CheckUpdatesAsync();
    }

    partial void OnSelectedStrategyChanged(StrategyRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanApplySelectedStrategy));
        OnPropertyChanged(nameof(CanDeleteSelectedStrategy));
        OnPropertyChanged(nameof(GameFilterStrategyLabel));
    }

    partial void OnSelectedGameFilterModeChanged(GameFilterMode value)
    {
        OnPropertyChanged(nameof(CanEditGameFilterTcpPorts));
        OnPropertyChanged(nameof(CanEditGameFilterUdpPorts));
    }

    partial void OnSelectedEnginePackChanged(EnginePackRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanManageSelectedPackage));
        _ = LoadPackageFilesAsync(value);
    }

    partial void OnSelectedPackageProviderChanged(PackageProviderKind value) => UpdateAvailableVersions();

    partial void OnSelectedUpdateChanged(UpdateCandidate? value) => OnPropertyChanged(nameof(CanInstallSelectedVersion));

    partial void OnSelectedPackageFileChanged(PackageFileRowViewModel? value) =>
        _ = LoadPackageFileAsync(value);

    partial void OnStrategySearchChanged(string value) => ApplyStrategyFilter();
    partial void OnPackageFileSearchChanged(string value) => ApplyPackageFileFilter();

    partial void OnPackageEditorTextChanged(string value)
    {
        if (!_loadingPackageEditor && SelectedPackageFile?.Entry.EditKind == PackageFileEditKind.Text)
        {
            IsPackageEditorDirty = true;
            OnPropertyChanged(nameof(CanSavePackageText));
        }
    }

    partial void OnIsPackageEditorDirtyChanged(bool value) => OnPropertyChanged(nameof(CanSavePackageText));
    partial void OnDeadByDaylightServerFixEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(DeadByDaylightFixStateLabel));
        OnPropertyChanged(nameof(DeadByDaylightFixActionLabel));
        OnPropertyChanged(nameof(DeadByDaylightFixModeLabel));
    }
    partial void OnWinHttpProxyStatusChanged(WinHttpProxyStatus value)
    {
        OnPropertyChanged(nameof(EacNetworkLabel));
        OnPropertyChanged(nameof(CanRepairEacProxy));
    }
    partial void OnDbdEacCompatibilityStatusChanged(DbdEacCompatibilityStatus value) =>
        OnPropertyChanged(nameof(EacCompatibilityLabel));
    partial void OnIsCommandBusyChanged(bool value) => BusyStateChanged();
    partial void OnIsHealthCheckingChanged(bool value) => BusyStateChanged();
    partial void OnIsBenchmarkRunningChanged(bool value) => BusyStateChanged();
    partial void OnIsUpdatingChanged(bool value) => BusyStateChanged();
    partial void OnIsPackageBusyChanged(bool value) => BusyStateChanged();

    [RelayCommand]
    public async Task ToggleProtectionAsync()
    {
        if (IsBusy) return;
        IsCommandBusy = true;
        try
        {
            if (Snapshot.IsProtectionEnabled)
            {
                Snapshot = await _client.SendAsync<RuntimeSnapshot>(
                    ControlEnvelope.Request(ControlCommands.StopProtection, new StopProtectionRequest("Остановлено пользователем")));
            }
            else
            {
                Snapshot = await _client.SendAsync<RuntimeSnapshot>(
                    ControlEnvelope.Request(
                        ControlCommands.StartProtection,
                        new StartProtectionRequest(SelectedStrategy?.Model.IsEnabled == true ? SelectedStrategy.Model.Id : null)));
            }
            Activity = Snapshot.IsProtectionEnabled ? "Защита работает" : "Защита остановлена";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplySelectedStrategyAsync()
    {
        if (SelectedStrategy?.Model.IsEnabled != true || IsBusy) return;
        IsCommandBusy = true;
        try
        {
            Snapshot = await _client.SendAsync<RuntimeSnapshot>(
                ControlEnvelope.Request(ControlCommands.StartProtection, new StartProtectionRequest(SelectedStrategy.Model.Id)));
            _settings = _settings with { PreferredStrategyId = SelectedStrategy.Model.Id };
            await _client.SendAsync<AppSettings>(ControlEnvelope.Request(ControlCommands.SaveSettings, _settings));
            Activity = $"Активна: {SelectedStrategy.Model.DisplayName}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedStrategyAsync()
    {
        if (SelectedStrategy is null || IsBusy) return;
        IsCommandBusy = true;
        try
        {
            var updated = await _client.SendAsync<StrategyDefinition>(
                ControlEnvelope.Request(
                    ControlCommands.SetStrategyEnabled,
                    new SetStrategyEnabledRequest(
                        SelectedStrategy.Model.Id,
                        !SelectedStrategy.Model.IsEnabled,
                        SelectedStrategy.Model.IncludeInAutoSwitch)));
            SelectedStrategy.Update(updated);
            Activity = updated.IsEnabled ? "Конфигурация включена" : "Конфигурация выключена";
            await RefreshSnapshotAsync();
            OnPropertyChanged(nameof(CanApplySelectedStrategy));
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedStrategyAutoSwitchAsync()
    {
        if (SelectedStrategy is null || IsBusy) return;
        IsCommandBusy = true;
        try
        {
            var updated = await _client.SendAsync<StrategyDefinition>(
                ControlEnvelope.Request(
                    ControlCommands.SetStrategyEnabled,
                    new SetStrategyEnabledRequest(
                        SelectedStrategy.Model.Id,
                        SelectedStrategy.Model.IsEnabled,
                        !SelectedStrategy.Model.IncludeInAutoSwitch)));
            SelectedStrategy.Update(updated);
            Activity = updated.IncludeInAutoSwitch
                ? "Конфигурация участвует в авто-смене"
                : "Конфигурация исключена из авто-смены";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ImportStrategyAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Конфигурации zapret (*.bat;*.cmd)|*.bat;*.cmd",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        IsCommandBusy = true;
        try
        {
            var bytes = await File.ReadAllBytesAsync(dialog.FileName);
            var imported = await _client.SendAsync<StrategyDefinition>(
                ControlEnvelope.Request(
                    ControlCommands.ImportStrategy,
                    new ImportStrategyRequest(Path.GetFileName(dialog.FileName), bytes)));
            await RefreshStrategiesAsync(imported.Id);
            Activity = "Конфигурация импортирована";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedStrategyAsync()
    {
        if (SelectedStrategy?.Model.Origin != StrategyOrigin.Custom || IsBusy) return;
        IsCommandBusy = true;
        try
        {
            await _client.SendAsync(ControlEnvelope.Request(
                ControlCommands.DeleteStrategy,
                new DeleteByIdRequest(SelectedStrategy.Model.Id)));
            await RefreshStrategiesAsync();
            Activity = "Пользовательская конфигурация удалена";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestCriticalServicesAsync()
    {
        if (IsBusy) return;
        IsHealthChecking = true;
        Activity = "Проверяем критические сервисы…";
        try
        {
            await SaveSettingsCoreAsync();
            var ids = Services.Where(static service => service.IsCritical)
                .Select(static service => service.Profile.Id).ToList();
            var result = await _client.SendAsync<IReadOnlyList<ServiceHealthResult>>(
                ControlEnvelope.Request(ControlCommands.RunHealthCheck, new HealthCheckRequest(ids)),
                TimeSpan.FromMinutes(2));
            ApplyHealthResults(result, DateTimeOffset.Now);
            Snapshot = Snapshot with { Services = [.. result], LastHealthCheck = DateTimeOffset.Now };
            var available = result.Count(static service => service.IsReachable);
            Activity = $"Критические сервисы: доступно {available} из {result.Count}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsHealthChecking = false;
        }
    }

    [RelayCommand]
    private async Task TestSelectedServicesAsync()
    {
        if (IsBusy) return;
        IsHealthChecking = true;
        Activity = "Проверяем выбранные сервисы…";
        try
        {
            await SaveSettingsCoreAsync();
            var ids = Services.Where(static service => service.IsSelected)
                .Select(static service => service.Profile.Id).ToList();
            var result = await _client.SendAsync<IReadOnlyList<ServiceHealthResult>>(
                ControlEnvelope.Request(ControlCommands.RunHealthCheck, new HealthCheckRequest(ids, CriticalOnly: false)),
                TimeSpan.FromMinutes(3));
            ApplyHealthResults(result, DateTimeOffset.Now);
            Snapshot = Snapshot with { Services = [.. result], LastHealthCheck = DateTimeOffset.Now };
            Activity = $"Проверено сервисов: {result.Count}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsHealthChecking = false;
        }
    }

    [RelayCommand]
    private async Task TestDeadByDaylightServersAsync()
    {
        if (IsBusy) return;
        IsHealthChecking = true;
        Activity = "Проверяем региональные серверы Dead by Daylight…";
        try
        {
            var result = await _client.SendAsync<IReadOnlyList<ServiceHealthResult>>(
                ControlEnvelope.Request(
                    ControlCommands.RunHealthCheck,
                    new HealthCheckRequest(["dead-by-daylight"], CriticalOnly: false)),
                TimeSpan.FromMinutes(3));
            ApplyHealthResults(result, DateTimeOffset.Now);
            Snapshot = Snapshot with
            {
                Services = MergeHealthResults(Snapshot.Services, result),
                LastHealthCheck = DateTimeOffset.Now
            };
            await RefreshEacDiagnosticsAsync();
            Activity = DeadByDaylightPingLabel;
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsHealthChecking = false;
        }
    }

    [RelayCommand]
    private async Task RepairEacProxyAsync()
    {
        if (IsBusy || !WinHttpProxyStatus.RequiresRepair) return;
        IsCommandBusy = true;
        Activity = "Исправляем подключение EAC…";
        try
        {
            WinHttpProxyStatus = await _client.SendAsync<WinHttpProxyStatus>(
                ControlEnvelope.Request(ControlCommands.RepairDeadWinHttpProxy));
            Activity = "Подключение исправлено. Перезапустите DBD.";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleDeadByDaylightFixAsync()
    {
        if (IsBusy) return;
        IsCommandBusy = true;
        var target = !DeadByDaylightServerFixEnabled;
        Activity = target
            ? "Включаем фикс серверов Dead by Daylight…"
            : "Выключаем фикс серверов Dead by Daylight…";
        try
        {
            _settings = await _client.SendAsync<AppSettings>(
                ControlEnvelope.Request(
                    ControlCommands.SetDeadByDaylightFix,
                    new SetDeadByDaylightFixRequest(target)),
                TimeSpan.FromMinutes(2));
            DeadByDaylightServerFixEnabled = _settings.DeadByDaylightServerFixEnabled;
            var successActivity = target
                ? "Фикс серверов Dead by Daylight включён"
                : "Фикс серверов Dead by Daylight выключен";
            try
            {
                await RefreshSnapshotAsync();
                IsConnected = true;
            }
            catch
            {
                IsConnected = false;
            }
            Activity = successActivity;
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task PrepareDeadByDaylightLaunchAsync()
    {
        if (IsBusy) return;
        if (!DeadByDaylightServerFixEnabled)
        {
            Activity = "Сначала включите безопасный режим Dead by Daylight";
            return;
        }

        IsCommandBusy = true;
        Activity = "Подготавливаем подключение DBD…";
        var proxyLeaseWasActive = _userProxyLease.IsActive;
        try
        {
            await Task.Run(() => _userProxyLease.PrepareForLaunch(TimeSpan.FromMinutes(2)));
            OnPropertyChanged(nameof(EacCompatibilityLabel));
            await _client.SendAsync<DbdEngineStartGuardStatus>(
                ControlEnvelope.Request(
                    ControlCommands.PrepareDbdLaunch,
                    new PrepareDbdLaunchRequest(120)),
                TimeSpan.FromSeconds(20));
            await RefreshSnapshotAsync();
            await RefreshDbdEacStatusAsync();
            Activity = "Готово · запустите DBD самостоятельно в течение 2 минут";
        }
        catch (Exception exception)
        {
            if (!proxyLeaseWasActive)
            {
                try { await Task.Run(_userProxyLease.RestoreIfOwned); }
                catch { }
            }
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
            OnPropertyChanged(nameof(EacCompatibilityLabel));
        }
    }

    [RelayCommand]
    private async Task RunBenchmarkAsync()
    {
        if (IsBusy) return;
        IsBenchmarkRunning = true;
        Activity = "Пропинговка конфигураций: запуск…";
        try
        {
            await SaveSettingsCoreAsync();
            var request = new BenchmarkRequest
            {
                Mode = BenchmarkMode.Standard,
                ApplyBestWhenFinished = true,
                ServiceIds = Services.Where(static row => row.IsSelected)
                    .Select(static row => row.Profile.Id).ToList()
            };
            request = request with { LiveId = Guid.NewGuid() };
            var chosen = Services.Where(s => request.ServiceIds.Contains(s.Profile.Id)).ToArray();
            if (chosen.Length == 0) throw new InvalidOperationException("Выберите сервисы для теста.");
            var table = new System.Data.DataTable();
            table.Columns.Add("Конфигурация");
            for (var i = 0; i < chosen.Length; i++)
                table.Columns.Add("s" + i).Caption = chosen[i].Profile.DisplayName;
            Comparison = table.DefaultView;
            ShowComparison = true;
            void Add(StrategyBenchmarkResult result, bool bestRow, bool partial = false)
            {
                var row = table.NewRow();
                row[0] = (bestRow ? "Лучшая · " : partial ? "Частично · " : "") + $"{result.Services.Count(h => h.IsReachable)}/{chosen.Length}  {result.StrategyName}";
                for (var i = 0; i < chosen.Length; i++)
                {
                    var health = result.Services.FirstOrDefault(h => h.ServiceId == chosen[i].Profile.Id);
                    row[i + 1] = health is null ? result.Error ?? "Нет результата"
                        : health.IsReachable ? health.MedianLatencyMilliseconds is double ms ? $"{ms:F0} мс" : "Доступен"
                        : chosen[i].Failure(health);
                }
                table.Rows.Add(row);
            }
            var pending = _client.SendAsync<BenchmarkRun>(
                ControlEnvelope.Request(ControlCommands.RunBenchmark, request),
                TimeSpan.FromMinutes(45));
            while (await Task.WhenAny(pending, Task.Delay(700)) != pending)
            {
                try
                {
                    var rows = await _client.SendAsync<StrategyBenchmarkResult[]>(
                        ControlEnvelope.Request("benchmark.live", new LiveRequest(request.LiveId, table.Rows.Count)), TimeSpan.FromSeconds(3));
                    foreach (var row in rows) Add(row, false);
                }
                catch (Exception ex) { Activity = $"Ожидание результатов — {ex.Message}"; }
            }
            var run = await pending;
            table.Rows.Clear();
            var top = run.Results.FirstOrDefault(r => r.StrategyId == run.BestStrategyId)
                ?? run.Results.FirstOrDefault(r => r.Error is null);
            foreach (var row in run.Results.OrderByDescending(r => r == top))
                Add(row, !run.WasCancelled && row.StrategyId == run.BestStrategyId,
                    !run.WasCancelled && row == top && run.BestStrategyId is null && row.Services.Any(h => h.IsReachable));
            if (run.ActivationError is { } error)
                Activity = $"Не удалось запустить конфигурацию. {error}";
            else if (run.WasCancelled) Activity = "Подбор отменён";
            else if (top is null) Activity = "Проверки не завершились. Ошибки указаны в таблице.";
            else if (run.BestStrategyId is not null)
                Activity = $"Применена {top.StrategyName} · {chosen.Length}/{chosen.Length}";
            else
            {
                var failed = chosen.Where(s => !top.Services.Any(h => h.ServiceId == s.Profile.Id && h.IsReachable)).ToArray();
                var reasons = failed.Take(3).Select(s =>
                {
                    var h = top.Services.FirstOrDefault(h => h.ServiceId == s.Profile.Id);
                    return s.Profile.DisplayName + " — " + (h is null ? "нет ответа" : h.Probes.Any(p => p.DnsFailure) ? "Ошибка DNS" : s.Failure(h).Split(" — ").Last());
                });
                var more = failed.Length > 3 ? $" и ещё {failed.Length - 3}" : "";
                Activity = $"{top.StrategyName} · {chosen.Length - failed.Length}/{chosen.Length}. Замена не применена. {string.Join(", ", reasons)}{more}";
            }
            await RefreshSnapshotAsync();
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsBenchmarkRunning = false;
        }
    }

    [RelayCommand]
    private async Task CancelBenchmarkAsync()
    {
        try
        {
            await _client.SendAsync(ControlEnvelope.Request(ControlCommands.CancelBenchmark));
            Activity = "Отмена тестирования…";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
    }

    [RelayCommand]
    private async Task AddCustomServiceAsync()
    {
        var name = CustomServiceName.Trim();
        var host = CustomServiceHost.Trim();
        if (name.Length == 0 || host.Length == 0)
        {
            Activity = "Укажите название и домен сервиса";
            return;
        }

        var id = "custom-" + Guid.NewGuid().ToString("N");
        var service = new ServiceProfile
        {
            Id = id,
            DisplayName = name,
            Category = "Пользовательские",
            IsBuiltIn = false,
            IsEnabledForBypass = true,
            IsEnabledForTests = true,
            Rules = new ServiceRuleSet { Domains = [host] },
            Probes =
            [
                new ProbeDefinition
                {
                    Id = id + "-https",
                    Type = ProbeType.Http,
                    Host = host,
                    Port = 443,
                    Path = "/",
                    ExpectedStatusCodes = [200, 204, 301, 302, 401, 403, 404]
                }
            ]
        };

        IsCommandBusy = true;
        try
        {
            var saved = await _client.SendAsync<ServiceProfile>(
                ControlEnvelope.Request(ControlCommands.SaveService, new SaveServiceRequest(service)));
            AddServiceRow(new ServiceSelection(saved, true, false));
            CustomServiceName = string.Empty;
            CustomServiceHost = string.Empty;
            Activity = "Сервис добавлен";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedEngineAsync()
    {
        if (SelectedEnginePack is null || IsBusy) return;
        IsCommandBusy = true;
        try
        {
            var target = !SelectedEnginePack.Model.IsEnabled;
            await _client.SendAsync<IReadOnlyList<EnginePackManifest>>(
                ControlEnvelope.Request(
                    ControlCommands.SetEngineEnabled,
                    new SetEngineEnabledRequest(SelectedEnginePack.Model.Engine, target)));
            await RefreshEnginePacksAsync();
            await RefreshSnapshotAsync();
            await RefreshStrategiesAsync();
            Activity = target
                ? $"Движок {SelectedEnginePack?.Model.Engine} включён"
                : "Движок выключен";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (IsBusy) return;
        IsUpdating = true;
        Activity = "Проверка обновлений движков…";
        try
        {
            var found = await _client.SendAsync<IReadOnlyList<UpdateCandidate>>(
                ControlEnvelope.Request(ControlCommands.CheckUpdates),
                TimeSpan.FromMinutes(2));
            Updates.Clear();
            foreach (var item in found.OrderBy(static item => item.Provider))
                Updates.Add(item);
            UpdateAvailableVersions();
            Activity = $"Доступно версий: {Updates.Count}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private void UpdateAvailableVersions()
    {
        var version = SelectedUpdate?.Version;
        AvailableVersions.Clear();
        foreach (var candidate in Updates.Where(candidate => candidate.Provider == SelectedPackageProvider)
            .OrderByDescending(static candidate => candidate.Version, ReleaseVersionComparer.Instance))
            AvailableVersions.Add(candidate);
        SelectedUpdate = AvailableVersions.FirstOrDefault(candidate => candidate.Version == version) ?? AvailableVersions.FirstOrDefault();
    }

    [RelayCommand]
    private Task SelectEngineVersionAsync() => ManageSelectedPackageAsync(remove: false);

    [RelayCommand]
    private Task RemoveSelectedPackageAsync() => ManageSelectedPackageAsync(remove: true);

    private async Task ManageSelectedPackageAsync(bool remove)
    {
        if (!CanManageSelectedPackage || SelectedEnginePack is not { } selected) return;
        IsCommandBusy = true;
        try
        {
            await _client.SendAsync<IReadOnlyList<EnginePackManifest>>(
                ControlEnvelope.Request(remove ? ControlCommands.RemoveEnginePack : ControlCommands.SelectEnginePack,
                    new DeleteByIdRequest(selected.Model.Id)), TimeSpan.FromMinutes(2));
            await RefreshEnginePacksAsync();
            await RefreshStrategiesAsync();
            await RefreshSnapshotAsync();
            Activity = remove ? $"Пакет {selected.Title} удалён" : $"Выбрана версия {selected.Title}";
        }
        catch (Exception exception) { SetError(exception); }
        finally { IsCommandBusy = false; }
    }

    [RelayCommand]
    private async Task InstallSelectedUpdateAsync()
    {
        if (SelectedUpdate is not { } candidate || IsBusy) return;
        IsUpdating = true;
        Activity = $"Загрузка {candidate.Provider} {candidate.Version}…";
        try
        {
            var manifest = await _client.SendAsync<EnginePackManifest>(
                ControlEnvelope.Request(ControlCommands.StageUpdate, new StageUpdateRequest(candidate)),
                TimeSpan.FromMinutes(15));
            Activity = "Пакет проверен, активация…";
            await _client.SendAsync(
                ControlEnvelope.Request(ControlCommands.ActivateUpdate, new ActivateUpdateRequest(manifest.Id)),
                TimeSpan.FromMinutes(5));
            Activity = $"Установлен {candidate.Provider} {candidate.Version}";
            await RefreshStrategiesAsync();
            await RefreshEnginePacksAsync();
            await RefreshSnapshotAsync();
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsUpdating = false;
        }
    }

    [RelayCommand]
    private async Task RefreshPackageFilesAsync()
    {
        if (SelectedEnginePack is not null)
            await LoadPackageFilesAsync(SelectedEnginePack);
    }

    [RelayCommand]
    private async Task SavePackageTextAsync()
    {
        if (_currentPackageContent is null ||
            SelectedPackageFile?.Entry.EditKind != PackageFileEditKind.Text ||
            !IsPackageEditorDirty ||
            IsPackageBusy)
            return;
        IsPackageBusy = true;
        try
        {
            var result = await _client.SendAsync<PackageFileContent>(
                ControlEnvelope.Request(
                    ControlCommands.SavePackageText,
                    new SavePackageTextRequest(
                        _currentPackageContent.Entry.PackId,
                        _currentPackageContent.Entry.RelativePath,
                        PackageEditorText,
                        _currentPackageContent.Sha256)),
                TimeSpan.FromMinutes(2));
            ApplyPackageContent(result);
            Activity = $"Файл сохранён: {result.Entry.RelativePath}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsPackageBusy = false;
        }
    }

    [RelayCommand]
    private async Task ReplacePackageFileAsync()
    {
        if (_currentPackageContent is null || !CanReplacePackageFile) return;
        var dialog = new OpenFileDialog
        {
            Filter = _currentPackageContent.Entry.EditKind == PackageFileEditKind.BinaryPayload
                ? "Бинарные payload-файлы (*.bin)|*.bin|Все файлы (*.*)|*.*"
                : "Все файлы (*.*)|*.*",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        IsPackageBusy = true;
        try
        {
            var bytes = await File.ReadAllBytesAsync(dialog.FileName);
            var result = await _client.SendAsync<PackageFileContent>(
                ControlEnvelope.Request(
                    ControlCommands.ReplacePackageFile,
                    new ReplacePackageFileRequest(
                        _currentPackageContent.Entry.PackId,
                        _currentPackageContent.Entry.RelativePath,
                        bytes,
                        _currentPackageContent.Sha256)),
                TimeSpan.FromMinutes(2));
            ApplyPackageContent(result);
            Activity = $"Файл заменён: {result.Entry.RelativePath}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsPackageBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestorePackageFileAsync()
    {
        if (_currentPackageContent is null || !CanRestorePackageFile) return;
        IsPackageBusy = true;
        try
        {
            var result = await _client.SendAsync<PackageFileContent>(
                ControlEnvelope.Request(
                    ControlCommands.RestorePackageFile,
                    new RestorePackageFileRequest(
                        _currentPackageContent.Entry.PackId,
                        _currentPackageContent.Entry.RelativePath,
                        _currentPackageContent.Sha256)),
                TimeSpan.FromMinutes(2));
            ApplyPackageContent(result);
            Activity = $"Восстановлен официальный файл: {result.Entry.RelativePath}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsPackageBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (IsBusy) return;
        IsCommandBusy = true;
        try
        {
            var previousGameFilter = _settings.GameFilter;
            await SaveSettingsCoreAsync();
            Activity = previousGameFilter != _settings.GameFilter && Snapshot.IsProtectionEnabled
                ? "Настройки сохранены. Перезапустите защиту, чтобы применить TCP/UDP-фильтры."
                : "Настройки сохранены";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyDnsAsync()
    {
        if (IsBusy) return;
        IsCommandBusy = true;
        try
        {
            var profile = BuildDnsProfile();
            if (profile.Kind == DnsProviderKind.System)
                await _client.SendAsync(ControlEnvelope.Request(ControlCommands.RestoreDns));
            else
                await _client.SendAsync<IReadOnlyList<DnsAdapterSnapshot>>(
                    ControlEnvelope.Request(ControlCommands.ApplyDns, profile), TimeSpan.FromMinutes(2));
            _settings = _settings with { Dns = profile };
            Activity = profile.Kind == DnsProviderKind.System
                ? "Системный DNS восстановлен"
                : profile.LocalDoh ? $"Локальный DoH включён ({profile.Kind})" : "DNS-профиль применён";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsCommandBusy = false;
        }
    }

    public async Task ExitAndStopAsync()
    {
        _pollCancellation.Cancel();
        if (_userProxyLeaseMonitorTask is not null)
        {
            try { await _userProxyLeaseMonitorTask; }
            catch (OperationCanceledException) { }
            catch { }
        }

        try
        {
            await Task.Run(_userProxyLease.RestoreIfOwned);
        }
        catch
        {
            // The service stop below must still be attempted if proxy recovery fails.
        }

        try
        {
            await _client.SendAsync(
                ControlEnvelope.Request(ControlCommands.ExitAndStop),
                TimeSpan.FromSeconds(15));
        }
        catch
        {
            // The application is already exiting.
        }
    }

    private DnsProfile BuildDnsProfile()
    {
        var servers = CustomDnsServers.Split(
            [',', ';', ' ', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return new DnsProfile
        {
            Kind = SelectedDnsProvider,
            ServerAddresses = servers,
            LocalDoh = LocalDoh,
            InterfaceIndexes = _settings.Dns.InterfaceIndexes,
            DohTemplate = LocalDoh && SelectedDnsProvider == DnsProviderKind.Custom
                ? CustomDohTemplate.Trim() : null,
            AllowUnencryptedFallback = AllowUnencryptedDnsFallback
        };
    }

    private async Task SaveSettingsCoreAsync()
    {
        var gameFilter = new GameFilterSettings
        {
            Mode = SelectedGameFilterMode,
            TcpPorts = GameFilterTcpPorts,
            UdpPorts = GameFilterUdpPorts
        }.Normalize();
        var requested = _settings with
        {
            StartUiWithWindows = StartUiWithWindows,
            StartUiMinimized = StartUiMinimized,
            RestoreProtectionAtBoot = RestoreAtBoot,
            NotificationsEnabled = NotificationsEnabled,
            CheckUpdatesAutomatically = CheckUpdatesAutomatically,
            UpdateCheckHours = Math.Clamp(UpdateCheckHours, 1, 168),
            BenchmarkParallelism = Math.Clamp(BenchmarkParallelism, 1, 16),
            BenchmarkWarmupSeconds = Math.Clamp(BenchmarkWarmupSeconds, 2, 10),
            GameFilter = gameFilter,
            PackageIpSet = PackageIpSet,
            PreferredStrategyId = SelectedStrategy?.Model.IsEnabled == true
                ? SelectedStrategy.Model.Id
                : _settings.PreferredStrategyId,
            EnabledServiceIds = Services.Where(static row => row.IsSelected)
                .Select(static row => row.Profile.Id).ToList(),
            CriticalServiceIds = Services.Where(static row => row.IsCritical)
                .Select(static row => row.Profile.Id).ToList(),
            AutoSwitch = _settings.AutoSwitch with
            {
                Enabled = AutoSwitchEnabled,
                CheckIntervalSeconds = CheckIntervalSeconds,
                ConsecutiveFailures = ConsecutiveFailures,
                CooldownMinutes = CooldownMinutes,
                MaxSwitchesPerHour = MaxSwitchesPerHour,
                MaxCandidatesPerIncident = MaxCandidatesPerIncident,
                ReturnToPreferred = ReturnToPreferred
            }
        };
        _settings = await _client.SendAsync<AppSettings>(
            ControlEnvelope.Request(ControlCommands.SaveSettings, requested));
        GameFilterTcpPorts = _settings.GameFilter.TcpPorts;
        GameFilterUdpPorts = _settings.GameFilter.UdpPorts;
        StartupRegistration.Apply(_settings.StartUiWithWindows, _settings.StartUiMinimized);
        RebuildCriticalRows();
    }

    private async Task RefreshAllAsync()
    {
        var handshake = await _client.SendAsync<HandshakeResponse>(
            ControlEnvelope.Request(
                ControlCommands.Handshake,
                new HandshakeRequest(
                    ControlProtocol.Version,
                    typeof(MainViewModel).Assembly.GetName().Version?.ToString() ?? "1.4.1")));
        if (handshake.ProtocolVersion != ControlProtocol.Version)
            throw new InvalidOperationException(
                "Версии приложения и службы AutoZapret не совпадают. Перезапустите службу или установите актуальную версию.");

        _settings = await _client.SendAsync<AppSettings>(
            ControlEnvelope.Request(ControlCommands.GetSettings));
        LoadSettings();
        await RefreshStrategiesAsync();
        await RefreshServicesAsync();
        await RefreshSnapshotAsync();
        await RefreshEacDiagnosticsAsync();
        IsConnected = true;
        try
        {
            await RefreshEnginePacksAsync();
            Activity = "Готово";
        }
        catch (InvalidOperationException exception)
            when (exception.Message.Contains("Неизвестная IPC-команда", StringComparison.OrdinalIgnoreCase))
        {
            Activity = "Интерфейс обновлён. Перезапустите или обновите службу AutoZapret.";
        }
    }

    private void LoadSettings()
    {
        AutoSwitchEnabled = _settings.AutoSwitch.Enabled;
        DeadByDaylightServerFixEnabled = _settings.DeadByDaylightServerFixEnabled;
        CheckIntervalSeconds = _settings.AutoSwitch.CheckIntervalSeconds;
        ConsecutiveFailures = _settings.AutoSwitch.ConsecutiveFailures;
        CooldownMinutes = _settings.AutoSwitch.CooldownMinutes;
        MaxSwitchesPerHour = _settings.AutoSwitch.MaxSwitchesPerHour;
        MaxCandidatesPerIncident = _settings.AutoSwitch.MaxCandidatesPerIncident;
        ReturnToPreferred = _settings.AutoSwitch.ReturnToPreferred;
        StartUiWithWindows = _settings.StartUiWithWindows;
        StartUiMinimized = _settings.StartUiMinimized;
        RestoreAtBoot = _settings.RestoreProtectionAtBoot;
        NotificationsEnabled = _settings.NotificationsEnabled;
        CheckUpdatesAutomatically = _settings.CheckUpdatesAutomatically;
        UpdateCheckHours = _settings.UpdateCheckHours;
        BenchmarkParallelism = _settings.BenchmarkParallelism;
        BenchmarkWarmupSeconds = _settings.BenchmarkWarmupSeconds;
        PackageIpSet = _settings.PackageIpSet;
        SelectedGameFilterMode = _settings.GameFilter.Mode;
        GameFilterTcpPorts = _settings.GameFilter.TcpPorts;
        GameFilterUdpPorts = _settings.GameFilter.UdpPorts;
        CustomDnsServers = string.Join(", ", _settings.Dns.ServerAddresses);
        LocalDoh = _settings.Dns.Kind != DnsProviderKind.System &&
            (_settings.Dns.LocalDoh || !string.IsNullOrWhiteSpace(_settings.Dns.DohTemplate));
        SelectedDnsProvider = _settings.Dns.Kind;
        CustomDohTemplate = _settings.Dns.DohTemplate ?? string.Empty;
        AllowUnencryptedDnsFallback = _settings.Dns.AllowUnencryptedFallback;
    }

    private async Task RefreshStrategiesAsync(string? preferredSelectionId = null)
    {
        var selectedId = preferredSelectionId ?? SelectedStrategy?.Model.Id ?? _settings.PreferredStrategyId;
        var values = await _client.SendAsync<IReadOnlyList<StrategyDefinition>>(
            ControlEnvelope.Request(ControlCommands.ListStrategies));
        _allStrategies.Clear();
        _allStrategies.AddRange(values
            .OrderBy(static item => item.Engine)
            .ThenBy(static item => item.DisplayName)
            .Select(static item => new StrategyRowViewModel(item)));
        ApplyStrategyFilter();
        SelectedStrategy = Strategies.FirstOrDefault(item =>
                               item.Model.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase))
                           ?? Strategies.FirstOrDefault();
        OnPropertyChanged(nameof(DeadByDaylightFixModeLabel));
    }

    private async Task RefreshServicesAsync()
    {
        var enabled = new HashSet<string>(_settings.EnabledServiceIds, StringComparer.OrdinalIgnoreCase);
        var critical = new HashSet<string>(_settings.CriticalServiceIds, StringComparer.OrdinalIgnoreCase);
        var values = await _client.SendAsync<IReadOnlyList<ServiceProfile>>(
            ControlEnvelope.Request(ControlCommands.ListServices));
        Services.Clear();
        foreach (var item in values.OrderBy(static item => item.Category).ThenBy(static item => item.DisplayName))
        {
            AddServiceRow(new ServiceSelection(
                item,
                enabled.Contains(item.Id) || item.IsEnabledForTests,
                critical.Contains(item.Id)));
        }
        RebuildCriticalRows();
        OnPropertyChanged(nameof(DeadByDaylightPingLabel));
    }

    private void AddServiceRow(ServiceSelection row)
    {
        row.PropertyChanged += ServiceRowOnPropertyChanged;
        Services.Add(row);
    }

    private void ServiceRowOnPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ServiceSelection.IsCritical))
            RebuildCriticalRows();
    }

    private async Task RefreshEnginePacksAsync()
    {
        var selectedId = SelectedEnginePack?.Model.Id;
        var packs = await _client.SendAsync<IReadOnlyList<EnginePackManifest>>(
            ControlEnvelope.Request(ControlCommands.ListEnginePacks));
        EnginePacks.Clear();
        foreach (var pack in packs)
            EnginePacks.Add(new EnginePackRowViewModel(pack));
        SelectedEnginePack = EnginePacks.FirstOrDefault(item =>
                                 item.Model.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase))
                             ?? EnginePacks.FirstOrDefault();
        OnPropertyChanged(nameof(Zapret1Status));
        OnPropertyChanged(nameof(Zapret2Status));
        OnPropertyChanged(nameof(SelectedEnginePacks));
    }

    private async Task LoadPackageFilesAsync(EnginePackRowViewModel? pack)
    {
        _allPackageFiles.Clear();
        PackageFiles.Clear();
        SelectedPackageFile = null;
        if (pack is null) return;
        IsPackageBusy = true;
        try
        {
            var files = await _client.SendAsync<IReadOnlyList<PackageFileEntry>>(
                ControlEnvelope.Request(ControlCommands.ListPackageFiles, new PackageFilesRequest(pack.Model.Id)),
                TimeSpan.FromMinutes(2));
            if (!ReferenceEquals(pack, SelectedEnginePack)) return;
            _allPackageFiles.AddRange(files.Select(static entry => new PackageFileRowViewModel(entry)));
            ApplyPackageFileFilter();
            SelectedPackageFile = PackageFiles.FirstOrDefault();
            Activity = $"Файлов в пакете: {_allPackageFiles.Count}";
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            IsPackageBusy = false;
        }
    }

    private async Task LoadPackageFileAsync(PackageFileRowViewModel? file)
    {
        _currentPackageContent = null;
        _loadingPackageEditor = true;
        try
        {
            PackageEditorText = string.Empty;
            IsPackageEditorDirty = false;
            if (file is null) return;
            IsPackageBusy = true;
            var content = await _client.SendAsync<PackageFileContent>(
                ControlEnvelope.Request(
                    ControlCommands.ReadPackageFile,
                    new PackageFileRequest(file.Entry.PackId, file.Entry.RelativePath)),
                TimeSpan.FromMinutes(1));
            if (!ReferenceEquals(file, SelectedPackageFile)) return;
            _currentPackageContent = content;
            PackageEditorText = content.Text ?? string.Empty;
            IsPackageEditorDirty = false;
        }
        catch (Exception exception)
        {
            SetError(exception);
        }
        finally
        {
            _loadingPackageEditor = false;
            IsPackageBusy = false;
            NotifyPackageEditorState();
        }
    }

    private void ApplyPackageContent(PackageFileContent content)
    {
        _currentPackageContent = content;
        SelectedPackageFile?.Update(content.Entry);
        _loadingPackageEditor = true;
        PackageEditorText = content.Text ?? string.Empty;
        _loadingPackageEditor = false;
        IsPackageEditorDirty = false;
        NotifyPackageEditorState();
    }

    private async Task RefreshSnapshotAsync() =>
        Snapshot = await _client.SendAsync<RuntimeSnapshot>(
            ControlEnvelope.Request(ControlCommands.GetSnapshot));

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2_000, cancellationToken);
                await RefreshSnapshotAsync();
                await RefreshDbdEacStatusAsync();
                IsConnected = true;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                IsConnected = false;
            }
        }
    }

    private async Task RefreshEacDiagnosticsAsync()
    {
        WinHttpProxyStatus = await _client.SendAsync<WinHttpProxyStatus>(
            ControlEnvelope.Request(ControlCommands.GetWinHttpProxyStatus));
        await RefreshDbdEacStatusAsync();
    }

    private async Task RefreshDbdEacStatusAsync() =>
        DbdEacCompatibilityStatus = await _client.SendAsync<DbdEacCompatibilityStatus>(
            ControlEnvelope.Request(ControlCommands.GetDbdEacCompatibility));

    private async Task MonitorUserProxyLeaseAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var compatibilityEnabled = DeadByDaylightServerFixEnabled;
                var changed = await Task.Run(
                    () => _userProxyLease.Update(compatibilityEnabled),
                    cancellationToken);
                if (changed)
                    OnPropertyChanged(nameof(EacCompatibilityLabel));
                await Task.Delay(350, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                Activity = $"Ошибка подключения DBD: {exception.Message}";
                await Task.Delay(2_000, cancellationToken);
            }
        }
    }

    private void ApplyHealthResults(
        IReadOnlyList<ServiceHealthResult> results,
        DateTimeOffset? checkedAt)
    {
        var healthById = results.ToDictionary(static item => item.ServiceId, StringComparer.OrdinalIgnoreCase);
        if (healthById.TryGetValue(DbdServerFixCatalog.ServiceId, out var deadByDaylightHealth))
            _latestDeadByDaylightHealth = deadByDaylightHealth;

        foreach (var service in Services)
        {
            if (healthById.TryGetValue(service.Profile.Id, out var result))
                service.ApplyHealth(result, checkedAt);
        }
        RebuildCriticalRows();
        OnPropertyChanged(nameof(DeadByDaylightPingLabel));
        OnPropertyChanged(nameof(EacPingLabel));
    }

    private static List<ServiceHealthResult> MergeHealthResults(
        IReadOnlyList<ServiceHealthResult> existing,
        IReadOnlyList<ServiceHealthResult> updates)
    {
        var byId = existing.ToDictionary(static item => item.ServiceId, StringComparer.OrdinalIgnoreCase);
        foreach (var update in updates)
            byId[update.ServiceId] = update;
        return byId.Values.ToList();
    }

    private void RebuildCriticalRows()
    {
        CriticalHealthRows.Clear();
        foreach (var row in Services.Where(static service => service.IsCritical))
            CriticalHealthRows.Add(row);
    }

    private void ApplyStrategyFilter()
    {
        var selectedId = SelectedStrategy?.Model.Id;
        var query = StrategySearch.Trim();
        Strategies.Clear();
        foreach (var row in _allStrategies.Where(row =>
                     query.Length == 0 ||
                     row.Model.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     row.Model.Engine.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     row.Model.ProviderId.Contains(query, StringComparison.OrdinalIgnoreCase)))
            Strategies.Add(row);
        SelectedStrategy = Strategies.FirstOrDefault(row =>
                               row.Model.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase))
                           ?? Strategies.FirstOrDefault();
    }

    private void ApplyPackageFileFilter()
    {
        var selectedPath = SelectedPackageFile?.Entry.RelativePath;
        var query = PackageFileSearch.Trim();
        PackageFiles.Clear();
        foreach (var row in _allPackageFiles.Where(row =>
                     query.Length == 0 ||
                     row.Entry.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)))
            PackageFiles.Add(row);
        SelectedPackageFile = PackageFiles.FirstOrDefault(row =>
                                  row.Entry.RelativePath.Equals(selectedPath, StringComparison.OrdinalIgnoreCase))
                              ?? PackageFiles.FirstOrDefault();
    }

    private string GetEngineStatus(EngineKind engine)
    {
        var packs = EnginePacks.Where(pack => pack.Model.Engine == engine).ToArray();
        if (packs.Length == 0) return "Не установлен";
        return packs.Any(static pack => pack.Model.IsEnabled)
            ? $"Включён · {packs[0].Model.Version}"
            : $"Выключен · {packs[0].Model.Version}";
    }

    private void BusyStateChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanApplySelectedStrategy));
        OnPropertyChanged(nameof(CanDeleteSelectedStrategy));
        OnPropertyChanged(nameof(CanSavePackageText));
        OnPropertyChanged(nameof(CanReplacePackageFile));
        OnPropertyChanged(nameof(CanRestorePackageFile));
        OnPropertyChanged(nameof(CanRepairEacProxy));
        OnPropertyChanged(nameof(CanManageSelectedPackage));
        OnPropertyChanged(nameof(CanInstallSelectedVersion));
    }

    private void NotifyPackageEditorState()
    {
        OnPropertyChanged(nameof(PackageEditorTitle));
        OnPropertyChanged(nameof(PackageEditorPath));
        OnPropertyChanged(nameof(PackageEditorMetadata));
        OnPropertyChanged(nameof(IsPackageTextReadOnly));
        OnPropertyChanged(nameof(CanSavePackageText));
        OnPropertyChanged(nameof(CanReplacePackageFile));
        OnPropertyChanged(nameof(CanRestorePackageFile));
    }

    private void SetError(Exception exception)
    {
        if (exception is IOException or TimeoutException)
            IsConnected = false;
        Activity = $"Ошибка: {exception.Message}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / 1024d / 1024d:F1} МБ";
        if (bytes >= 1024) return $"{bytes / 1024d:F1} КБ";
        return $"{bytes} Б";
    }
}

public sealed class StrategyRowViewModel(StrategyDefinition model) : ObservableObject
{
    public StrategyDefinition Model { get; private set; } = model;
    public string DisplayName => Model.DisplayName;
    public string EngineLabel => Model.Engine.ToString();
    public string OriginLabel => Model.Origin switch
    {
        StrategyOrigin.Official => "Официальная",
        StrategyOrigin.Curated => "Рекомендованная",
        StrategyOrigin.Custom => "Пользовательская",
        _ => "Импортированная"
    };
    public string StateLabel => Model.IsEnabled ? "Включена" : "Выключена";
    public string AutoSwitchLabel => Model.IncludeInAutoSwitch ? "В авто-смене" : "Не участвует";
    public string ToggleActionLabel => Model.IsEnabled ? "Выключить конфигурацию" : "Включить конфигурацию";
    public string AutoSwitchActionLabel => Model.IncludeInAutoSwitch ? "Исключить из авто-смены" : "Добавить в авто-смену";
    public bool IsEnabled => Model.IsEnabled;
    public bool IncludeInAutoSwitch => Model.IncludeInAutoSwitch;
    public bool CanDelete => Model.Origin == StrategyOrigin.Custom;

    public void Update(StrategyDefinition value)
    {
        Model = value;
        OnPropertyChanged(string.Empty);
    }
}

public partial class ServiceSelection : ObservableObject
{
    public ServiceSelection(ServiceProfile profile, bool selected, bool critical)
    {
        Profile = profile;
        isSelected = selected;
        isCritical = critical;
    }

    public ServiceProfile Profile { get; }
    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private bool isCritical;
    [ObservableProperty] private bool? isReachable;
    [ObservableProperty] private double? medianLatencyMilliseconds;
    [ObservableProperty] private DateTimeOffset? lastCheckedAt;
    [ObservableProperty] private string probeSummary = "Нет результатов";
    [ObservableProperty] private string? probeDetails = "Проверка ещё не запускалась";
    [ObservableProperty] private bool expanded;
    [ObservableProperty] private string failureText = "";
    public string? Logo => Profile.IsBuiltIn && Profile.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
        ? "pack://application:,,,/Logos/" + Profile.Id + ".png" : null;

    public string Failure(ServiceHealthResult health)
    {
        var failed = health.Probes.FirstOrDefault(r => r.DnsFailure && Profile.Probes.Any(p => p.Required && p.Id == r.ProbeId)) ??
            health.Probes.FirstOrDefault(r => r.Status != ProbeStatus.Success &&
            Profile.Probes.Any(p => p.Required && p.Id == r.ProbeId)) ??
            health.Probes.FirstOrDefault(r => r.Status != ProbeStatus.Success);
        if (failed?.DnsFailure == true) return "Ошибка DNS — проверьте DoH в настройках";
        return failed is null ? "Недостаточно ответов" :
            $"{(failed.ProbeId == "gateway" ? "Шлюз" : failed.ProbeId)} — {ShortFailure(failed)}";
    }

    public string HealthState => IsReachable switch
    {
        true => "Доступен",
        false => "Недоступен",
        _ => "Не проверен"
    };
    public string PingText => MedianLatencyMilliseconds is { } latency
        ? $"{latency:F0} мс"
        : "—";
    public string LastCheckedText => LastCheckedAt is { } value
        ? value.ToLocalTime().ToString("HH:mm:ss")
        : "—";

    partial void OnIsReachableChanged(bool? value) => OnPropertyChanged(nameof(HealthState));
    partial void OnMedianLatencyMillisecondsChanged(double? value) => OnPropertyChanged(nameof(PingText));
    partial void OnLastCheckedAtChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(LastCheckedText));

    public void ApplyHealth(ServiceHealthResult health, DateTimeOffset? checkedAt)
    {
        IsReachable = health.IsReachable;
        MedianLatencyMilliseconds = health.MedianLatencyMilliseconds;
        LastCheckedAt = checkedAt;
        var passed = health.Probes.Count(static probe => probe.Status == ProbeStatus.Success);
        ProbeSummary = $"{passed}/{health.Probes.Count} проверок успешно";
        FailureText = health.IsReachable ? "" : Failure(health);
        ProbeDetails = string.Join(Environment.NewLine, from probe in Profile.Probes
                join result in health.Probes on probe.Id equals result.ProbeId
                select $"{probe.Type}  {probe.Host} — {FormatProbeStatus(result)}" + (result.LatencyMilliseconds is double ms ? $"  {ms:F0} мс" : ""));
    }

    private static string ShortFailure(ProbeResult result)
    {
        var detail = result.Detail ?? "";
        if (result.Status == ProbeStatus.TimedOut) return "Таймаут";
        if (result.HttpStatusCode is { } code) return $"HTTP {code}";
        if (result.DnsFailure) return "Ошибка DNS";
        if (detail.Contains("SSL", StringComparison.OrdinalIgnoreCase) || detail.Contains("TLS", StringComparison.OrdinalIgnoreCase)) return "Ошибка TLS";
        if (detail.Contains("transport", StringComparison.OrdinalIgnoreCase)) return "Обрыв связи";
        return detail.Length is > 0 and <= 40 ? detail : "Ошибка проверки";
    }

    private static string FormatProbeStatus(ProbeResult result) => result switch
    {
        { HttpStatusCode: { } code } => $"HTTP {code}",
        { Status: ProbeStatus.TimedOut } => "Таймаут",
        { Status: ProbeStatus.Success } => "Доступен",
        _ => result.Detail ?? "Ошибка"
    };
}

public sealed class EnginePackRowViewModel(EnginePackManifest model) : ObservableObject
{
    public EnginePackManifest Model { get; private set; } = model;
    public string Title => $"{Model.Provider} {Model.Version}";
    public string Subtitle => $"{Model.Engine} · {Model.Architecture}";
    public string StateLabel => !Model.IsEnabled ? "Выключен" : Model.IsPreferred ? "Выбрана" : "Включён";
    public string ToggleActionLabel => Model.IsEnabled ? "Выключить" : "Включить";
    public string ValidationLabel => Model.IsValidated ? "Проверен" : "Не проверен";

    public void Update(EnginePackManifest value)
    {
        Model = value;
        OnPropertyChanged(string.Empty);
    }
}

public sealed class PackageFileRowViewModel(PackageFileEntry entry) : ObservableObject
{
    public PackageFileEntry Entry { get; private set; } = entry;
    public string Path => Entry.RelativePath;
    public string KindLabel => Entry.EditKind switch
    {
        PackageFileEditKind.Text => "Текст",
        PackageFileEditKind.BinaryPayload => "BIN",
        _ => "Только чтение"
    };
    public string OverrideLabel => Entry.IsOverridden ? "Изменён" : string.Empty;

    public void Update(PackageFileEntry value)
    {
        Entry = value;
        OnPropertyChanged(string.Empty);
    }
}
