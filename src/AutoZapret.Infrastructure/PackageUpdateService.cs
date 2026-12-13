using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoZapret.Core;
using Microsoft.Extensions.Logging;

namespace AutoZapret.Infrastructure;

public sealed class PackageUpdateService(
    AppPaths paths,
    IStateStore store,
    IStrategyImporter importer,
    IPackageFileService packageFiles,
    HttpClient httpClient,
    ILogger<PackageUpdateService> logger) : IPackageUpdateService
{
    private readonly object _httpConfigurationSync = new();
    private bool _httpConfigured;
    private const long MaxArchiveBytes = 512L * 1024 * 1024;
    private static readonly IReadOnlyDictionary<string, string> KnownHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Flowseal:1.9.9d"] = "cca30a0c7a9327841047147af2c100024734855b9d18a4f9d84b81479afb2ef3",
        ["Zapret1:72.12"] = "cf1c5615d876c48364c43ee2811f89b58dbcf93bee2fba867d0be3893ec8c0ce",
        ["Zapret2:1.0.2"] = "45f90e1c70db104a735cd0f99e5644cea84689bf05dadb498953f334999b1ebb"
    };

    public async Task<IReadOnlyList<UpdateCandidate>> CheckAsync(CancellationToken cancellationToken = default)
    {
        EnsureUserAgent();
        var candidates = new List<UpdateCandidate>();
        await TryAddGitHubAsync(candidates, PackageProviderKind.Flowseal, "Flowseal/zapret-discord-youtube", EngineKind.Zapret1, cancellationToken).ConfigureAwait(false);
        if (candidates.All(static candidate => candidate.Provider != PackageProviderKind.Flowseal))
        {
            await TryAddSourceForgeAsync(candidates, cancellationToken).ConfigureAwait(false);
        }
        await TryAddGitHubAsync(candidates, PackageProviderKind.Zapret1, "bol-van/zapret", EngineKind.Zapret1, cancellationToken).ConfigureAwait(false);
        await TryAddGitHubAsync(candidates, PackageProviderKind.Zapret2, "bol-van/zapret2", EngineKind.Zapret2, cancellationToken).ConfigureAwait(false);
        return candidates
            .DistinctBy(static candidate => $"{candidate.Provider}:{candidate.Version}", StringComparer.OrdinalIgnoreCase)
            .OrderBy(static candidate => candidate.Provider)
            .ThenByDescending(static candidate => candidate.Version, ReleaseVersionComparer.Instance)
            .ToArray();
    }

    public async Task<EnginePackManifest> DownloadAndStageAsync(UpdateCandidate candidate, CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        EnsureUserAgent();
        ValidateVersion(candidate.Version);
        var stageId = $"{candidate.Provider}-{SafeSegment(candidate.Version)}-{Guid.NewGuid():N}";
        var stage = Path.Combine(paths.StagingRoot, stageId);
        var archive = Path.Combine(stage, "package.zip");
        var extracted = Path.Combine(stage, "content");
        Directory.CreateDirectory(extracted);

        try
        {
            using var response = await httpClient.GetAsync(candidate.DownloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
                throw new InvalidDataException("Архив движка превышает лимит 512 МБ.");

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxArchiveBytes) throw new InvalidDataException("Архив движка превышает лимит 512 МБ.");
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            var actualHash = await ComputeSha256Async(archive, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(candidate.Sha256) && !actualHash.Equals(candidate.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Контрольная сумма загруженного пакета не совпала.");

            ExtractZipSafely(archive, extracted);
            var engine = candidate.Provider == PackageProviderKind.Zapret2 ||
                         (candidate.Provider == PackageProviderKind.Flowseal &&
                          Directory.EnumerateFiles(extracted, "winws2.exe", SearchOption.AllDirectories).Any())
                ? EngineKind.Zapret2 : EngineKind.Zapret1;
            var executableName = engine == EngineKind.Zapret2 ? "winws2.exe" : "winws.exe";
            var executable = Directory.EnumerateFiles(extracted, executableName, SearchOption.AllDirectories)
                .OrderByDescending(path => ScoreAsset(Path.GetRelativePath(extracted, path), engine)).FirstOrDefault()
                ?? throw new InvalidDataException($"В пакете отсутствует {executableName}.");
            var relativeExecutable = Path.GetRelativePath(extracted, executable);

            var manifest = new EnginePackManifest
            {
                Id = $"{candidate.Provider}:{candidate.Version.TrimStart('v', 'V')}",
                Provider = candidate.Provider,
                Engine = engine,
                Version = candidate.Version.TrimStart('v', 'V'),
                ExecutableRelativePath = relativeExecutable,
                PackageRoot = extracted,
                SourceUrl = candidate.DownloadUri.ToString(),
                ArchiveSha256 = actualHash,
                InstalledAt = DateTimeOffset.UtcNow,
                IsValidated = File.Exists(executable)
            };
            await File.WriteAllTextAsync(Path.Combine(stage, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), cancellationToken).ConfigureAwait(false);
            return manifest;
        }
        catch
        {
            TryDeleteDirectory(stage);
            throw;
        }
    }

    public async Task ActivateAsync(EnginePackManifest manifest, CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        var stagedRoot = Path.GetFullPath(manifest.PackageRoot);
        var allowedRoot = Path.GetFullPath(paths.StagingRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!stagedRoot.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(stagedRoot))
            throw new InvalidDataException("Пакет не находится в управляемом staging-каталоге.");

        var destination = Path.Combine(paths.PacksRoot, SafeSegment(manifest.Provider.ToString()), SafeSegment(manifest.Version));
        var pending = destination + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        CopyDirectory(stagedRoot, pending);
        var existingPacks = await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false);
        var engineEnabled = !existingPacks.Any(pack => pack.Engine == manifest.Engine) ||
                            existingPacks.Any(pack => pack.Engine == manifest.Engine && pack.IsEnabled);
        var pendingManifest = manifest with
        {
            PackageRoot = pending,
            IsEnabled = engineEnabled
        };
        await packageFiles.ApplyOverridesAsync(pendingManifest, cancellationToken).ConfigureAwait(false);
        var executable = Path.GetFullPath(Path.Combine(pending, manifest.ExecutableRelativePath));
        if (!executable.StartsWith(Path.GetFullPath(pending) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
        {
            TryDeleteDirectory(pending);
            throw new InvalidDataException("После копирования исполняемый файл движка не найден.");
        }

        string? backup = null;
        if (Directory.Exists(destination))
        {
            backup = destination + ".old-" + Guid.NewGuid().ToString("N");
            Directory.Move(destination, backup);
        }
        try
        {
            Directory.Move(pending, destination);
            var activated = manifest with
            {
                Id = $"{manifest.Provider}:{manifest.Version}",
                PackageRoot = destination,
                InstalledAt = DateTimeOffset.UtcNow,
                IsValidated = true,
                IsEnabled = engineEnabled,
                IsPreferred = true,
                SelectedAt = DateTimeOffset.UtcNow
            };

            if (activated.Engine == EngineKind.Zapret2 && activated.Provider != PackageProviderKind.Flowseal)
            {
                await SaveStrategiesPreservingStateAsync(
                    CuratedStrategyCatalog.CreateZapret2Profiles(activated.Version),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ImportOfficialStrategiesAsync(activated, cancellationToken).ConfigureAwait(false);
            }

            await store.SaveEnginePackAsync(activated, cancellationToken).ConfigureAwait(false);
            foreach (var previous in existingPacks.Where(pack => pack.Provider == activated.Provider &&
                         pack.IsPreferred && !pack.Id.Equals(activated.Id, StringComparison.OrdinalIgnoreCase)))
                await store.SaveEnginePackAsync(previous with { IsPreferred = false }, cancellationToken).ConfigureAwait(false);
            foreach (var duplicate in existingPacks.Where(pack =>
                         pack.Provider == activated.Provider &&
                         pack.Version.Equals(activated.Version, StringComparison.OrdinalIgnoreCase) &&
                         !pack.Id.Equals(activated.Id, StringComparison.OrdinalIgnoreCase)))
            {
                await store.DeleteEnginePackAsync(duplicate.Id, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDeleteDirectory(destination);
            if (backup is not null && Directory.Exists(backup) && !Directory.Exists(destination))
                Directory.Move(backup, destination);
            throw;
        }
        TryDeleteDirectory(backup);
        TryDeleteDirectory(Directory.GetParent(stagedRoot)?.FullName);
    }

    public async Task SelectAsync(string packId, CancellationToken cancellationToken = default)
    {
        var packs = await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false);
        var selected = packs.FirstOrDefault(pack => pack.Id.Equals(packId, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Пакет не найден.");
        var executable = Path.GetFullPath(Path.Combine(selected.PackageRoot, selected.ExecutableRelativePath));
        EnginePackLayout.EnsureInside(selected.PackageRoot, executable);
        if (!selected.IsValidated || !File.Exists(executable))
            throw new InvalidDataException("Исполняемый файл пакета отсутствует.");
        if (selected.Engine == EngineKind.Zapret2 && selected.Provider != PackageProviderKind.Flowseal)
            await SaveStrategiesPreservingStateAsync(CuratedStrategyCatalog.CreateZapret2Profiles(selected.Version), cancellationToken).ConfigureAwait(false);
        else
            await ImportOfficialStrategiesAsync(selected, cancellationToken).ConfigureAwait(false);
        foreach (var pack in packs.Where(pack => pack.Provider == selected.Provider))
        {
            var preferred = pack.Id.Equals(selected.Id, StringComparison.OrdinalIgnoreCase);
            await store.SaveEnginePackAsync(pack with
            {
                IsPreferred = preferred,
                IsEnabled = preferred || pack.IsEnabled,
                SelectedAt = preferred ? DateTimeOffset.UtcNow : pack.SelectedAt
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RemoveAsync(string packId, CancellationToken cancellationToken = default)
    {
        var packs = await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false);
        var selected = packs.FirstOrDefault(pack => pack.Id.Equals(packId, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Пакет не найден.");
        ValidateVersion(selected.Version);
        var root = Path.GetFullPath(selected.PackageRoot).TrimEnd(Path.DirectorySeparatorChar);
        var expected = Path.GetFullPath(Path.Combine(paths.PacksRoot, selected.Provider.ToString(), SafeSegment(selected.Version)));
        var managedRoot = Path.GetFullPath(paths.PacksRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(managedRoot, StringComparison.OrdinalIgnoreCase) ||
            !root.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Пакет находится вне каталога установленных версий.");

        var removed = packs.Where(pack => pack.Provider == selected.Provider &&
            pack.Version.Equals(selected.Version, StringComparison.OrdinalIgnoreCase)).ToArray();
        var backup = root + ".removed-" + Guid.NewGuid().ToString("N");
        var moved = Directory.Exists(root);
        var strategies = await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false);
        if (moved) Directory.Move(root, backup);
        try
        {
            foreach (var pack in removed)
                await store.DeleteEnginePackAsync(pack.Id, cancellationToken).ConfigureAwait(false);
            var remaining = packs.Where(pack => pack.Provider == selected.Provider &&
                !removed.Any(item => item.Id.Equals(pack.Id, StringComparison.OrdinalIgnoreCase))).ToArray();
            var replacement = remaining.Where(pack => pack.IsEnabled && pack.IsValidated && Directory.Exists(pack.PackageRoot))
                .OrderByDescending(static pack => pack.IsPreferred)
                .ThenByDescending(static pack => pack.Version, ReleaseVersionComparer.Instance).FirstOrDefault();
            if (replacement is not null && (selected.IsPreferred || !remaining.Any(static pack => pack.IsPreferred)))
                await SelectAsync(replacement.Id, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (moved && Directory.Exists(backup)) Directory.Move(backup, root);
            foreach (var pack in packs.Where(pack => pack.Provider == selected.Provider))
                await store.SaveEnginePackAsync(pack, CancellationToken.None).ConfigureAwait(false);
            await store.SaveStrategiesAsync(strategies, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        TryDeleteDirectory(backup);
    }

    private async Task ImportOfficialStrategiesAsync(EnginePackManifest manifest, CancellationToken cancellationToken)
    {
        var scripts = Directory.EnumerateFiles(manifest.PackageRoot, "*.bat", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(manifest.PackageRoot, "*.cmd", SearchOption.AllDirectories))
            .Take(200);
        var imported = new List<StrategyDefinition>();
        foreach (var script in scripts)
        {
            try
            {
                var strategy = await importer.ImportAsync(script, manifest.Provider.ToString().ToLowerInvariant(), StrategyOrigin.Official, cancellationToken).ConfigureAwait(false);
                if (strategy.Engine == manifest.Engine)
                    imported.Add(strategy with { CompatibleEngineVersion = manifest.Version });
            }
            catch (Exception exception) when (exception is InvalidDataException or DecoderFallbackException)
            {
                logger.LogDebug("Skipped non-strategy script {Script}: {Reason}", script, exception.Message);
            }
        }
        if (imported.Count > 0)
            await SaveStrategiesPreservingStateAsync(imported, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveStrategiesPreservingStateAsync(
        IEnumerable<StrategyDefinition> incoming,
        CancellationToken cancellationToken)
    {
        var existing = (await store.GetStrategiesAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(static strategy => strategy.Id, StringComparer.OrdinalIgnoreCase);
        var merged = incoming.Select(strategy => existing.TryGetValue(strategy.Id, out var current)
            ? strategy with
            {
                IsEnabled = current.IsEnabled,
                IncludeInAutoSwitch = current.IncludeInAutoSwitch
            }
            : strategy).ToArray();
        await store.SaveStrategiesAsync(merged, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryAddGitHubAsync(List<UpdateCandidate> candidates, PackageProviderKind provider, string repository, EngineKind engine, CancellationToken cancellationToken)
    {
        try
        {
            for (var page = 1; ; page++)
            {
                using var response = await httpClient.GetAsync($"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}", cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return;
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                var releases = document.RootElement;
                foreach (var root in releases.EnumerateArray())
                {
                    if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean() ||
                        root.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean()) continue;
                    var version = root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
                    if (string.IsNullOrWhiteSpace(version)) continue;
                    var asset = root.GetProperty("assets").EnumerateArray()
                        .Where(element => element.GetProperty("name").GetString()?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true)
                        .OrderByDescending(element => ScoreAsset(element.GetProperty("name").GetString()!, engine))
                        .FirstOrDefault();
                    if (asset.ValueKind == JsonValueKind.Undefined) continue;
                    var uri = asset.GetProperty("browser_download_url").GetString();
                    if (!Uri.TryCreate(uri, UriKind.Absolute, out var downloadUri) || downloadUri.Scheme != Uri.UriSchemeHttps) continue;
                    KnownHashes.TryGetValue($"{provider}:{version}", out var hash);
                    var digest = asset.TryGetProperty("digest", out var digestElement) ? digestElement.GetString() : null;
                    if (digest is not null && Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant))
                        hash = digest[7..];
                    candidates.Add(new UpdateCandidate
                    {
                        Provider = provider,
                        Version = version,
                        DownloadUri = downloadUri,
                        Transport = UpdateTransport.GitHub,
                        Sha256 = hash,
                        Size = asset.TryGetProperty("size", out var size) ? size.GetInt64() : null,
                        PublishedAt = root.TryGetProperty("published_at", out var published) && published.TryGetDateTimeOffset(out var date) ? date : null,
                        RequiresMirrorWarning = false
                    });
                }
                if (releases.GetArrayLength() < 100) break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(exception, "Unable to check {Repository}", repository);
        }
    }

    private async Task TryAddSourceForgeAsync(List<UpdateCandidate> candidates, CancellationToken cancellationToken)
    {
        var version = "1.9.9d";
        try
        {
            using var response = await httpClient.GetAsync("https://sourceforge.net/projects/flowseal.mirror/best_release.json", cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (document.RootElement.TryGetProperty("release", out var release))
                {
                    var filename = release.TryGetProperty("filename", out var filenameElement) ? filenameElement.GetString() : null;
                    var match = Regex.Match(filename ?? string.Empty, @"(?<!\d)(\d+\.\d+\.\d+[a-z]?)(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (match.Success) version = match.Groups[1].Value;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(exception, "Unable to resolve SourceForge latest Flowseal release");
        }
        KnownHashes.TryGetValue($"Flowseal:{version}", out var hash);
        var escapedVersion = Uri.EscapeDataString(version);
        var uri = new Uri($"https://sourceforge.net/projects/flowseal.mirror/files/{escapedVersion}/zapret-discord-youtube-{escapedVersion}.zip/download");
        candidates.Add(new UpdateCandidate
        {
            Provider = PackageProviderKind.Flowseal,
            Version = version,
            DownloadUri = uri,
            Transport = UpdateTransport.SourceForge,
            Sha256 = hash,
            RequiresMirrorWarning = true
        });
    }

    private void EnsureUserAgent()
    {
        lock (_httpConfigurationSync)
        {
            if (_httpConfigured) return;
            if (httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
                httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AutoZapret", "1.0"));
            httpClient.Timeout = TimeSpan.FromMinutes(10);
            _httpConfigured = true;
        }
    }

    private static int ScoreAsset(string name, EngineKind engine)
    {
        var score = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? 10 : 0;
        if (name.Contains("win", StringComparison.OrdinalIgnoreCase)) score += 5;
        if (name.Contains("x64", StringComparison.OrdinalIgnoreCase) || name.Contains("x86_64", StringComparison.OrdinalIgnoreCase)) score += 3;
        if (engine == EngineKind.Zapret2 && name.Contains("zapret2", StringComparison.OrdinalIgnoreCase)) score += 2;
        return score;
    }

    private static void ExtractZipSafely(string archivePath, string destination)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var entry in archive.Entries)
        {
            var output = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!output.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Архив содержит небезопасный путь.");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(output);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            entry.ExtractToFile(output, overwrite: false);
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static string SafeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Where(c => !invalid.Contains(c) && c is not '/' and not '\\').ToArray()).Trim();
        return safe.Length == 0 ? "unknown" : safe;
    }

    private static void ValidateVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version) ||
            !Regex.IsMatch(version, "^[a-zA-Z0-9][a-zA-Z0-9._+-]{0,127}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Недопустимая версия пакета.");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: false);
    }

    private static void TryDeleteDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        try { Directory.Delete(directory, recursive: true); }
        catch { }
    }
}
