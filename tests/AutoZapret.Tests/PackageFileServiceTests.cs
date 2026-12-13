using System.Text;
using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class PackageFileServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveAndRestore_PersistsOverrideAndOriginalBackup()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _, manifest) = await CreatePackAsync("1.0", "official", cancellationToken);
        var initial = await service.ReadAsync(manifest.Id, "lists/service.txt", cancellationToken);

        var changed = await service.SaveTextAsync(
            manifest.Id,
            "lists/service.txt",
            "custom",
            initial.Sha256,
            cancellationToken);

        Assert.True(changed.Entry.IsOverridden);
        Assert.Equal("custom", changed.Text);

        var restored = await service.RestoreAsync(
            manifest.Id,
            "lists/service.txt",
            changed.Sha256,
            cancellationToken);

        Assert.False(restored.Entry.IsOverridden);
        Assert.Equal("official", restored.Text);
    }

    [Fact]
    public async Task Override_IsAppliedToNextPackageVersion_AndCanRestoreNewOfficialFile()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, store, first) = await CreatePackAsync("1.0", "official-v1", cancellationToken);
        var initial = await service.ReadAsync(first.Id, "lists/service.txt", cancellationToken);
        await service.SaveTextAsync(first.Id, "lists/service.txt", "my-list", initial.Sha256, cancellationToken);

        var (_, _, second) = await CreatePackAsync("2.0", "official-v2", cancellationToken, store, service);
        await service.ApplyOverridesAsync(second, cancellationToken);
        var effective = await service.ReadAsync(second.Id, "lists/service.txt", cancellationToken);

        Assert.Equal("my-list", effective.Text);
        Assert.True(effective.Entry.IsOverridden);

        var restored = await service.RestoreAsync(
            second.Id,
            "lists/service.txt",
            effective.Sha256,
            cancellationToken);
        Assert.Equal("official-v2", restored.Text);
    }

    [Fact]
    public async Task TraversalAndProtectedExecutables_AreRejected()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _, manifest) = await CreatePackAsync("1.0", "official", cancellationToken);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ReadAsync(manifest.Id, "../outside.txt", cancellationToken));

        var executable = await service.ReadAsync(manifest.Id, "bin/winws.exe", cancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReplaceAsync(manifest.Id, "bin/winws.exe", [1, 2, 3], executable.Sha256, cancellationToken));
    }

    [Fact]
    public async Task Save_RejectsStaleHash()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _, manifest) = await CreatePackAsync("1.0", "official", cancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SaveTextAsync(manifest.Id, "lists/service.txt", "custom", new string('0', 64), cancellationToken));
    }

    private async Task<(PackageFileService Service, SqliteStateStore Store, EnginePackManifest Manifest)> CreatePackAsync(
        string version,
        string listContent,
        CancellationToken cancellationToken,
        SqliteStateStore? existingStore = null,
        PackageFileService? existingService = null)
    {
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var store = existingStore ?? new SqliteStateStore(paths);
        if (existingStore is null) await store.InitializeAsync(cancellationToken);
        paths.EnsureCreated();
        var packageRoot = Path.Combine(paths.PacksRoot, "Flowseal", version);
        Directory.CreateDirectory(Path.Combine(packageRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(packageRoot, "lists"));
        Directory.CreateDirectory(Path.Combine(packageRoot, "utils"));
        await File.WriteAllBytesAsync(Path.Combine(packageRoot, "bin", "winws.exe"), [0, 1], cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(packageRoot, "bin", "fake.bin"), [2, 3], cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(packageRoot, "lists", "service.txt"),
            listContent,
            new UTF8Encoding(false),
            cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(packageRoot, "utils", "helper.cmd"), "@echo off", cancellationToken);
        var manifest = new EnginePackManifest
        {
            Id = $"Flowseal:{version}",
            Provider = PackageProviderKind.Flowseal,
            Engine = EngineKind.Zapret1,
            Version = version,
            ExecutableRelativePath = Path.Combine("bin", "winws.exe"),
            PackageRoot = packageRoot,
            IsValidated = true
        };
        await store.SaveEnginePackAsync(manifest, cancellationToken);
        return (existingService ?? new PackageFileService(paths, store), store, manifest);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
