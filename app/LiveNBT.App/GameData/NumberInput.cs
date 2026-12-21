using System.Globalization;

namespace LiveNBT.App.GameData;

/// <summary>
/// Parses what a person types into a number box, with friendly messages instead of exceptions.
/// Accepts thousands separators and underscores ("24,000", "1_000"), surrounding spaces and a
/// leading plus sign. Always invariant culture: a dot is the decimal point.
/// </summary>
public static class NumberInput
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string Clean(string? text) =>
        (text ?? "").Trim().Replace(",", "").Replace("_", "").Replace(" ", "").TrimStart('+');

    public static bool TryWhole(string? text, long min, long max, out long value, out string error)
    {
        value = 0;
        string s = Clean(text);
        if (s.Length == 0) { error = "Enter a number"; return false; }
        if (!long.TryParse(s, NumberStyles.AllowLeadingSign, Inv, out value))
        {
            error = double.TryParse(s, NumberStyles.Float, Inv, out _) ? "Use a whole number" : "That is not a number";
            return false;
        }
        if (value < min) { error = $"Must be at least {Format(min)}"; return false; }
        if (value > max) { error = $"Must be at most {Format(max)}"; return false; }
        error = "";
        return true;
    }

    public static bool TryDecimal(string? text, double min, double max, out double value, out string error)
    {
        value = 0;
        string s = Clean(text);
        if (s.Length == 0) { error = "Enter a number"; return false; }
        if (!double.TryParse(s, NumberStyles.Float, Inv, out value) || !double.IsFinite(value))
        {
            error = "That is not a number";
            return false;
        }
        if (value < min) { error = $"Must be at least {Format(min)}"; return false; }
        if (value > max) { error = $"Must be at most {Format(max)}"; return false; }
        error = "";
        return true;
    }

    /// <summary>Plain invariant text, at most <paramref name="decimals"/> decimals, no trailing zeros.</summary>
    public static string Format(double v, int decimals = 3)
    {
        if (Math.Abs(v) >= 1e15) return v.ToString("0", Inv);
        return Math.Round(v, decimals).ToString("0." + new string('#', Math.Max(1, decimals)), Inv);
    }

    /// <summary>Grouped for display only ("24,000"). Never fed back into parsing as-is (Clean strips it anyway).</summary>
    public static string Grouped(double v) => Math.Round(v).ToString("#,0", Inv);
}
