using System.Text.RegularExpressions;

namespace LiveNBT.App.Mods;

public enum VersionFit { Match, Mismatch, Unknown }

/// <summary>
/// Compares the Minecraft version a mod declares with the version that is running.
/// Accepts the shapes people actually write: "26.4.1", "26.4.x", "26.4.*", "*", "&gt;=26.4",
/// "&gt;=26.3 &lt;26.5" (space means AND), "26.4.1, 26.4.2" or "a || b" (OR), "~26.4" (same minor).
/// </summary>
public static class VersionMatch
{
    public static VersionFit Check(string? declared, string? running)
    {
        if (string.IsNullOrWhiteSpace(declared) || string.IsNullOrWhiteSpace(running)) return VersionFit.Unknown;
        // OR separators: "||" or a comma that is not inside a [a,b) range
        string[] alternatives = Regex.Split(declared.Trim(), @"\s*(?:\|\||,(?![^\[\(]*[\]\)]))\s*");
        bool anyParsed = false;
        foreach (string alt in alternatives)
        {
            if (alt.Length == 0) continue;
            bool? ok = MatchAll(alt, running.Trim());
            if (ok is null) continue;
            anyParsed = true;
            if (ok.Value) return VersionFit.Match;
        }
        return anyParsed ? VersionFit.Mismatch : VersionFit.Unknown;
    }

    /// <summary>Short text for a card: "Made for 26.4.1 (matches)" and so on.</summary>
    public static string Describe(string? declared, string? running)
    {
        if (string.IsNullOrWhiteSpace(declared)) return "Minecraft version not declared";
        if (string.IsNullOrWhiteSpace(running)) return $"Made for {declared}";
        return Check(declared, running) switch
        {
            VersionFit.Match => $"Made for {declared}, matches {running}",
            VersionFit.Mismatch => $"Made for {declared}, the game is {running}",
            _ => $"Made for {declared}",
        };
    }

    private static bool? MatchAll(string spec, string running)
    {
        string[] parts = spec.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool parsed = false;
        foreach (string p in parts)
        {
            bool? ok = MatchOne(p, running);
            if (ok is null) continue;
            parsed = true;
            if (!ok.Value) return false;
        }
        return parsed ? true : null;
    }

    private static bool? MatchOne(string p, string running)
    {
        if (p is "*" or "x" or "any") return true;
        // Forge style ranges: [26.4,26.5) or [26.4.1]
        Match range = Regex.Match(p, @"^([\[\(])\s*([^,\]\)]*)\s*(?:,\s*([^\]\)]*))?\s*([\]\)])$");
        if (range.Success)
        {
            string lo = range.Groups[2].Value, hi = range.Groups[3].Success ? range.Groups[3].Value : lo;
            if (!range.Groups[3].Success) return Compare(running, lo) == 0;
            bool loOk = lo.Length == 0 || (range.Groups[1].Value == "[" ? Compare(running, lo) >= 0 : Compare(running, lo) > 0);
            bool hiOk = hi.Length == 0 || (range.Groups[4].Value == "]" ? Compare(running, hi) <= 0 : Compare(running, hi) < 0);
            return loOk && hiOk;
        }
        Match op = Regex.Match(p, @"^(>=|<=|>|<|=|~|\^)?v?(\d+(?:\.(?:\d+|x|\*))*)(-[\w.]+)?$", RegexOptions.IgnoreCase);
        if (!op.Success) return null;
        string ver = op.Groups[2].Value;
        string o = op.Groups[1].Value;
        if (ver.Contains('x', StringComparison.OrdinalIgnoreCase) || ver.Contains('*'))
        {
            string prefix = Regex.Replace(ver, @"\.(x|\*)$", "", RegexOptions.IgnoreCase);
            prefix = Regex.Replace(prefix, @"\.(x|\*).*$", "", RegexOptions.IgnoreCase);
            return running == prefix || running.StartsWith(prefix + ".", StringComparison.Ordinal);
        }
        int c = Compare(running, ver);
        return o switch
        {
            ">=" => c >= 0,
            "<=" => c <= 0,
            ">" => c > 0,
            "<" => c < 0,
            "~" => SameMinor(running, ver) && c >= 0,
            "^" => SameMajor(running, ver) && c >= 0,
            _ => c == 0,
        };
    }

    private static int[] Parts(string v) =>
        Regex.Matches(v, @"\d+").Select(m => int.TryParse(m.Value, out int n) ? n : 0).ToArray();

    public static int Compare(string a, string b)
    {
        // "26.4.1-pre2" and similar: compare the numeric core only
        int[] x = Parts(a.Split('-')[0]), y = Parts(b.Split('-')[0]);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int xi = i < x.Length ? x[i] : 0, yi = i < y.Length ? y[i] : 0;
            if (xi != yi) return xi.CompareTo(yi);
        }
        return 0;
    }

    private static bool SameMinor(string a, string b)
    {
        int[] x = Parts(a), y = Parts(b);
        return x.Length >= 2 && y.Length >= 2 && x[0] == y[0] && x[1] == y[1];
    }

    private static bool SameMajor(string a, string b)
    {
        int[] x = Parts(a), y = Parts(b);
        return x.Length >= 1 && y.Length >= 1 && x[0] == y[0];
    }
}
