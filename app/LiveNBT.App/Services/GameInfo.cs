using System.Reflection;
using System.Text.Json;

namespace LiveNBT.App.Services;

/// <summary>
/// What the agent says about itself in its pre-auth <c>hello</c>. Every field is optional: older
/// agents send only <c>protocol</c> and <c>authRequired</c>, so callers feature-detect on null.
/// </summary>
public sealed record HelloInfo(int? Protocol, string? Agent, string? Minecraft, string? Side, string? Session)
{
    public static HelloInfo Parse(string? frame)
    {
        if (string.IsNullOrEmpty(frame)) return new HelloInfo(null, null, null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(frame);
            JsonElement e = doc.RootElement;
            return new HelloInfo(
                e.TryGetProperty("protocol", out var p) && p.TryGetInt32(out int pv) ? pv : null,
                GameInfo.Str(e, "agent"), GameInfo.Str(e, "minecraft"), GameInfo.Str(e, "side"), GameInfo.Str(e, "session"));
        }
        catch (JsonException) { return new HelloInfo(null, null, null, null, null); }
    }
}

/// <summary>The <c>info</c> reply (newer agents, auth required): which world is open and who is on.</summary>
public sealed record GameInfo(string? World, string? Session, string? Agent, string? Minecraft, string? Side,
    int? Players, int? MaxPlayers, bool? Paused)
{
    /// <summary>Reads the reply's <c>value</c> object, or the top-level fields when an agent puts them there.</summary>
    public static GameInfo? Parse(string? rawValue, string? frame)
    {
        foreach (string? json in new[] { rawValue, frame })
        {
            if (string.IsNullOrEmpty(json)) continue;
            try
            {
                using var doc = JsonDocument.Parse(json);
                JsonElement e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (!e.TryGetProperty("world", out _) && !e.TryGetProperty("session", out _)) continue;
                return new GameInfo(Str(e, "world"), Str(e, "session"), Str(e, "agent"), Str(e, "minecraft"), Str(e, "side"),
                    Int(e, "players"), Int(e, "maxPlayers"),
                    e.TryGetProperty("paused", out var pa) && pa.ValueKind is JsonValueKind.True or JsonValueKind.False ? pa.GetBoolean() : null);
            }
            catch (JsonException) { }
        }
        return null;
    }

    internal static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;
}

/// <summary>Versions of this app and the game build it was made for.</summary>
public static class AppInfo
{
    /// <summary>The Minecraft Java version this release of LiveNBT is built and tested against.</summary>
    public const string BuiltForMinecraft = "26.4.1";

    public static string Version
    {
        get
        {
            var asm = typeof(AppInfo).Assembly;
            string v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                       ?? asm.GetName().Version?.ToString() ?? "";
            int plus = v.IndexOf('+');
            return plus > 0 ? v[..plus] : v;
        }
    }

    /// <summary>True when the game reports a version and it is not the one this app was built for.</summary>
    public static bool IsDifferentMinecraft(string? minecraft) =>
        minecraft is { Length: > 0 } && !LiveNBT.Setup.MinecraftVersionComparer.Same(minecraft, BuiltForMinecraft);
}
