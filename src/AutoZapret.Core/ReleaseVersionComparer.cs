using System.Text.RegularExpressions;

namespace AutoZapret.Core;

public sealed partial class ReleaseVersionComparer : IComparer<string>
{
    public static ReleaseVersionComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        var left = Parse(x);
        var right = Parse(y);
        var count = Math.Max(left.Numbers.Length, right.Numbers.Length);
        for (var i = 0; i < count; i++)
        {
            var a = i < left.Numbers.Length ? left.Numbers[i] : 0;
            var b = i < right.Numbers.Length ? right.Numbers[i] : 0;
            var comparison = a.CompareTo(b);
            if (comparison != 0) return comparison;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left.Suffix, right.Suffix);
    }

    private static (int[] Numbers, string Suffix) Parse(string value)
    {
        var match = VersionPattern().Match(value.Trim().TrimStart('v', 'V'));
        if (!match.Success) return ([], value);
        var numbers = match.Groups[1].Value.Split('.').Select(static p => int.TryParse(p, out var n) ? n : 0).ToArray();
        return (numbers, match.Groups[2].Value);
    }

    [GeneratedRegex(@"^(\d+(?:\.\d+)*)(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
