using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AutoZapret.App;

internal sealed record AppRelease(Version Version, Uri Url, long Size, string Sha256);

internal sealed class ApplicationUpdater(HttpClient client, string directory, Version installed)
{
    private const string Repository = "dotnetov/AutoZapret";
    private const string Asset = "AutoZapret-x64.msi";
    private const long MaximumSize = 512L * 1024 * 1024;
    private string Manifest => Path.Combine(directory, "release.json");
    internal string Installer => Path.Combine(directory, Asset);
    private string Partial => Installer + ".part";

    private bool Valid(AppRelease release) =>
        release.Version is { Build: >= 0, Revision: -1 } && release.Version > installed &&
        release.Size is > 0 and <= MaximumSize &&
        release.Sha256 is { Length: 64 } && release.Sha256.All(char.IsAsciiHexDigit) &&
        release.Url is { IsAbsoluteUri: true, Scheme: "https", Host: "github.com", IsDefaultPort: true } &&
        release.Url.UserInfo.Length == 0 && release.Url.Query.Length == 0 && release.Url.Fragment.Length == 0 &&
        release.Url.AbsolutePath.StartsWith($"/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase) &&
        release.Url.Segments.Length == 7 &&
        release.Url.Segments[^1].Equals(Asset, StringComparison.OrdinalIgnoreCase) &&
        Version.TryParse(release.Url.Segments[^2].TrimEnd('/').TrimStart('v','V'), out var tag) && tag == release.Version;

    internal bool IsMatchingInstaller(AppRelease release)
    {
        dynamic installer = Activator.CreateInstance(Type.GetTypeFromProgID("WindowsInstaller.Installer", true)!)!;
        dynamic db = installer.OpenDatabase(Installer, 0);
        try
        {
            string Property(string key)
            {
                dynamic view = db.OpenView($"SELECT Value FROM Property WHERE Property = '{key}'");
                try
                {
                    view.Execute();
                    dynamic record = view.Fetch();
                    return record.StringData[1];
                }
                finally
                {
                    view.Close();
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(view);
                }
            }
            return Property("ProductName") == "AutoZapret" &&
                Property("UpgradeCode").Equals("{54F9D3E2-9A4D-49C7-9CF5-14C9DBF479D3}", StringComparison.OrdinalIgnoreCase) &&
                Version.TryParse(Property("ProductVersion"), out var version) && version == release.Version;
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(db);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(installer);
        }
    }

    internal async Task<string[]> ChangelogAsync(CancellationToken token)
    {
        foreach (var tag in new[] { $"v{installed}", installed.ToString() })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/tags/{tag}");
            request.Headers.UserAgent.ParseAdd($"AutoZapret/{installed}");
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.GetProperty("tag_name").GetString() != tag || root.GetProperty("draft").GetBoolean() ||
                root.GetProperty("prerelease").GetBoolean() || root.GetProperty("body").ValueKind != JsonValueKind.String)
                return [];
            return ParseChangelog(root.GetProperty("body").GetString()!);
        }
        return [];
    }

    internal static string[] ParseChangelog(string body)
    {
        var lines = body.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var heading = Array.FindIndex(lines, line => line.StartsWith('#') &&
            line.TrimStart('#', ' ').Equals("Changelog", StringComparison.OrdinalIgnoreCase));
        var depth = heading < 0 ? 0 : lines[heading].Length - lines[heading].TrimStart('#').Length;
        var items = new List<string>();
        foreach (var line in lines.Skip(heading + 1))
        {
            if (line.StartsWith('#'))
            {
                if (line.Length - line.TrimStart('#').Length <= depth) break;
                continue;
            }
            var text = line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("+ ") ? line[2..] : line;
            text = text.Replace("**", "").Replace("`", "").Trim();
            if (text.Length > 0) items.Add(text);
        }
        return items.ToArray();
    }

    internal async Task<AppRelease?> LatestAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"AutoZapret/{installed}");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString();
        if (!Version.TryParse(tag?.TrimStart('v','V'), out var version) || version.Build < 0 || version <= installed)
            return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (!Asset.Equals(asset.GetProperty("name").GetString(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!asset.TryGetProperty("digest", out var digest) || digest.GetString() is not string hash ||
                !hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("В релизе отсутствует SHA-256.");
            var release = new AppRelease(version, new Uri(asset.GetProperty("browser_download_url").GetString()!),
                asset.GetProperty("size").GetInt64(), hash[7..]);
            if (!Valid(release)) throw new InvalidDataException("Некорректные данные установщика.");
            return release;
        }
        throw new InvalidDataException("В релизе нет AutoZapret-x64.msi.");
    }

    internal async Task<AppRelease?> CachedAsync(CancellationToken token)
    {
        if (!File.Exists(Manifest)) return null;
        try
        {
            var json = await File.ReadAllTextAsync(Manifest, token).ConfigureAwait(false);
            if (JsonSerializer.Deserialize<AppRelease>(json) is { } cached && Valid(cached)) return cached;
        }
        catch (JsonException) { }
        File.Delete(Manifest);
        File.Delete(Partial);
        File.Delete(Installer);
        return null;
    }

    internal async Task<bool> VerifyAsync(AppRelease release, string path, CancellationToken token)
    {
        if (!Valid(release) || !File.Exists(path)) return false;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (file.Length != release.Size) return false;
        var hash = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task DownloadAsync(AppRelease release, IProgress<int> progress, CancellationToken token)
    {
        if (!Valid(release)) throw new InvalidDataException("Некорректный релиз.");
        Directory.CreateDirectory(directory);
        if (await CachedAsync(token).ConfigureAwait(false) != release)
        {
            File.Delete(Partial);
            await File.WriteAllTextAsync(Manifest + ".tmp", JsonSerializer.Serialize(release), token).ConfigureAwait(false);
            File.Move(Manifest + ".tmp", Manifest, true);
        }
        if (await VerifyAsync(release, Installer, token).ConfigureAwait(false)) return;
        var length = File.Exists(Partial) ? new FileInfo(Partial).Length : 0;
        if (length > release.Size) length = 0;
        if (length < release.Size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.Url);
            request.Headers.UserAgent.ParseAdd($"AutoZapret/{installed}");
            if (length > 0) request.Headers.Range = new RangeHeaderValue(length, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) File.Delete(Partial);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode == HttpStatusCode.OK) length = 0;
            else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != length)
                throw new InvalidDataException("Некорректный диапазон загрузки.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = new FileStream(Partial, length == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            var previous = -1;
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length > release.Size) throw new InvalidDataException("Превышен размер обновления.");
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                var percent = Math.Min(99, (int)(length * 100 / release.Size));
                if (percent != previous) progress.Report(percent);
                previous = percent;
            }
        }
        if (length < release.Size) throw new IOException("Загрузка прервана.");
        if (!await VerifyAsync(release, Partial, token).ConfigureAwait(false))
        {
            File.Delete(Partial);
            throw new InvalidDataException("SHA-256 установщика не совпадает.");
        }
        File.Move(Partial, Installer, true);
        progress.Report(100);
    }
}
