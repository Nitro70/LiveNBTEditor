using System.IO;
using LiveNBT.Setup;

namespace LiveNBT.App.Services;

/// <summary>A LiveNBT config found on this PC, ready to fill a profile from.</summary>
/// <param name="Label">"Prism: Fabulously Vanilla", "Minecraft Launcher: Modded profile", ".minecraft".</param>
/// <param name="Running">A game using this config is running right now.</param>
public sealed record FoundGameConfig(string Label, string ConfigFile, int Port, string Token, bool Running)
{
    public string Summary => $"{Label}, port {Port}{(Running ? " (running)" : "")}";
}

/// <summary>
/// Finds every LiveNBT config on this PC: games running now (their real config, wherever their
/// launcher put the game), the default .minecraft, every official launcher profile with its own game
/// folder, and Prism / MultiMC / CurseForge / Modrinth instances. Profiles, Detect uses it.
/// </summary>
public static class GameConfigLocator
{
    public static IReadOnlyList<FoundGameConfig> FindAll(IReadOnlyList<MinecraftInstance>? running = null, ClientLocations? loc = null)
    {
        loc ??= ClientLocations.Default;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<FoundGameConfig>();
        var runningFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string label, string file, bool isRunning)
        {
            string key = AttachMemory.Normalize(file);
            if (key.Length == 0 || !seen.Add(key)) return;
            if (AttachService.ReadConfig(file) is not { } ep) return;
            list.Add(new FoundGameConfig(label, file, ep.Port, ep.Token, isRunning || runningFiles.Contains(key)));
        }

        foreach (MinecraftInstance g in running ?? [])
            runningFiles.Add(AttachMemory.Normalize(g.Target.ConfigPath));
        foreach (MinecraftInstance g in running ?? [])
            Add($"{g.Place} ({g.Title}, pid {g.Target.Pid})", g.Target.ConfigPath, true);

        string official = loc.OfficialMinecraftDir;
        Add("Minecraft Launcher: .minecraft", ConfigIn(official), false);
        try
        {
            foreach (LauncherProfile p in ClientDetector.DetectOfficial(loc).Profiles)
                if (!string.IsNullOrWhiteSpace(p.GameDir))
                    Add($"Minecraft Launcher: {p.DisplayName}", ConfigIn(p.GameDir!), false);
        }
        catch { /* unreadable launcher files: skip them */ }
        try
        {
            foreach (ThirdPartyInstance i in ClientDetector.DetectThirdParty(loc))
                Add(AttachService.PlaceLabel(i.LauncherName, i.Name), ConfigIn(i.GameDir), false);
        }
        catch { /* skip */ }

        // running first, then the rest by label
        return list.OrderByDescending(c => c.Running).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string ConfigIn(string gameDir) => Path.Combine(gameDir, "config", "livenbt.json");

    /// <summary>The folders Detect looked in, for the "nothing found" message.</summary>
    public static string WhereWeLooked =>
        "running games, .minecraft, the Minecraft Launcher's profiles, and Prism, MultiMC, CurseForge and Modrinth instances";
}
