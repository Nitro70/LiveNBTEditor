using System.IO;
using System.Text.Json.Nodes;
using LiveNBT.Setup;
using Xunit;

namespace LiveNBT.Tests.Setup;

/// <summary>Round 2 installer fixes: the Store launcher file (A14), profiles with their own game
/// folder (A15), app profiles that keep their token (A16), snapshot and latest-release wiring (A27),
/// and the masked token (C42).</summary>
public class LauncherProfileFixTests
{
    private const string Classic = """
    {
      "profiles": {
        "latest": { "name": "", "type": "latest-release", "lastVersionId": "latest-release", "lastUsed": "2026-12-20T21:17:51.236Z" },
        "snap": { "name": "", "type": "latest-snapshot", "lastVersionId": "latest-snapshot" },
        "modded": { "name": "Modded", "type": "custom", "lastVersionId": "26.4.1", "gameDir": "GAMEDIR", "javaArgs": "-Xmx6G" }
      },
      "version": 3
    }
    """;

    private const string Store = """
    {
      "profiles": {
        "latest": { "name": "", "type": "latest-release", "lastVersionId": "latest-release" },
        "storeSnap": { "name": "", "type": "latest-snapshot", "lastVersionId": "latest-snapshot" }
      },
      "version": 3
    }
    """;

    private sealed record Fake(TempDir T, ClientLocations Loc, string Mc, string Agent, string AgentDir, string GameDir) : IDisposable
    {
        public string ClassicFile => Path.Combine(Mc, OfficialLauncherInfo.ClassicProfilesName);
        public string StoreFile => Path.Combine(Mc, OfficialLauncherInfo.StoreProfilesName);
        public JsonObject Profiles(string file) => (JsonObject)JsonNode.Parse(File.ReadAllText(file))!["profiles"]!;
        public string? Args(string file, string key) => Profiles(file)[key]?["javaArgs"]?.GetValue<string>();
        public ClientInstallOptions Options(bool dryRun = false, IReadOnlyCollection<string>? keys = null, string? adopt = null, bool running = false) => new()
        {
            Agents = [new AgentSpec(Agent, "livenbt-agent.jar")], Locations = Loc, AgentDir = AgentDir, AgentMinecraftVersion = "26.4.1",
            IsLauncherRunning = () => running, DryRun = dryRun, ProfileKeys = keys, TokenForNewConfig = adopt,
        };
        public void Dispose() => T.Dispose();
    }

    private static Fake Make(bool store = true, string userFolder = "user", bool classic = true)
    {
        var t = new TempDir();
        string root = t.Sub(userFolder);
        string mc = Path.Combine(root, "AppData", "Roaming", ".minecraft");
        Directory.CreateDirectory(mc);
        string gameDir = Path.Combine(root, "games", "modded");
        string json = Classic.Replace("GAMEDIR", gameDir.Replace("\\", "\\\\"));
        if (classic) File.WriteAllText(Path.Combine(mc, OfficialLauncherInfo.ClassicProfilesName), json);
        if (store) File.WriteAllText(Path.Combine(mc, OfficialLauncherInfo.StoreProfilesName), Store);
        void Version(string id, string type, string time)
        {
            string d = Path.Combine(mc, "versions", id);
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, id + ".json"), $"{{\"id\":\"{id}\",\"type\":\"{type}\",\"releaseTime\":\"{time}\"}}");
        }
        Version("26.4.1", "release", "2026-12-17T14:36:40+00:00");
        Version("26.5-snapshot-1", "snapshot", "2026-12-19T10:00:00+00:00");   // newest snapshot: what latest-snapshot runs
        string agent = FakeJars.Agent(Path.Combine(t.Path, "dl", "livenbt-agent.jar"));
        return new Fake(t, ClientLocations.UnderRoot(root, mc), mc, agent, Path.Combine(t.Path, "agents"), gameDir);
    }

    // ---- A14: the Microsoft Store / Xbox app launcher's profile file

    [Fact]
    public void Store_launcher_file_is_read_and_patched_too()
    {
        using Fake f = Make();
        OfficialLauncherInfo info = ClientDetector.DetectOfficial(f.Loc);
        Assert.True(info.HasClassicProfiles && info.HasStoreProfiles);
        Assert.Equal(2, info.ProfilesFiles.Count);
        Assert.Contains(info.Profiles, p => p.Store && p.Id == "msstore:latest");
        Assert.Contains(info.Profiles, p => !p.Store && p.Id == "latest");
        Assert.Contains("Microsoft Store", info.LauncherDescription);

        InstallReport r = ClientInstaller.Install(f.Options());
        Assert.False(r.HasErrors);
        Assert.Contains("-javaagent:", f.Args(f.StoreFile, "latest"));
        Assert.Contains("-javaagent:", f.Args(f.ClassicFile, "latest"));
        Assert.Contains(f.StoreFile, r.ChangedFiles);
        Assert.Contains(r.Lines, l => l.Text.Contains("patched " + OfficialLauncherInfo.StoreProfilesName));
        Assert.True(File.Exists(f.StoreFile + ClientInstaller.ProfilesBackupSuffix));
    }

    [Fact]
    public void Only_the_store_file_is_enough_and_the_same_key_can_be_picked_per_file()
    {
        using Fake f = Make(classic: false);
        Assert.True(ClientDetector.DetectOfficial(f.Loc).HasProfiles);
        ClientInstaller.Install(f.Options(keys: ["msstore:latest"]));
        Assert.Contains("-javaagent:", f.Args(f.StoreFile, "latest"));
    }

    [Fact]
    public void Uninstall_cleans_both_files()
    {
        using Fake f = Make();
        ClientInstaller.Install(f.Options());
        InstallReport u = ClientInstaller.Uninstall(f.Loc, ["livenbt-agent.jar"], false, f.AgentDir, () => false);
        Assert.False(u.HasErrors);
        Assert.Null(f.Args(f.StoreFile, "latest"));
        Assert.Null(f.Args(f.ClassicFile, "latest"));
        Assert.Equal("-Xmx6G", f.Args(f.ClassicFile, "modded"));       // -Dlivenbt.config removed as well
    }

    // ---- A15: a profile with its own game folder reads the shared config

    [Fact]
    public void Custom_game_dir_profile_points_at_the_shared_config()
    {
        using Fake f = Make(store: false);
        ClientInstaller.Install(f.Options());
        string shared = LiveNbtConfig.PathIn(f.Mc);
        string args = f.Args(f.ClassicFile, "modded")!;
        Assert.Equal(shared, JavaCommandLine.PropertyValue(args, LiveNbtConfig.ConfigProperty));
        Assert.Null(JavaCommandLine.PropertyValue(f.Args(f.ClassicFile, "latest")!, LiveNbtConfig.ConfigProperty));   // default dir: not needed
        Assert.False(File.Exists(LiveNbtConfig.PathIn(f.GameDir)));

        // idempotent: a second run changes nothing
        string before = File.ReadAllText(f.ClassicFile);
        Assert.Equal(0, ClientInstaller.Install(f.Options()).ChangeCount);
        Assert.Equal(before, File.ReadAllText(f.ClassicFile));
    }

    [Fact]
    public void An_older_install_without_the_config_argument_is_repaired()
    {
        using Fake f = Make(store: false);
        ClientInstaller.Install(f.Options());
        JsonObject p = f.Profiles(f.ClassicFile);
        p["modded"]!["javaArgs"] = JavaCommandLine.RemoveProperty(f.Args(f.ClassicFile, "modded")!, LiveNbtConfig.ConfigProperty, out _);
        File.WriteAllText(f.ClassicFile, new JsonObject { ["profiles"] = p.DeepClone() }.ToJsonString());
        InstallReport r = ClientInstaller.Install(f.Options());
        Assert.Contains(r.Lines, l => l.Kind == ReportKind.Changed && l.Text.Contains("Modded"));
        Assert.NotNull(JavaCommandLine.PropertyValue(f.Args(f.ClassicFile, "modded")!, LiveNbtConfig.ConfigProperty));
    }

    [Fact]
    public void Shared_path_with_a_space_copies_the_token_into_the_game_dir_instead()
    {
        using Fake f = Make(store: false, userFolder: "A B");
        ClientInstaller.Install(f.Options());
        Assert.Null(JavaCommandLine.PropertyValue(f.Args(f.ClassicFile, "modded")!, LiveNbtConfig.ConfigProperty));
        LiveNbtConfig shared = LiveNbtConfig.TryRead(f.Mc)!;
        Assert.Equal(shared, LiveNbtConfig.TryRead(f.GameDir));
    }

    [Fact]
    public void Same_game_dir_as_minecraft_is_not_custom()
    {
        var p = new LauncherProfile("k", "n", "custom", "26.4.1", "26.4.1", "26.4.1", null, null, @"C:\x\.minecraft\");
        Assert.False(ClientInstaller.HasOwnGameDir(p, @"C:\x\.minecraft"));
        Assert.True(ClientInstaller.HasOwnGameDir(p with { GameDir = @"C:\x\other" }, @"C:\x\.minecraft"));
        Assert.False(ClientInstaller.HasOwnGameDir(p with { GameDir = null }, @"C:\x\.minecraft"));
    }

    // ---- A27: snapshots never, latest-release only while it resolves to the supported version

    [Fact]
    public void Latest_snapshot_is_never_wired_even_when_picked()
    {
        using Fake f = Make();
        InstallReport r = ClientInstaller.Install(f.Options(keys: ["snap", "msstore:storeSnap", "latest"]));
        Assert.Null(f.Args(f.ClassicFile, "snap"));
        Assert.Null(f.Args(f.StoreFile, "storeSnap"));
        Assert.Contains(r.Lines, l => l.Kind == ReportKind.Skipped && l.Text.Contains("snapshots are not supported"));
    }

    [Fact]
    public void Latest_snapshot_is_skipped_by_the_generic_rule_too()
    {
        var snap = new LauncherProfile("s", "Latest snapshot", "latest-snapshot", "latest-snapshot", "26.4.1", "26.4.1", null, null, null);
        Assert.False(ClientInstaller.IsTarget(snap, "26.4.1"));
        Assert.False(ClientInstaller.IsTarget(snap, null));
        var latest = new LauncherProfile("l", "Latest release", "latest-release", "latest-release", "26.4.1", "26.4.1", null, null, null);
        Assert.True(ClientInstaller.IsTarget(latest, "26.4.1"));
        Assert.False(ClientInstaller.IsTarget(latest with { GameVersion = "26.5" }, "26.4.1"));
        Assert.False(ClientInstaller.IsTarget(latest with { GameVersion = null, ResolvedVersionId = null }, null));
    }

    [Fact]
    public void Latest_release_is_wired_with_a_warning_and_flagged_after_a_minecraft_update()
    {
        using Fake f = Make(store: false);
        InstallReport r = ClientInstaller.Install(f.Options());
        Assert.Contains(r.Lines, l => l.Kind == ReportKind.Warning && l.Text.Contains("follows the newest Minecraft release"));
        Assert.True(File.Exists(Path.Combine(f.AgentDir, ClientInstallRecord.FileName)));
        Assert.Empty(ClientInstaller.StaleProfiles(f.Loc, f.AgentDir));

        // Minecraft 26.5 comes out: latest-release now runs it, the agent is still for 26.4.1
        string d = Path.Combine(f.Mc, "versions", "26.5");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "26.5.json"), "{\"id\":\"26.5\",\"type\":\"release\",\"releaseTime\":\"2027-03-01T10:00:00+00:00\"}");
        string stale = Assert.Single(ClientInstaller.StaleProfiles(f.Loc, f.AgentDir));
        Assert.Contains("Minecraft 26.5", stale);
        Assert.Contains("26.4.1", stale);
        Assert.False(ClientInstaller.IsTarget(ClientDetector.DetectOfficial(f.Loc).Profiles.Single(p => p.Key == "latest"), "26.4.1"));
    }

    // ---- A16: an existing app profile keeps its token

    [Fact]
    public void A_local_server_profile_is_never_overwritten()
    {
        ConnectionEntry server = new("My server", "127.0.0.1", 25600, "server-token");
        ConnectionPlan plan = ConnectionProfiles.Plan([server], "Singleplayer", "127.0.0.1", 25599, "game-token");
        Assert.Equal(ConnectionAction.Added, plan.Action);
        Assert.Equal("Singleplayer", plan.Name);
    }

    [Fact]
    public void A_singleplayer_profile_with_another_token_is_kept_and_a_new_one_added()
    {
        using var t = new TempDir();
        string file = t.File("profiles.json", """
            [ { "Name": "Singleplayer", "Host": "127.0.0.1", "Port": 25599, "Token": "old" },
              { "Name": "Singleplayer 2", "Host": "10.0.0.2", "Port": 25599, "Token": "x", "Extra": 1 } ]
            """);
        ConnectionPlan plan = ConnectionProfiles.Save(file, "Singleplayer", "127.0.0.1", 25599, "new", dryRun: false);
        Assert.Equal(ConnectionAction.Added, plan.Action);
        Assert.Equal("Singleplayer 3", plan.Name);
        Assert.Equal("Singleplayer", plan.KeptName);
        List<ConnectionEntry> after = ConnectionProfiles.Read(file);
        Assert.Equal("old", after.Single(p => p.Name == "Singleplayer").Token);
        Assert.Equal("new", after.Single(p => p.Name == "Singleplayer 3").Token);
        Assert.Contains("\"Extra\": 1", File.ReadAllText(file));                 // unknown fields survive

        // same token again: nothing added
        Assert.Equal(ConnectionAction.Unchanged, ConnectionProfiles.Save(file, "Singleplayer", "localhost", 25599, "new", false).Action);
        Assert.Equal(3, ConnectionProfiles.Read(file).Count);
    }

    [Fact]
    public void A_fresh_game_config_adopts_the_app_profile_token()
    {
        using Fake f = Make(store: false);
        var app = new List<ConnectionEntry> { new("Singleplayer", "127.0.0.1", 25599, "abcdabcdabcdabcdabcdabcdabcdabcd") };
        string? adopt = ConnectionProfiles.TokenToAdopt(app, "Singleplayer", "127.0.0.1", 25599);
        InstallReport r = ClientInstaller.Install(f.Options(adopt: adopt));
        Assert.Equal("abcdabcdabcdabcdabcdabcdabcdabcd", LiveNbtConfig.TryRead(f.Mc)!.Token);
        Assert.Contains(r.Lines, l => l.Text.Contains("token your LiveNBT app already uses"));
        Assert.Equal(ConnectionAction.Unchanged, ConnectionProfiles.Plan(app, "Singleplayer", "127.0.0.1", 25599, LiveNbtConfig.TryRead(f.Mc)!.Token).Action);
    }

    [Fact]
    public void An_existing_config_token_is_never_replaced_by_the_adopted_one()
    {
        using Fake f = Make(store: false);
        Directory.CreateDirectory(Path.Combine(f.Mc, "config"));
        File.WriteAllText(LiveNbtConfig.PathIn(f.Mc), "{\"token\":\"keepme\"}");
        ClientInstaller.Install(f.Options(adopt: "other"));
        Assert.Equal("keepme", LiveNbtConfig.TryRead(f.Mc)!.Token);
    }

    [Fact]
    public void Unreadable_app_profiles_are_left_alone()
    {
        using var t = new TempDir();
        string file = t.File("profiles.json", "{ not json");
        Assert.Throws<IOException>(() => ConnectionProfiles.Save(file, "Singleplayer", "127.0.0.1", 25599, "t", false));
        Assert.Equal("{ not json", File.ReadAllText(file));
    }

    // ---- C42 and small helpers

    [Fact]
    public void Token_mask_shows_only_the_first_four_characters()
    {
        string token = "d6c5d26c16f4a75d953a9c9ce7ca0013";
        string masked = LiveNbtConfig.Mask(token);
        Assert.StartsWith("d6c5", masked);
        Assert.DoesNotContain(token[4..8], masked);
        Assert.Contains("32 characters", masked);
        Assert.Equal("(none)", LiveNbtConfig.Mask(""));
    }

    [Fact]
    public void Property_helpers_append_once_and_remove_cleanly()
    {
        string a = JavaCommandLine.AppendProperty("-Xmx2G -javaagent:x.jar", "livenbt.config", @"C:\m\config\livenbt.json", out bool c1);
        Assert.True(c1);
        Assert.Equal(@"-Xmx2G -javaagent:x.jar -Dlivenbt.config=C:\m\config\livenbt.json", a);
        Assert.Equal(a, JavaCommandLine.AppendProperty(a, "livenbt.config", "other", out bool c2));
        Assert.False(c2);
        Assert.Equal("-Xmx2G -javaagent:x.jar", JavaCommandLine.RemoveProperty(a, "livenbt.config", out bool c3));
        Assert.True(c3);
        Assert.Equal("\"-Dk=a b\"", JavaCommandLine.PropertyArg("k", "a b"));
    }

    [Fact]
    public void Profile_json_keeps_plus_signs_readable()
    {
        using Fake f = Make(store: false);
        ClientInstaller.Install(f.Options());
        string text = File.ReadAllText(f.ClassicFile);
        Assert.Contains("-XX:+UseG1GC", text);
        Assert.DoesNotContain("\\u002B", text);
    }

    [Fact]
    public void Launcher_open_is_flagged_on_the_report()
    {
        using Fake f = Make();
        InstallReport r = ClientInstaller.Install(f.Options(running: true));
        Assert.True(r.LauncherWasOpen);
        Assert.Null(f.Args(f.StoreFile, "latest"));
        Assert.Contains(r.Manual, m => m.Where.StartsWith("Minecraft Launcher"));
    }
}
