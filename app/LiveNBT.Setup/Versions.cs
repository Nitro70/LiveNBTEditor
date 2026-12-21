using System.Text.RegularExpressions;

namespace LiveNBT.Setup;

/// <summary>Minecraft version ids: equality ignores a trailing ".0", ordering is numeric.</summary>
public sealed class MinecraftVersionComparer : IComparer<string?>
{
    public static MinecraftVersionComparer Instance { get; } = new();

    private static readonly Regex Release = new(@"^(\d+)\.(\d+)(?:\.(\d+))?$", RegexOptions.CultureInvariant);

    /// <summary>"26.3.0" becomes "26.3"; other ids (snapshots, rc) are returned trimmed.</summary>
    public static string Normalize(string id)
    {
        id = id.Trim();
        Match m = Release.Match(id);
        if (!m.Success) return id;
        return m.Groups[3].Success && m.Groups[3].Value != "0" ? $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}"
                                                                : $"{m.Groups[1].Value}.{m.Groups[2].Value}";
    }

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a plain release id like 26.4.1 (not a snapshot, rc or pre-release).</summary>
    public static bool IsRelease(string id) => Release.IsMatch(id.Trim());

    public int Compare(string? x, string? y)
    {
        if (x is null || y is null) return x is null ? (y is null ? 0 : -1) : 1;
        int[] a = Numbers(x), b = Numbers(y);
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            int ai = i < a.Length ? a[i] : 0, bi = i < b.Length ? b[i] : 0;
            if (ai != bi) return ai.CompareTo(bi);
        }
        // same numbers: a release sorts after its own snapshots/rc ("26.4" > "26.4-rc-1")
        bool ra = IsRelease(x), rb = IsRelease(y);
        if (ra != rb) return ra ? 1 : -1;
        return string.CompareOrdinal(x, y);
    }

    private static int[] Numbers(string v)
    {
        Match m = Regex.Match(v, @"^(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return [];
        return m.Groups.Cast<Group>().Skip(1).Where(g => g.Success).Select(g => int.Parse(g.Value)).ToArray();
    }
}

/// <summary>A release tag like <c>v0.6.0</c> or <c>v1.2.3-beta.1</c>.</summary>
public readonly record struct ReleaseVersion(int Major, int Minor, int Patch, string? Suffix) : IComparable<ReleaseVersion>
{
    private static readonly Regex Pattern = new(@"^v?(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.\-]+))?", RegexOptions.CultureInvariant);

    public static ReleaseVersion? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        Match m = Pattern.Match(text.Trim());
        if (!m.Success) return null;
        return new ReleaseVersion(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0, m.Groups[4].Success ? m.Groups[4].Value : null);
    }

    public int CompareTo(ReleaseVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        if (Suffix == other.Suffix) return 0;
        if (Suffix is null) return 1;          // 1.0.0 > 1.0.0-beta
        if (other.Suffix is null) return -1;
        return string.CompareOrdinal(Suffix, other.Suffix);
    }

    public static bool operator >(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) < 0;
    public static bool operator >=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) >= 0;
    public static bool operator <=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) <= 0;

    public override string ToString() => $"v{Major}.{Minor}.{Patch}" + (Suffix is null ? "" : "-" + Suffix);
}
