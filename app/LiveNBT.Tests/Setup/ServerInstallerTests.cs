using Xunit;
using System.IO;
using System.Text;
using LiveNBT.Setup;

namespace LiveNBT.Tests.Setup;

public class LaunchScriptTests
{
    [Fact]
    public void Patches_lf_script_and_keeps_line_endings_and_backup()
    {
        using var t = new TempDir();
        string original = "#!/bin/bash\n# java -jar old.jar (comment, untouched)\ncd \"$(dirname \"$0\")\"\njava -Xmx4G -jar server.jar nogui\n";
        string sh = t.File("start.sh", original);
        var report = new InstallReport(false);

        Assert.Equal(ScriptPatchOutcome.Patched, LaunchScripts.Patch(sh, ["livenbt-agent.jar"], true, false, report));
        string after = File.ReadAllText(sh);
        Assert.Equal(original.Replace("java -Xmx4G -jar", "java -Xmx4G -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar"), after);
        Assert.DoesNotContain("\r\n", after);
        Assert.Equal(original, File.ReadAllText(sh + SafeFile.BackupSuffix));

        // second run: nothing changes, the backup stays the pre-install original
        Assert.Equal(ScriptPatchOutcome.AlreadyPresent, LaunchScripts.Patch(sh, ["livenbt-agent.jar"], true, false, new InstallReport(false)));
        Assert.Equal(after, File.ReadAllText(sh));
        Assert.Equal(original, File.ReadAllText(sh + SafeFile.BackupSuffix));

        // uninstall: byte-identical original, backup removed
        Assert.True(LaunchScripts.Unpatch(sh, ["livenbt-agent.jar"], false, new InstallReport(false)));
        Assert.Equal(original, File.ReadAllText(sh));
        Assert.False(File.Exists(sh + SafeFile.BackupSuffix));
    }

    [Fact]
    public void Patches_crlf_batch_file_with_bom_and_skips_rem_lines()
    {
        using var t = new TempDir();
        string text = "@echo off\r\nREM java -jar server.jar\r\n:: java -jar server.jar\r\njava -Xmx2G -jar server.jar nogui\r\npause\r\n";
        string bat = Path.Combine(t.Path, "start.bat");
        File.WriteAllBytes(bat, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]);

        LaunchScripts.Patch(bat, ["livenbt-agent.jar"], true, false, new InstallReport(false));
        byte[] bytes = File.ReadAllBytes(bat);
        Assert.True(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        string after = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Equal(text.Replace("\r\njava -Xmx2G -jar", "\r\njava -Xmx2G -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar"), after);
        Assert.Contains("REM java -jar server.jar\r\n", after);
        Assert.Equal(5, after.Split("\r\n").Length - 1);
    }

    [Fact]
    public void Dry_run_writes_nothing()
    {
        using var t = new TempDir();
        string sh = t.File("run.sh", "java -jar server.jar\n");
        var report = new InstallReport(true);
        Assert.Equal(ScriptPatchOutcome.Patched, LaunchScripts.Patch(sh, ["livenbt-agent.jar"], true, true, report));
        Assert.Equal("java -jar server.jar\n", File.ReadAllText(sh));
        Assert.False(File.Exists(sh + SafeFile.BackupSuffix));
        Assert.Contains(report.Lines, l => l.Text.StartsWith("(dry run)"));
    }

    [Fact]
    public void Repair_restores_a_broken_script_from_backup()
    {
        using var t = new TempDir();
        string sh = t.File("start.sh", "java -jar server.jar nogui\n");
        LaunchScripts.Patch(sh, ["livenbt-agent.jar"], true, false, new InstallReport(false));
        File.WriteAllText(sh, "echo oops\n");    // someone broke it
        Assert.True(LaunchScripts.RestoreBackup(sh, false, new InstallReport(false)));
        Assert.Equal("java -jar server.jar nogui\n", File.ReadAllText(sh));
    }

    [Fact]
    public void User_jvm_args_gets_one_arg_per_line_and_is_reversible()
    {
        using var t = new TempDir();
        string original = "# Xmx and Xms set the maximum and minimum RAM usage\n-Xmx4G\n";
        string f = t.File("user_jvm_args.txt", original);
        Assert.True(UserJvmArgsFile.Patch(f, ["livenbt-agent.jar"], true, false, new InstallReport(false)));
        Assert.Equal(original + "-javaagent:livenbt-agent.jar\n-Dnet.bytebuddy.experimental=true\n", File.ReadAllText(f));
        Assert.False(UserJvmArgsFile.Patch(f, ["livenbt-agent.jar"], true, false, new InstallReport(false)));
        Assert.True(UserJvmArgsFile.Unpatch(f, ["livenbt-agent.jar"], false, new InstallReport(false)));
        Assert.Equal(original, File.ReadAllText(f));
    }
}

public class ServerInstallerTests
{
    private static SystemLocations NoSystem(TempDir t) => new() { SystemdUnitDirs = [], McsManagerDataDirs = [] };

    private static (TempDir T, string Server, string Agent) Plain(string version = "26.4.1")
    {
        var t = new TempDir();
        string server = t.Sub("server");
        FakeJars.Server(Path.Combine(server, "server.jar"), version);
        File.WriteAllText(Path.Combine(server, "server.properties"), "server-port=25565\nlevel-name=world\n");
        File.WriteAllText(Path.Combine(server, "eula.txt"), "eula=true\n");
        string agent = FakeJars.Agent(Path.Combine(t.Path, "dl", "livenbt-agent.jar"));
        return (t, server, agent);
    }

    [Fact]
    public void Inspect_reads_version_json_properties_and_config()
    {
        var (t, server, _) = Plain();
        using (t)
        {
            File.WriteAllText(Path.Combine(server, "start.sh"), "java -jar server.jar nogui\n");
            Directory.CreateDirectory(Path.Combine(server, "config"));
            File.WriteAllText(Path.Combine(server, "config", "livenbt.json"), "{\"bind\":\"0.0.0.0\",\"port\":25600,\"token\":\"abc\"}");
            ServerInfo info = ServerInspector.Inspect(server, NoSystem(t));
            Assert.True(info.LooksLikeServer);
            Assert.Equal("26.4.1", info.MinecraftVersion);
            Assert.Equal(25565, info.ServerPort);
            Assert.Equal("abc", info.ExistingConfig!.Token);
            Assert.Equal(25600, info.ExistingConfig.Port);
            Assert.Single(info.ScriptLaunches);
        }
    }

    [Fact]
    public void Plain_folder_without_scripts_gets_the_manual_line()
    {
        var (t, server, agent) = Plain();
        using (t)
        {
            InstallReport r = ServerInstaller.Install(new ServerInstallOptions
            {
                ServerDir = server, Agents = [new AgentSpec(agent)], System = NoSystem(t), AgentMinecraftVersion = "26.4.1",
            });
            Assert.False(r.HasErrors);
            Assert.True(File.Exists(Path.Combine(server, "livenbt-agent.jar")));
            LiveNbtConfig cfg = LiveNbtConfig.TryRead(server)!;
            Assert.Equal("127.0.0.1", cfg.Bind);
            Assert.Equal(32, cfg.Token.Length);
            ManualStep step = Assert.Single(r.Manual);
            Assert.Equal("-javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true", step.Text);
            Assert.Contains("-jar server.jar nogui", step.Note);
        }
    }

    [Fact]
    public void Install_keeps_existing_token_and_changes_bind_and_port()
    {
        var (t, server, agent) = Plain();
        using (t)
        {
            Directory.CreateDirectory(Path.Combine(server, "config"));
            File.WriteAllText(Path.Combine(server, "config", "livenbt.json"), "{\"bind\":\"127.0.0.1\",\"port\":25599,\"token\":\"keepme\"}");
            ServerInstaller.Install(new ServerInstallOptions
            {
                ServerDir = server, Agents = [new AgentSpec(agent)], System = NoSystem(t), Bind = "0.0.0.0", Port = 25610,
            });
            LiveNbtConfig cfg = LiveNbtConfig.TryRead(server)!;
            Assert.Equal(("0.0.0.0", 25610, "keepme"), (cfg.Bind, cfg.Port, cfg.Token));
        }
    }

    [Fact]
    public void Script_folder_is_patched_and_uninstall_restores_everything()
    {
        var (t, server, agent) = Plain();
        using (t)
        {
            const string sh = "#!/bin/sh\njava -Xmx2G -jar server.jar nogui\n";
            const string bat = "@echo off\r\njava -Xmx2G -jar server.jar nogui\r\n";
            File.WriteAllText(Path.Combine(server, "start.sh"), sh);
            File.WriteAllText(Path.Combine(server, "start.bat"), bat);
            var opts = new ServerInstallOptions { ServerDir = server, Agents = [new AgentSpec(agent)], System = NoSystem(t) };

            InstallReport r = ServerInstaller.Install(opts);
            Assert.Empty(r.Manual);
            Assert.Contains("-javaagent:livenbt-agent.jar", File.ReadAllText(Path.Combine(server, "start.sh")));
            Assert.Contains("-javaagent:livenbt-agent.jar", File.ReadAllText(Path.Combine(server, "start.bat")));

            InstallReport again = ServerInstaller.Install(opts);
            Assert.Equal(0, again.ChangeCount);

            InstallReport u = ServerInstaller.Uninstall(server, null, false, NoSystem(t));
            Assert.False(u.HasErrors);
            Assert.Equal(sh, File.ReadAllText(Path.Combine(server, "start.sh")));
            Assert.Equal(bat, File.ReadAllText(Path.Combine(server, "start.bat")));
            Assert.False(File.Exists(Path.Combine(server, "livenbt-agent.jar")));
            Assert.Empty(Directory.GetFiles(server, "*" + SafeFile.BackupSuffix));
            Assert.True(File.Exists(LiveNbtConfig.PathIn(server)));   // the token is kept unless asked
        }
    }

    [Fact]
    public void Version_mismatch_warns()
    {
        var (t, server, agent) = Plain("26.3");
        using (t)
        {
            InstallReport r = ServerInstaller.Install(new ServerInstallOptions
            {
                ServerDir = server, Agents = [new AgentSpec(agent)], System = NoSystem(t), AgentMinecraftVersion = "26.4.1", DryRun = true,
            });
            Assert.Contains(r.Lines, l => l.Kind == ReportKind.Warning && l.Text.Contains("built for Minecraft 26.4.1 but the server runs 26.3"));
            Assert.False(File.Exists(Path.Combine(server, "livenbt-agent.jar")));     // dry run
        }
    }

    [Fact]
    public void McsManager_layout_prints_the_new_start_command_and_edits_no_daemon_file()
    {
        using var t = new TempDir();
        string data = t.Sub("opt", "mcsmanager", "daemon", "data");
        const string uuid = "8f3b2c1d9e0a4b5c8d7e6f5a4b3c2d1e";
        string server = t.Sub("opt", "mcsmanager", "daemon", "data", "InstanceData", uuid);
        FakeJars.Server(Path.Combine(server, "server.jar"), "26.4.1");
        File.WriteAllText(Path.Combine(server, "eula.txt"), "eula=true\n");
        string cfg = t.File(Path.Combine("opt", "mcsmanager", "daemon", "data", "InstanceConfig", uuid + ".json"),
            "{\"nickname\":\"LiveNBT-26.4\",\"startCommand\":\"java -Xmx4G -jar server.jar nogui\",\"cwd\":\"" +
            server.Replace("\\", "\\\\") + "\",\"processType\":\"general\"}");
        string before = File.ReadAllText(cfg);
        string agent = FakeJars.Agent(Path.Combine(t.Path, "livenbt-agent.jar"));

        InstallReport r = ServerInstaller.Install(new ServerInstallOptions
        {
            ServerDir = server, Agents = [new AgentSpec(agent)],
            System = new SystemLocations { SystemdUnitDirs = [], McsManagerDataDirs = [] },   // found from the folder layout alone
        });
        ManualStep step = Assert.Single(r.Manual);
        Assert.StartsWith("MCSManager", step.Where);
        Assert.Equal("java -Xmx4G -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar server.jar nogui", step.Text);
        Assert.Equal(before, File.ReadAllText(cfg));
        Assert.True(File.Exists(Path.Combine(server, "livenbt-agent.jar")));
        Assert.Contains(r.Lines, l => l.Text.Contains("instance \"LiveNBT-26.4\""));
        _ = data;
    }

    [Fact]
    public void McsManager_custom_cwd_is_matched_through_the_config()
    {
        using var t = new TempDir();
        string data = t.Sub("mcsm-data");
        string server = t.Sub("srv", "survival");
        FakeJars.Server(Path.Combine(server, "server.jar"), "26.4.1");
        t.File(Path.Combine("mcsm-data", "InstanceConfig", "abc.json"),
            "{\"nickname\":\"Survival\",\"startCommand\":\"java -jar server.jar\",\"cwd\":\"" + server.Replace("\\", "\\\\") + "\"}");
        PanelInfo p = ServerInspector.DetectPanel(server, new SystemLocations { McsManagerDataDirs = [data], SystemdUnitDirs = [] });
        Assert.Equal(PanelKind.McsManager, p.Kind);
        Assert.Equal("abc", p.InstanceId);
        Assert.Equal("Survival", p.InstanceName);
    }

    [Fact]
    public void Systemd_unit_is_reported_with_the_exact_exec_line()
    {
        using var t = new TempDir();
        string server = t.Sub("srv", "mc");
        FakeJars.Server(Path.Combine(server, "server.jar"), "26.4.1");
        string units = t.Sub("systemd");
        File.WriteAllText(Path.Combine(units, "minecraft.service"),
            $"[Service]\nWorkingDirectory={server}\nExecStart=/usr/bin/java -Xmx4G -jar server.jar nogui\n");
        string agent = FakeJars.Agent(Path.Combine(t.Path, "livenbt-agent.jar"));
        InstallReport r = ServerInstaller.Install(new ServerInstallOptions
        {
            ServerDir = server, Agents = [new AgentSpec(agent)], DryRun = true,
            System = new SystemLocations { SystemdUnitDirs = [units], McsManagerDataDirs = [] },
        });
        ManualStep step = Assert.Single(r.Manual);
        Assert.Equal("ExecStart=/usr/bin/java -Xmx4G -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar server.jar nogui", step.Text);
        Assert.Contains("daemon-reload", step.Note);
    }

    [Fact]
    public void Pterodactyl_paths_get_panel_instructions()
    {
        PanelInfo p = ServerInspector.DetectPanel("/var/lib/pterodactyl/volumes/1234-abcd", new SystemLocations { McsManagerDataDirs = [], SystemdUnitDirs = [] });
        Assert.Equal(PanelKind.Pterodactyl, p.Kind);
    }

    [Fact]
    public void Missing_folder_is_an_error()
    {
        InstallReport r = ServerInstaller.Install(new ServerInstallOptions
        {
            ServerDir = Path.Combine(Path.GetTempPath(), "definitely-not-here-" + Guid.NewGuid()), Agents = [],
        });
        Assert.True(r.HasErrors);
    }

    [Fact]
    public void Non_agent_jar_gets_a_warning()
    {
        var (t, server, _) = Plain();
        using (t)
        {
            string notAgent = FakeJars.Server(Path.Combine(t.Path, "plain.jar"), "1.0");
            InstallReport r = ServerInstaller.Install(new ServerInstallOptions { ServerDir = server, Agents = [new AgentSpec(notAgent)], DryRun = true, System = NoSystem(t) });
            Assert.Contains(r.Lines, l => l.Kind == ReportKind.Warning && l.Text.Contains("no Premain-Class"));
            Assert.True(r.HasErrors);                       // nothing loadable was left to install
            Assert.Empty(r.Manual);
        }
    }

    [Fact]
    public void Attach_only_jar_is_skipped_but_real_agents_still_install()
    {
        var (t, server, agent) = Plain();
        using (t)
        {
            File.WriteAllText(Path.Combine(server, "start.sh"), "java -jar server.jar nogui\n");
            string attachOnly = Path.Combine(t.Path, "attach-only.jar");
            using (var z = System.IO.Compression.ZipFile.Open(attachOnly, System.IO.Compression.ZipArchiveMode.Create))
            using (var w = new StreamWriter(z.CreateEntry("META-INF/MANIFEST.MF").Open()))
                w.Write("Manifest-Version: 1.0\r\nAgent-Class: x.Y\r\n\r\n");
            InstallReport r = ServerInstaller.Install(new ServerInstallOptions
            {
                ServerDir = server, Agents = [new AgentSpec(agent), new AgentSpec(attachOnly)], System = NoSystem(t),
            });
            Assert.False(r.HasErrors);
            string sh = File.ReadAllText(Path.Combine(server, "start.sh"));
            Assert.Contains("-javaagent:livenbt-agent.jar", sh);
            Assert.DoesNotContain("attach-only.jar", sh);
            Assert.False(File.Exists(Path.Combine(server, "attach-only.jar")));
        }
    }

    [Fact]
    public void Bind_warning_for_all_interfaces()
    {
        Assert.Null(NetworkInfo.BindWarning("127.0.0.1"));
        Assert.Contains("firewall", NetworkInfo.BindWarning("0.0.0.0"));
        Assert.Null(NetworkInfo.BindWarning("192.168.1.50"));
        Assert.NotNull(NetworkInfo.BindWarning("8.8.8.8"));
    }
}
