using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveNBT.Setup;

public sealed class ClientInstallOptions
{
    public required IReadOnlyList<AgentSpec> Agents { get; init; }
    public ClientLocations Locations { get; init; } = ClientLocations.Default;

    /// <summary>Where the jars are copied. Null picks <see cref="ClientInstaller.DefaultAgentDir"/>.</summary>
    public string? AgentDir { get; init; }

    public bool DryRun { get; init; }

    /// <summary>The Minecraft version the agents are built for. Profiles running another version are
    /// skipped. Null falls back to every 26.x profile (the old rule, for agents of unknown version).</summary>
    public string? AgentMinecraftVersion { get; init; }

    /// <summary>Explicit profile keys to wire (from a picker). Null means choose by version.</summary>
    public IReadOnlyCollection<string>? ProfileKeys { get; init; }

    /// <summary>Is the official launcher open? Null uses a process check (Windows only).</summary>
    public Func<bool>? IsLauncherRunning { get; init; }

    public bool AddByteBuddyFlag { get; init; } = true;

    /// <summary>Write .minecraft/config/livenbt.json when the LiveNBT agent is installed.</summary>
    public bool WriteLiveNbtConfig { get; init; } = true;

    /// <summary>When the config has no token yet, use this one (the token of the app's existing
    /// local profile) so that profile keeps working. Null makes a random one.</summary>
    public string? TokenForNewConfig { get; init; }
}

/// <summary>What a client install left behind (<c>livenbt-install.json</c> in the agent folder), so a
/// later run can tell when a "Latest release" profile has moved on to a Minecraft the agent does not support.</summary>
public sealed record ClientInstallRecord(string? AgentMinecraft, DateTimeOffset InstalledAt, IReadOnlyList<string> ProfileIds)
{
    public const string FileName = "livenbt-install.json";

    public static ClientInstallRecord? TryRead(string agentDir)
    {
        try
        {
            string f = Path.Combine(agentDir, FileName);
            return File.Exists(f) ? JsonSerializer.Deserialize<ClientInstallRecord>(File.ReadAllText(f)) : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// Client install for any set of Java agent jars: copies them to a space-free folder the game can
/// read and adds <c>-javaagent</c> to the official launcher's matching profiles. Idempotent (an
/// agent already in a profile is left alone, or its path updated) and reversible.
/// </summary>
public static class ClientInstaller
{
    public const string ProfilesBackupSuffix = ".livenbt-backup";

    /// <summary>Mojang's stock profile JVM args: used only when a profile has none of its own, so
    /// adding the agent never strips the launcher's default heap and GC settings.</summary>
    public const string DefaultJvmArgs =
        "-Xmx2G -XX:+UnlockExperimentalVMOptions -XX:+UseG1GC -XX:G1NewSizePercent=20 " +
        "-XX:G1ReservePercent=20 -XX:MaxGCPauseMillis=50 -XX:G1HeapRegionSize=32M";

    /// <summary>
    /// The vanilla launcher splits javaArgs on spaces with no quote handling, so the jar folder must
    /// have no spaces. The game can always read its own game folder (the Store launcher's sandbox
    /// blocks some other paths), so that is the first choice, then %APPDATA%\LiveNBT, then C:\LiveNBT.
    /// </summary>
    public static string DefaultAgentDir(ClientLocations loc)
    {
        string[] candidates =
        [
            Path.Combine(loc.OfficialMinecraftDir, "livenbt-agents"),
            Path.Combine(loc.AppData, "LiveNBT", "agents"),
            Path.Combine(Path.GetPathRoot(loc.AppData) is { Length: > 0 } r ? r : "/", "LiveNBT", "agents"),
        ];
        return candidates.FirstOrDefault(c => !c.Contains(' ')) ?? candidates[0];
    }

    /// <summary>Whether a profile should get an agent built for <paramref name="agentMc"/>. Snapshot
    /// profiles never do; "Latest release" only while it resolves to the supported version.</summary>
    public static bool IsTarget(LauncherProfile p, string? agentMc)
    {
        if (p.TracksLatestSnapshot) return false;
        if (agentMc is not null) return MinecraftVersionComparer.Same(p.GameVersion, agentMc);
        if (p.TracksLatestRelease)
            return p.GameVersion is { } g && g.StartsWith("26.", StringComparison.Ordinal) && MinecraftVersionComparer.IsRelease(g);
        string? v = p.LastVersionId;
        return v is not null && (v.StartsWith("26.", StringComparison.Ordinal) || v.Contains("-26.", StringComparison.Ordinal));
    }

    /// <summary>True when the profile runs from its own game folder, so the agent would look for
    /// its config (and token) there instead of in the shared .minecraft one.</summary>
    public static bool HasOwnGameDir(LauncherProfile p, string minecraftDir)
    {
        if (string.IsNullOrWhiteSpace(p.GameDir)) return false;
        try
        {
            static string N(string d) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.Trim()));
            return !string.Equals(N(p.GameDir), N(minecraftDir), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch { return true; }
    }

    private static readonly string[] LauncherProcessNames = ["MinecraftLauncher", "Minecraft Launcher", "Minecraft"];

    public static bool OfficialLauncherRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return LauncherProcessNames.Any(n => Process.GetProcessesByName(n).Length > 0); }
        catch { return false; }
    }

    /// <summary>Asks the Minecraft launcher to close (like clicking its X, so it saves its profiles
    /// first) and waits for it. Returns true once it is gone. Never kills it.</summary>
    public static bool CloseOfficialLauncher(TimeSpan wait)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            foreach (string n in LauncherProcessNames)
                foreach (Process p in Process.GetProcessesByName(n))
                    try { p.CloseMainWindow(); } catch { /* exited meanwhile */ }
        }
        catch { return false; }
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < wait)
        {
            if (!OfficialLauncherRunning()) return true;
            Thread.Sleep(250);
        }
        return !OfficialLauncherRunning();
    }

    /// <summary>
    /// Launcher profiles that load the LiveNBT agent but now run another Minecraft than the one it
    /// was installed for (a "Latest release" profile after a Minecraft update). One sentence each.
    /// </summary>
    public static IReadOnlyList<string> StaleProfiles(ClientLocations loc, string? agentDir = null)
    {
        OfficialLauncherInfo launcher = ClientDetector.DetectOfficial(loc);
        ClientInstallRecord? rec = ClientInstallRecord.TryRead(agentDir ?? DefaultAgentDir(loc));
        if (rec?.AgentMinecraft is not { } mc) return [];
        bool both = launcher.HasClassicProfiles && launcher.HasStoreProfiles;
        return launcher.Profiles
            .Where(p => p.JavaArgs is { } a && JavaCommandLine.HasAgent(a, LiveNbtJar) && p.GameVersion is not null
                        && !MinecraftVersionComparer.Same(p.GameVersion, mc))
            .Select(p => $"\"{p.DisplayName}\"{(both && p.Store ? " in the Store launcher" : "")} now runs Minecraft {p.GameVersion}, " +
                         $"but the installed LiveNBT agent is for {mc}, so it will not load there. " +
                         $"Install the LiveNBT version for {p.GameVersion}, or pick Minecraft {mc} in that profile.")
            .ToList();
    }

    private const string LiveNbtJar = "livenbt-agent.jar";

    public static InstallReport Install(ClientInstallOptions o)
    {
        var report = new InstallReport(o.DryRun);
        OfficialLauncherInfo launcher = ClientDetector.DetectOfficial(o.Locations);
        string agentDir = o.AgentDir ?? DefaultAgentDir(o.Locations);
        if (agentDir.Contains(' '))
            report.Warn($"\"{agentDir}\" contains a space. The Minecraft launcher cannot pass that path to Java; move the jars to a folder without spaces.");

        // 1. jars
        var paths = new List<string>();
        foreach (AgentSpec a in o.Agents)
        {
            if (!File.Exists(a.SourceJar)) { report.Error($"agent jar not found: {a.SourceJar}"); continue; }
            AgentJarInfo ai = AgentJar.Inspect(a.SourceJar);
            if (!ai.Readable) { report.Error($"{Path.GetFileName(a.SourceJar)} is not a readable jar"); continue; }
            if (!ai.SupportsJavaAgentFlag)
            {
                // a -javaagent jar without Premain-Class stops the JVM at startup, so never wire one
                report.Warn($"skipped {Path.GetFileName(a.SourceJar)}: it has no Premain-Class, so -javaagent cannot load it " +
                            "(Minecraft would not start). Attach it to a running game instead.");
                continue;
            }
            string dst = Path.Combine(agentDir, a.FileName);
            paths.Add(dst);
            if (Path.GetFullPath(a.SourceJar) == Path.GetFullPath(dst) || (File.Exists(dst) && SafeFile.SameContent(a.SourceJar, dst)))
            {
                report.Unchanged($"{a.FileName} is already in {agentDir}");
                continue;
            }
            bool update = File.Exists(dst);
            try
            {
                if (!o.DryRun) { Directory.CreateDirectory(agentDir); File.Copy(a.SourceJar, dst, overwrite: true); }
                report.Changed(update ? $"updated {dst}" : $"agent jar -> {dst}", dst);
            }
            catch (IOException e) { report.Error($"could not write {dst}: {e.Message} (close Minecraft first: a running game keeps the jar open)"); }
        }
        if (report.HasErrors) return report;
        if (paths.Count == 0) { report.Error("none of these jars can be loaded with -javaagent"); return report; }

        // 2. LiveNBT config in the game folder (one config, one token, for every profile)
        LiveNbtConfig? shared = null;
        if (o.WriteLiveNbtConfig && o.Agents.Any(a => a.IsLiveNbt))
            shared = LiveNbtConfig.Ensure(launcher.MinecraftDir, null, null, o.DryRun, report, o.TokenForNewConfig);
        string sharedPath = LiveNbtConfig.PathIn(launcher.MinecraftDir);
        // the launcher splits javaArgs on spaces, so a path with a space cannot go on the line
        string? configArg = shared is not null && !sharedPath.Contains(' ') ? JavaCommandLine.PropertyArg(LiveNbtConfig.ConfigProperty, sharedPath) : null;

        // 3. launcher profiles
        string manualArgs = string.Join(" ", paths.Select(JavaCommandLine.AgentArg)) + (o.AddByteBuddyFlag ? " " + JavaCommandLine.ByteBuddyFlag : "");
        var wiredProfiles = new List<LauncherProfile>();
        int wired = PatchProfiles(o, launcher, paths, shared, report, wiredProfiles);
        if (wired == 0)
            report.AddManual(new ManualStep("Minecraft Launcher: Installations, your profile's ... menu, Edit, More options, JVM arguments. Add at the end",
                manualArgs, JoinNotes(o.AgentMinecraftVersion is { } v ? $"use a profile that runs Minecraft {v}" : null,
                    configArg is not null ? $"if that installation has its own game directory, also add {configArg} so it uses the same token" : null)));
        else if (!o.DryRun)
            WriteRecord(agentDir, o.AgentMinecraftVersion, wiredProfiles, report);

        // 4. other launchers: print only. Their instances have their own game folders, so the line
        // also points the agent at the shared config (the same token as the official launcher).
        foreach (ThirdPartyInstance inst in ClientDetector.DetectThirdParty(o.Locations))
        {
            bool match = o.AgentMinecraftVersion is { } want
                ? MinecraftVersionComparer.Same(inst.MinecraftVersion, want)
                : inst.MinecraftVersion?.StartsWith("26.", StringComparison.Ordinal) == true;
            if (!match) continue;
            report.AddManual(new ManualStep($"{inst.LauncherName}, instance \"{inst.Name}\" (Minecraft {inst.MinecraftVersion}): {inst.SettingsPath}",
                configArg is null ? manualArgs : manualArgs + " " + configArg,
                shared is not null && configArg is null
                    ? $"that instance makes its own token in {LiveNbtConfig.PathIn(inst.GameDir)}; copy the token from {sharedPath} into it"
                    : null));
        }
        return report;
    }

    private static string? JoinNotes(params string?[] notes) =>
        notes.OfType<string>().ToList() is { Count: > 0 } l ? string.Join("; ", l) : null;

    private static string Label(LauncherProfile p, OfficialLauncherInfo launcher) =>
        $"\"{p.DisplayName}\" (Minecraft {p.GameVersion ?? "?"}" +
        (launcher.HasClassicProfiles && launcher.HasStoreProfiles && p.Store ? ", Store launcher" : "") + ")";

    /// <summary>The quoted name, marked when the same name could be in both launchers' files.</summary>
    private static string Name(LauncherProfile p, OfficialLauncherInfo launcher) =>
        $"\"{p.DisplayName}\"" + (launcher.HasClassicProfiles && launcher.HasStoreProfiles && p.Store ? " in the Store launcher" : "");

    private static int PatchProfiles(ClientInstallOptions o, OfficialLauncherInfo launcher, IReadOnlyList<string> agentPaths,
                                     LiveNbtConfig? shared, InstallReport report, List<LauncherProfile> wiredProfiles)
    {
        if (!launcher.HasProfiles)
        {
            report.Warn($"no {OfficialLauncherInfo.ClassicProfilesName} or {OfficialLauncherInfo.StoreProfilesName} in {launcher.MinecraftDir}: " +
                        "the Minecraft launcher is not set up here. Open it once, then run this again.");
            return 0;
        }
        report.Info($"found {launcher.LauncherDescription}");
        if ((o.IsLauncherRunning ?? OfficialLauncherRunning)())
        {
            report.LauncherWasOpen = true;
            report.Warn("the Minecraft launcher is open. It rewrites its profiles from memory when it closes, which would undo the change. " +
                        "Close it and run this again (or add the line below by hand).");
            return 0;
        }

        string sharedPath = LiveNbtConfig.PathIn(launcher.MinecraftDir);
        int wired = 0, skipped = 0;
        var leftAlone = new List<string>();
        var followsLatest = new List<string>();
        foreach (string file in launcher.ProfilesFiles)
        {
            bool store = OfficialLauncherInfo.IsStoreFile(file);
            string fileName = Path.GetFileName(file);
            JsonNode? root;
            try { root = JsonNode.Parse(File.ReadAllText(file)); }
            catch (Exception e) { report.Error($"{fileName} is unreadable: {e.Message}"); continue; }
            if (root?["profiles"] is not JsonObject profiles) { report.Warn($"{fileName} has no profiles"); continue; }

            int changed = 0;
            foreach (LauncherProfile p in launcher.Profiles.Where(p => p.Store == store))
            {
                bool picked = o.ProfileKeys is not null ? o.ProfileKeys.Contains(p.Id) : IsTarget(p, o.AgentMinecraftVersion);
                if (p.TracksLatestSnapshot)
                {
                    // never, even when picked: the next snapshot can change any class the agent hooks
                    if (picked || p.GameVersion?.StartsWith("26.", StringComparison.Ordinal) == true)
                        leftAlone.Add($"{Name(p, launcher)} (snapshots are not supported)");
                    continue;
                }
                if (!picked)
                {
                    if (p.GameVersion?.StartsWith("26.", StringComparison.Ordinal) == true && o.AgentMinecraftVersion is not null)
                    {
                        skipped++;
                        leftAlone.Add($"{Name(p, launcher)} (Minecraft {p.GameVersion})");
                    }
                    continue;
                }
                if (profiles[p.Key] is not JsonObject node) continue;
                string existing = p.JavaArgs ?? "";

                // an agent with the same file name but another path (an older install location): move it
                string updated = existing;
                foreach (string path in agentPaths)
                {
                    string name = Path.GetFileName(path);
                    bool samePath = JavaCommandLine.Tokenize(updated).Any(t => JavaCommandLine.AgentPathOf(t) is { } ap &&
                        string.Equals(ap, path, StringComparison.OrdinalIgnoreCase));
                    if (JavaCommandLine.HasAgent(updated, name) && !samePath)
                        updated = JavaCommandLine.RemoveAgents(updated, [name], out _);
                }
                string baseArgs = existing.Length == 0 ? DefaultJvmArgs : updated;
                string result = JavaCommandLine.AppendAgents(baseArgs, agentPaths, o.AddByteBuddyFlag, out _);

                // a profile with its own game directory would read (and create) its own config with
                // another token: point it at the shared one, or copy the token there if the path has a space
                if (shared is not null && HasOwnGameDir(p, launcher.MinecraftDir))
                {
                    if (!sharedPath.Contains(' '))
                        result = JavaCommandLine.AppendProperty(result, LiveNbtConfig.ConfigProperty, sharedPath, out _);
                    else
                        LiveNbtConfig.Mirror(p.GameDir!, shared, o.DryRun, report);
                }

                wired++;
                wiredProfiles.Add(p);
                if (result == existing) { report.Unchanged($"profile {Label(p, launcher)} already loads the agent"); continue; }
                node["javaArgs"] = result;
                changed++;
                report.Changed($"wired profile {Label(p, launcher)}", file);
                if (p.TracksLatestRelease) followsLatest.Add(Name(p, launcher));
            }

            if (changed > 0)
            {
                if (!o.DryRun)
                {
                    string backup = file + ProfilesBackupSuffix;
                    if (!File.Exists(backup)) File.Copy(file, backup);
                    SafeFile.WriteAtomic(file, SafeFile.JsonBytes(root!));
                }
                report.Info($"{(o.DryRun ? "would patch" : "patched")} {fileName} ({OfficialLauncherInfo.LauncherNameFor(file)}): {changed} profile(s)");
            }
        }
        if (followsLatest.Count > 0)
            report.Warn($"{string.Join(" and ", followsLatest)} follow{(followsLatest.Count == 1 ? "s" : "")} the newest Minecraft release " +
                        $"(now {o.AgentMinecraftVersion ?? launcher.LatestRelease}). After a Minecraft update {(followsLatest.Count == 1 ? "it starts" : "they start")} " +
                        "without LiveNBT until you install the matching version; this setup warns you then.");
        if (leftAlone.Count > 0)
            report.Skipped("left alone: " + string.Join(", ", leftAlone) + (o.AgentMinecraftVersion is { } am ? $"; this agent is for Minecraft {am}" : ""));
        if (wired == 0)
            report.Warn(o.AgentMinecraftVersion is { } v
                ? $"no launcher profile runs Minecraft {v}." + (skipped > 0 ? "" : " Create one in the launcher (Installations, New installation) and run this again.")
                : "no launcher profile runs Minecraft 26.x.");
        return wired;
    }

    private static void WriteRecord(string agentDir, string? agentMc, List<LauncherProfile> wired, InstallReport report)
    {
        try
        {
            var rec = new ClientInstallRecord(agentMc, DateTimeOffset.UtcNow, wired.Select(p => p.Id).ToList());
            SafeFile.WriteAtomic(Path.Combine(agentDir, ClientInstallRecord.FileName),
                System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rec, SafeFile.JsonOptions)));
        }
        catch (Exception e) { report.Info($"could not save the install record ({e.Message}); later version checks are skipped"); }
    }

    /// <summary>Removes the agents (and the shared-config argument) from every profile in both
    /// profile files and deletes the jars from the agent folder. A profile that had no JVM args
    /// before the install gets the launcher defaults back.</summary>
    public static InstallReport Uninstall(ClientLocations loc, IReadOnlyCollection<string> jarFileNames, bool dryRun,
                                          string? agentDir = null, Func<bool>? isLauncherRunning = null)
    {
        var report = new InstallReport(dryRun);
        OfficialLauncherInfo launcher = ClientDetector.DetectOfficial(loc);
        bool liveNbt = jarFileNames.Any(n => n.StartsWith("livenbt-agent", StringComparison.OrdinalIgnoreCase));
        if (launcher.HasProfiles)
        {
            if ((isLauncherRunning ?? OfficialLauncherRunning)())
            {
                report.LauncherWasOpen = true;
                report.Warn("the Minecraft launcher is open; close it and run this again so it does not restore the old profiles.");
            }
            else
                foreach (string file in launcher.ProfilesFiles)
                {
                    JsonNode? root;
                    try { root = JsonNode.Parse(File.ReadAllText(file)); }
                    catch (Exception e) { report.Error($"{Path.GetFileName(file)} is unreadable: {e.Message}"); continue; }
                    JsonObject? backupProfiles = null;
                    try
                    {
                        string bak = file + ProfilesBackupSuffix;
                        if (File.Exists(bak)) backupProfiles = JsonNode.Parse(File.ReadAllText(bak))?["profiles"] as JsonObject;
                    }
                    catch { /* no usable backup */ }
                    int changed = 0;
                    if (root?["profiles"] is JsonObject profiles)
                        foreach ((string key, JsonNode? n) in profiles.ToList())
                        {
                            if (n is not JsonObject p || p["javaArgs"] is not JsonValue jv || !jv.TryGetValue(out string? args)) continue;
                            string updated = JavaCommandLine.RemoveAgents(args, jarFileNames, out bool c);
                            if (!c) continue;
                            if (liveNbt) updated = JavaCommandLine.RemoveProperty(updated, LiveNbtConfig.ConfigProperty, out _);
                            bool hadNone = backupProfiles?[key] is JsonObject bp && bp["javaArgs"] is null;
                            if (hadNone && updated.Trim() == DefaultJvmArgs) p.Remove("javaArgs");
                            else p["javaArgs"] = updated;
                            changed++;
                            string type = p["type"]?.GetValue<string>() ?? "";
                            string name = p["name"]?.GetValue<string>() is { Length: > 0 } nm ? nm
                                : type == "latest-release" ? "Latest release" : type == "latest-snapshot" ? "Latest snapshot" : key;
                            report.Changed($"removed the agent from profile \"{name}\"" +
                                           (OfficialLauncherInfo.IsStoreFile(file) && launcher.HasClassicProfiles ? " (Store launcher)" : ""), file);
                        }
                    if (changed > 0 && !dryRun)
                        SafeFile.WriteAtomic(file,
                            SafeFile.JsonBytes(root!));
                }
        }
        string dir = agentDir ?? DefaultAgentDir(loc);
        foreach (string n in jarFileNames)
        {
            string jar = Path.Combine(dir, n);
            if (!File.Exists(jar)) continue;
            try { if (!dryRun) File.Delete(jar); report.Changed($"deleted {jar}", jar); }
            catch (IOException e) { report.Error($"could not delete {jar}: {e.Message} (close Minecraft first)"); }
        }
        string record = Path.Combine(dir, ClientInstallRecord.FileName);
        if (liveNbt && File.Exists(record))
            try { if (!dryRun) File.Delete(record); } catch (IOException) { /* a harmless leftover */ }
        if (report.ChangeCount == 0 && !report.HasErrors) report.Unchanged("nothing to remove: no launcher profile loads these agents");
        return report;
    }
}
