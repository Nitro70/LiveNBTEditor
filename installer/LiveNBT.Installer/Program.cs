using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiveNBT.Setup;

namespace LiveNBT.Installer;

/// <summary>
/// LiveNBT Setup: a friendly console wizard (Windows and Linux) that installs the LiveNBT agent into
/// this PC's Minecraft launcher or into a server folder, picks the right release for the detected
/// game version from GitHub, patches the launch command where it can and prints the exact line to
/// add where it cannot. Every step also has a flag for non-interactive use; <c>--dry-run</c>
/// previews every change without writing anything.
/// </summary>
internal static class Program
{
    private const string AgentResource = "LiveNBT.Installer.Resources.livenbt-agent.jar";
    private const string ManifestResource = "LiveNBT.Installer.Resources.livenbt-release.json";
    private const string AgentFileName = "livenbt-agent.jar";

    private static Options _o = new();

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* redirected console */ }
        try { _o = Options.Parse(args); }
        catch (ArgumentException e)
        {
            Ui.Bad(e.Message);
            Options.PrintUsage();
            return 2;
        }
        if (_o.Help) { Options.PrintUsage(); return 0; }
        _launcherOverride = _o.LauncherState switch { "open" => true, "closed" => false, _ => null };

        Ui.Title($"LiveNBT Setup {SetupVersion()}");
        if (_o.DryRun) Ui.Warn("dry run: nothing will be written");

        int code;
        try
        {
            code = await RunAsync();
        }
        catch (Exception e)
        {
            Console.WriteLine();
            Ui.Bad("Setup failed: " + e.Message);
            code = 1;
        }
        Ui.Pause(_o.Yes || _o.DryRun);
        return code;
    }

    private static async Task<int> RunAsync()
    {
        if (_o.ListVersions) { await ShowVersionsOnlyAsync(); return 0; }
        if (_o.ServerDir is not null)
            return _o.Uninstall ? ServerUninstall(_o.ServerDir) : await ServerFlowAsync(_o.ServerDir, _o.Repair);
        if (_o.Client)
            return _o.Uninstall ? ClientUninstall() : await ClientFlowAsync();

        if (!Ui.CanAsk || (!Ui.Interactive && _o.Yes))
        {
            // double-click compatibility: no flags and nobody to ask means the classic client install
            if (OperatingSystem.IsWindows()) return _o.Uninstall ? ClientUninstall() : await ClientFlowAsync();
            Ui.Warn("nothing to do: pass --server <folder> (or --client).");
            Options.PrintUsage();
            return 2;
        }

        while (true)
        {
            Ui.Section("What do you want to do?");
            Ui.Dim("LiveNBT Setup installs the LiveNBT agent into Minecraft (this PC or a server) and sets up -javaagent for you.");
            string[] menu =
            [
                "Install on this PC (Minecraft launcher)",
                "Install into a server folder",
                "Repair or uninstall",
                "Show all LiveNBT versions",
            ];
            int choice = Ui.Menu("Choose", menu, OperatingSystem.IsWindows() ? 0 : 1);
            switch (choice)
            {
                case -1: return 0;
                case 0: return await ClientFlowAsync();
                case 1: return await ServerFlowAsync(null, repair: false);
                case 2:
                {
                    Ui.Section("Repair or uninstall");
                    int r = Ui.Menu("Choose", ["Repair a server folder", "Uninstall from a server folder",
                                               "Repair this PC (run the client install again)", "Uninstall from this PC"], 0);
                    if (r == 0) return await ServerFlowAsync(null, repair: true);
                    if (r == 1) return ServerUninstall(AskServerFolder());
                    if (r == 2) return await ClientFlowAsync();
                    if (r == 3) return ClientUninstall();
                    continue;
                }
                case 3: await ShowVersionsOnlyAsync(); continue;
            }
        }
    }

    // ------------------------------------------------------------------ client

    private static ClientLocations ClientLoc()
    {
        string? mc = _o.MinecraftDir is { } m ? Path.GetFullPath(Ui.CleanPath(m)) : null;
        if (_o.UserRoot is { } root) return ClientLocations.UnderRoot(Path.GetFullPath(Ui.CleanPath(root)), mc);
        return mc is null ? ClientLocations.Default : new ClientLocations { MinecraftDir = mc };
    }

    private static async Task<int> ClientFlowAsync()
    {
        const int total = 3;
        ClientLocations loc = ClientLoc();
        Ui.Step(1, total, "Find Minecraft on this PC");
        OfficialLauncherInfo launcher = ClientDetector.DetectOfficial(loc);
        string? game = _o.Mc ?? DescribeClient(launcher, loc);

        Ui.Step(2, total, "Choose the LiveNBT version");
        AgentSource? source = await ChooseVersionAsync(game);
        if (source is null) return 1;

        Ui.Step(3, total, "Install");
        if (!EnsureLauncherClosed(launcher)) return 0;

        // the app's existing local profile keeps its token: a fresh game config adopts it
        string appDir = _o.AppDir ?? Path.Combine(loc.AppData, "LiveNBT");
        string appProfiles = Path.Combine(appDir, "profiles.json");
        int port = LiveNbtConfig.TryRead(launcher.MinecraftDir)?.Port ?? LiveNbtConfig.DefaultPort;
        string? adopt = OperatingSystem.IsWindows()
            ? ConnectionProfiles.TokenToAdopt(ConnectionProfiles.Read(appProfiles), AppProfileName, LiveNbtConfig.Loopback, port) : null;
        ClientInstallOptions Opts(bool dry) => new()
        {
            Agents = [new AgentSpec(source.JarPath, AgentFileName)],
            Locations = loc,
            AgentDir = _o.AgentDir,
            DryRun = dry,
            AgentMinecraftVersion = source.Minecraft,
            IsLauncherRunning = LauncherRunning,
            TokenForNewConfig = adopt,
        };

        // B22: show the plan first and ask once (a dry run is the plan; --yes skips the question)
        bool planned = !_o.DryRun && !_o.Yes && Ui.CanAsk;
        if (planned)
        {
            InstallReport plan = ClientInstaller.Install(Opts(dry: true));
            Ui.Dim("This will change (nothing is written yet):");
            PrintCompact(plan, planOnly: true);
            if (plan.HasErrors) { Summary(plan); return 1; }
            Ui.Dim(AntivirusNote);
            if (!Ui.Confirm($"Install {source.Label}?")) return 0;
        }
        else if (!_o.DryRun) Ui.Dim(AntivirusNote);

        InstallReport report = ClientInstaller.Install(Opts(_o.DryRun));
        PrintCompact(report, afterPlan: planned);

        LiveNbtConfig? cfg = LiveNbtConfig.TryRead(launcher.MinecraftDir);
        if (OperatingSystem.IsWindows() && !report.HasErrors)
        {
            if (cfg is not null) WriteAppProfile(appProfiles, cfg.Token, cfg.Port);
            else Ui.Dim("(dry run) the app would get a connection profile for this game");
            if (!_o.NoApp) InstallApp(appDir, loc);
        }

        Summary(report);
        bool officialByHand = report.Manual.Any(m => m.Where.StartsWith("Minecraft Launcher", StringComparison.Ordinal));
        string connect = "open a world, then click Connect in the LiveNBT app.";
        if (!report.HasErrors)
            Next(report.LauncherWasOpen ? "close the Minecraft launcher and run this setup again (or paste the line above into your profile)."
                : officialByHand ? "paste the line above where it says, start Minecraft, " + connect
                : report.Manual.Count > 0 ? $"start Minecraft {source.Minecraft} from the launcher and {connect} (Other launchers: paste the line above first.)"
                : $"start Minecraft {source.Minecraft} from the launcher and {connect}");
        return report.HasErrors ? 1 : 0;
    }

    private const string AppProfileName = "Singleplayer";

    private const string AntivirusNote =
        "If your antivirus asks about LiveNBT-Setup, choose Allow: it only copies livenbt-agent.jar and adds one startup argument to Minecraft.";

    private static bool? _launcherOverride;

    /// <summary>The launcher check, or the --launcher-state test override (so a test run never looks
    /// at, or closes, the real launcher).</summary>
    private static bool LauncherRunning() => _launcherOverride ?? ClientInstaller.OfficialLauncherRunning();

    /// <summary>B22: when the launcher is open, offer to close it (it saves its profiles as it
    /// closes) instead of giving up. Returns false when the user chose to stop.</summary>
    private static bool EnsureLauncherClosed(OfficialLauncherInfo launcher)
    {
        if (!launcher.HasProfiles || !LauncherRunning()) return true;
        Ui.Warn("The Minecraft launcher is open. It saves its profiles when it closes, which would undo the change.");
        int pick;
        if (_o.CloseLauncher) pick = 0;
        else if (!Ui.CanAsk || _o.Yes) return true;   // the report explains, and prints the line to add by hand
        else pick = Ui.Menu("Choose", ["Close the launcher for me and continue", "I closed it myself, continue",
                                        "Leave it open and show me the line to add by hand"], 0);
        if (pick < 0) return false;
        if (pick == 0)
        {
            Ui.Dim("asking the launcher to close...");
            bool closed;
            if (_launcherOverride is not null) { _launcherOverride = false; closed = true; }   // test run: never touch a real process
            else closed = ClientInstaller.CloseOfficialLauncher(TimeSpan.FromSeconds(15));
            if (closed) Ui.Good("the launcher is closed");
            else Ui.Warn("the launcher did not close (it may be in the system tray). Close it there, then run this again.");
        }
        return true;
    }

    /// <summary>Prints what was found; returns the game version of the most recently played profile.</summary>
    private static string? DescribeClient(OfficialLauncherInfo launcher, ClientLocations loc)
    {
        if (!launcher.Exists) { Ui.Warn($"no Minecraft folder at {launcher.MinecraftDir}"); }
        else
        {
            Ui.Info($"Minecraft folder: {launcher.MinecraftDir}");
            Ui.Info(launcher.HasProfiles
                ? $"launcher: {launcher.LauncherDescription}, {launcher.Profiles.Count} profiles, {launcher.Versions.Count} installed versions"
                : "no launcher profiles yet: open the Minecraft launcher once, then run this again");
        }
        var others = ClientDetector.DetectThirdParty(loc);
        if (others.Count > 0)
            Ui.Info("also found: " + string.Join(", ", others.Select(i => $"{i.LauncherName} \"{i.Name}\"" + (i.MinecraftVersion is { } v ? $" ({v})" : ""))));
        foreach (string stale in ClientInstaller.StaleProfiles(loc, _o.AgentDir)) Ui.Warn(stale);

        LauncherProfile? recent = launcher.MostRecentProfile;
        if (recent?.GameVersion is { } game)
        {
            Ui.Good($"detected game: Minecraft {game} (profile \"{recent.DisplayName}\", last played {recent.LastUsed?.ToLocalTime():yyyy-MM-dd})");
            return game;
        }
        if (launcher.LatestRelease is { } latest) { Ui.Good($"detected game: Minecraft {latest} (newest installed release)"); return latest; }
        Ui.Warn("could not tell which Minecraft version you play; every version is shown as unknown");
        return null;
    }

    private static int ClientUninstall()
    {
        ClientLocations loc = ClientLoc();
        Ui.Section("Uninstall from this PC");
        OfficialLauncherInfo launcher = ClientDetector.DetectOfficial(loc);
        if (!EnsureLauncherClosed(launcher)) return 0;
        if (!ConfirmOrYes("Remove the LiveNBT agent from your Minecraft launcher profiles?")) return 0;
        InstallReport r = ClientInstaller.Uninstall(loc, [AgentFileName], _o.DryRun, _o.AgentDir, LauncherRunning);
        PrintCompact(r);
        if (OperatingSystem.IsWindows())
        {
            string lnk = Path.Combine(StartMenuDir(loc), "LiveNBT.lnk");
            if (File.Exists(lnk))
            {
                try
                {
                    if (!_o.DryRun) File.Delete(lnk);
                    Ui.ReportLine(new ReportLine(ReportKind.Changed, (_o.DryRun ? "(dry run) " : "") + "removed the Start menu shortcut"));
                }
                catch (IOException e) { Ui.Warn("could not remove the Start menu shortcut: " + e.Message); }
            }
        }
        Summary(r);
        Next(r.LauncherWasOpen ? "close the Minecraft launcher and run the uninstall again."
            : $"you are done. The desktop app and its profiles stay; delete {_o.AppDir ?? Path.Combine(loc.AppData, "LiveNBT")} to remove them too.");
        return r.HasErrors ? 1 : 0;
    }

    // ------------------------------------------------------------------ server

    private static SystemLocations SystemLoc() => new()
    {
        SystemdUnitDirs = _o.SystemdDir is { } s ? [s] : SystemLocations.Default.SystemdUnitDirs,
        McsManagerDataDirs = _o.McsManagerData is { } m ? [m] : SystemLocations.Default.McsManagerDataDirs,
    };

    private static string AskServerFolder()
    {
        for (int attempt = 0; ; attempt++)
        {
            if (attempt >= 5) throw new InvalidOperationException("no server folder given");
            Ui.Info("Drag the server folder into this window, or type or paste its path, then press Enter.");
            string raw = Ui.Ask("Server folder", Directory.GetCurrentDirectory());
            string dir = Ui.CleanPath(raw);
            if (Directory.Exists(dir)) return Path.GetFullPath(dir);
            if (File.Exists(dir)) return Path.GetDirectoryName(Path.GetFullPath(dir))!;   // dropped the jar or a script
            Ui.Warn($"not a folder: {dir}");
        }
    }

    private static async Task<int> ServerFlowAsync(string? dir, bool repair)
    {
        const int total = 4;
        Ui.Step(1, total, "Choose the server folder");
        dir = dir is null ? AskServerFolder() : Path.GetFullPath(Ui.CleanPath(dir));
        if (!Directory.Exists(dir)) { Ui.Bad($"folder not found: {dir}"); return 1; }
        SystemLocations sys = SystemLoc();
        ServerInfo info = ServerInspector.Inspect(dir, sys);
        DescribeServer(info);
        string? game = _o.Mc ?? info.MinecraftVersion;

        Ui.Step(2, total, "Choose the LiveNBT version");
        AgentSource? source = await ChooseVersionAsync(game);
        if (source is null) return 1;

        Ui.Step(3, total, "Network: who may connect");
        (string bind, int port) = ChooseNetwork(info);

        Ui.Step(4, total, repair ? "Repair" : "Install");
        ServerInstallOptions Opts(bool dry) => new()
        {
            ServerDir = dir,
            Agents = [new AgentSpec(source.JarPath, AgentFileName)],
            DryRun = dry,
            Bind = bind,
            Port = port,
            AgentMinecraftVersion = source.Minecraft,
            System = sys,
        };
        InstallReport Run(bool dry) => repair ? ServerInstaller.Repair(Opts(dry)) : ServerInstaller.Install(Opts(dry));

        // B22: the plan first (with the edited start-script line), then one question
        bool planned = !_o.DryRun && !_o.Yes && Ui.CanAsk;
        if (planned)
        {
            InstallReport plan = Run(dry: true);
            Ui.Dim("This will change (nothing is written yet):");
            PrintCompact(plan, planOnly: true);
            if (plan.HasErrors) { Summary(plan); return 1; }
            Ui.Dim(AntivirusNote);
            if (!Ui.Confirm($"{(repair ? "Repair" : "Install")} {source.Label} in this folder?")) return 0;
        }
        else if (!_o.DryRun) Ui.Dim(AntivirusNote);
        InstallReport report = Run(_o.DryRun);
        PrintCompact(report, afterPlan: planned);
        Summary(report);

        if (!report.HasErrors)
        {
            LiveNbtConfig? cfg = LiveNbtConfig.TryRead(dir);
            Ui.Section("Connect from the LiveNBT app");
            string host = bind is LiveNbtConfig.AllInterfaces or LiveNbtConfig.Loopback
                ? NetworkInfo.LanAddresses().FirstOrDefault() ?? "<this server's IP>" : bind;
            if (bind == LiveNbtConfig.Loopback)
            {
                Ui.Info("Only programs on this machine can connect. From another PC, tunnel first:");
                Ui.Line($"    ssh -L {port}:127.0.0.1:{port} <user>@{host}", ConsoleColor.White);
                host = "127.0.0.1";
            }
            Ui.Info($"In the app: Profiles, Add. Host {host}, port {port}, token:");
            ShowToken(cfg?.Token, LiveNbtConfig.PathIn(dir));
            Next(report.Manual.Count > 0
                ? "paste the line above where it says, restart the server, then add the profile in the app and click Connect."
                : "restart the server, then add the profile in the app and click Connect.");
        }
        return report.HasErrors ? 1 : 0;
    }

    /// <summary>C42: the token is masked unless --show-token is given or the user asks for it.</summary>
    private static void ShowToken(string? token, string configPath)
    {
        if (token is null) { Ui.Line("    (a new token is written when you run without --dry-run)", ConsoleColor.White); return; }
        bool full = _o.ShowToken || (Ui.Interactive && !_o.Yes && Ui.Confirm($"Show the full token ({LiveNbtConfig.Mask(token)})?", defaultYes: false));
        Ui.Line("    " + (full ? token : LiveNbtConfig.Mask(token)), ConsoleColor.White);
        if (!full) Ui.Dim($"(hidden: run with --show-token to print it, or read \"token\" in {configPath})");
    }

    private static void DescribeServer(ServerInfo info)
    {
        Ui.Info($"folder: {info.Dir}");
        if (info.ServerJar is { } j)
            Ui.Good($"server jar: {Path.GetFileName(j.Path)}" + (j.MinecraftVersion is { } v ? $", Minecraft {v}" : ", version unknown"));
        else Ui.Warn("no Minecraft server jar found here");
        foreach (string s in info.ScriptLaunches.Select(s => Path.GetFileName(s.ScriptPath)).Distinct())
            Ui.Info($"start script: {s}");
        if (info.UserJvmArgsPath is not null) Ui.Info($"JVM args file: {UserJvmArgsFile.FileName}");
        if (info.Panel.Kind != PanelKind.None)
            Ui.Info($"panel: {ServerInstaller.PanelName(info.Panel.Kind)}" + (info.Panel.InstanceName is { } n ? $", instance \"{n}\"" : "")
                    + (info.Panel.StartCommand is { } c ? $", start command: {c}" : ""));
        foreach (SystemdUnit u in info.SystemdUnits) Ui.Info($"systemd unit: {u.UnitPath}");
        if (info.ExistingConfig is { } cfg) Ui.Info($"existing LiveNBT config: bind {cfg.Bind}, port {cfg.Port} (its token is kept)");
        if (info.InstalledAgents.Count > 0) Ui.Info($"agents already here: {string.Join(", ", info.InstalledAgents)}");
        if (info.ServerPort is { } p) Ui.Dim($"Minecraft port: {p}");
    }

    private static (string Bind, int Port) ChooseNetwork(ServerInfo info)
    {
        string? existing = info.ExistingConfig?.Bind;
        int port = _o.Port ?? info.ExistingConfig?.Port ?? LiveNbtConfig.DefaultPort;
        IReadOnlyList<string> lan = NetworkInfo.LanAddresses();
        string bind;
        if (_o.Bind is { } b)
        {
            bind = b.ToLowerInvariant() switch
            {
                "loopback" or "local" or "localhost" => LiveNbtConfig.Loopback,
                "all" or "any" => LiveNbtConfig.AllInterfaces,
                "lan" => lan.FirstOrDefault() ?? throw new InvalidOperationException("--bind lan: no LAN address found on this machine"),
                _ => b,
            };
        }
        else if (!Ui.CanAsk || _o.Yes)
        {
            bind = existing ?? LiveNbtConfig.Loopback;
            if (existing is null) Ui.Dim("using 127.0.0.1 (pass --bind lan to let other PCs on your network connect)");
        }
        else
        {
            var options = new List<string> { "This machine only (127.0.0.1): safest, use an SSH tunnel from other PCs" };
            var values = new List<string> { LiveNbtConfig.Loopback };
            foreach (string ip in lan) { options.Add($"My local network ({ip}): other PCs on the LAN can connect"); values.Add(ip); }
            options.Add("Every network (0.0.0.0): only behind a firewall");
            values.Add(LiveNbtConfig.AllInterfaces);
            options.Add("Type another address");
            values.Add("");
            int def = existing is not null && values.IndexOf(existing) is >= 0 and var ei ? ei : lan.Count > 0 ? 1 : 0;
            int pick = Ui.Menu("Bind", options, def, allowExit: false);
            bind = values[pick].Length > 0 ? values[pick] : Ui.Ask("Address", existing ?? LiveNbtConfig.Loopback);
            string ps = Ui.Ask("LiveNBT port", port.ToString());
            if (!int.TryParse(ps, out port) || port is < 1 or > 65535) { Ui.Warn("not a port; keeping " + LiveNbtConfig.DefaultPort); port = LiveNbtConfig.DefaultPort; }
        }
        if (NetworkInfo.BindWarning(bind, port) is { } w) Ui.Warn(w);
        Ui.Info($"LiveNBT will listen on {bind}:{port}");
        return (bind, port);
    }

    private static int ServerUninstall(string dir)
    {
        dir = Path.GetFullPath(Ui.CleanPath(dir));
        Ui.Section("Uninstall from a server folder");
        if (!ConfirmOrYes($"Remove the LiveNBT agent from {dir}?")) return 0;
        InstallReport r = ServerInstaller.Uninstall(dir, [AgentFileName], _o.DryRun, SystemLoc(), _o.RemoveConfig);
        PrintCompact(r);
        Summary(r);
        if (!r.HasErrors) Next(r.Manual.Count > 0 ? "make the change above, then restart the server." : "restart the server.");
        return r.HasErrors ? 1 : 0;
    }

    // ------------------------------------------------------------------ versions

    private sealed record AgentSource(string JarPath, string Label, string? Minecraft, string? Tag);

    private sealed record Choice(string Row, ReleaseInfo? Release, bool Embedded, SupportStatus Status);

    private static ReleaseManifest? EmbeddedManifest()
    {
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream(ManifestResource);
        if (s is null) return null;
        using var r = new StreamReader(s);
        return ReleaseManifest.Parse(r.ReadToEnd());
    }

    private static bool HasEmbeddedJar() => Assembly.GetExecutingAssembly().GetManifestResourceInfo(AgentResource) is not null;

    private static string ExtractEmbeddedJar()
    {
        string dir = Path.Combine(CacheDir(), "embedded");
        Directory.CreateDirectory(dir);
        string dst = Path.Combine(dir, AgentFileName);
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(AgentResource)!;
        using (FileStream fs = File.Create(dst)) s.CopyTo(fs);
        return dst;
    }

    private static string CacheDir() => GitHubReleases.DefaultCacheDir() is { Length: > 0 } c ? c : Path.Combine(Path.GetTempPath(), "LiveNBT");

    private static async Task<ReleaseFeed?> FetchFeedAsync()
    {
        if (_o.Offline) { Ui.Dim("offline mode: not asking GitHub"); return null; }
        Ui.Dim("checking GitHub for LiveNBT releases...");
        ReleaseFeed feed = await new GitHubReleases().GetAsync(forceRefresh: _o.Refresh);
        if (feed.Error is { } e) Ui.Warn(e + (feed.Source == FeedSource.StaleCache ? $" Showing the list saved at {feed.FetchedAt?.ToLocalTime():HH:mm}." : ""));
        else if (feed.Source == FeedSource.Cache) Ui.Dim($"(list from {feed.FetchedAt?.ToLocalTime():HH:mm}, refreshed every 10 minutes)");
        return feed;
    }

    private static List<Choice> BuildChoices(ReleaseFeed? feed, string? game)
    {
        var list = new List<Choice>();
        ReleaseManifest? em = EmbeddedManifest();
        if (HasEmbeddedJar())
        {
            (SupportStatus st, string text) = em?.Minecraft is { } emc
                ? game is null ? (SupportStatus.Unknown, $"for {emc}")
                  : MinecraftVersionComparer.Same(emc, game) ? (SupportStatus.Supported, "Supported") : (SupportStatus.NotSupported, $"Not supported (you have {game})")
                : (SupportStatus.Unknown, "Minecraft version unknown");
            list.Add(new Choice(Row("built-in", em?.Version is { } v ? "v" + v.TrimStart('v') : "this setup", em?.Minecraft ?? "?", text, "in this installer"), null, true, st));
        }
        foreach (ReleaseInfo r in feed?.Releases ?? [])
        {
            (SupportStatus st, string text) = ReleaseMapping.Evaluate(r, game);
            string tags = string.Join(", ", new[] { r.IsLatest ? "latest" : null, r.Prerelease ? "pre-release" : null }.OfType<string>());
            list.Add(new Choice(Row(r.Tag, r.PublishedAt?.ToString("yyyy-MM-dd") ?? "", r.Minecraft ?? "?", text, tags), r, false, st));
        }
        return list;
    }

    private static string Row(string version, string date, string mc, string status, string extra) =>
        $"{version,-9} {date,-11} {mc,-10} {status,-32} {extra}".TrimEnd();

    private static int DefaultChoice(List<Choice> choices, string? game)
    {
        int Idx(Func<Choice, bool> f) => choices.FindIndex(c => f(c));
        int embedded = Idx(c => c.Embedded);
        ReleaseInfo? best = ReleaseMapping.BestFor(choices.Where(c => c.Release is not null).Select(c => c.Release!), game);
        ReleaseVersion? embVer = ReleaseVersion.TryParse(EmbeddedManifest()?.Version);
        if (embedded >= 0 && choices[embedded].Status == SupportStatus.Supported && (best is null || embVer is null || embVer >= best.Version))
            return embedded;
        if (best is not null) return Idx(c => c.Release == best);
        if (embedded >= 0) return embedded;
        int latest = Idx(c => c.Release is { IsLatest: true } && c.Status != SupportStatus.NotInstallable);
        return latest >= 0 ? latest : Math.Max(0, Idx(c => c.Status != SupportStatus.NotInstallable));
    }

    private static async Task ShowVersionsOnlyAsync()
    {
        string? game = _o.Mc;
        if (game is null && _o.ServerDir is { } d) game = ServerInspector.Inspect(d, SystemLoc()).MinecraftVersion;
        if (game is null && OperatingSystem.IsWindows()) game = ClientDetector.DetectOfficial(ClientLoc()).MostRecentProfile?.GameVersion;
        Ui.Section("LiveNBT versions" + (game is null ? "" : $" (your game: Minecraft {game})"));
        ReleaseFeed? feed = await FetchFeedAsync();
        List<Choice> choices = BuildChoices(feed, game);
        if (choices.Count == 0) { Ui.Warn("no versions to show"); return; }
        Ui.Dim(Row("version", "released", "Minecraft", "status", ""));
        foreach (Choice c in choices)
            Ui.Line("  " + c.Row, c.Status switch
            {
                SupportStatus.Supported => ConsoleColor.Green,
                SupportStatus.NotSupported => ConsoleColor.Gray,
                SupportStatus.NotInstallable => ConsoleColor.DarkGray,
                _ => ConsoleColor.Gray,
            });
    }

    private static async Task<AgentSource?> ChooseVersionAsync(string? game)
    {
        if (_o.Jar is { } local)
        {
            string p = Path.GetFullPath(Ui.CleanPath(local));
            if (!File.Exists(p)) { Ui.Bad($"jar not found: {p}"); return null; }
            Ui.Info($"using the jar you gave: {p}");
            return new AgentSource(p, Path.GetFileName(p), _o.Mc, null);
        }

        ReleaseFeed? feed = await FetchFeedAsync();
        List<Choice> choices = BuildChoices(feed, game);
        if (choices.Count == 0) { Ui.Bad("no LiveNBT version available: GitHub is unreachable and this build has no built-in agent."); return null; }

        int pick;
        if (_o.Version is { } want)
        {
            pick = want.ToLowerInvariant() switch
            {
                "latest" => choices.FindIndex(c => c.Release is { IsLatest: true }),
                "builtin" or "built-in" or "embedded" => choices.FindIndex(c => c.Embedded),
                _ => choices.FindIndex(c => c.Release is { } r && (r.Tag.Equals(want, StringComparison.OrdinalIgnoreCase)
                                                               || r.Tag.Equals("v" + want, StringComparison.OrdinalIgnoreCase))),
            };
            if (pick < 0)
            {
                Ui.Bad($"version {want} is not available" + (feed?.Ok == true ? "" : " (GitHub could not be reached)"));
                return null;
            }
        }
        else
        {
            int def = DefaultChoice(choices, game);
            if (Ui.CanAsk && !_o.Yes)
            {
                Ui.Dim("    " + Row("version", "released", "Minecraft", game is null ? "status" : $"for your game ({game})", ""));
                pick = Ui.Menu("Version", choices.Select(c => c.Row).ToList(), def, allowExit: true);
                if (pick < 0) return null;
            }
            else pick = def;
        }

        Choice choice = choices[pick];
        if (choice.Status == SupportStatus.NotInstallable)
        {
            Ui.Bad($"{choice.Release?.Tag} cannot be installed: {ReleaseMapping.Evaluate(choice.Release!, game).Text}.");
            return null;
        }
        if (choice.Status == SupportStatus.NotSupported)
        {
            Ui.Warn($"this version does not support Minecraft {game}; the agent will not load in that game.");
            if (Ui.Interactive && !_o.Yes && _o.Version is null && !Ui.Confirm("Install it anyway?", defaultYes: false)) return null;
        }

        if (choice.Embedded)
        {
            ReleaseManifest? em = EmbeddedManifest();
            Ui.Good($"using the agent built into this installer" + (em?.Minecraft is { } m ? $" (Minecraft {m})" : ""));
            return new AgentSource(ExtractEmbeddedJar(), "the built-in LiveNBT agent", em?.Minecraft, null);
        }

        ReleaseInfo rel = choice.Release!;
        ReleaseAsset asset = rel.AgentAsset!;
        string dst = Path.Combine(CacheDir(), "downloads", rel.Tag, AgentFileName);
        if (File.Exists(dst) && asset.Sha256 is { } known && Sha256(dst) == known && new FileInfo(dst).Length == asset.Size)
            Ui.Good($"{rel.Tag} agent already downloaded and verified");
        else
        {
            Ui.Info($"downloading {asset.Name} from {rel.Tag} ({asset.Size / 1024.0 / 1024.0:0.0} MB)...");
            DownloadResult d = await ReleaseDownloader.DownloadAsync(asset, dst);
            if (!d.Ok)
            {
                Ui.Warn(d.Message);
                if (HasEmbeddedJar())
                {
                    Ui.Warn("falling back to the agent built into this installer");
                    ReleaseManifest? em = EmbeddedManifest();
                    return new AgentSource(ExtractEmbeddedJar(), "the built-in LiveNBT agent", em?.Minecraft, null);
                }
                return null;
            }
            Ui.Good(d.Message);
        }
        return new AgentSource(dst, $"LiveNBT {rel.Tag}", rel.Minecraft, rel.Tag);
    }

    private static string Sha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ desktop app (Windows)

    /// <summary>Adds the app's local connection profile for this game. An existing profile is never
    /// changed: one with this token already is reported as such, any other (a local dedicated
    /// server, one made by hand) keeps its token and a new profile is added beside it.</summary>
    private static void WriteAppProfile(string file, string token, int port)
    {
        try
        {
            ConnectionPlan plan = ConnectionProfiles.Save(file, AppProfileName, LiveNbtConfig.Loopback, port, token, _o.DryRun);
            Ui.ReportLine(new ReportLine(plan.Action == ConnectionAction.Unchanged ? ReportKind.Unchanged : ReportKind.Changed,
                (_o.DryRun && plan.Action == ConnectionAction.Added ? "(dry run) " : "") + plan.Describe()));
        }
        catch (IOException e) { Ui.Warn(e.Message + ". Add a profile in the app by hand: host 127.0.0.1, port " + port + "."); }
    }

    /// <summary>The Start menu Programs folder (under --user-root in test runs).</summary>
    private static string StartMenuDir(ClientLocations loc) => _o.UserRoot is not null
        ? Path.Combine(loc.AppData, "Microsoft", "Windows", "Start Menu", "Programs")
        : Environment.GetFolderPath(Environment.SpecialFolder.Programs);

    /// <summary>If the release shipped the desktop app in ".\app" beside this exe, copy it in and make a shortcut.</summary>
    private static void InstallApp(string appDir, ClientLocations loc)
    {
        string src = Path.Combine(AppContext.BaseDirectory, "app");
        if (!Directory.Exists(src)) { Ui.Dim("desktop app not bundled beside the installer: download LiveNBT.App.exe from the release page"); return; }
        string dst = Path.Combine(appDir, "app");
        if (!_o.DryRun) CopyDirectory(src, dst);
        Ui.ReportLine(new ReportLine(ReportKind.Changed, (_o.DryRun ? "(dry run) " : "") + $"installed the desktop app -> {dst}"));
        string exe = Path.Combine(dst, "LiveNBT.App.exe");
        if (!_o.DryRun && File.Exists(exe)) CreateStartMenuShortcut(exe, StartMenuDir(loc));
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, dir)));
        foreach (string f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(dst, Path.GetRelativePath(src, f)), overwrite: true);
    }

    private static void CreateStartMenuShortcut(string targetExe, string programsDir)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            Directory.CreateDirectory(programsDir);
            string lnk = Path.Combine(programsDir, "LiveNBT.lnk");
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnk);
            shortcut.TargetPath = targetExe;
            shortcut.WorkingDirectory = Path.GetDirectoryName(targetExe);
            shortcut.Description = "LiveNBT: live Minecraft NBT editor";
            shortcut.Save();
            Ui.ReportLine(new ReportLine(ReportKind.Changed, "Start menu shortcut created"));
        }
        catch { /* a shortcut is a nice-to-have, not worth failing the install */ }
    }

    // ------------------------------------------------------------------ helpers

    private static bool ConfirmOrYes(string question) => _o.Yes || !Ui.CanAsk || Ui.Confirm(question);

    /// <summary>
    /// C40: the report in as few lines as it takes. Changes, warnings and errors are printed; lines
    /// that say "already set up" become one count; --verbose prints everything.
    /// </summary>
    private static void PrintCompact(InstallReport r, bool planOnly = false, bool afterPlan = false)
    {
        if (_o.Verbose) { foreach (ReportLine l in r.Lines) Ui.ReportLine(l); return; }
        if (afterPlan)
        {
            // the plan is already on screen: only what differs from it, plus one line of result
            foreach (ReportLine l in r.Lines.Where(l => l.Kind == ReportKind.Error || (l.Kind == ReportKind.Warning && !Ui.Printed.Contains(l.Text))))
                Ui.ReportLine(l);
            if (!r.HasErrors) Ui.ReportLine(new ReportLine(ReportKind.Changed, $"done: {r.ChangeCount} change(s) written"));
            return;
        }
        int unchanged = 0;
        foreach (ReportLine l in r.Lines)
        {
            if (l.Kind == ReportKind.Unchanged) { unchanged++; continue; }
            // already shown in step 1, or a warning that is already on screen
            if (l.Kind == ReportKind.Info && (l.Text.StartsWith("server folder: ", StringComparison.Ordinal) || l.Text.StartsWith("server jar: ", StringComparison.Ordinal)
                                              || l.Text.StartsWith("found the ", StringComparison.Ordinal))) continue;
            if (l.Kind == ReportKind.Warning && Ui.Printed.Contains(l.Text)) continue;
            Ui.ReportLine(planOnly && l.Kind == ReportKind.Changed && l.Text.StartsWith("(dry run) ", StringComparison.Ordinal)
                ? l with { Text = l.Text["(dry run) ".Length..] } : l);
        }
        if (unchanged > 0) Ui.ReportLine(new ReportLine(ReportKind.Unchanged, $"{unchanged} thing(s) already set up" + (r.ChangeCount == 0 ? ": nothing to change" : "")));
    }

    private static void Summary(InstallReport r)
    {
        if (r.HasErrors) Ui.Bad("finished with errors (see the lines marked x above)");
        if (r.ChangedFiles.Count > 0)
        {
            if (_o.Verbose)
            {
                Ui.Info(r.DryRun ? "files that would change:" : "files changed:");
                foreach (string f in r.ChangedFiles) Ui.Dim("    " + f);
            }
            else
                Ui.Dim((r.DryRun ? "dry run, nothing written. Would change: " : "changed: ") +
                       string.Join(", ", r.ChangedFiles.Select(Path.GetFileName).Distinct()) + "  (--verbose for full paths)");
        }
        else if (r.DryRun) Ui.Dim("dry run, nothing written");
        Ui.ManualSteps(r.Manual);
        // C40: when it could not patch, the line is already on the clipboard (Windows)
        if (r.Manual.Count > 0 && OperatingSystem.IsWindows() && !_o.NoClipboard)
        {
            string text = r.Manual[0].Text;
            if (Ui.CopyToClipboard(text))
                Ui.Good(r.Manual.Select(m => m.Text).Distinct().Count() == 1
                    ? "copied that line to the clipboard: paste it with Ctrl+V"
                    : "copied line 1 to the clipboard: paste it with Ctrl+V");
        }
    }

    /// <summary>The one next step, last on the screen.</summary>
    private static void Next(string step)
    {
        Console.WriteLine();
        Ui.Write("  Next: ", ConsoleColor.Cyan);
        Ui.Line(char.ToUpperInvariant(step[0]) + step[1..], ConsoleColor.White);
    }

    private static string SetupVersion()
    {
        if (EmbeddedManifest()?.Version is { } v) return "v" + v.TrimStart('v');
        string? info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return info is null ? "" : "v" + info.Split('+')[0];
    }
}

/// <summary>Command-line flags. Every wizard question has one, so scripts never block on input.</summary>
internal sealed class Options
{
    public bool Client, Uninstall, Repair, Yes, DryRun, ListVersions, Offline, NoApp, RemoveConfig, Help, Refresh,
                ShowToken, NoClipboard, CloseLauncher, Verbose;
    public string? ServerDir, Version, Bind, MinecraftDir, AppDir, AgentDir, Jar, Mc, McsManagerData, SystemdDir, UserRoot, LauncherState;
    public int? Port;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a)
            {
                case "--client": o.Client = true; break;
                case "--server": o.ServerDir = Next(); break;
                case "--version": o.Version = Next(); break;
                case "--bind": o.Bind = Next(); break;
                case "--port":
                    o.Port = int.TryParse(Next(), out int p) && p is > 0 and < 65536 ? p : throw new ArgumentException("--port needs a number from 1 to 65535");
                    break;
                case "--yes" or "-y": o.Yes = true; break;
                case "--dry-run": o.DryRun = true; break;
                case "--uninstall": o.Uninstall = true; break;
                case "--repair": o.Repair = true; break;
                case "--list-versions": o.ListVersions = true; break;
                case "--offline": o.Offline = true; break;
                case "--refresh": o.Refresh = true; break;
                case "--no-app": o.NoApp = true; break;
                case "--remove-config": o.RemoveConfig = true; break;
                case "--minecraft-dir": o.MinecraftDir = Next(); break;
                case "--app-dir": o.AppDir = Next(); break;
                case "--user-root": o.UserRoot = Next(); break;
                case "--agent-dir": o.AgentDir = Next(); break;
                case "--jar": o.Jar = Next(); break;
                case "--mc": o.Mc = Next(); break;
                case "--mcsmanager-data": o.McsManagerData = Next(); break;
                case "--systemd-dir": o.SystemdDir = Next(); break;
                case "--show-token": o.ShowToken = true; break;
                case "--no-clipboard": o.NoClipboard = true; break;
                case "--close-launcher": o.CloseLauncher = true; break;
                case "--verbose" or "-v": o.Verbose = true; break;
                case "--launcher-state":
                    o.LauncherState = Next().ToLowerInvariant();
                    if (o.LauncherState is not ("open" or "closed")) throw new ArgumentException("--launcher-state needs open or closed");
                    break;
                case "--help" or "-h" or "/?": o.Help = true; break;
                default: throw new ArgumentException($"unknown option: {a}");
            }
        }
        if (o.Client && o.ServerDir is not null) throw new ArgumentException("use --client or --server, not both");
        return o;
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""

        Usage: LiveNBT-Setup [options]          (no options: the step-by-step wizard)

          --client                 install into this PC's Minecraft launcher
          --server <folder>        install into a server folder (drag the folder in for the path)
          --version <tag|latest|builtin>
                                   which LiveNBT release to install (default: the newest one that
                                   supports the detected Minecraft version)
          --bind <loopback|lan|all|IP>   server only: who may connect (default: keep, else 127.0.0.1)
          --port <n>               server only: LiveNBT port (default: keep, else 25599)
          --uninstall              remove the agent (with --client or --server)
          --repair                 restore broken start scripts, then install again
          --list-versions          list every release and whether it supports your game
          --yes, -y                do not ask; take the defaults
          --dry-run                show every change without writing anything
          --offline                do not contact GitHub; use the built-in agent
          --jar <file>             install this agent jar instead of a release
          --mc <version>           assume this Minecraft version instead of detecting it
          --no-app                 client: do not install the desktop app
          --remove-config          uninstall: also delete config/livenbt.json (the token)
          --show-token             print the server's access token in full (it is masked otherwise)
          --close-launcher         client: if the Minecraft launcher is open, close it and continue
          --no-clipboard           do not copy the line to add by hand to the clipboard
          --verbose, -v            print every step and full file paths
          --minecraft-dir <dir>    client: use this folder instead of the real .minecraft
          --app-dir, --agent-dir <dir>    client: where the app and the agent jar go
          --user-root <dir>        client: treat this folder as the user profile (testing)
          --launcher-state <open|closed>  client: pretend the launcher is open or closed (testing)
          --mcsmanager-data <dir>, --systemd-dir <dir>   look for panels and services here

        Examples:
          LiveNBT-Setup --client --yes
          ./LiveNBT-Setup-linux --server /opt/mcsmanager/daemon/data/InstanceData/<id> --bind lan --yes
          LiveNBT-Setup --server "D:\Servers\Survival" --dry-run
        """);
    }
}
