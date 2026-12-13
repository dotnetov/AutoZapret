namespace AutoZapret.Infrastructure;

public sealed class AppPaths
{
    public AppPaths(string? dataRoot = null)
    {
        DataRoot = dataRoot
                   ?? Environment.GetEnvironmentVariable("AUTOZAPRET_DATA_ROOT")
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutoZapret");
    }

    public string DataRoot { get; }
    public string PacksRoot => Path.Combine(DataRoot, "packs");
    public string StagingRoot => Path.Combine(DataRoot, "staging");
    public string CustomRoot => Path.Combine(DataRoot, "custom");
    public string OverlaysRoot => Path.Combine(DataRoot, "overlays");
    public string PackageOverridesRoot => Path.Combine(DataRoot, "package-overrides");
    public string PackageBackupsRoot => Path.Combine(DataRoot, "package-backups");
    public string RuntimeRoot => Path.Combine(DataRoot, "runtime");
    public string StateRoot => Path.Combine(DataRoot, "state");
    public string LogsRoot => Path.Combine(DataRoot, "logs");
    public string DatabasePath => Path.Combine(StateRoot, "autozapret.db");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(PacksRoot);
        Directory.CreateDirectory(StagingRoot);
        Directory.CreateDirectory(CustomRoot);
        Directory.CreateDirectory(OverlaysRoot);
        Directory.CreateDirectory(PackageOverridesRoot);
        Directory.CreateDirectory(PackageBackupsRoot);
        Directory.CreateDirectory(RuntimeRoot);
        Directory.CreateDirectory(StateRoot);
        Directory.CreateDirectory(LogsRoot);
    }
}
