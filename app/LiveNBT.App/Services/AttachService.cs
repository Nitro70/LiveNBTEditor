using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiveNBT.App.Services;

/// <summary>A running Minecraft we can attach to: its pid, its own java.exe, and its game directory.</summary>
/// <remarks><see cref="ConfigFile"/> is where the LiveNBT agent inside that game keeps its port and
/// token (the agent uses <c>&lt;user.dir&gt;/config/livenbt.json</c>, or <c>-Dlivenbt.config</c>).
/// When it is null the file is assumed to sit under <see cref="GameDir"/>.</remarks>
public sealed record MinecraftTarget(int Pid, string JavaExe, string GameDir)
{
    public string? ConfigFile { get; init; }

    public string ConfigPath => ConfigFile ?? Path.Combine(GameDir, "config", "livenbt.json");
}

/// <summary>Outcome of <see cref="AttachService.AttachAsync"/>.</summary>
/// <param name="Ok">The agent is loaded in the game (or was already).</param>
/// <param name="Token">Null while the agent has not written its config yet (no world opened so far).</param>
public sealed record AttachResult(bool Ok, string Message, string? Host = null, int Port = 0, string? Token = null)
{
    /// <summary>The agent's WebSocket server already accepts connections (a world or server is running).</summary>
    public bool WorldOpen { get; init; }

    /// <summary>One plain sentence on what to do about a failure, or null.</summary>
    public string? Hint { get; init; }
}

/// <summary>What the agent wrote into its config file: where to connect and with which key.</summary>
public sealed record AgentEndpoint(string Host, int Port, string Token);

/// <summary>Raw facts about one java process, as Windows reports them. Tests build these by hand.</summary>
public sealed record JavaProcessFacts(int Pid, string Exe, string CommandLine)
{
    /// <summary>The process's current directory (Java's user.dir), when it could be read.</summary>
    public string? WorkingDir { get; init; }
    public DateTime? StartTime { get; init; }
    public string? WindowTitle { get; init; }
}

/// <summary>Which clue decided where the agent's config lives.</summary>
public enum GameDirSource { ConfigOverride, WorkingDirectory, GameDirArgument, InstanceLayout, Default }

/// <summary>Where a game keeps its files (<see cref="GameDir"/>) and where its LiveNBT config is.</summary>
public sealed record GameDirInfo(string GameDir, string ConfigFile, GameDirSource Source, string? InstanceRoot);

/// <summary>
/// "Arg-less" setup: find a running Minecraft, load the LiveNBT agent into it via the JVM Dynamic
/// Attach API, launched by Minecraft's OWN bundled Java (every Mojang runtime ships the
/// <c>jdk.attach</c> module), so nothing external is needed. Then read the token the agent uses so
/// the app can connect. No <c>-javaagent</c> argument, no launcher edits, no installer.
/// </summary>
public static class AttachService
{
    private const string AgentResource = "LiveNBT.App.Resources.livenbt-agent.jar";
    private const string AgentFileName = "livenbt-agent.jar";
    private const string AttacherMain = "dev.nitro.livenbt.attach.SelfAttach";

    /// <summary>Locate a running Minecraft client, or null if none is running.</summary>
    public static MinecraftTarget? FindMinecraft() =>
        FindAllMinecraft().Where(m => m.Kind == MinecraftKind.Client)
            .OrderByDescending(m => m.StartTime ?? DateTime.MinValue).FirstOrDefault()?.Target;

    private static List<JavaProcessFacts> QueryJavaProcesses()
    {
        var results = new List<JavaProcessFacts>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, ExecutablePath, CommandLine, CreationDate FROM Win32_Process WHERE Name = 'javaw.exe' OR Name = 'java.exe'");
            foreach (ManagementBaseObject mo in searcher.Get())
            {
                int pid = Convert.ToInt32(mo["ProcessId"] ?? 0);
                string exe = mo["ExecutablePath"] as string ?? "";
                string cmd = mo["CommandLine"] as string ?? "";
                DateTime? started = null;
                try { if (mo["CreationDate"] is string cd && cd.Length > 0) started = ManagementDateTimeConverter.ToDateTime(cd); }
                catch { /* odd date: leave it unknown */ }
                if (pid != 0 && exe.Length > 0) results.Add(new JavaProcessFacts(pid, exe, cmd) { StartTime = started });
            }
        }
        catch { /* WMI unavailable: nothing to attach to */ }
        return results;
    }

    /// <summary>A Minecraft client: the vanilla main class, a launcher's entry point, or the usual client arguments.</summary>
    public static bool LooksLikeMinecraft(string cmd) =>
        cmd.Contains("net.minecraft.client.main.Main", StringComparison.OrdinalIgnoreCase)
        || (cmd.Contains("--gameDir", StringComparison.OrdinalIgnoreCase) && cmd.Contains("--assetIndex", StringComparison.OrdinalIgnoreCase))
        || cmd.Contains("-Dminecraft.launcher", StringComparison.OrdinalIgnoreCase)
        // Prism, MultiMC and PolyMC start java with their own entry point and send --gameDir and the
        // main class on stdin, so neither shows up in the command line
        || cmd.Contains("org.prismlauncher.EntryPoint", StringComparison.Ordinal)
        || cmd.Contains("org.multimc.EntryPoint", StringComparison.Ordinal)
        || cmd.Contains("org.polymc.EntryPoint", StringComparison.Ordinal)
        || ClientJarVersion.IsMatch(cmd);

    private static string DefaultGameDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    private static readonly Regex ClientJarVersion = new(
        @"[\\/]minecraft-(\d+\.\d+(?:\.\d+)?(?:-(?:pre|rc)-?\d+)?)-client\.jar", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VersionsJar = new(
        @"[\\/]versions[\\/]([^\\/;""]+)[\\/]\1\.jar", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Where a game process keeps its files and, more importantly, where the agent inside it reads and
    /// writes <c>livenbt.json</c>. The agent uses <c>-Dlivenbt.config</c> when given, else
    /// <c>&lt;user.dir&gt;/config</c>, and user.dir is the process's working directory: that is the
    /// best clue. Prism and MultiMC pass <c>--gameDir</c> on stdin where the command line does not
    /// show it, but they start java inside the instance's game folder and point
    /// <c>java.library.path</c> at <c>&lt;instance&gt;/natives</c>, so both still lead to the instance.
    /// </summary>
    public static GameDirInfo ResolveGameDir(string commandLine, string? workingDir, string? defaultDir = null,
        Func<string, bool>? dirExists = null)
    {
        dirExists ??= Directory.Exists;
        defaultDir ??= DefaultGameDir;
        List<string> tokens = Tokenize(commandLine);
        string? cwd = string.IsNullOrWhiteSpace(workingDir) || IsSystemDir(workingDir) ? null : workingDir.TrimEnd('\\', '/');

        string? argDir = ValueAfter(tokens, "--gameDir");
        if (argDir is not null && !Path.IsPathRooted(argDir) && cwd is not null) argDir = Path.GetFullPath(Path.Combine(cwd, argDir));

        string? instanceRoot = InstanceRootFromNatives(tokens);
        string? layoutDir = null;
        if (instanceRoot is not null)
        {
            foreach (string name in new[] { ".minecraft", "minecraft" })
            {
                string d = Path.Combine(instanceRoot, name);
                if (dirExists(d)) { layoutDir = d; break; }
            }
        }

        string gameDir = argDir ?? cwd ?? layoutDir ?? defaultDir;

        string? overrideValue = tokens.FirstOrDefault(t => t.StartsWith("-Dlivenbt.config=", StringComparison.Ordinal))?["-Dlivenbt.config=".Length..];
        if (!string.IsNullOrWhiteSpace(overrideValue))
        {
            string p = overrideValue!;
            if (!Path.IsPathRooted(p)) p = Path.GetFullPath(Path.Combine(cwd ?? gameDir, p));
            string file = dirExists(p) ? Path.Combine(p, "livenbt.json") : p;
            return new GameDirInfo(gameDir, file, GameDirSource.ConfigOverride, instanceRoot);
        }
        if (cwd is not null)
            return new GameDirInfo(gameDir, Path.Combine(cwd, "config", "livenbt.json"), GameDirSource.WorkingDirectory, instanceRoot);
        if (argDir is not null)
            return new GameDirInfo(gameDir, Path.Combine(argDir, "config", "livenbt.json"), GameDirSource.GameDirArgument, instanceRoot);
        if (layoutDir is not null)
            return new GameDirInfo(gameDir, Path.Combine(layoutDir, "config", "livenbt.json"), GameDirSource.InstanceLayout, instanceRoot);
        return new GameDirInfo(gameDir, Path.Combine(defaultDir, "config", "livenbt.json"), GameDirSource.Default, instanceRoot);
    }

    /// <summary>A working directory that is clearly not a game folder (java started from System32 or the launcher's own folder).</summary>
    private static bool IsSystemDir(string dir)
    {
        string d = dir.TrimEnd('\\', '/');
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return windows.Length > 0 && d.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><c>-Djava.library.path=&lt;instance&gt;\natives</c> (Prism, MultiMC) gives the instance root.</summary>
    private static string? InstanceRootFromNatives(List<string> tokens)
    {
        foreach (string t in tokens)
        {
            if (!t.StartsWith("-Djava.library.path=", StringComparison.Ordinal)) continue;
            string value = t["-Djava.library.path=".Length..];
            foreach (string part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string p = part.Trim().TrimEnd('\\', '/');
                if (Path.GetFileName(p).Equals("natives", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(p) is { Length: > 0 } root)
                    return root;
            }
        }
        return null;
    }

    /// <summary>Which launcher started a game and what it calls the instance, for labels like "Prism: Fabulously Vanilla".</summary>
    public static (string Launcher, string? Instance) DetectLauncher(string commandLine, GameDirInfo dirs)
    {
        string cmd = commandLine;
        bool Has(string s) => cmd.Contains(s, StringComparison.OrdinalIgnoreCase);
        string gameDir = dirs.GameDir;
        bool DirHas(string s) => gameDir.Contains(s, StringComparison.OrdinalIgnoreCase);
        string? instanceRoot = dirs.InstanceRoot ?? InstanceRootOfGameDir(gameDir);

        string? MmcName()
        {
            if (instanceRoot is null) return null;
            try
            {
                string cfg = Path.Combine(instanceRoot, "instance.cfg");
                if (File.Exists(cfg) && LiveNBT.Setup.ClientDetector.ReadIni(cfg).TryGetValue("name", out string? n) && n.Length > 0) return n;
            }
            catch { /* unreadable: use the folder name */ }
            return Path.GetFileName(instanceRoot);
        }

        if (Has("org.prismlauncher.") || Has("PrismLauncher")) return ("Prism Launcher", MmcName());
        if (Has("PolyMC") || Has("org.polymc.")) return ("PolyMC", MmcName());
        if (Has("org.multimc.") || Has("MultiMC")) return ("MultiMC", MmcName());
        if (DirHas("curseforge") || DirHas(@"\Curse\")) return ("CurseForge", Path.GetFileName(gameDir.TrimEnd('\\', '/')));
        if (DirHas("ModrinthApp") || DirHas("com.modrinth.theseus")) return ("Modrinth App", Path.GetFileName(gameDir.TrimEnd('\\', '/')));
        if (DirHas("ATLauncher")) return ("ATLauncher", Path.GetFileName(gameDir.TrimEnd('\\', '/')));
        if (DirHas("gdlauncher")) return ("GDLauncher", Path.GetFileName(gameDir.TrimEnd('\\', '/')));
        string folder = Path.GetFileName(gameDir.TrimEnd('\\', '/'));
        if (Has("-Dminecraft.launcher.brand=minecraft-launcher") || Has("-Dminecraft.launcher.brand=\"minecraft-launcher"))
            return ("Minecraft Launcher", folder.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) ? null : folder);
        Match brand = Regex.Match(cmd, @"-Dminecraft\.launcher\.brand=""?([^\s""]+)");
        if (brand.Success) return (brand.Groups[1].Value, folder);
        return ("Minecraft", folder.Length > 0 ? folder : null);
    }

    /// <summary>Instance root for a game dir named .minecraft or minecraft inside an instance folder that has instance.cfg.</summary>
    private static string? InstanceRootOfGameDir(string gameDir)
    {
        string name = Path.GetFileName(gameDir.TrimEnd('\\', '/'));
        if (!name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) && !name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) return null;
        string? parent = Path.GetDirectoryName(gameDir.TrimEnd('\\', '/'));
        return parent is not null && File.Exists(Path.Combine(parent, "instance.cfg")) ? parent : null;
    }

    /// <summary>Client version: <c>--version</c>, else the client jar on the class path (Prism, MultiMC), else the instance's mmc-pack.json.</summary>
    public static string? ClientVersion(string commandLine, string? instanceRoot)
    {
        List<string> tokens = Tokenize(commandLine);
        if (CleanVersion(ValueAfter(tokens, "--version")) is { } v) return v;
        Match m = ClientJarVersion.Match(commandLine);
        if (m.Success) return m.Groups[1].Value;
        m = VersionsJar.Match(commandLine);
        if (m.Success && CleanVersion(m.Groups[1].Value) is { } fromJar && char.IsDigit(fromJar[0])) return fromJar;
        if (instanceRoot is not null)
        {
            try
            {
                string pack = Path.Combine(instanceRoot, "mmc-pack.json");
                if (File.Exists(pack))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(pack));
                    foreach (JsonElement c in doc.RootElement.GetProperty("components").EnumerateArray())
                        if (c.TryGetProperty("uid", out var uid) && uid.GetString() == "net.minecraft" && c.TryGetProperty("version", out var ver))
                            return ver.GetString();
                }
            }
            catch { /* no readable pack file */ }
        }
        return null;
    }

    /// <summary>Split a command line on spaces, respecting double-quoted runs (paths may contain spaces).</summary>
    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (char c in s)
        {
            if (c == '"') quoted = !quoted;
            else if (c == ' ' && !quoted) { if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); } }
            else sb.Append(c);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    // ===================================================================================
    // Loading LiveNBT itself
    // ===================================================================================

    /// <summary>Load the agent into the target. When a world is already open the result carries the
    /// host, port and token to connect with; otherwise <see cref="AttachResult.WorldOpen"/> is false
    /// and the caller waits with <see cref="WaitForAgentAsync"/>.</summary>
    public static async Task<AttachResult> AttachAsync(MinecraftTarget target, CancellationToken cancel = default)
    {
        string agentJar;
        try { agentJar = PlaceWhereTargetCanRead(EnsureAgentJar(), target.GameDir); }
        catch (Exception e)
        {
            return new AttachResult(false, "LiveNBT's agent jar is not available: " + e.Message)
            { Hint = "Reinstall LiveNBT, or put livenbt-agent.jar next to LiveNBT.App.exe." };
        }

        var psi = new ProcessStartInfo
        {
            FileName = target.JavaExe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in AttachArguments(agentJar, target.Pid, agentJar, null)) psi.ArgumentList.Add(a);

        try
        {
            using var p = Process.Start(psi)!;
            Task<string> outTask = p.StandardOutput.ReadToEndAsync(cancel);
            Task<string> errTask = p.StandardError.ReadToEndAsync(cancel);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return new AttachResult(false, "Loading LiveNBT into the game did not finish within 90 seconds.")
                { Hint = "The game may be frozen or still starting. Wait until it shows the title screen, then try again." };
            }
            string output = ((await outTask) + "\n" + (await errTask)).Trim();
            if (p.ExitCode != 0)
            {
                string first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
                return new AttachResult(false, "Could not load LiveNBT into Minecraft" + (first.Length > 0 ? ": " + first : "."))
                { Hint = ExplainAttachFailure(output) };
            }
        }
        catch (Exception e)
        {
            return new AttachResult(false, "Could not start the game's Java to attach: " + e.Message)
            { Hint = $"Tried to run {target.JavaExe}. If the game was closed, start it again." };
        }

        // The agent starts its WebSocket server on the first server tick (when a world opens) and
        // creates config/livenbt.json then. A config may already exist from an earlier session while
        // the game sits on the title screen, so only an accepting port means "ready".
        AgentEndpoint? endpoint = null;
        for (int i = 0; i < 12 && !cancel.IsCancellationRequested; i++)
        {
            endpoint = ReadConfig(target.ConfigPath);
            if (endpoint is not null && await ProbeAsync(endpoint.Host, endpoint.Port, 400))
                return new AttachResult(true, "Attached to Minecraft", endpoint.Host, endpoint.Port, endpoint.Token) { WorldOpen = true };
            await Task.Delay(250, CancellationToken.None);
        }
        return new AttachResult(true, WaitingMessage, endpoint?.Host, endpoint?.Port ?? 0, endpoint?.Token) { WorldOpen = false };
    }

    public const string WaitingMessage = "LiveNBT is loaded. Open a world in Minecraft (or wait for the server to finish starting) and it connects by itself.";

    /// <summary>
    /// Wait until the agent is reachable: its config has a token and its port accepts a connection.
    /// Returns null when the game exits first or <paramref name="cancel"/> fires. Polls every
    /// <paramref name="interval"/>. Everything is injectable for tests.
    /// </summary>
    public static async Task<AgentEndpoint?> WaitForAgentAsync(string configFile, Func<bool> gameAlive,
        TimeSpan interval, CancellationToken cancel, Func<string, int, Task<bool>>? probe = null)
    {
        probe ??= (h, p) => ProbeAsync(h, p, 500);
        while (!cancel.IsCancellationRequested)
        {
            if (!gameAlive()) return null;
            if (ReadConfig(configFile) is { } ep && await probe(ep.Host, ep.Port)) return ep;
            try { await Task.Delay(interval, cancel); }
            catch (OperationCanceledException) { return null; }
        }
        return null;
    }

    /// <summary>True when something accepts a TCP connection at host:port within the timeout.</summary>
    public static async Task<bool> ProbeAsync(string host, int port, int timeoutMs)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    /// <summary>The agent's config: token, port, and the host to reach it on (loopback unless it binds one address).</summary>
    public static AgentEndpoint? ReadConfig(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            JsonElement root = doc.RootElement;
            string? token = root.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            int port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out int pv) ? pv : 25599;
            string? bind = root.TryGetProperty("bind", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            string host = bind is null or "" or "0.0.0.0" or "::" or "localhost" or "::1" ? "127.0.0.1" : bind;
            return string.IsNullOrWhiteSpace(token) ? null : new AgentEndpoint(host, port, token!);
        }
        catch { return null; }
    }

    /// <summary>
    /// Copy the agent jar somewhere the TARGET game process can actually read it. The MS Store
    /// launcher runs Minecraft's Java sandboxed away from arbitrary paths like %APPDATA%\LiveNBT, so
    /// <c>loadAgent</c> reports "jar not found", but the game can always read its own game directory
    /// (verified in-game), and ProgramData is a world-readable fallback. Returns the path to pass to
    /// the attacher (also fine for the -cp launcher, which runs unsandboxed).
    /// </summary>
    private static string PlaceWhereTargetCanRead(string src, string gameDir)
    {
        byte[] content = File.ReadAllBytes(src);
        string commonData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LiveNBT");
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameDir)) dirs.Add(gameDir);
        dirs.Add(commonData);
        foreach (string dir in dirs)
        {
            try { return AgentJarFiles.EnsureCopy(content, dir, AgentFileName); }
            catch { /* not writable: try the next location */ }
        }
        return src;   // last resort; works when the game isn't sandboxed
    }

    /// <summary>Materialize the agent jar (embedded, to %APPDATA%\LiveNBT, or a jar already there / beside the exe).</summary>
    private static string EnsureAgentJar()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveNBT");
        string dst = Path.Combine(dir, AgentFileName);

        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream(AgentResource);
        if (s is not null)
        {
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return AgentJarFiles.EnsureCopy(ms.ToArray(), dir, AgentFileName);
        }
        if (File.Exists(dst)) return dst;                                       // installer / a previous attach wrote it
        string beside = Path.Combine(AppContext.BaseDirectory, AgentFileName);
        if (File.Exists(beside)) return beside;
        throw new FileNotFoundException("livenbt-agent.jar is not bundled with this build");
    }

    // ===================================================================================
    // Generic agent injection (the Agent mods page). Same proven mechanism as AttachAsync:
    // Minecraft's own java.exe runs SelfAttach from livenbt-agent.jar, which loads a jar into
    // the target JVM through the Dynamic Attach API.
    // ===================================================================================

    /// <summary>
    /// Every running Minecraft on this PC: clients (vanilla launcher, Prism, MultiMC and others) and
    /// dedicated servers started from a server jar. Never throws; an empty list means none.
    /// </summary>
    public static IReadOnlyList<MinecraftInstance> FindAllMinecraft()
    {
        var list = new List<MinecraftInstance>();
        foreach (JavaProcessFacts raw in QueryJavaProcesses())
        {
            try
            {
                if (raw.CommandLine.Contains(AttacherMain, StringComparison.Ordinal)) continue;   // our own attacher
                JavaProcessFacts facts = raw with
                {
                    WorkingDir = ProcessCwd.TryGet(raw.Pid),
                    WindowTitle = WindowTitleOf(raw.Pid),
                };
                if (Classify(facts) is { } inst) list.Add(inst);
            }
            catch { /* one odd process must not hide the others */ }
        }
        return list;
    }

    private static string? WindowTitleOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            string t = p.MainWindowTitle;
            return string.IsNullOrWhiteSpace(t) ? null : t;
        }
        catch { return null; }
    }

    /// <summary>Turn one java process into a Minecraft client or dedicated server, or null when it is neither.</summary>
    public static MinecraftInstance? Classify(JavaProcessFacts p, Func<string, bool>? dirExists = null, string? defaultDir = null)
    {
        string cmd = p.CommandLine;
        if (cmd.Contains(AttacherMain, StringComparison.Ordinal)) return null;
        string javaExe = JavaExeFor(p.Exe);
        bool attachOff = cmd.Contains("-XX:+DisableAttachMechanism", StringComparison.OrdinalIgnoreCase);
        if (LooksLikeMinecraft(cmd))
        {
            GameDirInfo dirs = ResolveGameDir(cmd, p.WorkingDir, defaultDir, dirExists);
            string? version = ClientVersion(cmd, dirs.InstanceRoot ?? InstanceRootOfGameDir(dirs.GameDir));
            string loader = DetectLoader(cmd);
            (string launcher, string? instance) = DetectLauncher(cmd, dirs);
            var target = new MinecraftTarget(p.Pid, javaExe, dirs.GameDir) { ConfigFile = dirs.ConfigFile };
            string place = PlaceLabel(launcher, instance);
            string label = $"Minecraft {version ?? "client"}{loader} ({place}, pid {p.Pid})";
            return new MinecraftInstance(target, MinecraftKind.Client, CleanVersion(version), label, attachOff)
            {
                Launcher = launcher, InstanceName = instance, StartTime = p.StartTime, WindowTitle = p.WindowTitle,
                GameDirSource = dirs.Source,
            };
        }
        if (DetectServer(p.Pid, cmd, p.WorkingDir) is { } server)
        {
            string dir = TrimDir(server.Dir);
            GameDirInfo dirs = ResolveGameDir(cmd, server.Dir, dir.Length > 0 ? dir : defaultDir, dirExists);
            var target = new MinecraftTarget(p.Pid, javaExe, dir) { ConfigFile = dir.Length > 0 || dirs.Source == GameDirSource.ConfigOverride ? dirs.ConfigFile : null };
            string what = server.Paper ? "Paper server" : "dedicated server";
            string folder = dir.Length == 0 ? "" : Path.GetFileName(dir.TrimEnd('\\', '/'));
            string where = folder.Length == 0 ? "" : $", {folder}";
            string label = $"Minecraft {server.Version ?? ""} {what} (pid {p.Pid}{where})".Replace("  ", " ");
            return new MinecraftInstance(target, MinecraftKind.DedicatedServer, server.Version, label, attachOff)
            {
                Launcher = server.Paper ? "Paper server" : "Server", InstanceName = folder.Length > 0 ? folder : null,
                StartTime = p.StartTime, WindowTitle = p.WindowTitle, GameDirSource = dirs.Source,
            };
        }
        return null;
    }

    /// <summary>"D:\servers\survival\" to "D:\servers\survival" (a drive root keeps its slash).</summary>
    private static string TrimDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return "";
        string t = dir.TrimEnd('\\', '/');
        return t.Length <= 2 ? dir : t;
    }

    /// <summary>"Prism: Fabulously Vanilla", "Minecraft Launcher", "Server: survival".</summary>
    public static string PlaceLabel(string launcher, string? instance)
    {
        string shortName = launcher switch
        {
            "Prism Launcher" => "Prism",
            _ => launcher,
        };
        return string.IsNullOrWhiteSpace(instance) ? shortName : $"{shortName}: {instance}";
    }

    /// <summary>
    /// Load any Java agent jar into a running game. <paramref name="options"/> is the agent's
    /// argument string (what follows "=" in -javaagent:jar=options); it is passed to SelfAttach as
    /// a third argument only when not empty. Older SelfAttach builds ignore a third argument, in
    /// which case the result message says the options were not delivered.
    /// </summary>
    public static async Task<AgentAttachResult> AttachAgentAsync(MinecraftTarget target, string jarPath, string? options,
        CancellationToken cancel = default)
    {
        if (!File.Exists(jarPath)) return AgentAttachResult.Fail("The mod jar was not found: " + jarPath, "", null);

        string attacher;
        try { attacher = EnsureAgentJar(); }
        catch (Exception e)
        {
            return AgentAttachResult.Fail("LiveNBT's attach helper (livenbt-agent.jar) is not available: " + e.Message, "",
                "Reinstall LiveNBT, or put livenbt-agent.jar next to LiveNBT.App.exe.");
        }

        string placed;
        try { placed = PlaceAgentWhereTargetCanRead(jarPath, target.GameDir); }
        catch (Exception e) { return AgentAttachResult.Fail("Could not copy the mod jar for the game: " + e.Message, "", null); }

        bool sendOptions = !string.IsNullOrWhiteSpace(options);
        bool optionsSupported = !sendOptions || AttacherSupportsOptions(attacher);

        var psi = new ProcessStartInfo
        {
            FileName = target.JavaExe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in AttachArguments(attacher, target.Pid, placed, sendOptions ? options : null))
            psi.ArgumentList.Add(a);

        string output;
        int exitCode;
        try
        {
            using var p = Process.Start(psi)!;
            Task<string> outTask = p.StandardOutput.ReadToEndAsync(cancel);
            Task<string> errTask = p.StandardError.ReadToEndAsync(cancel);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return AgentAttachResult.Fail("The attach did not finish within 90 seconds and was stopped.", "",
                    "The game may be frozen or busy loading. Wait until it is in a world or the server says Done, then try again.");
            }
            output = ((await outTask) + "\n" + (await errTask)).Trim();
            exitCode = p.ExitCode;
        }
        catch (Exception e)
        {
            return AgentAttachResult.Fail("Could not start the game's Java to attach: " + e.Message, "",
                $"Tried to run {target.JavaExe}. If the game was closed, refresh the list.");
        }

        if (exitCode != 0)
            return AgentAttachResult.Fail("Injection failed (exit code " + exitCode + ").", output, ExplainAttachFailure(output));

        string msg = "Injected " + Path.GetFileName(jarPath) + " into pid " + target.Pid + ".";
        if (sendOptions && !optionsSupported)
            msg += " Note: this LiveNBT build's attach helper cannot pass options yet, so the mod started without them.";
        return new AgentAttachResult(true, msg, output, null, placed);
    }

    /// <summary>The attacher command line (after the java.exe), exposed for tests and the guide.</summary>
    public static IReadOnlyList<string> AttachArguments(string attacherJar, int pid, string agentJar, string? options)
    {
        var args = new List<string> { "--add-modules", "jdk.attach", "-cp", attacherJar, AttacherMain, pid.ToString(), agentJar };
        if (!string.IsNullOrWhiteSpace(options)) args.Add(options!);
        return args;
    }

    /// <summary>Plain-language explanation for the usual attach errors, or null if nothing matches.</summary>
    public static string? ExplainAttachFailure(string output)
    {
        string o = output ?? "";
        bool Has(string s) => o.Contains(s, StringComparison.OrdinalIgnoreCase);

        if (Has("jdk.attach") && (Has("not found") || Has("FindException") || Has("ResolutionException")))
            return "The game's Java has no attach support (the jdk.attach module is missing). Start the game or server with a full JDK 25, for example Eclipse Temurin, or install the mod permanently with -javaagent instead.";
        if (Has("Agent-Class") || Has("no Agent-Class attribute"))
            return "This jar has no Agent-Class in its manifest, so it cannot be injected into a running game. If it has a Premain-Class, install it permanently (-javaagent) instead.";
        if (Has("UnsupportedClassVersionError"))
            return "The mod was compiled for a newer Java than the game runs on. Rebuild it for Java 25 or older (the template uses Java 21 bytecode).";
        if (Has("AgentInitializationException") || Has("agentmain") || Has("Agent JAR loaded but agent failed"))
            return "The jar was loaded but its own start-up code threw an error. The details are in the game or server log (logs/latest.log), right after the injection time.";
        if (Has("AgentLoadException"))
            return "The game refused the jar. It may be corrupt, not an agent, or already loaded in a way that cannot be repeated. Check the game log.";
        if (Has("Access is denied") || Has("access denied"))
            return "Windows denied access to the game process. Run the game and LiveNBT as the same user, and both without (or both with) Run as administrator. Antivirus tools that block process attach cause this too: allow LiveNBT or the game's java.exe.";
        if (Has("No such process") || Has("process not found") || Has("not a valid process"))
            return "The game is no longer running under that process id. Refresh the list of running games and try again.";
        if (Has("AttachNotSupportedException") || Has("Unable to open socket") || Has("Unable to attach") || Has("attach listener"))
            return "The game did not accept the attach request. Common causes: the game was started with -XX:+DisableAttachMechanism, it runs as a different user or elevated, or antivirus is blocking the attach. Installing the mod permanently avoids attaching.";
        if (Has("jar not found") || Has("NoSuchFileException") || Has("FileNotFoundException") || Has("ZipException"))
            return "The game could not read the mod jar from where LiveNBT placed it. This happens with sandboxed launchers. Try again, or install the mod permanently.";
        if (Has("ClassNotFoundException") && Has("SelfAttach"))
            return "The attach helper inside livenbt-agent.jar is missing. Reinstall LiveNBT.";
        return null;
    }

    /// <summary>
    /// True if this attacher build accepts the optional third <c>&lt;options&gt;</c> argument.
    /// Detected from the SelfAttach class itself: builds that support it mention "options".
    /// </summary>
    public static bool AttacherSupportsOptions(string attacherJar)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(attacherJar);
            var entry = zip.GetEntry(AttacherMain.Replace('.', '/') + ".class");
            if (entry is null) return false;
            using var ms = new MemoryStream();
            using (Stream s = entry.Open()) s.CopyTo(ms);
            string text = Encoding.Latin1.GetString(ms.ToArray());
            return text.Contains("options", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Copy a mod jar where the game can read it: &lt;gameDir&gt;/livenbt-agents, then ProgramData.
    /// The file name carries a hash prefix so a rebuilt jar never collides with one the running
    /// game still holds open (Windows locks a loaded jar).
    /// </summary>
    private static string PlaceAgentWhereTargetCanRead(string src, string gameDir)
    {
        byte[] content = File.ReadAllBytes(src);
        string hash = AgentJarFiles.ShortHash(content);
        string name = Path.GetFileNameWithoutExtension(src) + "-" + hash + ".jar";
        string commonData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LiveNBT", "agents");
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir)) dirs.Add(Path.Combine(gameDir, "livenbt-agents"));
        dirs.Add(commonData);
        foreach (string dir in dirs)
        {
            try { return AgentJarFiles.EnsureCopy(content, dir, name); }
            catch { /* not writable, try the next location */ }
        }
        return src;
    }

    private static string JavaExeFor(string exe)
    {
        string javaExe = Path.Combine(Path.GetDirectoryName(exe) ?? "", "java.exe");   // attach needs java.exe, not javaw.exe
        return File.Exists(javaExe) ? javaExe : exe;
    }

    private static string? ValueAfter(List<string> tokens, string flag)
    {
        for (int i = 0; i < tokens.Count - 1; i++)
            if (string.Equals(tokens[i], flag, StringComparison.Ordinal)) return tokens[i + 1];
        return null;
    }

    private static string DetectLoader(string cmd)
    {
        if (cmd.Contains("net.fabricmc.loader", StringComparison.OrdinalIgnoreCase)) return " Fabric";
        if (cmd.Contains("org.quiltmc.loader", StringComparison.OrdinalIgnoreCase)) return " Quilt";
        if (cmd.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) return " NeoForge";
        if (cmd.Contains("minecraftforge", StringComparison.OrdinalIgnoreCase)) return " Forge";
        return "";
    }

    /// <summary>"26.4.1" stays; launcher ids like "fabric-loader-0.16.10-26.4.1" reduce to their last version-looking part.</summary>
    public static string? CleanVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var m = Regex.Matches(version, @"\d+\.\d+(?:\.\d+)?(?:-(?:pre|rc)\d+)?");
        return m.Count == 0 ? version : m[^1].Value;
    }

    private sealed record ServerInfo(string? Dir, string? Version, bool Paper);

    /// <summary>A dedicated server: -jar of a Minecraft server jar, or its main class on the command line.</summary>
    private static ServerInfo? DetectServer(int pid, string cmd, string? knownCwd)
    {
        bool mainClass = cmd.Contains("net.minecraft.server.Main", StringComparison.Ordinal)
                         || cmd.Contains("net.minecraft.bundler.Main", StringComparison.Ordinal)
                         || cmd.Contains("io.papermc.paperclip", StringComparison.Ordinal);
        List<string> tokens = Tokenize(cmd);
        string? jarArg = ValueAfter(tokens, "-jar");
        if (!mainClass && jarArg is null) return null;

        string? cwd = knownCwd ?? ProcessCwd.TryGet(pid);
        string? jarPath = null;
        if (jarArg is not null)
        {
            jarPath = Path.IsPathRooted(jarArg) ? jarArg : cwd is null ? null : Path.GetFullPath(Path.Combine(cwd, jarArg));
        }

        string? version = null;
        bool paper = cmd.Contains("paper", StringComparison.OrdinalIgnoreCase);
        bool isServerJar = mainClass;
        if (jarPath is not null && File.Exists(jarPath))
        {
            try
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(jarPath);
                bool bundler = zip.GetEntry("net/minecraft/bundler/Main.class") is not null;
                bool direct = zip.GetEntry("net/minecraft/server/Main.class") is not null;
                bool paperclip = zip.GetEntry("io/papermc/paperclip/Main.class") is not null
                                 || zip.GetEntry("io/papermc/paperclip/Paperclip.class") is not null;
                isServerJar |= bundler || direct || paperclip;
                paper |= paperclip;
                if (zip.GetEntry("version.json") is { } vj)
                {
                    using Stream s = vj.Open();
                    using var doc = JsonDocument.Parse(s);
                    if (doc.RootElement.TryGetProperty("id", out var id)) version = id.GetString();
                    else if (doc.RootElement.TryGetProperty("name", out var nm)) version = nm.GetString();
                }
            }
            catch { /* unreadable jar: fall back to the name */ }
        }
        else if (jarArg is not null)
        {
            string n = Path.GetFileName(jarArg).ToLowerInvariant();
            isServerJar |= n.Contains("server") || n.Contains("minecraft") || n.Contains("paper") || n.Contains("purpur");
        }
        if (!isServerJar) return null;
        if (version is null && jarArg is not null)
        {
            string? fromName = CleanVersion(Path.GetFileNameWithoutExtension(jarArg));   // minecraft_server.26.4.1.jar
            if (fromName is not null && char.IsDigit(fromName[0])) version = fromName;
        }
        return new ServerInfo(cwd, CleanVersion(version), paper);
    }
}

/// <summary>
/// Agent jar copies decided by content, not size: a rebuilt jar of the same size is still copied,
/// and when the old copy is locked (a running game holds a loaded jar open) the new one goes next
/// to it under a hash-suffixed name instead of failing.
/// </summary>
public static class AgentJarFiles
{
    public static string ShortHash(byte[] content) => Convert.ToHexString(SHA256.HashData(content))[..10].ToLowerInvariant();

    /// <summary>True when <paramref name="path"/> exists and has exactly this content (SHA-256).</summary>
    public static bool Matches(string path, byte[] content)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length != content.Length) return false;
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return SHA256.HashData(fs).AsSpan().SequenceEqual(SHA256.HashData(content));
        }
        catch { return false; }
    }

    /// <summary>
    /// Make <c>dir/fileName</c> hold <paramref name="content"/> and return its path. If that file is
    /// locked, write (or reuse) <c>name-&lt;hash&gt;.jar</c> in the same folder and return that.
    /// Throws when the folder itself is not writable.
    /// </summary>
    public static string EnsureCopy(byte[] content, string dir, string fileName)
    {
        Directory.CreateDirectory(dir);
        string dst = Path.Combine(dir, fileName);
        if (Matches(dst, content)) return dst;
        try
        {
            WriteAtomically(dst, content);
            return dst;
        }
        catch (IOException) when (File.Exists(dst))
        {
            string hashed = Path.Combine(dir, Path.GetFileNameWithoutExtension(fileName) + "-" + ShortHash(content) + Path.GetExtension(fileName));
            if (!Matches(hashed, content)) WriteAtomically(hashed, content);
            return hashed;
        }
        catch (UnauthorizedAccessException) when (File.Exists(dst))
        {
            string hashed = Path.Combine(dir, Path.GetFileNameWithoutExtension(fileName) + "-" + ShortHash(content) + Path.GetExtension(fileName));
            if (!Matches(hashed, content)) WriteAtomically(hashed, content);
            return hashed;
        }
    }

    private static void WriteAtomically(string dst, byte[] content)
    {
        string tmp = dst + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, content);
            File.Move(tmp, dst, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }
}

public enum MinecraftKind { Client, DedicatedServer }

/// <summary>A running game LiveNBT can attach to or the Agent mods page can inject into.</summary>
/// <param name="Version">Minecraft version if it could be read (client --version or class path, server jar's version.json).</param>
/// <param name="AttachDisabled">The JVM was started with -XX:+DisableAttachMechanism; injection cannot work.</param>
public sealed record MinecraftInstance(MinecraftTarget Target, MinecraftKind Kind, string? Version, string Label, bool AttachDisabled)
{
    /// <summary>"Minecraft Launcher", "Prism Launcher", "MultiMC", "Server", ...</summary>
    public string Launcher { get; init; } = "Minecraft";
    /// <summary>The launcher's instance or profile folder name, when there is one.</summary>
    public string? InstanceName { get; init; }
    public DateTime? StartTime { get; init; }
    /// <summary>The game window's title ("Minecraft 26.4.1 - Singleplayer"), when Windows reports one.</summary>
    public string? WindowTitle { get; init; }
    public GameDirSource GameDirSource { get; init; } = GameDirSource.Default;

    /// <summary>"Prism: Fabulously Vanilla", "Minecraft Launcher", "Server: survival".</summary>
    public string Place => AttachService.PlaceLabel(Launcher, InstanceName);

    /// <summary>"Minecraft 26.4.1" or "Minecraft 26.4.1 server".</summary>
    public string Title => $"Minecraft {Version ?? ""}".TrimEnd() + (Kind == MinecraftKind.DedicatedServer ? " server" : "");

    /// <summary>True in a world, false on the title screen, null when the title does not say (servers, no window yet).</summary>
    public bool? InWorld
    {
        get
        {
            if (Kind != MinecraftKind.Client || string.IsNullOrWhiteSpace(WindowTitle)) return null;
            if (!WindowTitle!.StartsWith("Minecraft", StringComparison.OrdinalIgnoreCase)) return null;
            return WindowTitle.Contains(" - ", StringComparison.Ordinal);
        }
    }

    public override string ToString() => Label;
}

/// <summary>Outcome of <see cref="AttachService.AttachAgentAsync"/>. <c>Output</c> is the attacher's raw stdout+stderr.</summary>
public sealed record AgentAttachResult(bool Ok, string Message, string Output, string? Hint, string? PlacedJar)
{
    public static AgentAttachResult Fail(string message, string output, string? hint) => new(false, message, output, hint, null);
}

/// <summary>Reads another process's current directory (where a dedicated server keeps its world and config).</summary>
internal static class ProcessCwd
{
    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2a, Reserved2b;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    private const int ProcessQueryInformation = 0x0400, ProcessVmRead = 0x0010;

    public static string? TryGet(int pid)
    {
        if (!Environment.Is64BitProcess) return null;   // the offsets below are for 64-bit processes
        IntPtr h = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var pbi = new ProcessBasicInformation();
            if (NtQueryInformationProcess(h, 0, ref pbi, System.Runtime.InteropServices.Marshal.SizeOf(pbi), out _) != 0) return null;
            IntPtr parameters = ReadPtr(h, pbi.PebBaseAddress + 0x20);           // PEB.ProcessParameters
            if (parameters == IntPtr.Zero) return null;
            byte[] us = Read(h, parameters + 0x38, 16);                         // CurrentDirectory.DosPath (UNICODE_STRING)
            int len = BitConverter.ToUInt16(us, 0);
            IntPtr buf = (IntPtr)BitConverter.ToInt64(us, 8);
            if (len == 0 || len > 4096 || buf == IntPtr.Zero) return null;
            string dir = Encoding.Unicode.GetString(Read(h, buf, len));
            return Directory.Exists(dir) ? dir : null;
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    private static IntPtr ReadPtr(IntPtr h, IntPtr address) => (IntPtr)BitConverter.ToInt64(Read(h, address, 8), 0);

    private static byte[] Read(IntPtr h, IntPtr address, int size)
    {
        var buf = new byte[size];
        if (!ReadProcessMemory(h, address, buf, (IntPtr)size, out IntPtr read) || read.ToInt64() != size)
            throw new IOException("ReadProcessMemory failed");
        return buf;
    }
}
