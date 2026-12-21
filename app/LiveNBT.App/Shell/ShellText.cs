using System.Globalization;
using System.IO;
using System.Text.Json;

namespace LiveNBT.App.Shell;

/// <summary>Friendly labels for root ids (<c>player:Steve</c>, <c>world:minecraft:overworld</c>, <c>inventory:Steve</c>).</summary>
public static class RootNames
{
    public const string PersonGlyph = "\uE77B";
    public const string WorldGlyph = "\uE909";
    public const string InventoryGlyph = "\uE7B8";
    public const string OtherGlyph = "\uE8A5";

    /// <summary>"Steve", "Overworld", "The Nether", "Steve's inventory"; unknown shapes come back unchanged.</summary>
    public static string Label(string? root)
    {
        if (string.IsNullOrEmpty(root)) return "";
        if (root.StartsWith("player:", StringComparison.Ordinal)) return root["player:".Length..];
        if (root.StartsWith("inventory:", StringComparison.Ordinal)) return root["inventory:".Length..] + "'s inventory";
        if (root.StartsWith("world:", StringComparison.Ordinal)) return DimensionLabel(root["world:".Length..]);
        return root;
    }

    /// <summary>"Player", "World", "Inventory" or "" for an unknown root.</summary>
    public static string Kind(string? root) => root switch
    {
        null => "",
        _ when root.StartsWith("player:", StringComparison.Ordinal) => "Player",
        _ when root.StartsWith("world:", StringComparison.Ordinal) => "World",
        _ when root.StartsWith("inventory:", StringComparison.Ordinal) => "Inventory",
        _ => "",
    };

    public static string Glyph(string? root) => Kind(root) switch
    {
        "Player" => PersonGlyph,
        "World" => WorldGlyph,
        "Inventory" => InventoryGlyph,
        _ => OtherGlyph,
    };

    /// <summary>minecraft:the_nether becomes "The Nether"; a modded dimension keeps its namespace in brackets.</summary>
    public static string DimensionLabel(string id)
    {
        int colon = id.IndexOf(':');
        string ns = colon > 0 ? id[..colon] : "minecraft";
        string path = colon > 0 ? id[(colon + 1)..] : id;
        string words = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(path.Replace('_', ' ').Replace('/', ' '));
        return ns == "minecraft" ? words : $"{words} ({ns})";
    }
}

/// <summary>Short human strings for the status bar and cards.</summary>
public static class Humanize
{
    /// <summary>"just now", "5 s ago", "3 min ago", "2 h ago".</summary>
    public static string Ago(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.FromSeconds(2)) return "just now";
        if (elapsed < TimeSpan.FromMinutes(1)) return $"{(int)elapsed.TotalSeconds} s ago";
        if (elapsed < TimeSpan.FromHours(1)) return $"{(int)elapsed.TotalMinutes} min ago";
        return $"{(int)elapsed.TotalHours} h ago";
    }

    public static string Players(int count) => count switch
    {
        0 => "no players online",
        1 => "1 player online",
        _ => $"{count} players online",
    };
}

/// <summary>Reads the LiveNBT agent config the local game writes (.minecraft/config/livenbt.json).</summary>
public static class LocalGameConfig
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "config", "livenbt.json");

    /// <summary>True with a port and token when the file exists and has a token; otherwise a readable message.</summary>
    public static bool TryRead(string file, out int port, out string token, out string message)
    {
        port = 25599;
        token = "";
        try
        {
            if (!File.Exists(file))
            {
                message = "No livenbt.json found. Launch Minecraft (with the LiveNBT agent) once, then try again.";
                return false;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            string? t = doc.RootElement.TryGetProperty("token", out var tv) && tv.ValueKind == JsonValueKind.String ? tv.GetString() : null;
            if (doc.RootElement.TryGetProperty("port", out var po) && po.TryGetInt32(out int pv)) port = pv;
            if (string.IsNullOrWhiteSpace(t))
            {
                message = "livenbt.json exists but has no token. Start the game once so it can generate one.";
                return false;
            }
            token = t;
            message = "Found it: host, port and token filled in from this PC's game config.";
            return true;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            message = "Couldn't read the game config: " + e.Message;
            return false;
        }
    }
}
