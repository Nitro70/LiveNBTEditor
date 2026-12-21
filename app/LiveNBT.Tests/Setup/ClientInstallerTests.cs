using Xunit;
using System.IO;
using System.Text.Json.Nodes;
using LiveNBT.Setup;

namespace LiveNBT.Tests.Setup;

public class ClientInstallerTests
{
    private const string Profiles = """
    {
      "profiles": {
        "latest": { "name": "", "type": "latest-release", "lastVersionId": "latest-release", "lastUsed": "2026-12-20T21:17:51.236Z" },
        "snap": { "name": "", "type": "latest-snapshot", "lastVersionId": "latest-snapshot", "lastUsed": "2026-05-15T01:01:02.343Z" },
        "old263": { "name": "Survival 26.3", "type": "custom", "lastVersionId": "26.3", "javaArgs": "-Xmx4G", "lastUsed": "2026-10-01T00:00:00.000Z" },
        "fabric": { "name": "Fabric 26.4", "type": "custom", "lastVersionId": "fabric-loader-0.20.1-26.4", "lastUsed": "2026-12-12T21:29:20.000Z" },
        "legacy": { "name": "1.12.2", "type": "custom", "lastVersionId": "1.12.2-forge-14.23.5.2860" },
        "mine": { "name": "Mine", "type": "custom", "lastVersionId": "26.4.1", "javaArgs": "-Xmx6G -javaagent:C:\\Old\\livenbt-agent.jar -Dnet.bytebuddy.experimental=true" }
      },
      "settings": { "keepLauncherOpen": false },
      "version": 3
    }
    """;

    private static (TempDir T, ClientLocations Loc, string Mc, string Agent) Fake()
    {
        var t = new TempDir();
        string mc = t.Sub("AppData", "Roaming", ".minecraft");
        File.WriteAllText(Path.Combine(mc, "launcher_profiles.json"), Profiles);
        void Version(string id, string type, string time, string? inherits = null)
        {
            string d = Path.Combine(mc, "versions", id);
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, id + ".json"),
                $"{{\"id\":\"{id}\",\"type\":\"{type}\",\"releaseTime\":\"{time}\"" + (inherits is null ? "" : $",\"inheritsFrom\":\"{inherits}\"") + "}");
        }
        Version("26.3", "release", "2026-09-15T10:00:00+00:00");
        Version("26.4.1", "release", "2026-12-17T14:36:40+00:00");
        Version("26.4.1-rc-1", "snapshot", "2026-12-10T10:08:56+00:00");
        Version("fabric-loader-0.20.1-26.4", "release", "2026-12-12T00:00:00+00:00", "26.4");
        var loc = ClientLocations.UnderRoot(t.Path, mc);
        string agent = FakeJars.Agent(Path.Combine(t.Path, "dl", "livenbt-agent.jar"));
        return (t, loc, mc, agent);
    }

    [Fact]
    public void Detects_versions_profiles_and_resolves_latest_release()
    {
        var (t, loc, _, _) = Fake();
        using (t)
        {
            OfficialLauncherInfo info = ClientDetector.DetectOfficial(loc);
            Assert.Equal("26.4.1", info.LatestRelease);
            LauncherProfile latest = info.Profiles.Single(p => p.Key == "latest");
            Assert.Equal("Latest release", latest.DisplayName);
            Assert.Equal("26.4.1", latest.GameVersion);
            Assert.Equal("26.4", info.Profiles.Single(p => p.Key == "fabric").GameVersion);
            Assert.Equal("1.12.2", info.Profiles.Single(p => p.Key == "legacy").GameVersion);
            Assert.Equal("latest", info.MostRecentProfile!.Key);
        }
    }

    [Fact]
    public void Wires_only_profiles_for_the_agent_version_and_moves_old_paths()
    {
        var (t, loc, mc, agent) = Fake();
        using (t)
        {
            string agentDir = Path.Combine(t.Path, "agents");
            InstallReport r = ClientInstaller.Install(new ClientInstallOptions
            {
                Agents = [new AgentSpec(agent)], Locations = loc, AgentDir = agentDir, AgentMinecraftVersion = "26.4.1",
                IsLauncherRunning = () => false,
            });
            Assert.False(r.HasErrors);
            JsonObject p = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mc, "launcher_profiles.json")))!["profiles"]!;
            string jar = Path.Combine(agentDir, "livenbt-agent.jar");
            Assert.Equal($"{ClientInstaller.DefaultJvmArgs} -javaagent:{jar} -Dnet.bytebuddy.experimental=true", p["latest"]!["javaArgs"]!.GetValue<string>());
            Assert.Equal($"-Xmx6G -javaagent:{jar} -Dnet.bytebuddy.experimental=true", p["mine"]!["javaArgs"]!.GetValue<string>());
            Assert.Equal("-Xmx4G", p["old263"]!["javaArgs"]!.GetValue<string>());     // 26.3 profile skipped
            Assert.Null(p["fabric"]!["javaArgs"]);
            Assert.True(File.Exists(Path.Combine(mc, "launcher_profiles.json" + ClientInstaller.ProfilesBackupSuffix)));
            Assert.True(File.Exists(LiveNbtConfig.PathIn(mc)));
            Assert.Contains(r.Lines, l => l.Kind == ReportKind.Skipped && l.Text.Contains("\"Survival 26.3\" (Minecraft 26.3)"));
        }
    }

    [Fact]
    public void Install_is_idempotent_and_uninstall_restores_the_launcher_defaults()
    {
        var (t, loc, mc, agent) = Fake();
        using (t)
        {
            string agentDir = Path.Combine(t.Path, "agents");
            var opts = new ClientInstallOptions
            {
                Agents = [new AgentSpec(agent)], Locations = loc, AgentDir = agentDir, AgentMinecraftVersion = "26.4.1", IsLauncherRunning = () => false,
            };
            ClientInstaller.Install(opts);
            string once = File.ReadAllText(Path.Combine(mc, "launcher_profiles.json"));
            InstallReport again = ClientInstaller.Install(opts);
            Assert.Equal(0, again.ChangeCount);
            Assert.Equal(once, File.ReadAllText(Path.Combine(mc, "launcher_profiles.json")));

            InstallReport u = ClientInstaller.Uninstall(loc, ["livenbt-agent.jar"], false, agentDir, () => false);
            Assert.False(u.HasErrors);
            JsonObject p = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mc, "launcher_profiles.json")))!["profiles"]!;
            Assert.Null(p["latest"]!["javaArgs"]);                     // had none before: launcher defaults again
            Assert.Equal("-Xmx6G", p["mine"]!["javaArgs"]!.GetValue<string>());
            Assert.False(File.Exists(Path.Combine(agentDir, "livenbt-agent.jar")));
        }
    }

    [Fact]
    public void Launcher_open_means_no_edit_and_a_manual_line()
    {
        var (t, loc, mc, agent) = Fake();
        using (t)
        {
            string before = File.ReadAllText(Path.Combine(mc, "launcher_profiles.json"));
            InstallReport r = ClientInstaller.Install(new ClientInstallOptions
            {
                Agents = [new AgentSpec(agent)], Locations = loc, AgentDir = Path.Combine(t.Path, "agents"),
                AgentMinecraftVersion = "26.4.1", IsLauncherRunning = () => true,
            });
            Assert.Equal(before, File.ReadAllText(Path.Combine(mc, "launcher_profiles.json")));
            Assert.Contains(r.Lines, l => l.Kind == ReportKind.Warning && l.Text.Contains("launcher is open"));
            Assert.Single(r.Manual);
        }
    }

    [Fact]
    public void Dry_run_touches_nothing()
    {
        var (t, loc, mc, agent) = Fake();
        using (t)
        {
            string before = File.ReadAllText(Path.Combine(mc, "launcher_profiles.json"));
            InstallReport r = ClientInstaller.Install(new ClientInstallOptions
            {
                Agents = [new AgentSpec(agent)], Locations = loc, AgentDir = Path.Combine(t.Path, "agents"),
                AgentMinecraftVersion = "26.4.1", IsLauncherRunning = () => false, DryRun = true,
            });
            Assert.True(r.ChangeCount > 0);
            Assert.Equal(before, File.ReadAllText(Path.Combine(mc, "launcher_profiles.json")));
            Assert.False(Directory.Exists(Path.Combine(t.Path, "agents")));
            Assert.False(File.Exists(LiveNbtConfig.PathIn(mc)));
        }
    }

    [Fact]
    public void Generic_agent_without_version_uses_the_26x_rule_and_many_jars()
    {
        var (t, loc, mc, agent) = Fake();
        using (t)
        {
            string other = FakeJars.Agent(Path.Combine(t.Path, "dl", "xray-agent.jar"));
            ClientInstaller.Install(new ClientInstallOptions
            {
                Agents = [new AgentSpec(agent), new AgentSpec(other)], Locations = loc, AgentDir = Path.Combine(t.Path, "agents"),
                IsLauncherRunning = () => false, WriteLiveNbtConfig = false,
            });
            JsonObject p = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mc, "launcher_profiles.json")))!["profiles"]!;
            string fabric = p["fabric"]!["javaArgs"]!.GetValue<string>();
            Assert.Contains("livenbt-agent.jar", fabric);
            Assert.Contains("xray-agent.jar", fabric);
            Assert.Null(p["legacy"]!["javaArgs"]);
            Assert.False(File.Exists(LiveNbtConfig.PathIn(mc)));
        }
    }

    [Fact]
    public void Third_party_instances_are_listed_not_edited()
    {
        var (t, loc, _, agent) = Fake();
        using (t)
        {
            string inst = t.Sub("AppData", "Roaming", "PrismLauncher", "instances", "Vanilla 26.4.1");
            File.WriteAllText(Path.Combine(inst, "instance.cfg"), "[General]\nname=Vanilla 26.4.1\n");
            File.WriteAllText(Path.Combine(inst, "mmc-pack.json"), "{\"components\":[{\"uid\":\"net.minecraft\",\"version\":\"26.4.1\"}]}");
            string cfgBefore = File.ReadAllText(Path.Combine(inst, "instance.cfg"));
            var found = ClientDetector.DetectThirdParty(loc);
            Assert.Contains(found, i => i.Launcher == ThirdPartyLauncher.Prism && i.MinecraftVersion == "26.4.1");

            InstallReport r = ClientInstaller.Install(new ClientInstallOptions
            {
                Agents = [new AgentSpec(agent)], Locations = loc, AgentDir = Path.Combine(t.Path, "agents"),
                AgentMinecraftVersion = "26.4.1", IsLauncherRunning = () => false, DryRun = true,
            });
            Assert.Contains(r.Manual, m => m.Where.StartsWith("Prism Launcher") && m.Text.Contains("-javaagent:"));
            Assert.Equal(cfgBefore, File.ReadAllText(Path.Combine(inst, "instance.cfg")));
        }
    }

    [Fact]
    public void Default_agent_dir_has_no_spaces()
    {
        var loc = new ClientLocations { AppData = @"C:\Users\A B\AppData\Roaming", LocalAppData = @"C:\x", Home = @"C:\Users\A B", MinecraftDir = @"C:\Users\A B\AppData\Roaming\.minecraft" };
        Assert.DoesNotContain(' ', ClientInstaller.DefaultAgentDir(loc));
    }
}
