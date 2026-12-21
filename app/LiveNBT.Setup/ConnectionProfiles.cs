using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveNBT.Setup;

/// <summary>One saved connection in the desktop app's <c>profiles.json</c> (Name, Host, Port, Token).</summary>
public sealed record ConnectionEntry(string Name, string Host, int Port, string Token);

public enum ConnectionAction
{
    /// <summary>A profile with this host, port and token already exists; nothing to write.</summary>
    Unchanged,
    /// <summary>A new profile is added; existing ones are never modified.</summary>
    Added,
}

/// <summary>What saving a connection would do, and the name the profile ends up with.</summary>
public sealed record ConnectionPlan(ConnectionAction Action, string Name, string? KeptName = null)
{
    /// <summary>One plain-words line for an install report.</summary>
    public string Describe() => Action switch
    {
        ConnectionAction.Unchanged => $"the app's connection profile \"{Name}\" already has this token",
        _ when KeptName is not null => $"kept your app profile \"{KeptName}\" as it is (it uses another token or port); added \"{Name}\" for this game",
        _ => $"added the app connection profile \"{Name}\"",
    };
}

/// <summary>
/// Adds the installer's connection to the app's profile list without ever overwriting an existing
/// profile's token: a local dedicated server profile, or one the user made by hand, keeps working.
/// </summary>
public static class ConnectionProfiles
{
    public static bool SameHost(string a, string b)
    {
        static string N(string h) => h.Trim().ToLowerInvariant() is "localhost" or "::1" or "127.0.0.1" ? "127.0.0.1" : h.Trim().ToLowerInvariant();
        return N(a) == N(b);
    }

    public static ConnectionPlan Plan(IReadOnlyList<ConnectionEntry> existing, string wantedName, string host, int port, string token)
    {
        if (existing.FirstOrDefault(p => SameHost(p.Host, host) && p.Port == port && p.Token == token) is { } same)
            return new ConnectionPlan(ConnectionAction.Unchanged, same.Name);
        if (existing.All(p => !p.Name.Equals(wantedName, StringComparison.OrdinalIgnoreCase)))
            return new ConnectionPlan(ConnectionAction.Added, wantedName);
        for (int n = 2; ; n++)
        {
            string name = $"{wantedName} {n}";
            if (existing.All(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return new ConnectionPlan(ConnectionAction.Added, name, wantedName);
        }
    }

    /// <summary>
    /// The token a fresh game config should take so the app's existing profile keeps working: the
    /// token of the profile called <paramref name="name"/> on this host and port, if there is one.
    /// </summary>
    public static string? TokenToAdopt(IReadOnlyList<ConnectionEntry> existing, string name, string host, int port) =>
        existing.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && SameHost(p.Host, host) && p.Port == port
                                     && p.Token.Length > 0)?.Token;

    /// <summary>Reads the app's profiles.json (missing or broken reads as empty).</summary>
    public static List<ConnectionEntry> Read(string file)
    {
        var list = new List<ConnectionEntry>();
        try
        {
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonArray arr) return list;
            foreach (JsonObject o in arr.OfType<JsonObject>())
            {
                string S(string k) => o[k] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
                int port = o["Port"] is JsonValue pv && pv.TryGetValue(out int p) ? p : 0;
                list.Add(new ConnectionEntry(S("Name"), S("Host"), port, S("Token")));
            }
        }
        catch { /* unreadable: treat as empty, and never write over it (see Save) */ }
        return list;
    }

    /// <summary>
    /// Applies <see cref="Plan"/> to a profiles.json file: appends the new entry and leaves every
    /// other entry (and any extra fields) exactly as it was. A file that cannot be parsed is not touched.
    /// </summary>
    public static ConnectionPlan Save(string file, string wantedName, string host, int port, string token, bool dryRun)
    {
        JsonArray arr;
        try { arr = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonArray ?? throw new JsonException("not a list") : []; }
        catch (Exception e) { throw new IOException($"{file} could not be read ({e.Message}); left it alone", e); }
        ConnectionPlan plan = Plan(Read(file), wantedName, host, port, token);
        if (plan.Action == ConnectionAction.Added && !dryRun)
        {
            arr.Add(new JsonObject { ["Name"] = plan.Name, ["Host"] = host, ["Port"] = port, ["Token"] = token });
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            SafeFile.WriteAtomic(file, SafeFile.JsonBytes(arr));
        }
        return plan;
    }
}
