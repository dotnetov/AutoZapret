using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace AutoZapret.App;

public sealed class UserProxyLeaseManager
{
    private const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private static readonly string[] DbdProcessNames = ["DeadByDaylight", "DeadByDaylight-Win64-Shipping"];
    private static readonly string[] EacDirectBypass =
    [
        "easy.ac",
        "*.easy.ac",
        "eac.com",
        "*.eac.com",
        "easyanticheat.com",
        "*.easyanticheat.com",
        "*.easyanticheat.net",
        "anticheat.online",
        "*.anticheat.online",
        "download.eac-cdn.com",
        "*.eac-cdn.com",
        "modules-cdn.eac-prod.on.epicgames.com",
        "*.eac-prod.on.epicgames.com",
        "api.epicgames.dev",
        "*.api.epicgames.dev",
        "*.ol.epicgames.com",
        "graphql.epicgames.com"
    ];

    private readonly string _leasePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AutoZapret",
        "eac-proxy-lease.json");
    private readonly object _sync = new();
    private ProxyLease? _lease;
    private DateTimeOffset? _lastGameSeenAt;
    private DateTimeOffset? _preparedUntil;
    private string _summary = "EAC-маршрут через прокси не изменялся";

    public bool IsActive
    {
        get
        {
            lock (_sync) return _lease is not null;
        }
    }

    public string Summary
    {
        get
        {
            lock (_sync) return _summary;
        }
    }

    public bool Update(bool compatibilityEnabled)
    {
        lock (_sync) return UpdateCore(compatibilityEnabled);
    }

    public void PrepareForLaunch(TimeSpan grace)
    {
        if (grace <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(grace));

        lock (_sync)
        {
            RecoverLeaseFile();
            _preparedUntil = DateTimeOffset.UtcNow + grace;
            AcquireOrEnforce();
            if (_lease is not null)
                _summary = "Ожидание запуска DBD · EAC/EOS заранее направлены напрямую";
        }
    }

    private bool UpdateCore(bool compatibilityEnabled)
    {
        var previousSummary = _summary;
        var previousActive = _lease is not null;
        RecoverLeaseFile();
        var gameRunning = DetectDbdProcess();
        var now = DateTimeOffset.UtcNow;
        if (!compatibilityEnabled) _preparedUntil = null;
        var launchPrepared = _preparedUntil is { } preparedUntil && now < preparedUntil;

        if (compatibilityEnabled && (gameRunning || launchPrepared))
        {
            if (gameRunning)
            {
                _lastGameSeenAt = now;
                _preparedUntil = null;
            }
            AcquireOrEnforce();
            if (launchPrepared && !gameRunning && _lease is not null)
                _summary = "Ожидание запуска DBD · EAC/EOS заранее направлены напрямую";
        }
        else if (_lease is not null &&
                 (!compatibilityEnabled ||
                  !gameRunning &&
                  (_lastGameSeenAt is null ||
                   now - _lastGameSeenAt.Value >= TimeSpan.FromSeconds(6))))
        {
            RestoreIfOwned();
        }
        else if (_lease is null)
        {
            _summary = gameRunning
                ? "DBD запущен · прямой маршрут EAC выключен"
                : "EAC-маршрут через прокси не изменялся";
        }

        return previousActive != (_lease is not null) || !previousSummary.Equals(_summary, StringComparison.Ordinal);
    }

    public void RestoreIfOwned()
    {
        lock (_sync) RestoreIfOwnedCore();
    }

    private void RestoreIfOwnedCore()
    {
        _preparedUntil = null;
        RecoverLeaseFile();
        if (_lease is null) return;

        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true);
        if (key is null)
        {
            _summary = "Не удалось восстановить список обхода прокси; резервная копия сохранена";
            return;
        }

        var current = key.GetValue("ProxyOverride") as string;
        var currentExists = key.GetValue("ProxyOverride") is not null;
        var restored = RestoreBypassList(current, _lease.OriginalProxyOverride);
        var shouldExist = _lease.HadProxyOverride || !string.IsNullOrWhiteSpace(restored);
        var changed = currentExists != shouldExist ||
                      shouldExist && !string.Equals(current, restored ?? string.Empty, StringComparison.Ordinal);
        if (changed)
        {
            if (shouldExist)
                key.SetValue("ProxyOverride", restored ?? string.Empty, RegistryValueKind.String);
            else
                key.DeleteValue("ProxyOverride", throwOnMissingValue: false);

            NotifyInternetSettingsChanged();
        }
        _summary = "Исходный маршрут EAC через прокси восстановлен";
        _lease = null;
        _lastGameSeenAt = null;
        _preparedUntil = null;
        try { File.Delete(_leasePath); } catch { }
    }

    private void AcquireOrEnforce()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true);
        if (key is null)
        {
            _summary = "Не удалось открыть пользовательские настройки прокси";
            return;
        }

        if (ReadInt32(key, "ProxyEnable") != 1)
        {
            _summary = "DBD запущен · пользовательский прокси уже выключен";
            return;
        }

        var current = key.GetValue("ProxyOverride") as string;
        if (_lease is null)
        {
            _lease = new ProxyLease
            {
                HadProxyOverride = key.GetValue("ProxyOverride") is not null,
                OriginalProxyOverride = current,
                CapturedAt = DateTimeOffset.UtcNow
            };

            // The original value must be durable before ProxyOverride is changed.
            SaveLeaseFile(_lease);
        }
        else if (!File.Exists(_leasePath))
        {
            // Keep crash recovery available if the backup was removed while the app was running.
            SaveLeaseFile(_lease);
        }

        var applied = MergeBypassList(current, EacDirectBypass);
        if (!string.Equals(current, applied, StringComparison.Ordinal))
        {
            key.SetValue("ProxyOverride", applied, RegistryValueKind.String);
            NotifyInternetSettingsChanged();
        }

        if (!string.Equals(_lease.AppliedProxyOverride, applied, StringComparison.Ordinal))
        {
            var updatedLease = _lease with { AppliedProxyOverride = applied };
            SaveLeaseFile(updatedLease);
            _lease = updatedLease;
        }

        _summary = "DBD запущен · только EAC/EOS направлены напрямую, остальной прокси сохранён";
    }

    private void RecoverLeaseFile()
    {
        if (_lease is not null || !File.Exists(_leasePath)) return;
        try
        {
            _lease = JsonSerializer.Deserialize<ProxyLease>(File.ReadAllText(_leasePath))
                ?? throw new InvalidDataException("Proxy lease backup is empty.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            // A corrupt backup must not be used to rewrite the user's proxy.
            try
            {
                File.Move(_leasePath, _leasePath + ".corrupt", overwrite: true);
            }
            catch (Exception moveException)
            {
                throw new IOException("The corrupt proxy lease backup could not be quarantined.", moveException);
            }
        }
    }

    private void SaveLeaseFile(ProxyLease lease)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_leasePath)!);
        var temp = $"{_leasePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(lease);
            using (var stream = new FileStream(
                       temp,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }

            // A same-directory move/replace keeps readers from observing a partial JSON document.
            if (File.Exists(_leasePath))
                File.Replace(temp, _leasePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temp, _leasePath);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    public static string MergeBypassList(string? current, IEnumerable<string> additions)
    {
        var values = SplitBypassList(current).ToList();
        var seen = new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
        foreach (var addition in additions.Where(static value => !string.IsNullOrWhiteSpace(value)))
        {
            if (seen.Add(addition)) values.Add(addition);
        }
        return string.Join(';', values);
    }

    public static string? RestoreBypassList(string? current, string? original)
    {
        var originalValues = SplitBypassList(original).ToList();
        var originalSet = new HashSet<string>(originalValues, StringComparer.OrdinalIgnoreCase);
        var injected = new HashSet<string>(EacDirectBypass, StringComparer.OrdinalIgnoreCase);
        var restored = originalValues.ToList();
        var seen = new HashSet<string>(restored, StringComparer.OrdinalIgnoreCase);
        foreach (var value in SplitBypassList(current))
        {
            if (injected.Contains(value) && !originalSet.Contains(value)) continue;
            if (seen.Add(value)) restored.Add(value);
        }
        return restored.Count == 0 ? null : string.Join(';', restored);
    }

    private static IEnumerable<string> SplitBypassList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int? ReadInt32(RegistryKey key, string name) => key.GetValue(name) switch
    {
        int value => value,
        long value => checked((int)value),
        _ => null
    };

    private static bool DetectDbdProcess()
    {
        foreach (var name in DbdProcessNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            try
            {
                if (processes.Any(static process => !process.HasExited)) return true;
            }
            catch { }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        return false;
    }

    private static void NotifyInternetSettingsChanged()
    {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr internet, int option, IntPtr buffer, int bufferLength);

    private sealed record ProxyLease
    {
        public bool HadProxyOverride { get; init; }
        public string? OriginalProxyOverride { get; init; }
        public string? AppliedProxyOverride { get; init; }
        public DateTimeOffset CapturedAt { get; init; }
    }
}
