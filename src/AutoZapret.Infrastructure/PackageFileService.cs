using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public sealed class PackageFileService(AppPaths paths, IStateStore store) : IPackageFileService
{
    private const int MaxListedFiles = 5_000;
    private const long MaxTextBytes = 4L * 1024 * 1024;
    private const long MaxPayloadBytes = 8L * 1024 * 1024;
    private readonly ConcurrentDictionary<PackageProviderKind, SemaphoreSlim> _providerGates = new();

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".list", ".conf", ".cfg", ".ini", ".json", ".xml", ".yaml", ".yml",
        ".csv", ".md", ".hosts", ".rules", ".enabled", ".disabled", ".bat", ".cmd"
    };

    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".com", ".scr", ".cpl", ".msi", ".msp",
        ".lua", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf"
    };

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    static PackageFileService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public async Task<IReadOnlyList<PackageFileEntry>> ListAsync(
        string packId,
        CancellationToken cancellationToken = default)
    {
        var context = await GetContextAsync(packId, cancellationToken).ConfigureAwait(false);
        var entries = new List<PackageFileEntry>();
        foreach (var file in Directory.EnumerateFiles(context.ContentRoot, "*", SearchOption.AllDirectories)
                     .Order(StringComparer.OrdinalIgnoreCase)
                     .Take(MaxListedFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePoints(context.PackageRoot, file);
            entries.Add(CreateEntry(context, file));
        }
        return entries;
    }

    public async Task<PackageFileContent> ReadAsync(
        string packId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        var context = await GetContextAsync(packId, cancellationToken).ConfigureAwait(false);
        var target = ResolveExistingFile(context, relativePath);
        return await ReadCoreAsync(context, target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PackageFileContent> SaveTextAsync(
        string packId,
        string relativePath,
        string text,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        if (text.IndexOf('\0') >= 0) throw new InvalidDataException("Текст содержит недопустимый нулевой символ.");
        var context = await GetContextAsync(packId, cancellationToken).ConfigureAwait(false);
        var gate = _providerGates.GetOrAdd(context.Manifest.Provider, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveExistingFile(context, relativePath);
            EnsureEditable(target, PackageFileEditKind.Text);
            var current = await File.ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
            EnsureExpectedHash(current, expectedSha256);
            var (_, encoding, includePreamble, _) = DecodeText(current);
            var encoded = EncodeText(text, encoding, includePreamble);
            if (encoded.LongLength > MaxTextBytes) throw new InvalidDataException("Текстовый файл превышает лимит 4 МБ.");
            await SaveOverrideAndActiveAsync(context, target, encoded, cancellationToken).ConfigureAwait(false);
            return await ReadCoreAsync(context, target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PackageFileContent> ReplaceAsync(
        string packId,
        string relativePath,
        byte[] content,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        var context = await GetContextAsync(packId, cancellationToken).ConfigureAwait(false);
        var gate = _providerGates.GetOrAdd(context.Manifest.Provider, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveExistingFile(context, relativePath);
            var kind = GetEditKind(target);
            if (kind == PackageFileEditKind.Protected)
                throw new InvalidOperationException("Этот тип файла доступен только для просмотра.");
            var limit = kind == PackageFileEditKind.Text ? MaxTextBytes : MaxPayloadBytes;
            if (content.LongLength is 0 || content.LongLength > limit)
                throw new InvalidDataException($"Размер файла должен быть от 1 байта до {limit / 1024 / 1024} МБ.");
            var current = await File.ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
            EnsureExpectedHash(current, expectedSha256);
            if (kind == PackageFileEditKind.Text) _ = DecodeText(content);
            await SaveOverrideAndActiveAsync(context, target, content, cancellationToken).ConfigureAwait(false);
            return await ReadCoreAsync(context, target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PackageFileContent> RestoreAsync(
        string packId,
        string relativePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        var context = await GetContextAsync(packId, cancellationToken).ConfigureAwait(false);
        var gate = _providerGates.GetOrAdd(context.Manifest.Provider, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveExistingFile(context, relativePath);
            var current = await File.ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
            EnsureExpectedHash(current, expectedSha256);
            var relative = NormalizeRelativePath(Path.GetRelativePath(context.ContentRoot, target));
            var backup = GetBackupPath(context.Manifest, relative);
            var overridePath = GetOverridePath(context.Manifest.Provider, relative);
            if (!File.Exists(backup) || !File.Exists(overridePath))
                throw new InvalidOperationException("Для этого файла нет сохранённого пользовательского изменения.");
            await AtomicCopyAsync(backup, target, cancellationToken).ConfigureAwait(false);
            File.Delete(overridePath);
            DeleteEmptyParents(Path.GetDirectoryName(overridePath), GetOverrideRoot(context.Manifest.Provider));
            return await ReadCoreAsync(context, target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ApplyOverridesAsync(
        EnginePackManifest manifest,
        CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        var packageRoot = Path.GetFullPath(manifest.PackageRoot);
        if (!EnginePackLayout.IsInside(paths.PacksRoot, packageRoot))
            throw new InvalidDataException("Override можно применить только к управляемому пакету.");
        var context = new PackContext(manifest, packageRoot, EnginePackLayout.ResolveContentRoot(manifest));
        var overrideRoot = GetOverrideRoot(manifest.Provider);
        if (!Directory.Exists(overrideRoot)) return;

        var gate = _providerGates.GetOrAdd(manifest.Provider, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var source in Directory.EnumerateFiles(overrideRoot, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureNoReparsePoints(overrideRoot, source);
                var relative = NormalizeRelativePath(Path.GetRelativePath(overrideRoot, source));
                var target = ResolvePath(context.ContentRoot, relative);
                if (!File.Exists(target) || GetEditKind(target) == PackageFileEditKind.Protected) continue;
                EnsureNoReparsePoints(context.PackageRoot, target);
                await EnsureBackupAsync(context, target, cancellationToken).ConfigureAwait(false);
                await AtomicCopyAsync(source, target, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<PackContext> GetContextAsync(string packId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(packId)) throw new InvalidDataException("Не указан пакет.");
        var manifest = (await store.GetEnginePacksAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(pack => pack.Id.Equals(packId, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Установленный пакет не найден.");
        var packageRoot = Path.GetFullPath(manifest.PackageRoot);
        if (!manifest.IsValidated || !Directory.Exists(packageRoot) ||
            !EnginePackLayout.IsInside(paths.PacksRoot, packageRoot))
            throw new InvalidDataException("Пакет не является активным управляемым пакетом.");
        EnsureNoReparsePoints(packageRoot, packageRoot);
        return new PackContext(manifest, packageRoot, EnginePackLayout.ResolveContentRoot(manifest));
    }

    private string ResolveExistingFile(PackContext context, string relativePath)
    {
        var target = ResolvePath(context.ContentRoot, relativePath);
        if (!File.Exists(target)) throw new FileNotFoundException("Файл пакета не найден.", target);
        EnsureNoReparsePoints(context.PackageRoot, target);
        return target;
    }

    private static string ResolvePath(string root, string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        var target = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        EnginePackLayout.EnsureInside(root, target);
        return target;
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathFullyQualified(relativePath) ||
            relativePath.StartsWith(@"\\", StringComparison.Ordinal) || relativePath.Contains(':'))
            throw new InvalidDataException("Недопустимый относительный путь.");

        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new InvalidDataException("Недопустимый относительный путь.");
        foreach (var segment in segments)
        {
            var stem = segment.Split('.')[0];
            if (segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || DeviceNames.Contains(stem))
                throw new InvalidDataException("Путь содержит недопустимый компонент.");
        }
        return string.Join('/', segments);
    }

    private PackageFileEntry CreateEntry(PackContext context, string path)
    {
        var relative = NormalizeRelativePath(Path.GetRelativePath(context.ContentRoot, path));
        var info = new FileInfo(path);
        return new PackageFileEntry
        {
            PackId = context.Manifest.Id,
            RelativePath = relative,
            FileName = info.Name,
            DirectoryName = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? string.Empty,
            SizeBytes = info.Length,
            ModifiedAt = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            EditKind = GetEditKind(path),
            IsOverridden = File.Exists(GetOverridePath(context.Manifest.Provider, relative))
        };
    }

    private async Task<PackageFileContent> ReadCoreAsync(
        PackContext context,
        string target,
        CancellationToken cancellationToken)
    {
        var entry = CreateEntry(context, target);
        var bytes = await File.ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
        string? text = null;
        string? encodingName = null;
        if (entry.EditKind == PackageFileEditKind.Text)
        {
            if (bytes.LongLength > MaxTextBytes) throw new InvalidDataException("Текстовый файл превышает лимит 4 МБ.");
            var decoded = DecodeText(bytes);
            text = decoded.Text;
            encodingName = decoded.Name;
        }
        return new PackageFileContent
        {
            Entry = entry,
            Text = text,
            EncodingName = encodingName,
            Sha256 = ComputeSha256(bytes)
        };
    }

    private async Task SaveOverrideAndActiveAsync(
        PackContext context,
        string target,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var relative = NormalizeRelativePath(Path.GetRelativePath(context.ContentRoot, target));
        await EnsureBackupAsync(context, target, cancellationToken).ConfigureAwait(false);
        var overridePath = GetOverridePath(context.Manifest.Provider, relative);
        byte[]? previousOverride = File.Exists(overridePath)
            ? await File.ReadAllBytesAsync(overridePath, cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            await AtomicWriteAsync(overridePath, content, cancellationToken).ConfigureAwait(false);
            await AtomicWriteAsync(target, content, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (previousOverride is null)
            {
                try { File.Delete(overridePath); } catch { }
            }
            else
            {
                try { await AtomicWriteAsync(overridePath, previousOverride, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            throw;
        }
    }

    private async Task EnsureBackupAsync(PackContext context, string target, CancellationToken cancellationToken)
    {
        var relative = NormalizeRelativePath(Path.GetRelativePath(context.ContentRoot, target));
        var backup = GetBackupPath(context.Manifest, relative);
        if (File.Exists(backup)) return;
        await AtomicCopyAsync(target, backup, cancellationToken).ConfigureAwait(false);
    }

    private string GetOverrideRoot(PackageProviderKind provider) =>
        Path.Combine(paths.PackageOverridesRoot, SafeSegment(provider.ToString()));

    private string GetOverridePath(PackageProviderKind provider, string relativePath) =>
        ResolvePath(GetOverrideRoot(provider), relativePath);

    private string GetBackupPath(EnginePackManifest manifest, string relativePath) =>
        ResolvePath(Path.Combine(paths.PackageBackupsRoot, SafeSegment(manifest.Provider.ToString()), SafeSegment(manifest.Version)), relativePath);

    private static PackageFileEditKind GetEditKind(string path)
    {
        var extension = Path.GetExtension(path);
        if (ProtectedExtensions.Contains(extension)) return PackageFileEditKind.Protected;
        if (extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)) return PackageFileEditKind.BinaryPayload;
        return TextExtensions.Contains(extension) ? PackageFileEditKind.Text : PackageFileEditKind.Protected;
    }

    private static void EnsureEditable(string path, PackageFileEditKind expected)
    {
        if (GetEditKind(path) != expected)
            throw new InvalidOperationException("Этот файл нельзя редактировать как текст.");
    }

    private static void EnsureExpectedHash(byte[] content, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256) ||
            !ComputeSha256(content).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Файл уже изменился. Обновите содержимое перед сохранением.");
    }

    private static (string Text, Encoding Encoding, bool IncludePreamble, string Name) DecodeText(byte[] bytes)
    {
        try
        {
            if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
                return (new UTF8Encoding(false, true).GetString(bytes.AsSpan(Encoding.UTF8.Preamble.Length)),
                    new UTF8Encoding(false, true), true, "UTF-8 BOM");
            if (bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble))
                return (Encoding.Unicode.GetString(bytes.AsSpan(Encoding.Unicode.Preamble.Length)),
                    new UnicodeEncoding(false, false, true), true, "UTF-16 LE");
            if (bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble))
                return (Encoding.BigEndianUnicode.GetString(bytes.AsSpan(Encoding.BigEndianUnicode.Preamble.Length)),
                    new UnicodeEncoding(true, false, true), true, "UTF-16 BE");
            return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false, true), false, "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            var cp1251 = Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return (cp1251.GetString(bytes), cp1251, false, "Windows-1251");
        }
    }

    private static byte[] EncodeText(string text, Encoding encoding, bool includePreamble)
    {
        var body = encoding.GetBytes(text);
        if (!includePreamble) return body;
        var preamble = encoding.CodePage switch
        {
            65001 => Encoding.UTF8.Preamble,
            1200 => Encoding.Unicode.Preamble,
            1201 => Encoding.BigEndianUnicode.Preamble,
            _ => []
        };
        return [.. preamble, .. body];
    }

    private static async Task AtomicCopyAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllBytesAsync(source, cancellationToken).ConfigureAwait(false);
        await AtomicWriteAsync(destination, content, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AtomicWriteAsync(string destination, byte[] content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(
                             temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    private static string ComputeSha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string SafeSegment(string value)
    {
        var safe = new string(value.Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c is not '/' and not '\\').ToArray());
        return safe.Length == 0 ? "unknown" : safe;
    }

    private static void EnsureNoReparsePoints(string root, string path)
    {
        EnginePackLayout.EnsureInside(root, path);
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var current = Path.GetFullPath(path);
        while (true)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse point внутри пакета запрещён.");
            if (current.Equals(rootFull, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(current)
                      ?? throw new InvalidDataException("Не удалось проверить путь пакета.");
        }
    }

    private static void DeleteEmptyParents(string? directory, string stopAt)
    {
        var stop = Path.GetFullPath(stopAt).TrimEnd(Path.DirectorySeparatorChar);
        while (!string.IsNullOrWhiteSpace(directory) &&
               EnginePackLayout.IsInside(stop, directory) &&
               !directory.Equals(stop, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any()) break;
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private sealed record PackContext(
        EnginePackManifest Manifest,
        string PackageRoot,
        string ContentRoot);
}
