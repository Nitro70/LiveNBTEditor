using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveNBT.Setup;

/// <summary>The agent's <c>config/livenbt.json</c> (bind address, port, access token).</summary>
public sealed record LiveNbtConfig(string Bind, int Port, string Token)
{
    public const int DefaultPort = 25599;
    public const string Loopback = "127.0.0.1";
    public const string AllInterfaces = "0.0.0.0";

    public static string PathIn(string gameDir) => Path.Combine(gameDir, "config", "livenbt.json");

    /// <summary>Reads the config, or null if it is missing or unreadable.</summary>
    public static LiveNbtConfig? TryRead(string gameDir)
    {
        string file = PathIn(gameDir);
        try
        {
            if (!File.Exists(file)) return null;
            JsonNode? root = JsonNode.Parse(File.ReadAllText(file));
            string bind = root?["bind"] is JsonValue b && b.TryGetValue(out string? bs) && !string.IsNullOrWhiteSpace(bs) ? bs! : Loopback;
            int port = root?["port"] is JsonValue p && p.TryGetValue(out int pv) ? pv : DefaultPort;
            string token = root?["token"] is JsonValue t && t.TryGetValue(out string? ts) ? ts ?? "" : "";
            return new LiveNbtConfig(bind, port, token);
        }
        catch { return null; }
    }

    public static string NewToken()
    {
        byte[] bytes = new byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>A token safe to print on screen: the first 4 characters, the rest as stars.</summary>
    public static string Mask(string? token) => string.IsNullOrEmpty(token) ? "(none)"
        : token.Length <= 4 ? new string('*', token.Length)
        : token[..4] + new string('*', Math.Min(12, token.Length - 4)) + $" ({token.Length} characters)";

    /// <summary>The system property the agent reads its config path from (instead of
    /// <c>&lt;game dir&gt;/config/livenbt.json</c>).</summary>
    public const string ConfigProperty = "livenbt.config";

    /// <summary>
    /// Makes <paramref name="gameDir"/>'s config carry exactly <paramref name="shared"/>'s bind, port
    /// and token (extra keys kept). Used for launcher profiles with their own game folder when the
    /// shared config path cannot go on the JVM line (it has a space), so every profile still has one token.
    /// </summary>
    public static void Mirror(string gameDir, LiveNbtConfig shared, bool dryRun, InstallReport report)
    {
        string file = PathIn(gameDir);
        LiveNbtConfig? old = TryRead(gameDir);
        if (old == shared) { report.Unchanged($"{file} already has the shared token"); return; }
        JsonObject obj = new();
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject existing) obj = existing;
        }
        catch { /* unreadable: replaced */ }
        obj["bind"] = shared.Bind;
        obj["port"] = shared.Port;
        obj["token"] = shared.Token;
        if (!dryRun)
        {
            bool isNew = !File.Exists(file);
            SafeFile.WriteAtomic(file, SafeFile.JsonBytes(obj));
            if (isNew || !OperatingSystem.IsWindows()) SafeFile.MakeOwnerOnly(file);
        }
        report.Changed(old is null ? $"{file} written with the shared token" : $"{file} now uses the shared token", file);
    }

    /// <summary>
    /// Writes the config, keeping an existing token (so connected apps keep working) and any extra
    /// keys a newer agent may have added. <paramref name="bind"/>/<paramref name="port"/> null means
    /// keep what is there (or the defaults). <paramref name="tokenIfNew"/> is used instead of a random
    /// token when the config has none yet (so an app profile that already holds it keeps working).
    /// Returns the effective config.
    /// </summary>
    public static LiveNbtConfig Ensure(string gameDir, string? bind, int? port, bool dryRun, InstallReport report, string? tokenIfNew = null)
    {
        string file = PathIn(gameDir);
        JsonObject obj = new();
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject existing) obj = existing;
        }
        catch { report.Warn($"{file} was unreadable; writing a fresh one"); }

        LiveNbtConfig? old = TryRead(gameDir);
        bool adopted = old is not { Token.Length: > 0 } && !string.IsNullOrWhiteSpace(tokenIfNew);
        string token = old is { Token.Length: > 0 } ? old.Token : adopted ? tokenIfNew!.Trim() : NewToken();
        string effBind = bind ?? old?.Bind ?? Loopback;
        int effPort = port ?? old?.Port ?? DefaultPort;
        var cfg = new LiveNbtConfig(effBind, effPort, token);

        if (old is not null && old.Bind == effBind && old.Port == effPort && old.Token == token)
        {
            report.Unchanged($"config/livenbt.json kept (bind {effBind}, port {effPort}, existing token)");
            return cfg;
        }

        obj["bind"] = effBind;
        obj["port"] = effPort;
        obj["token"] = token;
        if (!dryRun)
        {
            bool isNew = !File.Exists(file);
            SafeFile.WriteAtomic(file, SafeFile.JsonBytes(obj));
            if (isNew || !OperatingSystem.IsWindows()) SafeFile.MakeOwnerOnly(file);
        }
        report.Changed(old is { Token.Length: > 0 }
            ? $"config/livenbt.json updated (bind {effBind}, port {effPort}, existing token kept)"
            : adopted
                ? $"config/livenbt.json written with the token your LiveNBT app already uses (bind {effBind}, port {effPort})"
                : $"config/livenbt.json written with a new access token (bind {effBind}, port {effPort})", file);
        return cfg;
    }
}

/// <summary>Network facts the bind question needs.</summary>
public static class NetworkInfo
{
    /// <summary>This machine's IPv4 LAN addresses, private ranges first.</summary>
    public static IReadOnlyList<string> LanAddresses()
    {
        // (address, has a default gateway): the adapter with a gateway is the real LAN; host-only
        // adapters of VMware, VirtualBox or Hyper-V have none and sort after it
        var list = new List<(IPAddress Ip, bool Gateway)>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (UnicastIPAddressInformation a in props.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address)
                        && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        list.Add((a.Address, gw));
            }
        }
        catch { /* no network info: offer loopback and all-interfaces only */ }
        return list.DistinctBy(x => x.Ip)
                   .OrderBy(x => x.Gateway ? 0 : 1).ThenBy(x => IsPrivate(x.Ip) ? 0 : 1)
                   .Select(x => x.Ip.ToString()).ToList();
    }

    public static bool IsPrivate(IPAddress a)
    {
        byte[] b = a.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
                                 || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)); // CGNAT, e.g. Tailscale
    }

    /// <summary>A plain-words warning for a bind address, or null when it is loopback only.</summary>
    public static string? BindWarning(string bind, int port = LiveNbtConfig.DefaultPort)
    {
        if (bind is LiveNbtConfig.Loopback or "localhost" or "::1") return null;
        if (bind == LiveNbtConfig.AllInterfaces)
            return "0.0.0.0 listens on every network this machine has, including a public one. " +
                   $"Allow port {port} only from your LAN in the firewall (for example: sudo ufw allow from 192.168.0.0/16 to any port {port} proto tcp), " +
                   "or keep 127.0.0.1 and use an SSH tunnel.";
        return IPAddress.TryParse(bind, out IPAddress? ip) && !IsPrivate(ip)
            ? $"{bind} is not a private LAN address. Anyone who can reach it and has the token can edit the game."
            : null;
    }
}
