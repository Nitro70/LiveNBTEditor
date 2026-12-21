using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveNBT.Setup;

/// <summary>
/// Where to look for system-wide things (systemd units, MCSManager). Tests point these at fake
/// folders; the defaults are the real Linux locations.
/// </summary>
public sealed class SystemLocations
{
    public IReadOnlyList<string> SystemdUnitDirs { get; init; } = DefaultSystemdDirs();
    public IReadOnlyList<string> McsManagerDataDirs { get; init; } = ["/opt/mcsmanager/daemon/data"];

    public static SystemLocations Default { get; } = new();

    private static IReadOnlyList<string> DefaultSystemdDirs()
    {
        if (OperatingSystem.IsWindows()) return [];
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return ["/etc/systemd/system", "/lib/systemd/system", "/usr/lib/systemd/system", Path.Combine(home, ".config/systemd/user")];
    }
}

/// <summary>A Minecraft server jar in the folder and the game version it carries.</summary>
public sealed record ServerJarInfo(string Path, string? MinecraftVersion, bool IsBundler, string? VersionSource);

public enum PanelKind { None, McsManager, Pterodactyl, Crafty, Amp }

/// <summary>A server panel that owns the start command (edit it in the panel, not in a file).</summary>
public sealed record PanelInfo(PanelKind Kind, string? InstanceId, string? ConfigPath, string? StartCommand,
                               string? InstanceName, bool Docker);

/// <summary>A systemd unit that starts this server.</summary>
public sealed record SystemdUnit(string UnitPath, string? ExecStart, string? WorkingDirectory);

/// <summary>Everything found in a server folder.</summary>
public sealed class ServerInfo
{
    public required string Dir { get; init; }
    public bool Exists { get; init; }
    public bool LooksLikeServer { get; init; }
    public ServerJarInfo? ServerJar { get; init; }
    public IReadOnlyList<ServerJarInfo> OtherJars { get; init; } = [];
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();
    public LiveNbtConfig? ExistingConfig { get; init; }
    public IReadOnlyList<ScriptLaunch> ScriptLaunches { get; init; } = [];
    public string? UserJvmArgsPath { get; init; }
    public IReadOnlyList<SystemdUnit> SystemdUnits { get; init; } = [];
    public PanelInfo Panel { get; init; } = new(PanelKind.None, null, null, null, null, false);
    public IReadOnlyList<string> InstalledAgents { get; init; } = [];

    public string? MinecraftVersion => ServerJar?.MinecraftVersion;
    public int? ServerPort => Properties.TryGetValue("server-port", out string? p) && int.TryParse(p, out int v) ? v : null;
}

public static class ServerInspector
{
    public static ServerInfo Inspect(string dir, SystemLocations? sys = null)
    {
        sys ??= SystemLocations.Default;
        dir = Path.GetFullPath(dir.Trim().Trim('"', '\''));
        if (!Directory.Exists(dir)) return new ServerInfo { Dir = dir, Exists = false };

        var scripts = LaunchScripts.Candidates(dir).SelectMany(LaunchScripts.FindJavaLines).ToList();
        // a jar with Premain-Class/Agent-Class is an agent (ours or someone else's), never the server
        var allJars = Directory.EnumerateFiles(dir, "*.jar").ToList();
        var agentJars = allJars.Where(f => AgentJar.Inspect(f).IsAgent).ToList();
        var jars = allJars.Except(agentJars).Select(ReadJar).ToList();

        // the jar a start script launches wins; then one that carries a version; then server.jar
        ServerJarInfo? serverJar = null;
        foreach (ScriptLaunch s in scripts)
        {
            if (s.Launch.JarArgument is not { } arg) continue;
            string name = Path.GetFileName(arg.Replace('\\', '/'));
            serverJar = jars.FirstOrDefault(j => Path.GetFileName(j.Path).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (serverJar is not null) break;
        }
        serverJar ??= jars.Where(j => j.MinecraftVersion is not null)
                          .OrderByDescending(j => Path.GetFileName(j.Path).Equals("server.jar", StringComparison.OrdinalIgnoreCase))
                          .FirstOrDefault()
                      ?? jars.FirstOrDefault(j => Path.GetFileName(j.Path).Equals("server.jar", StringComparison.OrdinalIgnoreCase))
                      ?? (jars.Count == 1 ? jars[0] : null);

        // the bundler extracts versions/<id>/server-<id>.jar next to itself: a second version source
        if (serverJar is { MinecraftVersion: null })
        {
            string versions = Path.Combine(dir, "versions");
            if (Directory.Exists(versions))
            {
                string? id = Directory.EnumerateDirectories(versions)
                    .Select(Path.GetFileName)
                    .Where(n => n is not null && File.Exists(Path.Combine(versions, n, $"server-{n}.jar")))
                    .OrderByDescending(n => n, MinecraftVersionComparer.Instance).FirstOrDefault();
                if (id is not null) serverJar = serverJar with { MinecraftVersion = id, VersionSource = $"versions/{id}/server-{id}.jar" };
            }
        }

        var props = ReadProperties(Path.Combine(dir, "server.properties"));
        string uja = Path.Combine(dir, UserJvmArgsFile.FileName);
        var agents = agentJars.Select(f => Path.GetFileName(f)).ToList();

        return new ServerInfo
        {
            Dir = dir,
            Exists = true,
            LooksLikeServer = serverJar is not null || File.Exists(Path.Combine(dir, "server.properties")) || File.Exists(Path.Combine(dir, "eula.txt")),
            ServerJar = serverJar,
            OtherJars = jars.Where(j => j != serverJar).ToList(),
            Properties = props,
            ExistingConfig = LiveNbtConfig.TryRead(dir),
            ScriptLaunches = scripts,
            UserJvmArgsPath = File.Exists(uja) ? uja : null,
            SystemdUnits = FindSystemdUnits(dir, sys),
            Panel = DetectPanel(dir, sys),
            InstalledAgents = agents,
        };
    }

    /// <summary>Reads <c>version.json</c> (26.x bundler and older server jars carry it at the root).</summary>
    public static ServerJarInfo ReadJar(string path)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            bool bundler = zip.GetEntry("META-INF/versions.list") is not null;
            if (zip.GetEntry("version.json") is { } entry)
            {
                using var s = entry.Open();
                JsonNode? node = JsonNode.Parse(s);
                string? id = node?["id"]?.GetValue<string>() ?? node?["name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(id)) return new ServerJarInfo(path, id, bundler, "version.json in " + System.IO.Path.GetFileName(path));
            }
            if (bundler && zip.GetEntry("META-INF/versions.list") is { } vl)
            {
                using var r = new StreamReader(vl.Open());
                // "<sha256>\t<id>\t<id>/server-<id>.jar"
                string[] parts = (r.ReadLine() ?? "").Split('\t');
                if (parts.Length >= 2) return new ServerJarInfo(path, parts[1], true, "META-INF/versions.list");
            }
            return new ServerJarInfo(path, null, bundler, null);
        }
        catch { return new ServerJarInfo(path, null, false, null); }
    }

    public static Dictionary<string, string> ReadProperties(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(path)) return d;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or '!') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                d[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }
        catch { /* unreadable: no properties */ }
        return d;
    }

    private static string Norm(string p)
    {
        try { p = Path.GetFullPath(p); } catch { /* keep as is */ }
        return p.Replace('\\', '/').TrimEnd('/');
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Norm(a), Norm(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static IReadOnlyList<SystemdUnit> FindSystemdUnits(string dir, SystemLocations sys)
    {
        var found = new List<SystemdUnit>();
        string nd = Norm(dir);
        foreach (string unitDir in sys.SystemdUnitDirs)
        {
            IEnumerable<string> files;
            try { files = Directory.Exists(unitDir) ? Directory.EnumerateFiles(unitDir, "*.service") : []; }
            catch { continue; }
            foreach (string f in files)
            {
                string[] lines;
                try { lines = File.ReadAllLines(f); } catch { continue; }
                string? wd = lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("WorkingDirectory=", StringComparison.Ordinal))?["WorkingDirectory=".Length..];
                string? exec = lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ExecStart=", StringComparison.Ordinal))?["ExecStart=".Length..];
                bool match = (wd is not null && SamePath(wd, dir)) || (exec is not null && exec.Replace('\\', '/').Contains(nd + "/", StringComparison.Ordinal));
                if (match) found.Add(new SystemdUnit(f, exec, wd));
            }
        }
        return found;
    }

    public static PanelInfo DetectPanel(string dir, SystemLocations sys)
    {
        PanelInfo? mcsm = FindMcsManager(dir, sys);
        if (mcsm is not null) return mcsm;
        string n = Norm(dir).ToLowerInvariant();
        if (n == "/home/container" || n.Contains("/pterodactyl/volumes/") || n.Contains("/pelican/volumes/"))
            return new PanelInfo(PanelKind.Pterodactyl, Path.GetFileName(Norm(dir)), null, null, null, true);
        if (n.Contains("/crafty") && n.Contains("/servers/"))
            return new PanelInfo(PanelKind.Crafty, Path.GetFileName(Norm(dir)), null, null, null, false);
        if (n.Contains("/.ampdata/instances/") || n.Contains("/ampdatastore/instances/") || n.Contains("/amp/instances/"))
            return new PanelInfo(PanelKind.Amp, null, null, null, null, false);
        return new PanelInfo(PanelKind.None, null, null, null, null, false);
    }

    /// <summary>
    /// MCSManager daemon layout: <c>&lt;data&gt;/InstanceData/&lt;uuid&gt;</c> holds the files and
    /// <c>&lt;data&gt;/InstanceConfig/&lt;uuid&gt;.json</c> holds <c>startCommand</c>. Instances with a custom
    /// working folder are matched by the config's <c>cwd</c>.
    /// </summary>
    public static PanelInfo? FindMcsManager(string dir, SystemLocations sys)
    {
        string full = Norm(dir);
        var dataDirs = new List<string>();
        string? parent = Path.GetDirectoryName(full);
        if (parent is not null && Path.GetFileName(parent).Equals("InstanceData", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(parent) is { } dataRoot)
            dataDirs.Add(dataRoot);
        dataDirs.AddRange(sys.McsManagerDataDirs);

        foreach (string data in dataDirs.Distinct())
        {
            string cfgDir = Path.Combine(data, "InstanceConfig");
            if (!Directory.Exists(cfgDir)) continue;
            string uuidFile = Path.Combine(cfgDir, Path.GetFileName(full) + ".json");
            var candidates = File.Exists(uuidFile) ? [uuidFile] : Directory.EnumerateFiles(cfgDir, "*.json").ToList();
            foreach (string f in candidates)
            {
                JsonNode? node;
                try { node = JsonNode.Parse(File.ReadAllText(f)); } catch { continue; }
                if (node is not JsonObject o) continue;
                string? cwd = o["cwd"]?.GetValue<string>();
                bool byName = f == uuidFile;
                bool byCwd = cwd is { Length: > 0 } && (SamePath(cwd, dir) || (!Path.IsPathRooted(cwd) && SamePath(Path.Combine(data, cwd), dir)));
                if (!byName && !byCwd) continue;
                string? processType = o["processType"]?.GetValue<string>();
                return new PanelInfo(PanelKind.McsManager, Path.GetFileNameWithoutExtension(f), f,
                    o["startCommand"]?.GetValue<string>(), o["nickname"]?.GetValue<string>(),
                    string.Equals(processType, "docker", StringComparison.OrdinalIgnoreCase));
            }
        }
        return null;
    }
}

/// <summary>Manifest facts about a jar: is it a Java agent?</summary>
public sealed record AgentJarInfo(string Path, bool Readable, string? PremainClass, string? AgentClass, string? ImplementationVersion)
{
    public bool IsAgent => PremainClass is not null || AgentClass is not null;
    public bool SupportsJavaAgentFlag => PremainClass is not null;
}

public static class AgentJar
{
    public static AgentJarInfo Inspect(string path)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            if (zip.GetEntry("META-INF/MANIFEST.MF") is not { } mf) return new AgentJarInfo(path, true, null, null, null);
            using var r = new StreamReader(mf.Open());
            var attrs = ParseManifest(r.ReadToEnd());
            attrs.TryGetValue("Premain-Class", out string? pre);
            attrs.TryGetValue("Agent-Class", out string? agent);
            attrs.TryGetValue("Implementation-Version", out string? ver);
            return new AgentJarInfo(path, true, pre, agent, ver);
        }
        catch { return new AgentJarInfo(path, false, null, null, null); }
    }

    /// <summary>Jar manifest parsing with continuation lines (a line starting with one space).</summary>
    public static Dictionary<string, string> ParseManifest(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith(' ') && key is not null) { d[key] += raw[1..]; continue; }
            int c = raw.IndexOf(':');
            if (c <= 0) { key = null; continue; }
            key = raw[..c].Trim();
            d[key] = raw[(c + 1)..].Trim();
        }
        return d;
    }
}
