using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveNBT.Setup;

public sealed class ServerInstallOptions
{
    public required string ServerDir { get; init; }
    public required IReadOnlyList<AgentSpec> Agents { get; init; }
    public bool DryRun { get; init; }

    /// <summary>LiveNBT config bind address (only used when a LiveNBT agent is installed). Null keeps
    /// the existing value or the loopback default.</summary>
    public string? Bind { get; init; }
    public int? Port { get; init; }

    /// <summary>The Minecraft version the agents were built for, if known. A mismatch with the server
    /// jar gives a warning (26.x agents hook exact game internals).</summary>
    public string? AgentMinecraftVersion { get; init; }

    public bool AddByteBuddyFlag { get; init; } = true;
    public SystemLocations? System { get; init; }
}

/// <summary>
/// Installs Java agent jars into a Minecraft server folder: copies the jars, writes LiveNBT's config,
/// patches start scripts where it can, and produces the exact lines to paste where it cannot
/// (MCSManager, Pterodactyl, Crafty, AMP, systemd, hosted panels).
/// </summary>
public static class ServerInstaller
{
    public const string RecordFile = "livenbt-install.json";

    public static string RecordPath(string dir) => Path.Combine(dir, "config", RecordFile);

    public static InstallReport Install(ServerInstallOptions o)
    {
        var report = new InstallReport(o.DryRun);
        ServerInfo info = ServerInspector.Inspect(o.ServerDir, o.System);
        if (!info.Exists) { report.Error($"folder not found: {info.Dir}"); return report; }
        Describe(info, report);
        if (!info.LooksLikeServer)
            report.Warn("no server jar, server.properties or eula.txt here. Continuing, but check this is the server folder.");
        if (o.AgentMinecraftVersion is { } want && info.MinecraftVersion is { } have && !MinecraftVersionComparer.Same(want, have))
            report.Warn($"this agent is built for Minecraft {want} but the server runs {have}. It will not load; pick the release for {have}.");
        if (ServerProcess.LooksRunning(info) is { } running)
            report.Warn(running + " The new launch arguments take effect at the next restart.");

        // 1. the jars (a jar without Premain-Class would stop the JVM at startup, so it is skipped)
        var agents = o.Agents.Where(a => CopyAgent(a, info.Dir, o.DryRun, report)).ToList();
        if (report.HasErrors) return report;
        if (agents.Count == 0) { report.Error("none of these jars can be loaded with -javaagent"); return report; }

        // 2. LiveNBT's own config (bind, port, token)
        if (agents.Any(a => a.IsLiveNbt))
        {
            LiveNbtConfig cfg = LiveNbtConfig.Ensure(info.Dir, o.Bind, o.Port, o.DryRun, report);
            if (NetworkInfo.BindWarning(cfg.Bind, cfg.Port) is { } w) report.Warn(w);
            foreach (string key in new[] { "server-port", "rcon.port", "query.port" })
                if (info.Properties.TryGetValue(key, out string? v) && v == cfg.Port.ToString())
                    report.Warn($"LiveNBT port {cfg.Port} is the same as {key} in server.properties. Pick another port.");
        }

        // 3. the launch command
        IReadOnlyList<string> agentArgs = agents.Select(a => a.FileName).ToList();
        WireLaunch(info, agentArgs, o.AddByteBuddyFlag, o.DryRun, report);

        WriteRecord(info.Dir, agents.Select(a => a.FileName), report.ChangedFiles, o.DryRun);
        return report;
    }

    private static void Describe(ServerInfo info, InstallReport report)
    {
        report.Info($"server folder: {info.Dir}");
        if (info.ServerJar is { } j)
            report.Info($"server jar: {Path.GetFileName(j.Path)}" + (j.MinecraftVersion is { } v ? $" (Minecraft {v}, from {j.VersionSource})" : " (version unknown)"));
        if (info.Panel.Kind != PanelKind.None)
            report.Info($"managed by {PanelName(info.Panel.Kind)}" + (info.Panel.InstanceName is { } n ? $" (instance \"{n}\")" : ""));
    }

    public static string PanelName(PanelKind k) => k switch
    {
        PanelKind.McsManager => "MCSManager",
        PanelKind.Pterodactyl => "Pterodactyl",
        PanelKind.Crafty => "Crafty Controller",
        PanelKind.Amp => "AMP",
        _ => "no panel",
    };

    /// <summary>Copies one agent; false when it is skipped or failed.</summary>
    private static bool CopyAgent(AgentSpec a, string dir, bool dryRun, InstallReport report)
    {
        if (!File.Exists(a.SourceJar)) { report.Error($"agent jar not found: {a.SourceJar}"); return false; }
        AgentJarInfo ai = AgentJar.Inspect(a.SourceJar);
        if (!ai.Readable) { report.Error($"{Path.GetFileName(a.SourceJar)} is not a readable jar"); return false; }
        if (!ai.SupportsJavaAgentFlag)
        {
            report.Warn($"skipped {Path.GetFileName(a.SourceJar)}: it has no Premain-Class in its manifest, so -javaagent cannot load it" +
                        (ai.AgentClass is not null ? " (it only supports attaching to a running game)." : ".") +
                        " Wiring it in would stop the server from starting.");
            return false;
        }
        string dst = Path.Combine(dir, a.FileName);
        if (File.Exists(dst) && SafeFile.SameContent(a.SourceJar, dst)) { report.Unchanged($"{a.FileName} is already in place"); return true; }
        bool update = File.Exists(dst);
        try
        {
            if (!dryRun) File.Copy(a.SourceJar, dst, overwrite: true);
            report.Changed(update ? $"updated {a.FileName} in the server folder" : $"copied {a.FileName} into the server folder", dst);
            return true;
        }
        catch (IOException e)
        {
            report.Error($"could not write {a.FileName}: {e.Message} (stop the server first: a running server keeps the jar open)");
            return false;
        }
    }

    private static void WireLaunch(ServerInfo info, IReadOnlyList<string> agentArgs, bool flag, bool dryRun, InstallReport report)
    {
        string addArgs = string.Join(" ", agentArgs.Select(JavaCommandLine.AgentArg)) + (flag ? " " + JavaCommandLine.ByteBuddyFlag : "");
        string jarName = info.ServerJar is { } sj ? Path.GetFileName(sj.Path) : "server.jar";
        bool wired = false;
        var scriptsToPatch = info.ScriptLaunches.Select(s => s.ScriptPath).Distinct().ToList();

        switch (info.Panel.Kind)
        {
            case PanelKind.McsManager:
            {
                string? cmd = info.Panel.StartCommand;
                string? scriptRun = cmd is null ? null : scriptsToPatch.FirstOrDefault(s => cmd.Contains(Path.GetFileName(s), StringComparison.Ordinal));
                if (cmd is not null && JavaCommandLine.Analyze(cmd) is { JarFlagToken: >= 0 })
                {
                    string updated = JavaCommandLine.InsertAgents(cmd, agentArgs, flag, out bool changed)!;
                    if (!changed) { report.Unchanged("the MCSManager start command already loads the agent"); wired = true; }
                    else
                    {
                        report.Info("MCSManager keeps the start command in its own daemon config; it is not edited from here.");
                        report.AddManual(new ManualStep("MCSManager: open the instance, Settings (instance settings), Start command. Replace it with",
                            updated, info.Panel.Docker
                                ? "Docker instance: the jar sits in the instance folder, which is the container's working directory, so the relative path works."
                                : "Save, then restart the instance."));
                        wired = true;
                    }
                    scriptsToPatch.Clear();     // the panel runs java itself; scripts in the folder are not used
                }
                else if (scriptRun is not null)
                {
                    report.Info($"the MCSManager start command runs {Path.GetFileName(scriptRun)}, so that script is patched");
                    scriptsToPatch = [scriptRun];
                }
                else
                {
                    report.AddManual(new ManualStep("MCSManager: open the instance, Settings, Start command. Add before -jar",
                        addArgs, cmd is null ? null : "current command: " + cmd));
                    wired = true;
                    scriptsToPatch.Clear();
                }
                break;
            }
            case PanelKind.Pterodactyl:
                report.AddManual(new ManualStep("Pterodactyl: Startup tab, Startup Command (needs an admin if it is locked). Add before -jar",
                    addArgs, $"example: java -Xms128M -XX:MaxRAMPercentage=95.0 {addArgs} -jar {{{{SERVER_JARFILE}}}}"));
                wired = true; scriptsToPatch.Clear();
                break;
            case PanelKind.Crafty:
                report.AddManual(new ManualStep("Crafty: the server's Config tab, Server Execution Command. Add before -jar",
                    addArgs, $"example: java -Xms1000M -Xmx2000M {addArgs} -jar {jarName} nogui"));
                wired = true; scriptsToPatch.Clear();
                break;
            case PanelKind.Amp:
                report.AddManual(new ManualStep("AMP: Configuration, Java and Server Startup, Additional Java arguments (or Custom JVM args)",
                    addArgs));
                wired = true; scriptsToPatch.Clear();
                break;
        }

        // start scripts in the folder
        bool usesArgFile = false;
        foreach (string script in scriptsToPatch)
        {
            ScriptPatchOutcome outcome = LaunchScripts.Patch(script, agentArgs, flag, dryRun, report);
            if (outcome is ScriptPatchOutcome.Patched or ScriptPatchOutcome.AlreadyPresent) wired = true;
            if (outcome == ScriptPatchOutcome.ArgFileOnly) usesArgFile = true;
        }

        // user_jvm_args.txt: read by "java @user_jvm_args.txt ..." (Forge/NeoForge style run scripts)
        if (info.UserJvmArgsPath is { } uja && (usesArgFile || !wired))
        {
            UserJvmArgsFile.Patch(uja, agentArgs, flag, dryRun, report);
            if (!usesArgFile) report.Warn($"{UserJvmArgsFile.FileName} was updated, but no start script here reads it. Make sure your launch uses java @{UserJvmArgsFile.FileName}.");
            wired = true;
        }

        // systemd: print only (editing units needs root and a daemon-reload)
        foreach (SystemdUnit unit in info.SystemdUnits)
        {
            string unitName = Path.GetFileName(unit.UnitPath);
            if (unit.ExecStart is { } exec && JavaCommandLine.Analyze(exec) is { JarFlagToken: >= 0 })
            {
                string updated = JavaCommandLine.InsertAgents(exec, agentArgs, flag, out bool changed)!;
                if (changed)
                {
                    report.AddManual(new ManualStep($"systemd unit {unit.UnitPath}: replace the ExecStart line with",
                        "ExecStart=" + updated, $"then run: sudo systemctl daemon-reload && sudo systemctl restart {unitName}"));
                    wired = true;
                }
                else report.Unchanged($"{unitName} already loads the agent");
            }
            else report.Info($"systemd unit {unitName} starts this server through a script" + (wired ? " that is now patched." : "."));
            if (unit.WorkingDirectory is null)
                report.AddManual(new ManualStep($"systemd unit {unit.UnitPath}: add under [Service]", $"WorkingDirectory={info.Dir}",
                    "the agent finds its jar and config/livenbt.json relative to the working directory"));
        }

        if (!wired)
        {
            report.Warn("no start script, panel or service was found that launches this server, so nothing was patched.");
            report.AddManual(new ManualStep("Your start command (panel startup field, host JVM arguments, or the command you type). Add before -jar",
                addArgs, $"full example: java -Xmx4G {addArgs} -jar {jarName} nogui"));
        }
    }

    public static InstallReport Uninstall(string serverDir, IReadOnlyCollection<string>? jarFileNames, bool dryRun,
                                          SystemLocations? sys = null, bool removeConfig = false)
    {
        var report = new InstallReport(dryRun);
        ServerInfo info = ServerInspector.Inspect(serverDir, sys);
        if (!info.Exists) { report.Error($"folder not found: {info.Dir}"); return report; }
        var names = (jarFileNames is { Count: > 0 } ? jarFileNames : ReadRecord(info.Dir)).ToList();
        if (names.Count == 0) names.Add("livenbt-agent.jar");
        report.Info($"removing {string.Join(", ", names)} from {info.Dir}");

        foreach (string script in LaunchScripts.Candidates(info.Dir))
            LaunchScripts.Unpatch(script, names, dryRun, report);
        if (info.UserJvmArgsPath is { } uja) UserJvmArgsFile.Unpatch(uja, names, dryRun, report);

        if (info.Panel is { Kind: PanelKind.McsManager, StartCommand: { } cmd })
        {
            string updated = JavaCommandLine.RemoveAgents(cmd, names, out bool changed);
            if (changed) report.AddManual(new ManualStep("MCSManager: instance Settings, Start command. Replace it with", updated));
        }
        else if (info.Panel.Kind != PanelKind.None)
            report.AddManual(new ManualStep($"{PanelName(info.Panel.Kind)}: remove from the startup command",
                string.Join(" ", names.Select(n => "-javaagent:" + n)) + " " + JavaCommandLine.ByteBuddyFlag));
        foreach (SystemdUnit unit in info.SystemdUnits)
            if (unit.ExecStart is { } exec)
            {
                string updated = JavaCommandLine.RemoveAgents(exec, names, out bool changed);
                if (changed) report.AddManual(new ManualStep($"systemd unit {unit.UnitPath}: replace the ExecStart line with",
                    "ExecStart=" + updated, "then run: sudo systemctl daemon-reload"));
            }

        foreach (string n in names)
        {
            string jar = Path.Combine(info.Dir, n);
            if (!File.Exists(jar)) continue;
            try
            {
                if (!dryRun) File.Delete(jar);
                report.Changed($"deleted {n}", jar);
            }
            catch (IOException e) { report.Error($"could not delete {n}: {e.Message} (stop the server first)"); }
        }

        string cfg = LiveNbtConfig.PathIn(info.Dir);
        if (names.Any(n => n.StartsWith("livenbt-agent", StringComparison.OrdinalIgnoreCase)) && File.Exists(cfg))
        {
            if (removeConfig) { if (!dryRun) File.Delete(cfg); report.Changed("deleted config/livenbt.json", cfg); }
            else report.Info("kept config/livenbt.json (it holds the access token; delete it to make a new one next time)");
        }
        string rec = RecordPath(info.Dir);
        if (File.Exists(rec) && !dryRun) File.Delete(rec);
        if (report.ChangeCount == 0 && report.Manual.Count == 0) report.Unchanged("nothing to remove: the agent was not installed here");
        return report;
    }

    /// <summary>Repair: scripts whose java line no longer parses are restored from their backup, then
    /// the install runs again (it is idempotent, so a healthy install is left as is).</summary>
    public static InstallReport Repair(ServerInstallOptions o)
    {
        var report = new InstallReport(o.DryRun);
        string dir = Path.GetFullPath(o.ServerDir);
        foreach (string script in LaunchScripts.Candidates(dir))
        {
            if (!File.Exists(SafeFile.BackupPathFor(script))) continue;
            bool healthy = LaunchScripts.FindJavaLines(script).Any(l => l.Launch.JarFlagToken >= 0);
            if (!healthy) LaunchScripts.RestoreBackup(script, o.DryRun, report);
        }
        report.Merge(Install(o));
        return report;
    }

    private static IReadOnlyList<string> ReadRecord(string dir)
    {
        try
        {
            string f = RecordPath(dir);
            if (!File.Exists(f)) return [];
            return JsonNode.Parse(File.ReadAllText(f))?["agents"]?.AsArray().Select(n => n!.GetValue<string>()).ToList() ?? [];
        }
        catch { return []; }
    }

    private static void WriteRecord(string dir, IEnumerable<string> agents, IReadOnlyList<string> changed, bool dryRun)
    {
        if (dryRun) return;
        try
        {
            var all = ReadRecord(dir).Concat(agents).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var obj = new JsonObject
            {
                ["agents"] = new JsonArray(all.Select(a => (JsonNode)a).ToArray()),
                ["changedFiles"] = new JsonArray(changed.Select(c => (JsonNode)Path.GetRelativePath(dir, c)).ToArray()),
                ["updated"] = DateTimeOffset.Now.ToString("o"),
            };
            SafeFile.WriteAtomic(RecordPath(dir), System.Text.Encoding.UTF8.GetBytes(obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        }
        catch { /* the record only helps uninstall pick names; never fail an install over it */ }
    }
}

/// <summary>Best-effort "is this server running right now?" check.</summary>
public static class ServerProcess
{
    public static string? LooksRunning(ServerInfo info)
    {
        string level = info.Properties.TryGetValue("level-name", out string? l) && l.Length > 0 ? l : "world";
        string lockFile = Path.Combine(info.Dir, level, "session.lock");
        if (OperatingSystem.IsWindows() && File.Exists(lockFile))
        {
            try { using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return "The server looks like it is running (its world is locked)."; }
            catch { /* no access: unknown */ }
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (string p in Directory.EnumerateDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(p), out _)) continue;
                    try
                    {
                        string? cwd = new FileInfo(Path.Combine(p, "cwd")).LinkTarget;
                        if (cwd is null || cwd.TrimEnd('/') != info.Dir.TrimEnd('/')) continue;
                        string exe = new FileInfo(Path.Combine(p, "exe")).LinkTarget ?? "";
                        if (Path.GetFileName(exe).StartsWith("java", StringComparison.Ordinal))
                            return $"A Java process (pid {Path.GetFileName(p)}) is running in this folder.";
                    }
                    catch { /* other users' processes are not readable */ }
                }
            }
            catch { /* no /proc */ }
        }
        return null;
    }
}
