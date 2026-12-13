using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AutoZapret.App;

public partial class MainViewModel
{
    private static readonly HttpClient UpdateClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    internal static readonly Version InstalledVersion = GetInstalledVersion();
    internal Task<string[]> GetChangelogAsync() => appUpdater.ChangelogAsync(_pollCancellation.Token);
    private readonly ApplicationUpdater appUpdater = new(UpdateClient,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoZapret", "Updates"),
        InstalledVersion);
    private AppRelease? readyRelease;
    private DateTimeOffset lastUpdateAttempt = DateTimeOffset.MinValue;
    private bool retryUpdate;

    [ObservableProperty] private bool checkingApplication;
    [ObservableProperty] private bool downloadingApplication;
    [ObservableProperty] private int downloadPercent;
    [ObservableProperty] private bool updateReady;
    [ObservableProperty] private string updateMessage = $"AutoZapret {InstalledVersion}";

    private static Version GetInstalledVersion()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version!;
        return new Version(version.Major, version.Minor, version.Build);
    }

    private async Task WatchApplicationUpdatesAsync(CancellationToken token)
    {
        try
        {
            await CheckApplicationAsync(true);
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), token);
                var interval = retryUpdate ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(Math.Clamp(UpdateCheckHours, 1, 168));
                if (CheckUpdatesAutomatically && DateTimeOffset.UtcNow - lastUpdateAttempt >= interval)
                    await CheckApplicationAsync(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [RelayCommand]
    private Task CheckApplicationUpdateAsync() => CheckApplicationAsync(false);

    private async Task CheckApplicationAsync(bool startup)
    {
        if (CheckingApplication || _pollCancellation.IsCancellationRequested) return;
        CheckingApplication = true;
        lastUpdateAttempt = DateTimeOffset.UtcNow;
        retryUpdate = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_pollCancellation.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(30));
        var token = lifetime.Token;
        try
        {
            var cached = await appUpdater.CachedAsync(token);
            if (cached != null && await appUpdater.VerifyAsync(cached, appUpdater.Installer, token))
                MarkReady(cached);
            else
            {
                UpdateReady = false;
                readyRelease = null;
            }
            if (startup && !CheckUpdatesAutomatically) return;
            if (!UpdateReady) UpdateMessage = "Проверка обновлений…";
            var release = await appUpdater.LatestAsync(token);
            if (release == null)
            {
                if (!UpdateReady) UpdateMessage = $"AutoZapret {InstalledVersion} · обновлений нет";
                return;
            }
            if (readyRelease != null && readyRelease.Version >= release.Version && readyRelease.Sha256 == release.Sha256) return;
            UpdateReady = false;
            readyRelease = null;
            DownloadPercent = 0;
            DownloadingApplication = true;
            UpdateMessage = $"Загрузка AutoZapret {release.Version}";
            var progress = new Progress<int>(value => { if (DownloadingApplication) DownloadPercent = value; });
            await Task.Run(() => appUpdater.DownloadAsync(release, progress, token), token);
            MarkReady(release);
        }
        catch (OperationCanceledException) when (_pollCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            retryUpdate = true;
            if (!UpdateReady)
                UpdateMessage = ex is InvalidDataException ? ex.Message : "Не удалось получить обновление";
        }
        finally
        {
            DownloadingApplication = false;
            CheckingApplication = false;
        }
    }

    private void MarkReady(AppRelease release)
    {
        readyRelease = release;
        UpdateReady = true;
        DownloadPercent = 100;
        UpdateMessage = $"AutoZapret {release.Version} готов к установке";
    }

    [RelayCommand]
    private async Task InstallApplicationUpdateAsync()
    {
        if (CheckingApplication || readyRelease is not { } release || Application.Current is not App app) return;
        if (IsBusy)
        {
            Activity = "Дождитесь окончания операции";
            return;
        }
        CheckingApplication = true;
        try
        {
            if (!await appUpdater.VerifyAsync(release, appUpdater.Installer, _pollCancellation.Token) ||
                !await Task.Run(() => appUpdater.IsMatchingInstaller(release)))
            {
                UpdateReady = false;
                readyRelease = null;
                retryUpdate = true;
                UpdateMessage = Activity = "Проверьте обновления повторно";
                return;
            }
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = false
            };
            start.ArgumentList.Add("/i");
            start.ArgumentList.Add(appUpdater.Installer);
            using var installer = Process.Start(start) ?? throw new IOException("Windows Installer недоступен.");
            await app.ExitAsync();
        }
        catch (Exception ex)
        {
            Activity = $"Ошибка установки — {ex.Message}";
        }
        finally { CheckingApplication = false; }
    }
}
