using System.IO;
using System.IO.Compression;
using System.Text;
using LiveNBT.App.Mods;
using LiveNBT.App.Services;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>Builds throwaway jars in a temp folder for the mod inspector and library tests.</summary>
internal sealed class TempJars : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "livenbt-mods-tests-" + Guid.NewGuid().ToString("N"));

    public TempJars() => Directory.CreateDirectory(Dir);

    public string Jar(string name, IDictionary<string, string> textEntries, IDictionary<string, byte[]>? binaryEntries = null)
    {
        string path = Path.Combine(Dir, name);
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string k, string v) in textEntries)
        {
            using var w = new StreamWriter(zip.CreateEntry(k).Open(), new UTF8Encoding(false));
            w.Write(v);
        }
        if (binaryEntries is not null)
            foreach ((string k, byte[] v) in binaryEntries)
            {
                using Stream s = zip.CreateEntry(k).Open();
                s.Write(v);
            }
        return path;
    }

    public string File(string name, string content)
    {
        string path = Path.Combine(Dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    /// <summary>A class file header: CAFEBABE, minor 0, major = javaVersion + 44.</summary>
    public static byte[] ClassHeader(int javaVersion) => [0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, (byte)(javaVersion + 44)];

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); } catch { /* temp */ }
    }
}

public class ModInspectorTests : IDisposable
{
    private readonly TempJars _t = new();
    public void Dispose() => _t.Dispose();

    private const string AgentManifest =
        "Manifest-Version: 1.0\r\nPremain-Class: com.example.cool.agent.ModAgent\r\nAgent-Class: com.example.cool.agent.ModAgent\r\n" +
        "Can-Retransform-Classes: true\r\nCan-Redefine-Classes: true\r\nImplementation-Title: Cool Mod\r\n\r\n";

    [Fact]
    public void AgentJar_ReportsManifestMetadataAndJavaVersion()
    {
        string jar = _t.Jar("cool.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = AgentManifest,
            ["livenbt-mod.json"] = """{"id":"cool","name":"Cool Mod","version":"1.2.3","minecraft":"26.4.1","description":"Does cool things.","authors":["Ann","Bo"],"side":"both","homepage":"https://example.org"}""",
        }, new Dictionary<string, byte[]> { ["com/example/cool/agent/ModAgent.class"] = TempJars.ClassHeader(21) });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal(ModKind.AgentMod, r.Kind);
        Assert.Equal("com.example.cool.agent.ModAgent", r.PremainClass);
        Assert.Equal("com.example.cool.agent.ModAgent", r.AgentClass);
        Assert.True(r.CanRetransform);
        Assert.True(r.CanRedefine);
        Assert.True(r.CanInject);
        Assert.True(r.CanInstall);
        Assert.Equal(21, r.AgentJavaVersion);
        Assert.Equal(1, r.ClassCount);
        Assert.Equal("Cool Mod", r.DisplayName);
        Assert.Equal("1.2.3", r.DisplayVersion);
        Assert.Equal("26.4.1", r.DeclaredMinecraft);
        Assert.Equal("both", r.Info!.Side);
        Assert.Equal(["Ann", "Bo"], r.Info.Authors);
        Assert.Equal("https://example.org", r.Info.Homepage);
        Assert.Empty(r.Warnings);
        Assert.Equal(new FileInfo(jar).Length, r.Size);
        Assert.Equal(64, r.Sha256.Length);
        Assert.Equal(ModInspector.ComputeSha256(jar), r.Sha256);
    }

    [Fact]
    public void PremainOnly_CannotInject_ButCanInstall()
    {
        string jar = _t.Jar("pre.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nPremain-Class: a.B\r\n\r\n",
        }, new Dictionary<string, byte[]> { ["a/B.class"] = TempJars.ClassHeader(17) });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal(ModKind.AgentMod, r.Kind);
        Assert.False(r.CanInject);
        Assert.True(r.CanInstall);
        Assert.Contains("cannot be injected", r.Explanation);
    }

    [Fact]
    public void AgentClassMissingFromJar_AndNewerJava_AndNoRetransform_AreWarned()
    {
        string jar = _t.Jar("bad.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: x.Missing\r\nPremain-Class: x.Present\r\nBoot-Class-Path: evil.jar\r\n\r\n",
        }, new Dictionary<string, byte[]> { ["x/Present.class"] = TempJars.ClassHeader(26) });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal(ModKind.AgentMod, r.Kind);
        Assert.Equal("evil.jar", r.BootClassPath);
        Assert.Contains(r.Warnings, w => w.Contains("x.Missing") && w.Contains("not in the jar"));
        Assert.Contains(r.Warnings, w => w.Contains("Java 26"));
        Assert.Contains(r.Warnings, w => w.Contains("Can-Retransform-Classes"));
        Assert.Contains(r.Warnings, w => w.Contains("Boot-Class-Path"));
    }

    [Fact]
    public void ManifestContinuationLines_AreJoined()
    {
        string jar = _t.Jar("long.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: com.example.very.long.package.name.that.wraps.past.seventy\r\n -two.bytes.Agent\r\n\r\n",
        });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal("com.example.very.long.package.name.that.wraps.past.seventy-two.bytes.Agent", r.AgentClass);
    }

    [Fact]
    public void FabricMod_IsDetectedWithNameVersionAndMinecraft()
    {
        string jar = _t.Jar("sodium.jar", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = """{"schemaVersion":1,"id":"sodium","name":"Sodium","version":"0.7.0","depends":{"minecraft":">=26.4","fabricloader":"*"}}""",
            ["sodium.mixins.json"] = "{}",
        });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal(ModKind.Fabric, r.Kind);
        Assert.False(r.CanInject);
        Assert.False(r.CanInstall);
        Assert.Equal("Sodium", r.DisplayName);
        Assert.Equal("0.7.0", r.DisplayVersion);
        Assert.Equal(">=26.4", r.DeclaredMinecraft);
        Assert.Contains("fabric.mod.json", r.LoaderFiles);
        Assert.Contains("sodium.mixins.json", r.MixinConfigs);
        Assert.Contains("Fabric Loader", r.Explanation);
    }

    [Fact]
    public void QuiltMod_IsDetected()
    {
        string jar = _t.Jar("q.jar", new Dictionary<string, string>
        {
            ["quilt.mod.json"] = """{"schema_version":1,"quilt_loader":{"id":"qm","version":"2.0","metadata":{"name":"Quilty"}}}""",
        });
        ModReport r = ModInspector.Inspect(jar);
        Assert.Equal(ModKind.Quilt, r.Kind);
        Assert.Equal("Quilty", r.DisplayName);
        Assert.Contains("Quilt Loader", r.Explanation);
    }

    [Fact]
    public void ForgeModsToml_IsDetectedWithMinecraftRange()
    {
        string jar = _t.Jar("forge.jar", new Dictionary<string, string>
        {
            ["META-INF/mods.toml"] = """
                modLoader="javafml"
                loaderVersion="[47,)"
                [[mods]]
                modId="examplemod"
                version="1.0.0"
                displayName="Example Mod"
                [[dependencies.examplemod]]
                    modId="minecraft"
                    mandatory=true
                    versionRange="[1.20.1,1.21)"
                """,
        });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal(ModKind.Forge, r.Kind);
        Assert.Equal("Example Mod", r.DisplayName);
        Assert.Equal("1.0.0", r.DisplayVersion);
        Assert.Equal("[1.20.1,1.21)", r.DeclaredMinecraft);
        Assert.Contains("Minecraft Forge", r.Explanation);
    }

    [Fact]
    public void NeoForgeModsToml_IsNeoForge()
    {
        string jar = _t.Jar("neo.jar", new Dictionary<string, string>
        {
            ["META-INF/neoforge.mods.toml"] = "[[mods]]\nmodId=\"neo\"\nversion=\"${file.jarVersion}\"\ndisplayName=\"Neo Thing\"\n",
        });
        ModReport r = ModInspector.Inspect(jar);
        Assert.Equal(ModKind.NeoForge, r.Kind);
        Assert.Equal("Neo Thing", r.DisplayName);
        Assert.Null(r.DisplayVersion);   // unexpanded ${...} placeholders are not versions
        Assert.Contains("NeoForge", r.Explanation);
    }

    [Fact]
    public void McmodInfo_IsOldForge()
    {
        string jar = _t.Jar("old.jar", new Dictionary<string, string>
        {
            ["mcmod.info"] = """[{"modid":"old","name":"Old Mod","version":"1.0","mcversion":"1.12.2"}]""",
        });
        ModReport r = ModInspector.Inspect(jar);
        Assert.Equal(ModKind.Forge, r.Kind);
        Assert.Equal("1.12.2", r.DeclaredMinecraft);
    }

    [Fact]
    public void PluginYml_IsServerPlugin()
    {
        string jar = _t.Jar("plugin.jar", new Dictionary<string, string>
        {
            ["plugin.yml"] = "name: Essentials\nversion: '2.21.0'\nmain: com.earth2me.essentials.Essentials\napi-version: '1.21'\n",
        });

        ModReport r = ModInspector.Inspect(jar);

        Assert.Equal(ModKind.BukkitPlugin, r.Kind);
        Assert.Equal("Essentials", r.DisplayName);
        Assert.Equal("2.21.0", r.DisplayVersion);
        Assert.Contains("Paper", r.Explanation);
        Assert.Equal("Server plugin", r.KindLabel);
    }

    [Fact]
    public void PaperPluginYml_IsServerPlugin()
    {
        string jar = _t.Jar("pp.jar", new Dictionary<string, string> { ["paper-plugin.yml"] = "name: PaperThing\nversion: 1\n" });
        Assert.Equal(ModKind.BukkitPlugin, ModInspector.Inspect(jar).Kind);
    }

    [Fact]
    public void MixinConfigWithoutLoader_IsMixinMod()
    {
        string jar = _t.Jar("mx.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nMixinConfigs: thing.mixins.json\r\n\r\n",
            ["thing.mixins.json"] = "{}",
        });
        ModReport r = ModInspector.Inspect(jar);
        Assert.Equal(ModKind.MixinMod, r.Kind);
        Assert.Contains("Mixin", r.Explanation);
    }

    [Fact]
    public void PlainJar_IsLibrary_AndMainClassIsMentioned()
    {
        string lib = _t.Jar("lib.jar", new Dictionary<string, string> { ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\n\r\n" },
            new Dictionary<string, byte[]> { ["org/lib/Util.class"] = TempJars.ClassHeader(8) });
        string app = _t.Jar("app.jar", new Dictionary<string, string> { ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nMain-Class: org.app.Main\r\n\r\n" },
            new Dictionary<string, byte[]> { ["org/app/Main.class"] = TempJars.ClassHeader(17) });

        Assert.Equal(ModKind.Library, ModInspector.Inspect(lib).Kind);
        ModReport a = ModInspector.Inspect(app);
        Assert.Equal(ModKind.Library, a.Kind);
        Assert.Equal("org.app.Main", a.MainClass);
        Assert.Contains("Main-Class", a.Explanation);
    }

    [Fact]
    public void NotAJar_IsReportedWithoutThrowing()
    {
        string txt = _t.File("readme.jar", "this is not a zip");
        ModReport r = ModInspector.Inspect(txt);
        Assert.Equal(ModKind.NotAJar, r.Kind);
        Assert.Equal(64, r.Sha256.Length);
        Assert.False(r.CanInject);
        Assert.NotNull(r.Error);

        ModReport missing = ModInspector.Inspect(Path.Combine(_t.Dir, "nope.jar"));
        Assert.Equal(ModKind.NotAJar, missing.Kind);
    }

    [Fact]
    public void BrokenMetadata_IsAWarningNotAFailure()
    {
        string jar = _t.Jar("m.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: a.A\r\nCan-Retransform-Classes: true\r\n\r\n",
            ["livenbt-mod.json"] = "{ not json",
        }, new Dictionary<string, byte[]> { ["a/A.class"] = TempJars.ClassHeader(21) });
        ModReport r = ModInspector.Inspect(jar);
        Assert.Equal(ModKind.AgentMod, r.Kind);
        Assert.Null(r.Info);
        Assert.Contains(r.Warnings, w => w.Contains("livenbt-mod.json"));
    }

    [Fact]
    public void ModInfo_AcceptsAuthorsAsStringAndRejectsUnknownSide()
    {
        LiveNbtModInfo? i = ModInspector.ParseModInfo("""{"name":"X","authors":"A, B","side":"sideways"}""", out string? err);
        Assert.Null(err);
        Assert.Equal(["A", "B"], i!.Authors);
        Assert.Null(i.Side);
    }
}

public class VersionMatchTests
{
    [Theory]
    [InlineData("26.4.1", "26.4.1", VersionFit.Match)]
    [InlineData("26.4.1", "26.4.2", VersionFit.Mismatch)]
    [InlineData("26.4.x", "26.4.2", VersionFit.Match)]
    [InlineData("26.4.*", "26.5", VersionFit.Mismatch)]
    [InlineData("*", "26.4.1", VersionFit.Match)]
    [InlineData(">=26.4", "26.4.1", VersionFit.Match)]
    [InlineData(">=26.4", "26.3", VersionFit.Mismatch)]
    [InlineData(">=26.3 <26.5", "26.4.1", VersionFit.Match)]
    [InlineData(">=26.3 <26.4", "26.4.1", VersionFit.Mismatch)]
    [InlineData("26.3, 26.4.1", "26.4.1", VersionFit.Match)]
    [InlineData("26.3 || 26.4.1", "26.4.1", VersionFit.Match)]
    [InlineData("~26.4", "26.4.1", VersionFit.Match)]
    [InlineData("~26.4", "26.5", VersionFit.Mismatch)]
    [InlineData("[1.20.1,1.21)", "1.20.4", VersionFit.Match)]
    [InlineData("[1.20.1,1.21)", "1.21", VersionFit.Mismatch)]
    [InlineData("[26.4.1]", "26.4.1", VersionFit.Match)]
    [InlineData(null, "26.4.1", VersionFit.Unknown)]
    [InlineData("26.4.1", null, VersionFit.Unknown)]
    [InlineData("whatever", "26.4.1", VersionFit.Unknown)]
    public void Check(string? declared, string? running, VersionFit expected) =>
        Assert.Equal(expected, VersionMatch.Check(declared, running));

    [Fact]
    public void Describe_IsPlain()
    {
        Assert.Equal("Minecraft version not declared", VersionMatch.Describe(null, "26.4.1"));
        Assert.Equal("Made for 26.4.1, matches 26.4.1", VersionMatch.Describe("26.4.1", "26.4.1"));
        Assert.Equal("Made for 26.3, the game is 26.4.1", VersionMatch.Describe("26.3", "26.4.1"));
        Assert.Equal("Made for 26.3", VersionMatch.Describe("26.3", null));
    }
}

public class ModLibraryTests : IDisposable
{
    private readonly TempJars _t = new();
    public void Dispose() => _t.Dispose();

    private string Agent(string name, string marker) => _t.Jar(name, new Dictionary<string, string>
    {
        ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: a.A\r\n\r\n",
        ["marker.txt"] = marker,
    });

    [Fact]
    public void Add_List_Disable_Enable_Remove()
    {
        var lib = new ModLibrary(Path.Combine(_t.Dir, "lib"));
        string src = Agent("one.jar", "1");

        LibraryEntry e = lib.Add(src, "https://example.org/one.jar");
        Assert.True(File.Exists(e.Path));
        Assert.True(e.Enabled);
        LibraryEntry listed = Assert.Single(lib.List());
        Assert.Equal("https://example.org/one.jar", listed.Source);

        LibraryEntry off = lib.SetEnabled(listed, false);
        Assert.False(off.Enabled);
        Assert.StartsWith(lib.DisabledRoot, off.Path);
        Assert.False(Assert.Single(lib.List()).Enabled);

        LibraryEntry on = lib.SetEnabled(off, true);
        Assert.True(Assert.Single(lib.List()).Enabled);

        lib.Remove(on, recycle: false);
        Assert.Empty(lib.List());
    }

    [Fact]
    public void Add_SameContentTwice_DoesNotDuplicate_DifferentContentSameName_GetsSuffix()
    {
        var lib = new ModLibrary(Path.Combine(_t.Dir, "lib"));
        string a = Agent("mod.jar", "A");
        lib.Add(a);
        lib.Add(a);
        Assert.Single(lib.List());

        Directory.CreateDirectory(Path.Combine(_t.Dir, "other"));
        string b = Path.Combine(_t.Dir, "other", "mod.jar");
        File.Copy(Agent("mod-b.jar", "B"), b);
        LibraryEntry eb = lib.Add(b);
        Assert.Equal("mod (2).jar", eb.FileName);
        Assert.Equal(2, lib.List().Count);
    }

    [Fact]
    public void Add_ReplaceSameName_OverwritesInPlace()
    {
        var lib = new ModLibrary(Path.Combine(_t.Dir, "lib"));
        lib.Add(Agent("dev.jar", "build 1"));
        Directory.CreateDirectory(Path.Combine(_t.Dir, "b2"));
        string rebuilt = Path.Combine(_t.Dir, "b2", "dev.jar");
        File.Copy(Agent("dev2.jar", "build 2 is longer"), rebuilt);

        LibraryEntry e = lib.Add(rebuilt, "project", replaceSameName: true);

        Assert.Equal("dev.jar", e.FileName);
        Assert.Single(lib.List());
        Assert.Equal(ModInspector.ComputeSha256(rebuilt), ModInspector.ComputeSha256(e.Path));
    }

    [Fact]
    public void SafeFileName_StripsInvalidCharsAndLeadingDots()
    {
        Assert.Equal("a_b.jar", ModLibrary.SafeFileName("a:b.jar"));
        Assert.Equal("jar", ModLibrary.SafeFileName("..jar"));
        Assert.Equal("mod.jar", ModLibrary.SafeFileName("  "));
    }

    [Fact]
    public async Task Download_RejectsNonHttpUrls()
    {
        var lib = new ModLibrary(Path.Combine(_t.Dir, "lib"));
        using var http = new System.Net.Http.HttpClient();
        await Assert.ThrowsAsync<ArgumentException>(() => lib.DownloadToStagingAsync("file:///C:/Windows/notepad.exe", http));
        await Assert.ThrowsAsync<ArgumentException>(() => lib.DownloadToStagingAsync("not a url", http));
    }
}

public class ModTemplateTests : IDisposable
{
    private readonly TempJars _t = new();
    public void Dispose() => _t.Dispose();

    [Theory]
    [InlineData("my_mod", "My Mod", "com.me.mymod", true)]
    [InlineData("My_Mod", "My Mod", "com.me.mymod", false)]
    [InlineData("m", "My Mod", "com.me.mymod", false)]
    [InlineData("my_mod", "Bad \"quote\"", "com.me.mymod", false)]
    [InlineData("my_mod", "My Mod", "mymod", false)]
    [InlineData("my_mod", "My Mod", "com.class.mymod", false)]
    [InlineData("my_mod", "My Mod", "com.example.alwaysday", false)]
    [InlineData("my_mod", "My Mod", "dev.nitro.livenbt.x", false)]
    public void Validate(string id, string name, string package, bool ok) =>
        Assert.Equal(ok, ModTemplate.Validate(id, name, package) is null);

    [Fact]
    public void SuggestPackage_FromId() => Assert.Equal("com.example.welcomepack", ModTemplate.SuggestPackage("welcome_pack"));

    [Fact]
    public void EmbeddedTemplate_IsComplete()
    {
        var files = ModTemplate.LoadTemplateFiles().Select(f => f.RelativePath).ToList();
        Assert.Contains("build.gradle", files);
        Assert.Contains("settings.gradle", files);
        Assert.Contains("gradle.properties", files);
        Assert.Contains("gradlew.bat", files);
        Assert.Contains("gradle/wrapper/gradle-wrapper.jar", files);
        Assert.Contains("src/main/resources/livenbt-mod.json", files);
        Assert.Contains("src/main/java/com/example/alwaysday/agent/ModAgent.java", files);
        Assert.Contains("src/main/java/com/example/alwaysday/boot/ModBoot.java", files);
        Assert.DoesNotContain(files, f => f.StartsWith("build/") || f.StartsWith(".gradle/"));
    }

    [Fact]
    public void Create_SubstitutesIdNamePackage_InContentAndPaths()
    {
        string dest = Path.Combine(_t.Dir, "welcome_pack");
        int n = ModTemplate.Create(dest, "welcome_pack", "Welcome Pack", "com.me.welcome");

        Assert.True(n > 8);
        string agent = Path.Combine(dest, "src", "main", "java", "com", "me", "welcome", "agent", "ModAgent.java");
        Assert.True(File.Exists(agent));
        string agentText = File.ReadAllText(agent);
        Assert.StartsWith("package com.me.welcome.agent;", agentText);
        Assert.Contains("\"com/me/welcome/boot/ModBoot.class\"", agentText);
        Assert.Contains("[Welcome Pack]", agentText);
        Assert.DoesNotContain("alwaysday", agentText);

        string build = File.ReadAllText(Path.Combine(dest, "build.gradle"));
        Assert.Contains("'com.me.welcome.agent.ModAgent'", build);
        Assert.Contains("'com.me.welcome.shaded.bytebuddy'", build);
        string props = File.ReadAllText(Path.Combine(dest, "gradle.properties"));
        Assert.Contains("mod_id=welcome_pack", props);
        Assert.Contains("mod_name=Welcome Pack", props);
        Assert.Contains("rootProject.name = 'welcome_pack'", File.ReadAllText(Path.Combine(dest, "settings.gradle")));
        Assert.False(Directory.Exists(Path.Combine(dest, "src", "main", "java", "com", "example")));

        // the wrapper jar is copied byte for byte
        byte[] wrapper = File.ReadAllBytes(Path.Combine(dest, "gradle", "wrapper", "gradle-wrapper.jar"));
        Assert.Equal(0x50, wrapper[0]);   // 'P' of the zip header
        Assert.Equal(0x4B, wrapper[1]);
    }

    [Fact]
    public void Create_RefusesNonEmptyFolder()
    {
        string dest = Path.Combine(_t.Dir, "busy");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "x.txt"), "x");
        Assert.Throws<IOException>(() => ModTemplate.Create(dest, "my_mod", "My Mod", "com.me.mymod"));
    }
}

public class AgentAttachTests : IDisposable
{
    private readonly TempJars _t = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public void AttachArguments_UseTheProvenSelfAttachCommand_AndAddOptionsOnlyWhenSet()
    {
        var plain = AttachService.AttachArguments(@"C:\a\livenbt-agent.jar", 1234, @"C:\g\mod.jar", null);
        Assert.Equal(["--add-modules", "jdk.attach", "-cp", @"C:\a\livenbt-agent.jar", "dev.nitro.livenbt.attach.SelfAttach", "1234", @"C:\g\mod.jar"], plain);
        Assert.Equal(7, AttachService.AttachArguments("a", 1, "b", "   ").Count);
        var opts = AttachService.AttachArguments("a", 1, "b", "debug=true");
        Assert.Equal("debug=true", opts[^1]);
        Assert.Equal(8, opts.Count);
    }

    [Theory]
    [InlineData("Error occurred during initialization of boot layer\njava.lang.module.FindException: Module jdk.attach not found", "jdk.attach")]
    [InlineData("LiveNBT: attach failed: Agent JAR loaded but no Agent-Class attribute", "Agent-Class")]
    [InlineData("com.sun.tools.attach.AgentInitializationException: Agent JAR loaded but agent failed to initialize", "log")]
    [InlineData("LiveNBT: attach failed: Access is denied", "antivirus")]
    [InlineData("com.sun.tools.attach.AttachNotSupportedException: Unable to open socket file", "DisableAttachMechanism")]
    [InlineData("java.lang.UnsupportedClassVersionError: a/B has been compiled by a more recent version", "newer Java")]
    public void ExplainAttachFailure_GivesPlainHints(string output, string expectedFragment)
    {
        string? hint = AttachService.ExplainAttachFailure(output);
        Assert.NotNull(hint);
        Assert.Contains(expectedFragment, hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplainAttachFailure_UnknownOutput_IsNull() => Assert.Null(AttachService.ExplainAttachFailure("something else entirely"));

    [Fact]
    public void AttacherSupportsOptions_ReadsTheSelfAttachClass()
    {
        string without = _t.Jar("old.jar", new Dictionary<string, string>
        {
            ["dev/nitro/livenbt/attach/SelfAttach.class"] = "usage: SelfAttach <pid> <agent-jar-path>",
        });
        string with = _t.Jar("new.jar", new Dictionary<string, string>
        {
            ["dev/nitro/livenbt/attach/SelfAttach.class"] = "usage: SelfAttach <pid> <agent-jar-path> [options]",
        });
        Assert.False(AttachService.AttacherSupportsOptions(without));
        Assert.True(AttachService.AttacherSupportsOptions(with));
        Assert.False(AttachService.AttacherSupportsOptions(Path.Combine(_t.Dir, "missing.jar")));
    }

    [Theory]
    [InlineData("26.4.1", "26.4.1")]
    [InlineData("fabric-loader-0.16.10-26.4.1", "26.4.1")]
    [InlineData("1.21.4-pre2", "1.21.4-pre2")]
    [InlineData("", null)]
    public void CleanVersion(string input, string? expected) => Assert.Equal(expected, AttachService.CleanVersion(input));

    [Fact]
    public async Task AttachAgentAsync_MissingJar_FailsCleanly()
    {
        var target = new MinecraftTarget(999999, "java.exe", _t.Dir);
        AgentAttachResult r = await AttachService.AttachAgentAsync(target, Path.Combine(_t.Dir, "nope.jar"), null);
        Assert.False(r.Ok);
        Assert.Contains("not found", r.Message);
    }

    [Fact]
    public void FindAllMinecraft_NeverThrows() => Assert.NotNull(AttachService.FindAllMinecraft());
}

[Collection(InstallHooksCollection.Name)]
public class ModsPageViewModelTests : IDisposable
{
    private readonly TempJars _t = new();
    public void Dispose()
    {
        InjectionTracker.Clear();
        _t.Dispose();
    }

    private static MinecraftInstance Game(int pid, string? version, MinecraftKind kind = MinecraftKind.DedicatedServer) =>
        new(new MinecraftTarget(pid, "java.exe", ""), kind, version, $"game {pid}", false);

    [Fact]
    public void AddFiles_AgentGoesToLibrary_FabricIsExplainedNotAdded()
    {
        var vm = new ModsPageViewModel(null, new ModLibrary(Path.Combine(_t.Dir, "lib")));
        string agent = _t.Jar("a.jar", new Dictionary<string, string> { ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: a.A\r\n\r\n" });
        string fabric = _t.Jar("f.jar", new Dictionary<string, string> { ["fabric.mod.json"] = """{"id":"f","name":"F"}""" });

        int added = vm.AddFiles([agent, fabric]);

        Assert.Equal(1, added);
        Assert.Single(vm.Mods);
        Assert.True(vm.HasReview);
        Assert.Equal(ModKind.Fabric, vm.Review!.Kind);
        Assert.False(vm.ReviewCanAdd);
        vm.DismissReview();
        Assert.False(vm.HasReview);
    }

    [Fact]
    public void PreInjectWarning_CoversDoubleInjectionVersionAndSide()
    {
        string jar = _t.Jar("c.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: a.A\r\n\r\n",
            ["livenbt-mod.json"] = """{"name":"C","minecraft":"26.3","side":"client"}""",
        });
        var card = new ModCardViewModel(new LibraryEntry(jar, true, null, DateTime.UtcNow), ModInspector.Inspect(jar));

        string? w = card.PreInjectWarning(Game(10, "26.4.1"));
        Assert.NotNull(w);
        Assert.Contains("made for Minecraft 26.3", w);
        Assert.Contains("client only", w);

        InjectionTracker.Record(11, card.Report.Sha256);
        Assert.Contains("already injected", card.PreInjectWarning(Game(11, "26.3", MinecraftKind.Client)));
        Assert.Null(card.PreInjectWarning(Game(12, "26.3", MinecraftKind.Client)));
    }

    [Fact]
    public async Task InjectAsync_WithoutGame_ExplainsInsteadOfFailing()
    {
        string jar = _t.Jar("c.jar", new Dictionary<string, string> { ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: a.A\r\n\r\n" });
        var vm = new ModsPageViewModel(null, new ModLibrary(Path.Combine(_t.Dir, "lib")));
        vm.AddFiles([jar]);
        await vm.InjectAsync(vm.Mods[0]);
        Assert.Contains("No running game", vm.Mods[0].FailureMessage);
    }

    [Fact]
    public async Task InjectAsync_PremainOnly_ExplainsInstallInstead()
    {
        string jar = _t.Jar("p.jar", new Dictionary<string, string> { ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nPremain-Class: a.A\r\n\r\n" });
        var vm = new ModsPageViewModel(null, new ModLibrary(Path.Combine(_t.Dir, "lib")));
        vm.AddFiles([jar]);
        vm.ApplyGames([Game(20, "26.4.1")]);
        await vm.InjectAsync(vm.Mods[0]);
        Assert.Contains("cannot be injected", vm.Mods[0].FailureMessage);
        Assert.Contains("Install it permanently", vm.Mods[0].FailureHint);
    }

    [Fact]
    public void InstallPermanently_WithoutSetupFeature_GivesManualArgument()
    {
        var saved = InstallHooks.InstallAgentsPermanently;
        InstallHooks.InstallAgentsPermanently = null;
        try
        {
            string jar = _t.Jar("p.jar", new Dictionary<string, string> { ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nPremain-Class: a.A\r\n\r\n" });
            var vm = new ModsPageViewModel(null, new ModLibrary(Path.Combine(_t.Dir, "lib")));
            vm.AddFiles([jar]);
            string? msg = vm.InstallPermanently(null, vm.Mods);
            Assert.NotNull(msg);
            Assert.Contains("-javaagent:", msg);

            IReadOnlyList<string>? got = null;
            InstallHooks.InstallAgentsPermanently = (_, jars) => { got = jars; return true; };
            Assert.Null(vm.InstallPermanently(null, vm.Mods));
            Assert.Equal(vm.Mods[0].Entry.Path, Assert.Single(got!));
        }
        finally { InstallHooks.InstallAgentsPermanently = saved; }
    }

    [Fact]
    public void ApplyGames_KeepsSelectionByPid_AndUpdatesVersionFit()
    {
        string jar = _t.Jar("c.jar", new Dictionary<string, string>
        {
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\r\nAgent-Class: a.A\r\n\r\n",
            ["livenbt-mod.json"] = """{"name":"C","minecraft":"26.4.1"}""",
        });
        var vm = new ModsPageViewModel(null, new ModLibrary(Path.Combine(_t.Dir, "lib")));
        vm.AddFiles([jar]);
        vm.ApplyGames([Game(1, "26.3"), Game(2, "26.4.1")]);
        Assert.Equal(1, vm.SelectedGame!.Target.Pid);
        Assert.True(vm.Mods[0].VersionMismatch);
        vm.SelectedGame = vm.Games[1];
        Assert.True(vm.Mods[0].VersionMatches);
        vm.ApplyGames([Game(3, "26.4.1"), Game(2, "26.4.1")]);
        Assert.Equal(2, vm.SelectedGame!.Target.Pid);
        vm.ApplyGames([]);
        Assert.Null(vm.SelectedGame);
        Assert.Contains("No running Minecraft", vm.GameStatus);
    }

    [Fact]
    public void PageIsRegisteredInTheShell()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(LiveNBT.App.Views.ModsPage).Module.ModuleHandle);
        var page = LiveNBT.App.Views.ShellPages.All.Single(p => p.Key == "mods");
        Assert.Equal("Agent mods", page.Title);
        Assert.Equal(LiveNBT.App.Views.ShellGroup.Tools, page.Group);
        Assert.Contains("javaagent", page.Keywords!);
        Assert.Contains("bytebuddy", page.Keywords!);
    }
}
