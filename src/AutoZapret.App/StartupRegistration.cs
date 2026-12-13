using Microsoft.Win32;

namespace AutoZapret.App;

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AutoZapret";

    public static void Apply(bool enabled, bool minimized)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (!enabled) { key.DeleteValue(ValueName, throwOnMissingValue: false); return; }
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь AutoZapret.exe.");
        key.SetValue(ValueName, $"\"{executable}\"{(minimized ? " --minimized" : string.Empty)}", RegistryValueKind.String);
    }
}
