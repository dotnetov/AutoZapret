using AutoZapret.Core;

namespace AutoZapret.Infrastructure;

public static class EnginePackLayout
{
    public static string ResolveContentRoot(EnginePackManifest manifest)
    {
        var packageRoot = Path.GetFullPath(manifest.PackageRoot);
        var executable = Path.GetFullPath(Path.Combine(packageRoot, manifest.ExecutableRelativePath));
        EnsureInside(packageRoot, executable);
        return ResolveContentRoot(packageRoot, executable, manifest.Engine);
    }

    public static bool IsInside(string root, string path)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureInside(string root, string path)
    {
        if (!IsInside(root, path))
            throw new InvalidDataException("Путь выходит за пределы управляемого пакета.");
    }

    private static string ResolveContentRoot(string packageRoot, string executable, EngineKind engine)
    {
        var boundary = Path.GetFullPath(packageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = new DirectoryInfo(Path.GetDirectoryName(executable)!);
        while (current is not null && IsInside(boundary, current.FullName))
        {
            var isContentRoot = engine == EngineKind.Zapret2
                ? Directory.Exists(Path.Combine(current.FullName, "lua")) &&
                  (Directory.Exists(Path.Combine(current.FullName, "files")) || Directory.Exists(Path.Combine(current.FullName, "lists")))
                : Directory.Exists(Path.Combine(current.FullName, "bin")) &&
                  Directory.Exists(Path.Combine(current.FullName, "lists"));
            if (isContentRoot) return current.FullName;
            if (current.FullName.Equals(boundary, StringComparison.OrdinalIgnoreCase)) break;
            current = current.Parent;
        }
        return boundary;
    }
}
