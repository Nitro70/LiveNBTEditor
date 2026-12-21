using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveNBT.Setup;

/// <summary>Where the client-side launchers live. Tests set <see cref="MinecraftDir"/> and the
/// roots to fake folders so the real .minecraft is never touched.</summary>
public sealed class ClientLocations
{
    public string AppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Override for the official launcher's game folder (.minecraft).</summary>
    public string? MinecraftDir { get; init; }

    public static ClientLocations Default { get; } = new();

    /// <summary>A fake user profile rooted at one folder (AppData, LocalAppData and Home under it).</summary>
    public static ClientLocations UnderRoot(string root, string? minecraftDir = null) => new()
    {
        AppData = Path.Combine(root, "AppData", "Roaming"),
        LocalAppData = Path.Combine(root, "AppData", "Local"),
        Home = root,
        MinecraftDir = minecraftDir,
    };

    public string OfficialMinecraftDir => MinecraftDir ?? (
        OperatingSystem.IsWindows() ? Path.Combine(AppData, ".minecraft")
        : OperatingSystem.IsMacOS() ? Path.Combine(Home, "Library", "Application Support", "minecraft")
        : Path.Combine(Home, ".minecraft"));

    public const string StorePackage = "Microsoft.4297127D64EC6_8wekyb3d8bbwe";
    public string StorePackageDir => Path.Combine(LocalAppData, "Packages", StorePackage);
}

public sealed record InstalledVersion(string Id, string? Type, DateTimeOffset? ReleaseTime, string? InheritsFrom, string? GameVersion);

public sealed record LauncherProfile(
    string Key, string DisplayName, string? Type, string? LastVersionId, string? ResolvedVersionId,
    string? GameVersion, string? JavaArgs, DateTimeOffset? LastUsed, string? GameDir, bool Store = false)
{
    /// <summary>Unique across both profile files: the key, prefixed for the Store launcher's file
    /// (the two files can hold the same key).</summary>
    public string Id => Store ? StoreIdPrefix + Key : Key;

    public const string StoreIdPrefix = "msstore:";

    /// <summary>Follows Mojang's newest snapshot: never wired (snapshots change every week).</summary>
    public bool TracksLatestSnapshot => Type == "latest-snapshot" || LastVersionId == "latest-snapshot";

    /// <summary>Follows Mojang's newest release: its game version changes when Minecraft updates.</summary>
    public bool TracksLatestRelease => !TracksLatestSnapshot &&
        (LastVersionId == "latest-release" || (Type == "latest-release" && string.IsNullOrEmpty(LastVersionId)));
}

public sealed class OfficialLauncherInfo
{
    public const string ClassicProfilesName = "launcher_profiles.json";

    /// <summary>The Microsoft Store / Xbox app launcher keeps its installations in this file, beside
    /// the classic one in the same folder.</summary>
    public const string StoreProfilesName = "launcher_profiles_microsoft_store.json";

    public required string MinecraftDir { get; init; }

    /// <summary>The classic launcher's file (it may not exist; see <see cref="ProfilesFiles"/>).</summary>
    public required string ProfilesFile { get; init; }

    public string StoreProfilesFile => Path.Combine(MinecraftDir, StoreProfilesName);
    public bool Exists => Directory.Exists(MinecraftDir);
    public bool HasClassicProfiles => File.Exists(ProfilesFile);
    public bool HasStoreProfiles => File.Exists(StoreProfilesFile);
    public bool HasProfiles => HasClassicProfiles || HasStoreProfiles;

    /// <summary>Every profile file that exists, classic first.</summary>
    public IReadOnlyList<string> ProfilesFiles => new[] { ProfilesFile, StoreProfilesFile }.Where(File.Exists).ToList();

    /// <summary>Plain words for which launcher(s) were found.</summary>
    public string LauncherDescription => (HasClassicProfiles, HasStoreProfiles) switch
    {
        (true, true) => "the Minecraft Launcher and the Microsoft Store / Xbox app launcher (both profile files)",
        (false, true) => "the Microsoft Store / Xbox app launcher",
        (true, false) => "the Minecraft Launcher",
        _ => "no Minecraft launcher profiles",
    };

    public static bool IsStoreFile(string profilesFile) =>
        Path.GetFileName(profilesFile).Equals(StoreProfilesName, StringComparison.OrdinalIgnoreCase);

    public static string LauncherNameFor(string profilesFile) =>
        IsStoreFile(profilesFile) ? "Microsoft Store / Xbox app launcher" : "Minecraft Launcher";

    public string FileFor(LauncherProfile p) => p.Store ? StoreProfilesFile : ProfilesFile;

    public bool StoreLauncherInstalled { get; init; }
    public IReadOnlyList<InstalledVersion> Versions { get; init; } = [];
    public IReadOnlyList<LauncherProfile> Profiles { get; init; } = [];
    public string? LatestRelease { get; init; }
    public string? LatestSnapshot { get; init; }

    /// <summary>The game version of the most recently played profile (what "detected" means for a client).</summary>
    public LauncherProfile? MostRecentProfile =>
        Profiles.Where(p => p.GameVersion is not null).OrderByDescending(p => p.LastUsed ?? DateTimeOffset.MinValue).FirstOrDefault();
}

public enum ThirdPartyLauncher { Prism, MultiMC, CurseForge, Modrinth }

/// <summary>An instance in another launcher. These are never edited: the report says what to paste.</summary>
public sealed record ThirdPartyInstance(ThirdPartyLauncher Launcher, string Name, string Dir, string GameDir, string? MinecraftVersion)
{
    public string LauncherName => Launcher switch
    {
        ThirdPartyLauncher.Prism => "Prism Launcher",
        ThirdPartyLauncher.MultiMC => "MultiMC",
        ThirdPartyLauncher.CurseForge => "CurseForge",
        _ => "Modrinth App",
    };

    /// <summary>Where that launcher keeps per-instance JVM arguments.</summary>
    public string SettingsPath => Launcher switch
    {
        ThirdPartyLauncher.Prism or ThirdPartyLauncher.MultiMC => "right-click the instance, Edit, Settings, Java, tick Java arguments, JVM arguments",
        ThirdPartyLauncher.CurseForge => "the profile's ... menu, Profile Options, Java Settings, Additional Arguments (or Settings, Minecraft, Additional Arguments for all profiles)",
        _ => "the instance's Settings, Java and memory, Custom Java arguments",
    };
}

public static class ClientDetector
{
    private static readonly Regex TrailingMc = new(@"-(\d+\.\d+(?:\.\d+)?)$", RegexOptions.CultureInvariant);
    private static readonly Regex LeadingMc = new(@"^(\d+\.\d+(?:\.\d+)?)(?:[-_]|$)", RegexOptions.CultureInvariant);

    public static OfficialLauncherInfo DetectOfficial(ClientLocations? loc = null)
    {
        loc ??= ClientLocations.Default;
        string mc = loc.OfficialMinecraftDir;
        // the Store launcher normally shares %APPDATA%\.minecraft; a virtualised copy inside its package
        // folder is used only when the normal one has no profiles
        string virtualised = Path.Combine(loc.StorePackageDir, "LocalCache", "Roaming", ".minecraft");
        static bool AnyProfiles(string dir) => File.Exists(Path.Combine(dir, OfficialLauncherInfo.ClassicProfilesName))
                                               || File.Exists(Path.Combine(dir, OfficialLauncherInfo.StoreProfilesName));
        if (loc.MinecraftDir is null && !AnyProfiles(mc) && AnyProfiles(virtualised))
            mc = virtualised;
        string profilesFile = Path.Combine(mc, OfficialLauncherInfo.ClassicProfilesName);
        bool store = Directory.Exists(loc.StorePackageDir);

        var versions = ReadVersions(mc);
        string? latestRelease = versions.Where(v => v.Type == "release").OrderByDescending(v => v.ReleaseTime ?? DateTimeOffset.MinValue)
                                        .ThenByDescending(v => v.Id, MinecraftVersionComparer.Instance).FirstOrDefault()?.Id;
        string? latestSnapshot = versions.Where(v => v.Type is "release" or "snapshot" && v.InheritsFrom is null)
                                         .OrderByDescending(v => v.ReleaseTime ?? DateTimeOffset.MinValue).FirstOrDefault()?.Id;
        var profiles = new List<LauncherProfile>();
        foreach ((string file, bool isStore) in new[] { (profilesFile, false), (Path.Combine(mc, OfficialLauncherInfo.StoreProfilesName), true) })
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file))?["profiles"] is JsonObject po)
            {
                foreach ((string key, JsonNode? node) in po)
                {
                    if (node is not JsonObject p) continue;
                    string? type = Str(p, "type");
                    string? last = Str(p, "lastVersionId");
                    string? resolved = (type, last) switch
                    {
                        (_, "latest-release") or ("latest-release", null) => latestRelease,
                        (_, "latest-snapshot") or ("latest-snapshot", null) => latestSnapshot,
                        _ => last,
                    };
                    string? game = resolved is null ? null : GameVersionOf(resolved, versions);
                    string name = Str(p, "name") is { Length: > 0 } n ? n
                        : type == "latest-release" ? "Latest release" : type == "latest-snapshot" ? "Latest snapshot" : key;
                    DateTimeOffset? used = DateTimeOffset.TryParse(Str(p, "lastUsed"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var u) ? u : null;
                    profiles.Add(new LauncherProfile(key, name, type, last, resolved, game, Str(p, "javaArgs"), used, Str(p, "gameDir"), isStore));
                }
            }
        }
        catch { /* unreadable profiles: report as none */ }

        return new OfficialLauncherInfo
        {
            MinecraftDir = mc, ProfilesFile = profilesFile, StoreLauncherInstalled = store,
            Versions = versions, Profiles = profiles, LatestRelease = latestRelease, LatestSnapshot = latestSnapshot,
        };
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static List<InstalledVersion> ReadVersions(string minecraftDir)
    {
        var list = new List<InstalledVersion>();
        string dir = Path.Combine(minecraftDir, "versions");
        if (!Directory.Exists(dir)) return list;
        foreach (string vdir in Directory.EnumerateDirectories(dir))
        {
            string id = Path.GetFileName(vdir);
            string json = Path.Combine(vdir, id + ".json");
            if (!File.Exists(json)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(json)) is not JsonObject o) continue;
                DateTimeOffset? rt = DateTimeOffset.TryParse(Str(o, "releaseTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
                list.Add(new InstalledVersion(Str(o, "id") ?? id, Str(o, "type"), rt, Str(o, "inheritsFrom"), null));
            }
            catch { /* skip broken version json */ }
        }
        return list.Select(v => v with { GameVersion = GameVersionOf(v.Id, list) }).ToList();
    }

    /// <summary>The Minecraft version a version id runs: follows <c>inheritsFrom</c> (Fabric, Forge,
    /// OptiFine), else reads it from the id (<c>fabric-loader-0.20.1-26.4</c> is 26.4).</summary>
    public static string? GameVersionOf(string versionId, IReadOnlyList<InstalledVersion> installed)
    {
        string id = versionId;
        for (int depth = 0; depth < 5; depth++)
        {
            InstalledVersion? v = installed.FirstOrDefault(x => x.Id == id);
            if (v?.InheritsFrom is { Length: > 0 } parent) { id = parent; continue; }
            break;
        }
        if (id != versionId) return id;
        if (installed.FirstOrDefault(x => x.Id == id) is { Type: "release" or "snapshot" } && !id.Contains("loader", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("forge", StringComparison.OrdinalIgnoreCase))
            return id;
        if (LeadingMc.Match(id) is { Success: true } l) return l.Groups[1].Value;
        if (TrailingMc.Match(id) is { Success: true } t) return t.Groups[1].Value;
        return null;
    }

    public static IReadOnlyList<ThirdPartyInstance> DetectThirdParty(ClientLocations? loc = null)
    {
        loc ??= ClientLocations.Default;
        var found = new List<ThirdPartyInstance>();

        // Prism / MultiMC: instances/<name>/instance.cfg + mmc-pack.json
        var mmcRoots = new List<(ThirdPartyLauncher, string)>
        {
            (ThirdPartyLauncher.Prism, Path.Combine(loc.AppData, "PrismLauncher")),
            (ThirdPartyLauncher.Prism, Path.Combine(loc.Home, ".local", "share", "PrismLauncher")),
            (ThirdPartyLauncher.Prism, Path.Combine(loc.Home, ".var", "app", "org.prismlauncher.PrismLauncher", "data", "PrismLauncher")),
            (ThirdPartyLauncher.Prism, Path.Combine(loc.Home, "Library", "Application Support", "PrismLauncher")),
            (ThirdPartyLauncher.MultiMC, Path.Combine(loc.Home, "MultiMC")),
            (ThirdPartyLauncher.MultiMC, Path.Combine(loc.LocalAppData, "Programs", "MultiMC")),
        };
        foreach ((ThirdPartyLauncher kind, string root) in mmcRoots)
        {
            string instances = Path.Combine(root, "instances");
            string cfg = Path.Combine(root, kind == ThirdPartyLauncher.Prism ? "prismlauncher.cfg" : "multimc.cfg");
            var ini = ReadIni(cfg);
            if (ini.TryGetValue("InstanceDir", out string? custom) && custom.Length > 0)
                instances = Path.IsPathRooted(custom) ? custom : Path.Combine(root, custom);
            if (!Directory.Exists(instances)) continue;
            foreach (string inst in SafeDirs(instances))
            {
                string icfg = Path.Combine(inst, "instance.cfg");
                if (!File.Exists(icfg)) continue;
                var ic = ReadIni(icfg);
                string name = ic.TryGetValue("name", out string? n) && n.Length > 0 ? n : Path.GetFileName(inst);
                string? mcv = null;
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(Path.Combine(inst, "mmc-pack.json")))?["components"] is JsonArray comps)
                        mcv = comps.OfType<JsonObject>().FirstOrDefault(c => Str(c, "uid") == "net.minecraft") is { } m ? Str(m, "version") : null;
                }
                catch { /* no pack file */ }
                string game = Directory.Exists(Path.Combine(inst, ".minecraft")) ? Path.Combine(inst, ".minecraft") : Path.Combine(inst, "minecraft");
                found.Add(new ThirdPartyInstance(kind, name, inst, game, mcv));
            }
        }

        // CurseForge: <home>/curseforge/minecraft/Instances/<name>/minecraftinstance.json
        foreach (string root in new[] { Path.Combine(loc.Home, "curseforge", "minecraft", "Instances"), Path.Combine(loc.Home, "Documents", "Curse", "Minecraft", "Instances") })
            foreach (string inst in SafeDirs(root))
            {
                string meta = Path.Combine(inst, "minecraftinstance.json");
                if (!File.Exists(meta)) continue;
                string? mcv = null, name = null;
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(meta)) is JsonObject o) { mcv = Str(o, "gameVersion"); name = Str(o, "name"); }
                }
                catch { /* unreadable */ }
                found.Add(new ThirdPartyInstance(ThirdPartyLauncher.CurseForge, name ?? Path.GetFileName(inst), inst, inst, mcv));
            }

        // Modrinth App: profiles/<name> (older builds also keep profile.json with the game version)
        foreach (string root in new[] { Path.Combine(loc.AppData, "ModrinthApp", "profiles"), Path.Combine(loc.AppData, "com.modrinth.theseus", "profiles"),
                                        Path.Combine(loc.Home, ".local", "share", "ModrinthApp", "profiles") })
            foreach (string inst in SafeDirs(root))
            {
                string? mcv = null;
                try
                {
                    string pj = Path.Combine(inst, "profile.json");
                    if (File.Exists(pj)) mcv = JsonNode.Parse(File.ReadAllText(pj))?["metadata"]?["game_version"]?.GetValue<string>();
                }
                catch { /* newer app keeps metadata in a database */ }
                found.Add(new ThirdPartyInstance(ThirdPartyLauncher.Modrinth, Path.GetFileName(inst), inst, inst, mcv));
            }
        return found;
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).ToList() : []; }
        catch { return []; }
    }

    /// <summary>Minimal INI reader: key=value lines, sections ignored.</summary>
    public static Dictionary<string, string> ReadIni(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return d;
            foreach (string raw in File.ReadAllLines(path))
            {
                string l = raw.Trim();
                if (l.Length == 0 || l[0] is '[' or '#' or ';') continue;
                int eq = l.IndexOf('=');
                if (eq > 0) d[l[..eq].Trim()] = l[(eq + 1)..].Trim();
            }
        }
        catch { /* unreadable */ }
        return d;
    }
}
