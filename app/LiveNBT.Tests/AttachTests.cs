using System.IO;
using System.Net;
using System.Net.Sockets;
using LiveNBT.App.Services;
using LiveNBT.Setup;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>Regression tests for attach (audit A11, A12, A13, A18, A25, B14, C37, C38), all on fake
/// process data and temp folders: no game is started.</summary>
public sealed class AttachTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "livenbt-attach-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public AttachTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Mk(params string[] parts)
    {
        string p = Path.Combine([_dir, .. parts]);
        Directory.CreateDirectory(p);
        return p;
    }

    private static void WriteConfig(string gameDir, int port, string token, string? bind = null)
    {
        Directory.CreateDirectory(Path.Combine(gameDir, "config"));
        string bindJson = bind is null ? "" : $"\"bind\":\"{bind}\",";
        File.WriteAllText(Path.Combine(gameDir, "config", "livenbt.json"), $"{{{bindJson}\"port\":{port},\"token\":\"{token}\"}}");
    }

    private const string Javaw = @"C:\Program Files\Java\bin\javaw.exe";

    // ---------- process recognition and game dir (A12) ----------

    private static string VanillaCmd(string gameDir) =>
        $"\"{Javaw}\" -Xmx4G -Dminecraft.launcher.brand=minecraft-launcher -Dminecraft.launcher.version=3.0 -cp \"x.jar\" " +
        $"net.minecraft.client.main.Main --username Steve --version 26.4.1 --gameDir \"{gameDir}\" --assetsDir \"a\" --assetIndex 30";

    [Fact]
    public void Vanilla_launcher_client_uses_its_gameDir_and_version()
    {
        string game = Mk("vanilla", ".minecraft");
        var inst = AttachService.Classify(new JavaProcessFacts(100, Javaw, VanillaCmd(game)) { WorkingDir = game })!;
        Assert.Equal(MinecraftKind.Client, inst.Kind);
        Assert.Equal("26.4.1", inst.Version);
        Assert.Equal(game, inst.Target.GameDir);
        Assert.Equal(Path.Combine(game, "config", "livenbt.json"), inst.Target.ConfigPath);
        Assert.Equal("Minecraft Launcher", inst.Launcher);
        Assert.Equal("Minecraft Launcher", inst.Place);
    }

    [Fact]
    public void Prism_client_without_gameDir_on_the_command_line_resolves_the_instance_folder()
    {
        // Prism sends --gameDir and the main class on stdin; the command line only has its entry point
        string inst = Mk("PrismLauncher", "instances", "Fabulously Vanilla");
        string game = Mk("PrismLauncher", "instances", "Fabulously Vanilla", ".minecraft");
        File.WriteAllText(Path.Combine(inst, "instance.cfg"), "[General]\nname=Fabulously Vanilla\n");
        File.WriteAllText(Path.Combine(inst, "mmc-pack.json"), "{\"components\":[{\"uid\":\"net.minecraft\",\"version\":\"26.4.1\"}]}");
        string cmd = $"\"{Javaw}\" -Xmx4G \"-Djava.library.path={Path.Combine(inst, "natives")}\" -cp \"C:\\Prism\\NewLaunch.jar\" org.prismlauncher.EntryPoint";

        Assert.True(AttachService.LooksLikeMinecraft(cmd));

        // the working directory is readable: that is where the agent's config lives
        var withCwd = AttachService.Classify(new JavaProcessFacts(200, Javaw, cmd) { WorkingDir = game })!;
        Assert.Equal(game, withCwd.Target.GameDir);
        Assert.Equal(Path.Combine(game, "config", "livenbt.json"), withCwd.Target.ConfigPath);
        Assert.Equal(GameDirSource.WorkingDirectory, withCwd.GameDirSource);
        Assert.Equal("Prism Launcher", withCwd.Launcher);
        Assert.Equal("Fabulously Vanilla", withCwd.InstanceName);
        Assert.Equal("Prism: Fabulously Vanilla", withCwd.Place);
        Assert.Equal("26.4.1", withCwd.Version);

        // working directory unreadable (other user, elevated): the natives path still finds the instance
        var noCwd = AttachService.Classify(new JavaProcessFacts(200, Javaw, cmd), defaultDir: Mk("default"))!;
        Assert.Equal(game, noCwd.Target.GameDir);
        Assert.Equal(GameDirSource.InstanceLayout, noCwd.GameDirSource);
        Assert.Equal(Path.Combine(game, "config", "livenbt.json"), noCwd.Target.ConfigPath);
    }

    [Fact]
    public void MultiMC_instance_with_a_minecraft_folder_without_dot()
    {
        string inst = Mk("MultiMC", "instances", "Survival");
        string game = Mk("MultiMC", "instances", "Survival", "minecraft");
        string cmd = $"\"{Javaw}\" -Djava.library.path=\"{Path.Combine(inst, "natives")}\" -cp NewLaunch.jar org.multimc.EntryPoint";
        var mc = AttachService.Classify(new JavaProcessFacts(300, Javaw, cmd), defaultDir: Mk("default"))!;
        Assert.Equal(game, mc.Target.GameDir);
        Assert.Equal("MultiMC", mc.Launcher);
        Assert.Equal("MultiMC: Survival", mc.Place);
    }

    [Fact]
    public void Working_directory_beats_gameDir_for_the_config_because_the_agent_uses_user_dir()
    {
        string gameArg = Mk("arg");
        string cwd = Mk("cwd");
        GameDirInfo info = AttachService.ResolveGameDir(VanillaCmd(gameArg), cwd);
        Assert.Equal(gameArg, info.GameDir);
        Assert.Equal(Path.Combine(cwd, "config", "livenbt.json"), info.ConfigFile);
    }

    [Fact]
    public void Livenbt_config_override_wins()
    {
        string shared = Mk("shared");
        string cmd = VanillaCmd(Mk("g")) + $" -Dlivenbt.config=\"{shared}\"";
        GameDirInfo info = AttachService.ResolveGameDir(cmd, Mk("c"));
        Assert.Equal(GameDirSource.ConfigOverride, info.Source);
        Assert.Equal(Path.Combine(shared, "livenbt.json"), info.ConfigFile);

        string file = Path.Combine(_dir, "my.json");
        GameDirInfo direct = AttachService.ResolveGameDir($"java -Dlivenbt.config={file} net.minecraft.client.main.Main", null);
        Assert.Equal(file, direct.ConfigFile);
    }

    [Fact]
    public void Nothing_known_falls_back_to_the_default_folder()
    {
        string def = Mk("def", ".minecraft");
        GameDirInfo info = AttachService.ResolveGameDir("javaw net.minecraft.client.main.Main", null, def);
        Assert.Equal(def, info.GameDir);
        Assert.Equal(GameDirSource.Default, info.Source);
    }

    [Fact]
    public void Dedicated_server_uses_its_working_directory()
    {
        string server = Mk("servers", "survival");
        // the process's current directory comes back with a trailing backslash
        var inst = AttachService.Classify(new JavaProcessFacts(400, Javaw, $"\"{Javaw}\" -Xmx2G -jar minecraft_server.26.4.1.jar nogui") { WorkingDir = server + "\\" })!;
        Assert.Equal(MinecraftKind.DedicatedServer, inst.Kind);
        Assert.Equal("26.4.1", inst.Version);
        Assert.Equal(server, inst.Target.GameDir);
        Assert.Equal(Path.Combine(server, "config", "livenbt.json"), inst.Target.ConfigPath);
        Assert.Equal("Server: survival", inst.Place);
        Assert.Equal("Minecraft 26.4.1 server", inst.Title);
    }

    [Theory]
    [InlineData("\"javaw.exe\" -cp a.jar dev.nitro.livenbt.attach.SelfAttach 123 agent.jar")]
    [InlineData("\"javaw.exe\" -jar some-tool.jar")]
    [InlineData("\"javaw.exe\" -cp ide.jar com.jetbrains.Main")]
    public void Other_java_processes_are_ignored(string cmd) =>
        Assert.Null(AttachService.Classify(new JavaProcessFacts(500, Javaw, cmd)));

    [Fact]
    public void Client_version_from_the_class_path_when_version_is_on_stdin()
    {
        string cmd = @"java -cp C:\libs\com\mojang\minecraft\26.4.1\minecraft-26.4.1-client.jar;C:\x.jar org.prismlauncher.EntryPoint";
        Assert.Equal("26.4.1", AttachService.ClientVersion(cmd, null));
    }

    [Theory]
    [InlineData("Minecraft 26.4.1 - Singleplayer", true)]
    [InlineData("Minecraft* 26.4.1 - Multiplayer (LAN)", true)]
    [InlineData("Minecraft 26.4.1", false)]
    [InlineData(null, null)]
    public void Window_title_tells_title_screen_from_world(string? title, bool? inWorld)
    {
        var game = new MinecraftInstance(new MinecraftTarget(1, "java", "g"), MinecraftKind.Client, "26.4.1", "x", false) { WindowTitle = title };
        Assert.Equal(inWorld, game.InWorld);
    }

    // ---------- several games: picker decision and memory (A11, C38) ----------

    private MinecraftInstance Game(int pid, string folder, MinecraftKind kind = MinecraftKind.Client, string launcher = "Minecraft Launcher",
        int startedMinutesAgo = 10) =>
        new(new MinecraftTarget(pid, "java.exe", Mk(folder)), kind, "26.4.1", $"game {pid}", false)
        {
            Launcher = launcher, InstanceName = folder, StartTime = DateTime.Now.AddMinutes(-startedMinutesAgo),
        };

    [Fact]
    public void One_game_attaches_without_asking()
    {
        var only = Game(1, "a");
        AttachDecision d = AttachSelection.Decide([only], new AttachMemory(Mk("mem1")));
        Assert.Same(only, d.Auto);
        Assert.False(d.MustAsk);
    }

    [Fact]
    public void No_game_found()
    {
        AttachDecision d = AttachSelection.Decide([], null);
        Assert.True(d.NoneFound);
        Assert.Null(d.Auto);
    }

    [Fact]
    public void Several_games_ask_and_preselect_the_newest_client_first_time()
    {
        var older = Game(1, "old", startedMinutesAgo: 60);
        var newer = Game(2, "new", startedMinutesAgo: 1);
        var server = Game(3, "srv", MinecraftKind.DedicatedServer, "Server", startedMinutesAgo: 0);
        AttachDecision d = AttachSelection.Decide([server, older, newer], new AttachMemory(Mk("mem2")));
        Assert.True(d.MustAsk);
        Assert.Same(newer, d.Preselect);
        Assert.Equal([2, 1, 3], d.Candidates.Select(c => c.Target.Pid));   // clients first, newest first
    }

    [Fact]
    public void The_remembered_folder_is_preselected_and_survives_a_restart()
    {
        string memDir = Mk("mem3");
        var a = Game(1, "alpha", startedMinutesAgo: 1);
        var b = Game(2, "beta", MinecraftKind.DedicatedServer, "Server", startedMinutesAgo: 30);
        new AttachMemory(memDir).Remember(b);

        var fresh = new AttachMemory(memDir);   // a new app session reads the file
        Assert.Equal(AttachMemory.Normalize(b.Target.GameDir), fresh.LastGameDir);
        Assert.Equal("Server: beta", fresh.LastPlace);
        // new pids, same folders: the choice follows the folder, not the process
        var a2 = Game(11, "alpha", startedMinutesAgo: 1);
        var b2 = Game(12, "beta", MinecraftKind.DedicatedServer, "Server", startedMinutesAgo: 30);
        AttachDecision d = AttachSelection.Decide([a2, b2], fresh);
        Assert.Same(b2, d.Preselect);

        var item = new AttachPickerItem(b2, d.Candidates, fresh, readConfig: _ => null);
        Assert.True(item.IsRemembered);
        Assert.False(new AttachPickerItem(a2, d.Candidates, fresh, readConfig: _ => null).IsRemembered);
    }

    [Fact]
    public void Picker_rows_show_version_place_folder_and_state()
    {
        var g = Game(42, "Fabulously Vanilla", launcher: "Prism Launcher", startedMinutesAgo: 12) with { };
        g = g with { WindowTitle = "Minecraft 26.4.1 - Singleplayer" };
        var item = new AttachPickerItem(g, [g], null, DateTime.Now, _ => null);
        Assert.Equal("Minecraft 26.4.1", item.Title);
        Assert.Equal("Prism: Fabulously Vanilla", item.Place);
        Assert.Equal(g.Target.GameDir, item.Folder);
        Assert.Contains("In a world (Singleplayer)", item.Facts);
        Assert.Contains("started 12 min ago", item.Facts);
        Assert.Contains("pid 42", item.Facts);
        Assert.False(item.HasWarnings);
    }

    [Fact]
    public void Games_sharing_a_folder_or_a_port_get_a_warning()
    {
        string shared = Mk("shared");
        var a = new MinecraftInstance(new MinecraftTarget(1, "j", shared), MinecraftKind.Client, "26.4.1", "a", false);
        var b = new MinecraftInstance(new MinecraftTarget(2, "j", shared), MinecraftKind.Client, "26.4.1", "b", false);
        Assert.Contains(AttachSelection.WarningsFor(a, [a, b]), w => w.Contains("Shares its game folder with pid 2"));

        string s1 = Mk("s1"), s2 = Mk("s2");
        WriteConfig(s1, 25599, "t1");
        WriteConfig(s2, 25599, "t2");
        var x = new MinecraftInstance(new MinecraftTarget(3, "j", s1), MinecraftKind.DedicatedServer, "26.4.1", "x", false);
        var y = new MinecraftInstance(new MinecraftTarget(4, "j", s2), MinecraftKind.DedicatedServer, "26.4.1", "y", false);
        Assert.Contains(AttachSelection.WarningsFor(x, [x, y]), w => w.Contains("port 25599"));

        var off = new MinecraftInstance(new MinecraftTarget(5, "j", Mk("off")), MinecraftKind.Client, null, "o", true);
        Assert.Contains(AttachSelection.WarningsFor(off, [off]), w => w.Contains("DisableAttachMechanism"));
    }

    // ---------- waiting for a world (A13) ----------

    [Fact]
    public async Task Waits_for_the_config_and_the_port_instead_of_failing()
    {
        // title screen: no config yet, nothing listening. The world opens later.
        string game = Mk("titlescreen");
        string cfg = Path.Combine(game, "config", "livenbt.json");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();   // the port is closed until the "world" opens

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<AgentEndpoint?> wait = AttachService.WaitForAgentAsync(cfg, () => true, TimeSpan.FromMilliseconds(50), cts.Token);
        await Task.Delay(300);
        Assert.False(wait.IsCompleted);           // no config yet
        WriteConfig(game, port, "tok");
        await Task.Delay(300);
        Assert.False(wait.IsCompleted);           // config from an earlier session, but no world: keep waiting

        var server = new TcpListener(IPAddress.Loopback, port);
        server.Start();                           // the world opened: the agent listens
        try
        {
            AgentEndpoint? ep = await wait;
            Assert.NotNull(ep);
            Assert.Equal(port, ep!.Port);
            Assert.Equal("tok", ep.Token);
            Assert.Equal("127.0.0.1", ep.Host);
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task Stops_waiting_when_the_game_closes()
    {
        bool alive = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<AgentEndpoint?> wait = AttachService.WaitForAgentAsync(Path.Combine(_dir, "none.json"), () => alive, TimeSpan.FromMilliseconds(30), cts.Token);
        await Task.Delay(100);
        alive = false;
        Assert.Null(await wait);
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task Probe_reports_closed_and_open_ports()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        Assert.True(await AttachService.ProbeAsync("127.0.0.1", port, 1000));
        l.Stop();
        Assert.False(await AttachService.ProbeAsync("127.0.0.1", port, 300));
    }

    [Theory]
    [InlineData(null, "127.0.0.1")]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    public void Config_host_follows_the_bind_address(string? bind, string host)
    {
        string g = Mk("bind" + (bind ?? "none").Replace('.', '_'));
        WriteConfig(g, 25600, "abc", bind);
        AgentEndpoint ep = AttachService.ReadConfig(Path.Combine(g, "config", "livenbt.json"))!;
        Assert.Equal(host, ep.Host);
        Assert.Equal(25600, ep.Port);
    }

    // ---------- progress line per step (C37) ----------

    [Fact]
    public void Progress_reports_one_line_per_step()
    {
        var p = new AttachProgress();
        Assert.Equal("Step 1 of 4: Looking for Minecraft on this PC", p.Start(AttachProgress.Find, "Looking for Minecraft on this PC"));
        string line = p.Start(AttachProgress.Load, "Loading LiveNBT into Minecraft 26.4.1 (Prism: X)");
        Assert.StartsWith("Step 2 of 4: Loading LiveNBT", line);
        Assert.Equal(AttachStepState.Done, p.Steps[0].State);
        Assert.Equal(AttachStepState.Active, p.Steps[1].State);
        p.Start(AttachProgress.Wait, "Waiting for a world");
        Assert.Equal("Step 3 of 4: Waiting for a world", p.Line);
        p.Fail(AttachProgress.Wait, "The game closed");
        Assert.Equal(AttachStepState.Failed, p.Steps[2].State);
        p.Reset();
        Assert.All(p.Steps, s => Assert.Equal(AttachStepState.Pending, s.State));
    }

    // ---------- agent jar freshness (A25) ----------

    [Fact]
    public void Same_size_new_jar_replaces_the_old_copy()
    {
        string dir = Mk("jars");
        byte[] v1 = "AAAA-version-1"u8.ToArray();
        byte[] v2 = "BBBB-version-2"u8.ToArray();
        Assert.Equal(v1.Length, v2.Length);
        string p1 = AgentJarFiles.EnsureCopy(v1, dir, "livenbt-agent.jar");
        string p2 = AgentJarFiles.EnsureCopy(v2, dir, "livenbt-agent.jar");
        Assert.Equal(p1, p2);
        Assert.Equal(v2, File.ReadAllBytes(p2));   // the size-only check kept v1 here
    }

    [Fact]
    public void Identical_jar_is_not_rewritten()
    {
        string dir = Mk("jars2");
        byte[] v = "same"u8.ToArray();
        string p = AgentJarFiles.EnsureCopy(v, dir, "a.jar");
        DateTime t = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(p, t);
        AgentJarFiles.EnsureCopy(v, dir, "a.jar");
        Assert.Equal(t, File.GetLastWriteTimeUtc(p));
    }

    [Fact]
    public void Locked_old_jar_does_not_block_a_new_one()
    {
        // a running game holds the loaded jar open; the update goes next to it under a hashed name
        string dir = Mk("jars3");
        string p = AgentJarFiles.EnsureCopy("old"u8.ToArray(), dir, "livenbt-agent.jar");
        using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            byte[] fresh = "new-build"u8.ToArray();
            string placed = AgentJarFiles.EnsureCopy(fresh, dir, "livenbt-agent.jar");
            Assert.NotEqual(p, placed);
            Assert.StartsWith("livenbt-agent-", Path.GetFileName(placed));
            Assert.Equal(fresh, File.ReadAllBytes(placed));
            Assert.Equal(placed, AgentJarFiles.EnsureCopy(fresh, dir, "livenbt-agent.jar"));   // reused, not rewritten
        }
    }

    // ---------- -javaagent line with spaces in the path (C39) ----------

    [Fact]
    public void Javaagent_argument_avoids_spaces_by_copying_the_jar()
    {
        string spaced = Mk("My Mods");
        string jar = Path.Combine(spaced, "always day.jar");
        File.WriteAllBytes(jar, "jar"u8.ToArray());
        string safeDir = Mk("safe");
        string arg = LiveNBT.App.Mods.JavaAgentArgument.For(jar, out string? note, safeDir);
        Assert.Equal("-javaagent:" + Path.Combine(safeDir, "always-day.jar"), arg);
        Assert.DoesNotContain(' ', arg);
        Assert.True(File.Exists(Path.Combine(safeDir, "always-day.jar")));
        Assert.Contains("spaces", note);

        string plain = Path.Combine(Mk("plain"), "mod.jar");
        Assert.Equal("-javaagent:" + plain, LiveNBT.App.Mods.JavaAgentArgument.For(plain, out string? none, safeDir));
        Assert.Null(none);
    }

    // ---------- Profiles, Detect looks everywhere (A18) ----------

    [Fact]
    public void Detect_finds_configs_in_every_game_folder()
    {
        string root = Mk("home");
        var loc = ClientLocations.UnderRoot(root);
        string official = loc.OfficialMinecraftDir;
        WriteConfig(official, 25599, "vanilla");

        // a launcher profile with its own game folder
        string modded = Mk("home", "games", "modded");
        WriteConfig(modded, 25601, "modded");
        File.WriteAllText(Path.Combine(official, "launcher_profiles.json"),
            "{\"profiles\":{\"p1\":{\"name\":\"Modded\",\"type\":\"custom\",\"lastVersionId\":\"26.4.1\",\"gameDir\":" +
            System.Text.Json.JsonSerializer.Serialize(modded) + "}}}");

        // a Prism instance
        string inst = Mk("home", "AppData", "Roaming", "PrismLauncher", "instances", "FV");
        File.WriteAllText(Path.Combine(inst, "instance.cfg"), "name=Fabulously Vanilla\n");
        string prismGame = Mk("home", "AppData", "Roaming", "PrismLauncher", "instances", "FV", ".minecraft");
        WriteConfig(prismGame, 25602, "prism");

        // a running server somewhere else
        string srv = Mk("srv");
        WriteConfig(srv, 25603, "server");
        var running = new MinecraftInstance(new MinecraftTarget(9, "j", srv), MinecraftKind.DedicatedServer, "26.4.1", "s", false)
        { Launcher = "Server", InstanceName = "srv" };

        var found = GameConfigLocator.FindAll([running], loc);
        Assert.Equal(4, found.Count);
        Assert.True(found[0].Running);
        Assert.Equal("server", found[0].Token);
        Assert.Contains(found, f => f.Token == "vanilla" && f.Label == "Minecraft Launcher: .minecraft");
        Assert.Contains(found, f => f.Token == "modded" && f.Label == "Minecraft Launcher: Modded" && f.Port == 25601);
        Assert.Contains(found, f => f.Token == "prism" && f.Label == "Prism: Fabulously Vanilla");
    }

    [Fact]
    public void Detect_skips_folders_without_a_token_and_lists_each_file_once()
    {
        string root = Mk("home2");
        var loc = ClientLocations.UnderRoot(root);
        Directory.CreateDirectory(Path.Combine(loc.OfficialMinecraftDir, "config"));
        File.WriteAllText(GameConfigLocator.ConfigIn(loc.OfficialMinecraftDir), "{\"port\":25599}");
        Assert.Empty(GameConfigLocator.FindAll([], loc));

        WriteConfig(loc.OfficialMinecraftDir, 25599, "t");
        var running = new MinecraftInstance(new MinecraftTarget(9, "j", loc.OfficialMinecraftDir), MinecraftKind.Client, "26.4.1", "c", false);
        var found = GameConfigLocator.FindAll([running], loc);
        Assert.Single(found);
        Assert.True(found[0].Running);
    }
}
