namespace LiveNBT.App.GameData;

/// <summary>One vanilla game mode, with the ability flags the game gives a player in it
/// (mirrors <c>GameType.updatePlayerAbilities</c>).</summary>
public sealed record GameModeInfo(
    int Id, string Key, string Name, string Glyph, string Description,
    bool MayFly, bool InstaBuild, bool Invulnerable, bool MayBuild)
{
    public string Command => $"/gamemode {Key}";
    public override string ToString() => Name;
}

/// <summary>The four game modes by number, key and name, so nobody has to remember that 2 is Adventure.</summary>
public static class GameModeCatalog
{
    public static readonly GameModeInfo Survival = new(0, "survival", "Survival", "\uEB52",
        "Gather resources, craft, and survive. You have health and hunger.", false, false, false, true);
    public static readonly GameModeInfo Creative = new(1, "creative", "Creative", "\uF158",
        "Unlimited blocks, free flying, and you cannot be hurt.", true, true, true, true);
    public static readonly GameModeInfo Adventure = new(2, "adventure", "Adventure", "\uE707",
        "Like Survival, but blocks cannot be placed or broken.", false, false, false, false);
    public static readonly GameModeInfo Spectator = new(3, "spectator", "Spectator", "\uE890",
        "Fly through everything and look around without touching anything.", true, false, true, false);

    public static IReadOnlyList<GameModeInfo> All { get; } = [Survival, Creative, Adventure, Spectator];

    /// <summary>The mode with this <c>playerGameType</c> number, or null for anything else (-1 = none).</summary>
    public static GameModeInfo? ById(long? id) => All.FirstOrDefault(m => m.Id == id);

    /// <summary>Looks a mode up the way people type it: "creative", "Creative Mode", "c", "1".</summary>
    public static GameModeInfo? Find(string? text)
    {
        string s = (text ?? "").Trim().ToLowerInvariant();
        if (s.EndsWith(" mode")) s = s[..^5].TrimEnd();
        if (s.Length == 0) return null;
        if (int.TryParse(s, out int n)) return ById(n);
        return s switch
        {
            "s" => Survival, "c" => Creative, "a" => Adventure, "sp" => Spectator,
            _ => All.FirstOrDefault(m => m.Key == s),
        };
    }

    /// <summary>True when the player's ability flags already match what the game sets for <paramref name="mode"/>.</summary>
    public static bool AbilitiesMatch(GameModeInfo mode, bool mayfly, bool instabuild, bool invulnerable, bool mayBuild) =>
        mode.MayFly == mayfly && mode.InstaBuild == instabuild && mode.Invulnerable == invulnerable && mode.MayBuild == mayBuild;
}

public sealed record DifficultyInfo(string Key, string Name, string Glyph, string Description)
{
    public override string ToString() => Name;
}

/// <summary>World difficulty names and the game's own one-line descriptions.</summary>
public static class DifficultyCatalog
{
    public static IReadOnlyList<DifficultyInfo> All { get; } =
    [
        new("peaceful", "Peaceful", "\uEB51", "No hostile mobs. Hunger does not drop and health refills over time."),
        new("easy", "Easy", "\uE734", "Hostile mobs spawn but hit softer. Hunger can drain you down to 5 hearts."),
        new("normal", "Normal", "\uE735", "Standard damage. Hunger can drain you down to half a heart."),
        new("hard", "Hard", "\uECAD", "Mobs hit harder. Hunger can kill you. Zombies can break doors."),
    ];

    public static DifficultyInfo? Find(string? key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));
}
