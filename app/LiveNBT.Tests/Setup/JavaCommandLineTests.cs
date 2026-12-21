using Xunit;
using LiveNBT.Setup;

namespace LiveNBT.Tests.Setup;

public class JavaCommandLineTests
{
    private static readonly string[] Agent = ["livenbt-agent.jar"];

    [Theory]
    [InlineData("java -Xmx4G -jar server.jar nogui", "java -Xmx4G -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar server.jar nogui")]
    [InlineData("exec java -jar server.jar --nogui", "exec java -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar server.jar --nogui")]
    [InlineData("\"C:\\Program Files\\Java\\bin\\java.exe\" -Xms1G -jar \"my server.jar\" nogui",
                "\"C:\\Program Files\\Java\\bin\\java.exe\" -Xms1G -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar \"my server.jar\" nogui")]
    [InlineData("$JAVA_BIN -jar minecraft_server.jar", "$JAVA_BIN -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar minecraft_server.jar")]
    [InlineData("%JAVA% -jar server.jar", "%JAVA% -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar server.jar")]
    [InlineData("  /usr/lib/jvm/java-25/bin/java  -jar   server.jar", "  /usr/lib/jvm/java-25/bin/java  -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar   server.jar")]
    public void Inserts_before_jar_and_keeps_the_rest(string line, string expected)
    {
        string? result = JavaCommandLine.InsertAgents(line, Agent, true, out bool changed);
        Assert.True(changed);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Insert_is_idempotent_by_file_name()
    {
        string once = JavaCommandLine.InsertAgents("java -jar server.jar", Agent, true, out _)!;
        string twice = JavaCommandLine.InsertAgents(once, Agent, true, out bool changed)!;
        Assert.False(changed);
        Assert.Equal(once, twice);
        // a different path to the same jar name also counts as installed
        Assert.False(JavaCommandLine.InsertAgents("java -javaagent:/opt/x/livenbt-agent.jar -jar s.jar", Agent, true, out bool c2) is null);
        Assert.False(c2);
    }

    [Fact]
    public void Adds_only_missing_agents_and_the_flag_once()
    {
        string line = "java -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar s.jar";
        string result = JavaCommandLine.InsertAgents(line, ["livenbt-agent.jar", "xray.jar"], true, out bool changed)!;
        Assert.True(changed);
        Assert.Equal("java -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -javaagent:xray.jar -jar s.jar", result);
    }

    [Theory]
    [InlineData("echo starting")]
    [InlineData("java -version")]
    [InlineData("cd /srv/mc")]
    public void Non_launch_lines_are_ignored(string line)
    {
        Assert.Null(JavaCommandLine.InsertAgents(line, Agent, true, out bool changed));
        Assert.False(changed);
    }

    [Fact]
    public void Forge_argfile_line_is_recognised_but_not_patched()
    {
        var launch = JavaCommandLine.Analyze("java @user_jvm_args.txt @libraries/net/forge/unix_args.txt \"$@\"");
        Assert.NotNull(launch);
        Assert.True(launch!.UsesArgFile);
        Assert.Equal(-1, launch.JarFlagToken);
    }

    [Fact]
    public void Remove_restores_the_original_line_exactly()
    {
        const string original = "java -Xmx4G -jar server.jar nogui";
        string patched = JavaCommandLine.InsertAgents(original, ["livenbt-agent.jar", "b.jar"], true, out _)!;
        string removedOne = JavaCommandLine.RemoveAgents(patched, ["b.jar"], out bool c1);
        Assert.True(c1);
        Assert.Contains("-Dnet.bytebuddy.experimental=true", removedOne);    // another agent still needs the flag
        string removedAll = JavaCommandLine.RemoveAgents(removedOne, ["livenbt-agent.jar"], out bool c2);
        Assert.True(c2);
        Assert.Equal(original, removedAll);
    }

    [Fact]
    public void Remove_handles_quoted_and_absolute_paths()
    {
        string args = "-Xmx2G \"-javaagent:C:\\My Stuff\\livenbt-agent.jar\" -Dnet.bytebuddy.experimental=true";
        Assert.Equal("-Xmx2G", JavaCommandLine.RemoveAgents(args, ["livenbt-agent.jar"], out bool changed));
        Assert.True(changed);
    }

    [Fact]
    public void Append_to_jvm_args_string()
    {
        string r = JavaCommandLine.AppendAgents("-Xmx2G ", ["C:\\a\\livenbt-agent.jar"], true, out bool changed);
        Assert.True(changed);
        Assert.Equal("-Xmx2G -javaagent:C:\\a\\livenbt-agent.jar -Dnet.bytebuddy.experimental=true", r);
        Assert.Equal(r, JavaCommandLine.AppendAgents(r, ["C:\\a\\livenbt-agent.jar"], true, out bool again));
        Assert.False(again);
    }

    [Fact]
    public void Pterodactyl_style_command_with_template_jar()
    {
        string r = JavaCommandLine.InsertAgents("java -Xms128M -XX:MaxRAMPercentage=95.0 -jar {{SERVER_JARFILE}}", Agent, true, out _)!;
        Assert.Equal("java -Xms128M -XX:MaxRAMPercentage=95.0 -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar {{SERVER_JARFILE}}", r);
    }
}

public class VersionTests
{
    [Theory]
    [InlineData("26.3", "26.3.0", true)]
    [InlineData("26.4.1", "26.4.1", true)]
    [InlineData("26.4", "26.4.1", false)]
    [InlineData("26.2", "26.3", false)]
    public void Minecraft_equality(string a, string b, bool same) => Assert.Equal(same, MinecraftVersionComparer.Same(a, b));

    [Fact]
    public void Minecraft_ordering_is_numeric_and_release_after_rc()
    {
        var list = new[] { "26.10", "26.4.1", "26.4", "26.4-rc-1", "26.9" }.OrderBy(v => v, MinecraftVersionComparer.Instance).ToList();
        Assert.Equal(["26.4-rc-1", "26.4", "26.4.1", "26.9", "26.10"], list);
    }

    [Fact]
    public void Release_tags_compare()
    {
        Assert.True(ReleaseVersion.TryParse("v0.10.0") > ReleaseVersion.TryParse("v0.9.9"));
        Assert.True(ReleaseVersion.TryParse("v1.0.0") > ReleaseVersion.TryParse("v1.0.0-beta.1"));
        Assert.Equal(ReleaseVersion.TryParse("0.6.0"), ReleaseVersion.TryParse("v0.6.0"));
        Assert.Null(ReleaseVersion.TryParse("nightly"));
    }
}
