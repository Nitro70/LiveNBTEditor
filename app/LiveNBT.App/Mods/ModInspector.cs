using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiveNBT.App.Mods;

/// <summary>What a jar is, as far as running it without a mod loader goes.</summary>
public enum ModKind
{
    /// <summary>A Java agent (Premain-Class and/or Agent-Class): runs in vanilla Minecraft.</summary>
    AgentMod,
    Fabric,
    Quilt,
    Forge,
    NeoForge,
    /// <summary>Bukkit, Spigot or Paper plugin (plugin.yml or paper-plugin.yml).</summary>
    BukkitPlugin,
    /// <summary>Has Mixin configs but no loader metadata: still needs a loader that runs Mixin.</summary>
    MixinMod,
    /// <summary>A jar with classes but no agent manifest and no loader metadata.</summary>
    Library,
    /// <summary>Not a zip/jar at all, or unreadable.</summary>
    NotAJar,
}

/// <summary>Optional <c>livenbt-mod.json</c> at the root of an agent mod jar (written by our template).</summary>
public sealed record LiveNbtModInfo(
    string? Id,
    string? Name,
    string? Version,
    string? Minecraft,
    string? Description,
    IReadOnlyList<string> Authors,
    string? Side,
    string? Homepage);

/// <summary>Everything the inspector found in one jar.</summary>
public sealed record ModReport
{
    public required string Path { get; init; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public ModKind Kind { get; init; }

    public string? PremainClass { get; init; }
    public string? AgentClass { get; init; }
    public string? LauncherAgentClass { get; init; }
    public bool CanRedefine { get; init; }
    public bool CanRetransform { get; init; }
    public string? BootClassPath { get; init; }
    public string? MainClass { get; init; }
    public string? ImplementationTitle { get; init; }
    public string? ImplementationVersion { get; init; }

    /// <summary>Java version the agent class was compiled for (class file major - 44), if readable.</summary>
    public int? AgentJavaVersion { get; init; }
    public int ClassCount { get; init; }

    public LiveNbtModInfo? Info { get; init; }

    /// <summary>Loader / plugin metadata files found (fabric.mod.json, META-INF/mods.toml, ...).</summary>
    public IReadOnlyList<string> LoaderFiles { get; init; } = [];
    public IReadOnlyList<string> MixinConfigs { get; init; } = [];
    /// <summary>Name, version and Minecraft requirement read from loader metadata, when there is no livenbt-mod.json.</summary>
    public string? LoaderModName { get; init; }
    public string? LoaderModVersion { get; init; }
    public string? LoaderMinecraft { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? Error { get; init; }

    public bool IsAgent => PremainClass is not null || AgentClass is not null;
    /// <summary>Can be loaded into a running game (dynamic attach needs Agent-Class).</summary>
    public bool CanInject => AgentClass is not null;
    /// <summary>Can be started with the game via -javaagent (needs Premain-Class).</summary>
    public bool CanInstall => PremainClass is not null;

    public string DisplayName =>
        FirstNonEmpty(Info?.Name, LoaderModName, ImplementationTitle) ?? System.IO.Path.GetFileNameWithoutExtension(Path);

    public string? DisplayVersion => FirstNonEmpty(Info?.Version, LoaderModVersion, ImplementationVersion);

    /// <summary>The Minecraft version(s) the jar says it targets, if any.</summary>
    public string? DeclaredMinecraft => FirstNonEmpty(Info?.Minecraft, LoaderMinecraft);

    public string KindLabel => Kind switch
    {
        ModKind.AgentMod => "Agent mod",
        ModKind.Fabric => "Fabric mod",
        ModKind.Quilt => "Quilt mod",
        ModKind.Forge => "Forge mod",
        ModKind.NeoForge => "NeoForge mod",
        ModKind.BukkitPlugin => "Server plugin",
        ModKind.MixinMod => "Mixin mod",
        ModKind.Library => "Library",
        _ => "Not a jar",
    };

    /// <summary>One or two plain sentences: can this run without a loader, and if not, what it needs.</summary>
    public string Explanation => Kind switch
    {
        ModKind.AgentMod when CanInject && CanInstall =>
            "A Java agent mod. It runs in vanilla Minecraft with no mod loader: inject it into a running game, or install it so it loads every time.",
        ModKind.AgentMod when CanInject =>
            "A Java agent mod that can only be injected into a running game (it has Agent-Class but no Premain-Class).",
        ModKind.AgentMod =>
            "A Java agent mod that only loads at game start (Premain-Class, no Agent-Class). Install it permanently; it cannot be injected into a running game.",
        ModKind.Fabric =>
            "A Fabric mod. It needs Fabric Loader (and usually Fabric API): install Fabric for this Minecraft version and put the jar in the mods folder. It cannot be injected without the loader.",
        ModKind.Quilt =>
            "A Quilt mod. It needs Quilt Loader (many also run on Fabric Loader): install the loader and put the jar in the mods folder.",
        ModKind.Forge =>
            "A Forge mod. It needs Minecraft Forge for the matching Minecraft version: install Forge and put the jar in the mods folder.",
        ModKind.NeoForge =>
            "A NeoForge mod. It needs NeoForge for the matching Minecraft version: install NeoForge and put the jar in the mods folder.",
        ModKind.BukkitPlugin =>
            "A server plugin (Bukkit, Spigot or Paper). It needs a Paper (or Spigot) server: put it in that server's plugins folder. It does not run on a vanilla server or the client.",
        ModKind.MixinMod =>
            "This jar uses Mixin but has no agent manifest. Mixin only works inside a mod loader such as Fabric or NeoForge; it cannot be injected on its own.",
        ModKind.Library =>
            MainClass is not null
                ? "A Java program or library (it has a Main-Class but no agent entry point). It is not a mod LiveNBT can load into the game."
                : "A Java library with no agent entry point and no loader metadata. On its own it does nothing in the game; it is usually a dependency of another mod.",
        _ => "This file is not a jar (zip) file, or it could not be read.",
    };

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>Reads a jar and says what it is. Pure file reading; never loads or runs any of its code.</summary>
public static class ModInspector
{
    public const string MetadataFile = "livenbt-mod.json";

    public static ModReport Inspect(string path)
    {
        long size = 0;
        string sha = "";
        try
        {
            var fi = new FileInfo(path);
            size = fi.Length;
            sha = ComputeSha256(path);
        }
        catch (Exception e)
        {
            return new ModReport { Path = path, Kind = ModKind.NotAJar, Error = "Could not read the file: " + e.Message };
        }

        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            return InspectZip(zip, path, size, sha);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ModReport { Path = path, Size = size, Sha256 = sha, Kind = ModKind.NotAJar, Error = e.Message };
        }
    }

    public static string ComputeSha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static ModReport InspectZip(ZipArchive zip, string path, long size, string sha)
    {
        var warnings = new List<string>();
        Dictionary<string, string> manifest = ReadManifest(zip);
        string? M(string key) => manifest.TryGetValue(key, out string? v) && v.Length > 0 ? v : null;
        bool True(string key) => string.Equals(M(key), "true", StringComparison.OrdinalIgnoreCase);

        string? premain = M("Premain-Class");
        string? agent = M("Agent-Class");
        int classCount = zip.Entries.Count(e => e.FullName.EndsWith(".class", StringComparison.Ordinal));

        var loaderFiles = new List<string>();
        foreach (string f in new[] { "fabric.mod.json", "quilt.mod.json", "META-INF/mods.toml", "META-INF/neoforge.mods.toml",
                     "mcmod.info", "plugin.yml", "paper-plugin.yml", "bungee.yml", "velocity-plugin.json" })
            if (zip.GetEntry(f) is not null) loaderFiles.Add(f);

        var mixins = zip.Entries
            .Where(e => !e.FullName.Contains('/') && Regex.IsMatch(e.Name, @"(^|[.\-_])mixins?(\.[\w\-]+)*\.json$", RegexOptions.IgnoreCase))
            .Select(e => e.FullName)
            .ToList();
        if (M("MixinConfigs") is { } mc)
            foreach (string c in mc.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!mixins.Contains(c)) mixins.Add(c);

        LiveNbtModInfo? info = null;
        if (zip.GetEntry(MetadataFile) is { } metaEntry)
        {
            info = ReadModInfo(metaEntry, out string? metaError);
            if (metaError is not null) warnings.Add($"{MetadataFile} could not be read: {metaError}");
        }

        (string? lname, string? lversion, string? lmc) = ReadLoaderMetadata(zip, loaderFiles);

        ModKind kind;
        if (premain is not null || agent is not null) kind = ModKind.AgentMod;
        else if (loaderFiles.Contains("META-INF/neoforge.mods.toml")) kind = ModKind.NeoForge;
        else if (loaderFiles.Contains("fabric.mod.json")) kind = ModKind.Fabric;
        else if (loaderFiles.Contains("quilt.mod.json")) kind = ModKind.Quilt;
        else if (loaderFiles.Contains("META-INF/mods.toml") || loaderFiles.Contains("mcmod.info")) kind = ModKind.Forge;
        else if (loaderFiles.Contains("plugin.yml") || loaderFiles.Contains("paper-plugin.yml")) kind = ModKind.BukkitPlugin;
        else if (mixins.Count > 0) kind = ModKind.MixinMod;
        else if (zip.Entries.Count == 0) { kind = ModKind.NotAJar; warnings.Add("The archive is empty."); }
        else kind = ModKind.Library;

        int? javaVersion = null;
        if (kind == ModKind.AgentMod)
        {
            foreach (string? cls in new[] { agent, premain }.Distinct())
            {
                if (cls is null) continue;
                ZipArchiveEntry? ce = zip.GetEntry(cls.Replace('.', '/') + ".class");
                if (ce is null)
                {
                    warnings.Add($"The manifest names {cls}, but that class is not in the jar. The game will refuse to load it.");
                    continue;
                }
                javaVersion ??= ReadClassJavaVersion(ce);
            }
            if (javaVersion is > 25)
                warnings.Add($"The agent is compiled for Java {javaVersion}. Minecraft 26.x runs on Java 25, which cannot load it.");
            if (agent is not null && !True("Can-Retransform-Classes"))
                warnings.Add("Can-Retransform-Classes is not true. When injected into a running game, an agent like this usually cannot change game classes that are already loaded.");
            if (loaderFiles.Count > 0)
                warnings.Add("This jar also contains mod loader metadata (" + string.Join(", ", loaderFiles) + "). It may expect that loader as well.");
            if (M("Boot-Class-Path") is not null)
                warnings.Add("Boot-Class-Path adds jars to Java's bootstrap class path. That is unusual; only keep it if you trust the author.");
        }

        return new ModReport
        {
            Path = path,
            Size = size,
            Sha256 = sha,
            Kind = kind,
            PremainClass = premain,
            AgentClass = agent,
            LauncherAgentClass = M("Launcher-Agent-Class"),
            CanRedefine = True("Can-Redefine-Classes"),
            CanRetransform = True("Can-Retransform-Classes"),
            BootClassPath = M("Boot-Class-Path"),
            MainClass = M("Main-Class"),
            ImplementationTitle = M("Implementation-Title"),
            ImplementationVersion = M("Implementation-Version"),
            AgentJavaVersion = javaVersion,
            ClassCount = classCount,
            Info = info,
            LoaderFiles = loaderFiles,
            MixinConfigs = mixins,
            LoaderModName = lname,
            LoaderModVersion = lversion,
            LoaderMinecraft = lmc,
            Warnings = warnings,
        };
    }

    /// <summary>Parses META-INF/MANIFEST.MF, including 72-byte continuation lines.</summary>
    public static Dictionary<string, string> ReadManifest(ZipArchive zip)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ZipArchiveEntry? e = zip.GetEntry("META-INF/MANIFEST.MF")
                             ?? zip.Entries.FirstOrDefault(x => x.FullName.Equals("META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase));
        if (e is null) return map;
        string text = ReadText(e);
        string? key = null;
        var value = new StringBuilder();
        void Flush()
        {
            if (key is not null && !map.ContainsKey(key)) map[key] = value.ToString().Trim();
            key = null;
            value.Clear();
        }
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0) { Flush(); continue; }   // blank line ends the main section
            if (raw[0] == ' ' && key is not null) { value.Append(raw, 1, raw.Length - 1); continue; }
            Flush();
            int colon = raw.IndexOf(':');
            if (colon <= 0) continue;
            key = raw[..colon].Trim();
            value.Append(raw[(colon + 1)..].TrimStart());
        }
        Flush();
        return map;
    }

    public static LiveNbtModInfo? ParseModInfo(string json, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            JsonElement r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) { error = "not a JSON object"; return null; }
            string? S(string name) => r.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
                ? NullIfEmpty(v.GetString()) : null;
            var authors = new List<string>();
            if (r.TryGetProperty("authors", out JsonElement a))
            {
                if (a.ValueKind == JsonValueKind.Array)
                    authors.AddRange(a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Length > 0));
                else if (a.ValueKind == JsonValueKind.String)
                    authors.AddRange(a.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            string? side = S("side")?.ToLowerInvariant();
            if (side is not null and not ("client" or "server" or "both")) side = null;
            return new LiveNbtModInfo(S("id"), S("name"), S("version"), S("minecraft"), S("description"), authors, side, S("homepage"));
        }
        catch (JsonException e)
        {
            error = e.Message;
            return null;
        }
    }

    private static LiveNbtModInfo? ReadModInfo(ZipArchiveEntry e, out string? error) => ParseModInfo(ReadText(e), out error);

    private static (string? Name, string? Version, string? Minecraft) ReadLoaderMetadata(ZipArchive zip, List<string> files)
    {
        try
        {
            if (files.Contains("fabric.mod.json") && zip.GetEntry("fabric.mod.json") is { } f)
            {
                using var doc = JsonDocument.Parse(ReadText(f), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                JsonElement r = doc.RootElement;
                string? mcDep = r.TryGetProperty("depends", out JsonElement d) && d.ValueKind == JsonValueKind.Object
                                && d.TryGetProperty("minecraft", out JsonElement m)
                    ? m.ValueKind == JsonValueKind.Array ? string.Join(" || ", m.EnumerateArray().Select(x => x.GetString())) : m.GetString()
                    : null;
                return (Str(r, "name") ?? Str(r, "id"), Str(r, "version"), mcDep);
            }
            if (files.Contains("quilt.mod.json") && zip.GetEntry("quilt.mod.json") is { } q)
            {
                using var doc = JsonDocument.Parse(ReadText(q), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.TryGetProperty("quilt_loader", out JsonElement ql))
                {
                    string? name = ql.TryGetProperty("metadata", out JsonElement md) ? Str(md, "name") : null;
                    return (name ?? Str(ql, "id"), Str(ql, "version"), null);
                }
            }
            string? toml = files.Contains("META-INF/neoforge.mods.toml") ? "META-INF/neoforge.mods.toml"
                : files.Contains("META-INF/mods.toml") ? "META-INF/mods.toml" : null;
            if (toml is not null && zip.GetEntry(toml) is { } t)
            {
                string text = ReadText(t);
                string? name = TomlValue(text, "displayName") ?? TomlValue(text, "modId");
                string? version = TomlValue(text, "version");
                if (version is not null && version.StartsWith("${", StringComparison.Ordinal)) version = null;
                Match mc = Regex.Match(text, @"modId\s*=\s*""minecraft""[\s\S]*?versionRange\s*=\s*""([^""]*)""");
                return (name, version, mc.Success ? mc.Groups[1].Value : null);
            }
            string? yml = files.Contains("paper-plugin.yml") ? "paper-plugin.yml" : files.Contains("plugin.yml") ? "plugin.yml" : null;
            if (yml is not null && zip.GetEntry(yml) is { } y)
            {
                string text = ReadText(y);
                return (YamlValue(text, "name"), YamlValue(text, "version"), YamlValue(text, "api-version"));
            }
            if (files.Contains("mcmod.info") && zip.GetEntry("mcmod.info") is { } mi)
            {
                using var doc = JsonDocument.Parse(ReadText(mi), new JsonDocumentOptions { AllowTrailingCommas = true });
                JsonElement first = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().FirstOrDefault()
                    : doc.RootElement.TryGetProperty("modList", out JsonElement ml) ? ml.EnumerateArray().FirstOrDefault() : default;
                if (first.ValueKind == JsonValueKind.Object) return (Str(first, "name"), Str(first, "version"), Str(first, "mcversion"));
            }
        }
        catch { /* bad metadata: kind detection still stands */ }
        return (null, null, null);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? NullIfEmpty(v.GetString()) : null;

    private static string? TomlValue(string text, string key)
    {
        Match m = Regex.Match(text, @"(?m)^\s*" + Regex.Escape(key) + @"\s*=\s*[""']([^""']*)[""']");
        return m.Success ? NullIfEmpty(m.Groups[1].Value) : null;
    }

    private static string? YamlValue(string text, string key)
    {
        Match m = Regex.Match(text, @"(?m)^" + Regex.Escape(key) + @"\s*:\s*['""]?([^'""\r\n#]*)['""]?");
        return m.Success ? NullIfEmpty(m.Groups[1].Value.Trim()) : null;
    }

    private static int? ReadClassJavaVersion(ZipArchiveEntry e)
    {
        try
        {
            using Stream s = e.Open();
            var head = new byte[8];
            int n = 0;
            while (n < 8) { int r = s.Read(head, n, 8 - n); if (r <= 0) break; n += r; }
            if (n < 8 || head[0] != 0xCA || head[1] != 0xFE || head[2] != 0xBA || head[3] != 0xBE) return null;
            int major = (head[6] << 8) | head[7];
            return major - 44;
        }
        catch { return null; }
    }

    private static string ReadText(ZipArchiveEntry e)
    {
        using Stream s = e.Open();
        using var r = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
