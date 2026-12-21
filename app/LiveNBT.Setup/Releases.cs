using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveNBT.Setup;

public sealed record ReleaseAsset(string Name, long Size, string DownloadUrl, string? Sha256);

public enum MinecraftSource { Manifest, ReleaseNotes, BuiltInTable, Unknown }

public enum ReleaseKind
{
    /// <summary>A vanilla Java agent (<c>-javaagent</c> or attach).</summary>
    Agent,
    /// <summary>v0.1.0 was a Fabric mod, not an agent: it cannot be installed by this tool.</summary>
    FabricMod,
    Unknown,
}

/// <summary>The <c>livenbt-release.json</c> asset build.ps1 attaches to every release.</summary>
public sealed record ReleaseManifest(string? Version, string? Minecraft, string? AgentAsset, string? AppAsset,
                                     IReadOnlyList<string> SetupAssets, string? Kind)
{
    public const string AssetName = "livenbt-release.json";

    public static ReleaseManifest? Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            string? S(string k) => o[k] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
            var setup = o["setupAssets"] is JsonArray a ? a.Select(n => n?.GetValue<string>()).OfType<string>().ToList() : [];
            return new ReleaseManifest(S("version"), S("minecraft"), S("agentAsset"), S("appAsset"), setup, S("kind"));
        }
        catch { return null; }
    }

    public string ToJson() => new JsonObject
    {
        ["version"] = Version,
        ["minecraft"] = Minecraft,
        ["kind"] = Kind ?? "agent",
        ["agentAsset"] = AgentAsset,
        ["appAsset"] = AppAsset,
        ["setupAssets"] = new JsonArray(SetupAssets.Select(s => (JsonNode)s).ToArray()),
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

public sealed class ReleaseInfo
{
    public required string Tag { get; init; }
    public string Name { get; init; } = "";
    public DateTimeOffset? PublishedAt { get; init; }
    public string Body { get; init; } = "";
    public string HtmlUrl { get; init; } = "";
    public bool Prerelease { get; init; }
    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];

    public string? Minecraft { get; set; }
    public MinecraftSource MinecraftSource { get; set; } = MinecraftSource.Unknown;
    public ReleaseKind Kind { get; set; } = ReleaseKind.Unknown;
    public ReleaseManifest? Manifest { get; set; }

    /// <summary>Set by the feed on the newest non-prerelease.</summary>
    public bool IsLatest { get; set; }

    public ReleaseVersion? Version => ReleaseVersion.TryParse(Tag);

    /// <summary>The downloadable agent jar (null for v0.2.0, which only shipped it inside the exes).</summary>
    public ReleaseAsset? AgentAsset =>
        (Manifest?.AgentAsset is { } n ? Assets.FirstOrDefault(a => a.Name == n) : null)
        ?? Assets.FirstOrDefault(a => a.Name.Equals("livenbt-agent.jar", StringComparison.OrdinalIgnoreCase))
        ?? (Kind == ReleaseKind.Agent ? Assets.FirstOrDefault(a => a.Name.StartsWith("livenbt-agent", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".jar")) : null);

    public ReleaseAsset? AppAsset =>
        (Manifest?.AppAsset is { } n ? Assets.FirstOrDefault(a => a.Name == n) : null)
        ?? Assets.FirstOrDefault(a => a.Name.Equals("LiveNBT.App.exe", StringComparison.OrdinalIgnoreCase));
}

public enum SupportStatus { Supported, NotSupported, Unknown, NotInstallable }

public static class ReleaseMapping
{
    /// <summary>
    /// Read from the real releases (gh release view, 2026-12-20). Used only when a release has no
    /// livenbt-release.json and its notes name no version (v0.4.x say "agent unchanged from v0.3.0").
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string Minecraft, ReleaseKind Kind)> BuiltIn =
        new Dictionary<string, (string, ReleaseKind)>(StringComparer.OrdinalIgnoreCase)
        {
            ["v0.1.0"] = ("26.1.2", ReleaseKind.FabricMod),
            ["v0.2.0"] = ("26.2", ReleaseKind.Agent),
            ["v0.3.0"] = ("26.2", ReleaseKind.Agent),
            ["v0.4.0"] = ("26.2", ReleaseKind.Agent),
            ["v0.4.1"] = ("26.2", ReleaseKind.Agent),
            ["v0.5.0"] = ("26.3", ReleaseKind.Agent),
            ["v0.6.0"] = ("26.4.1", ReleaseKind.Agent),
            ["v0.7.0"] = ("26.4.1", ReleaseKind.Agent),
        };

    private const string Ver = @"(\d{2}\.\d{1,2}(?:\.\d{1,2})?)(?![\d.]*\d)";
    private static readonly Regex[] TextPatterns =
    [
        new(@"Minecraft(?:\s+Java)?(?:\s+Edition)?\s+" + Ver, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bvanilla\s+(?:Minecraft\s+)?" + Ver, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];
    private static readonly Regex FabricPattern = new(@"\(Fabric\)|\bFabric mod\b|\bFabric API\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The Minecraft version named in a release title or notes (title first), or null.</summary>
    public static string? FromText(string? title, string? body)
    {
        foreach (string? text in new[] { title, body })
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (Regex r in TextPatterns)
                if (r.Match(text) is { Success: true } m) return m.Groups[1].Value.TrimEnd('.');
        }
        return null;
    }

    /// <summary>Fills Minecraft, source and kind: manifest, then notes, then the built-in table.</summary>
    public static void Apply(ReleaseInfo r)
    {
        bool fabric = FabricPattern.IsMatch(r.Body ?? "") || FabricPattern.IsMatch(r.Name ?? "");
        if (r.Manifest is { Minecraft: { Length: > 0 } mm })
        {
            r.Minecraft = mm;
            r.MinecraftSource = MinecraftSource.Manifest;
            r.Kind = r.Manifest.Kind is "fabric" ? ReleaseKind.FabricMod : ReleaseKind.Agent;
            return;
        }
        if (FromText(r.Name, r.Body) is { } t)
        {
            r.Minecraft = t;
            r.MinecraftSource = MinecraftSource.ReleaseNotes;
            r.Kind = fabric ? ReleaseKind.FabricMod : ReleaseKind.Agent;
            if (BuiltIn.TryGetValue(r.Tag, out var known)) r.Kind = known.Kind;
            return;
        }
        if (BuiltIn.TryGetValue(r.Tag, out var b))
        {
            r.Minecraft = b.Minecraft;
            r.MinecraftSource = MinecraftSource.BuiltInTable;
            r.Kind = b.Kind;
            return;
        }
        r.Kind = fabric ? ReleaseKind.FabricMod : (r.AgentAsset is not null ? ReleaseKind.Agent : ReleaseKind.Unknown);
    }

    /// <summary>Supported means the release's Minecraft version is exactly the game's (26.x agents
    /// hook exact game internals, so a different version does not load).</summary>
    public static (SupportStatus Status, string Text) Evaluate(ReleaseInfo r, string? gameVersion)
    {
        if (r.Kind == ReleaseKind.FabricMod) return (SupportStatus.NotInstallable, "Fabric mod, not an agent");
        if (r.AgentAsset is null) return (SupportStatus.NotInstallable, "No agent jar to download");
        if (r.Minecraft is null) return (SupportStatus.Unknown, "Minecraft version unknown");
        if (gameVersion is null) return (SupportStatus.Unknown, $"for {r.Minecraft}");
        return MinecraftVersionComparer.Same(r.Minecraft, gameVersion)
            ? (SupportStatus.Supported, "Supported")
            : (SupportStatus.NotSupported, $"Not supported (you have {gameVersion})");
    }

    /// <summary>The newest release that supports the game version, else null.</summary>
    public static ReleaseInfo? BestFor(IEnumerable<ReleaseInfo> releases, string? gameVersion) =>
        releases.Where(r => !r.Prerelease && Evaluate(r, gameVersion).Status == SupportStatus.Supported)
                .OrderByDescending(r => r.Version ?? default).FirstOrDefault();
}
