using System.Globalization;
using System.Text.RegularExpressions;
using LiveNBT.Protocol;

namespace LiveNBT.App.GameData;

/// <summary>
/// Small helpers for reading typed values out of a fetched NBT tree and for building the nodes the
/// settings pages send back. Everything is invariant-culture; missing or malformed values read as null.
/// </summary>
public static partial class NbtValues
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"([^.\[\]]+)|\[(\d+)\]")]
    private static partial Regex Segment();

    /// <summary>Walks a dotted path with [index] segments ("abilities.mayfly", "Pos[1]").</summary>
    public static NbtNode? At(NbtNode? root, string path)
    {
        NbtNode? node = root;
        if (path.Length == 0) return node;
        foreach (Match m in Segment().Matches(path))
        {
            if (node is null) return null;
            if (m.Groups[2].Success)
            {
                int i = int.Parse(m.Groups[2].Value, Inv);
                if (node.Items is not { } items || i >= items.Count) return null;
                node = items[i];
            }
            else
            {
                node = node.Child(m.Groups[1].Value);
            }
        }
        return node;
    }

    public static double? Num(NbtNode? n) =>
        n?.Scalar is { } s && double.TryParse(s, NumberStyles.Float, Inv, out double d) && double.IsFinite(d) ? d : null;

    public static double? Num(NbtNode? root, string path) => Num(At(root, path));

    public static long? Long(NbtNode? n) =>
        n?.Scalar is { } s && long.TryParse(s, NumberStyles.Integer, Inv, out long l) ? l
        : Num(n) is { } d ? (long)Math.Floor(d) : null;

    public static long? Long(NbtNode? root, string path) => Long(At(root, path));

    public static int? Int(NbtNode? root, string path) => Long(At(root, path)) is { } l ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : null;

    public static bool? Bool(NbtNode? root, string path) => Long(At(root, path)) is { } l ? l != 0 : null;

    public static string? Str(NbtNode? root, string path) => At(root, path) is { Type: NbtType.String } n ? n.Scalar : null;

    // ---- node builders ----
    public static NbtNode Byte(bool b) => new(NbtType.Byte) { Scalar = b ? "1" : "0" };
    public static NbtNode Byte(int v) => new(NbtType.Byte) { Scalar = Math.Clamp(v, sbyte.MinValue, sbyte.MaxValue).ToString(Inv) };
    public static NbtNode Short(int v) => new(NbtType.Short) { Scalar = Math.Clamp(v, short.MinValue, short.MaxValue).ToString(Inv) };
    public static NbtNode Int(long v) => new(NbtType.Int) { Scalar = Math.Clamp(v, int.MinValue, int.MaxValue).ToString(Inv) };
    public static NbtNode LongNode(long v) => new(NbtType.Long) { Scalar = v.ToString(Inv) };
    public static NbtNode Float(double v) => new(NbtType.Float) { Scalar = FormatFloat(v) };
    public static NbtNode Double(double v) => new(NbtType.Double) { Scalar = v.ToString("R", Inv) };
    public static NbtNode String(string s) => new(NbtType.String) { Scalar = s };
    public static NbtNode List(IEnumerable<NbtNode> items) => new(NbtType.List) { Items = items.ToList() };
    public static NbtNode Compound(params (string Key, NbtNode Value)[] kv) =>
        new(NbtType.Compound) { Children = kv.Select(p => new KeyValuePair<string, NbtNode>(p.Key, p.Value)).ToList() };

    /// <summary>A node of the same numeric type as <paramref name="like"/> (falls back to <paramref name="fallback"/>).</summary>
    public static NbtNode NumberLike(NbtNode? like, double value, NbtType fallback)
    {
        NbtType t = like is { } l && l.Type is NbtType.Byte or NbtType.Short or NbtType.Int or NbtType.Long or NbtType.Float or NbtType.Double
            ? l.Type : fallback;
        return t switch
        {
            NbtType.Byte => Byte((int)Math.Round(value)),
            NbtType.Short => Short((int)Math.Round(value)),
            NbtType.Int => Int((long)Math.Round(value)),
            NbtType.Long => LongNode((long)Math.Round(value)),
            NbtType.Float => Float(value),
            _ => Double(value),
        };
    }

    /// <summary>Shortest text that round-trips as a 32-bit float ("0.05", not "0.0500000007").</summary>
    public static string FormatFloat(double v) => ((float)v).ToString(Inv);
}
