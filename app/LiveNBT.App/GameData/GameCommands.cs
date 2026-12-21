using System.Globalization;

namespace LiveNBT.App.GameData;

/// <summary>
/// The vanilla chat commands that do what a Player or World page setting does, so a server owner
/// can repeat a change elsewhere (or learn the command). Every number is written invariant, with a
/// dot for decimals, the way the game parses it.
/// </summary>
public static class GameCommands
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string N(double v, int decimals = 3) => NumberInput.Format(v, decimals);

    /// <summary>A player name as a command target (names never contain spaces; "@s" when unknown).</summary>
    public static string Target(string? player) => string.IsNullOrWhiteSpace(player) ? "@s" : player.Trim();

    public static string GameMode(string? player, GameModeInfo mode) => $"/gamemode {mode.Key} {Target(player)}";

    /// <summary><c>/time set</c> with the time of day. Note: the command also resets the day count.</summary>
    public static string TimeSet(int dayTime) => $"/time set {TimeOfDay.DayTimeOf(dayTime).ToString(Inv)}";

    /// <summary><c>/weather</c> with an optional length in ticks (no length: the game picks one).</summary>
    public static string Weather(WeatherKind kind, int? ticks) =>
        ticks is int t and > 0 ? $"/weather {WeatherCatalog.Info(kind).Key} {t.ToString(Inv)}" : $"/weather {WeatherCatalog.Info(kind).Key}";

    public static string Difficulty(DifficultyInfo d) => $"/difficulty {d.Key}";

    /// <summary><c>/gamerule</c> with the value the way the command takes it (true/false or a whole number).</summary>
    public static string GameRule(string id, string value) => $"/gamerule {GameRuleCatalog.NormalizeId(id)} {value.Trim().ToLowerInvariant()}";

    /// <summary><c>/tp</c> to a spot, with the facing when given.</summary>
    public static string Teleport(string? player, double x, double y, double z, double? yaw = null, double? pitch = null)
    {
        string cmd = $"/tp {Target(player)} {N(x)} {N(y)} {N(z)}";
        if (yaw is { } yw) cmd += $" {N(yw, 1)} {N(pitch ?? 0, 1)}";
        return cmd;
    }

    /// <summary>A teleport into another dimension: <c>/execute in &lt;dim&gt; run tp ...</c>.</summary>
    public static string TeleportIn(string dimension, string? player, double x, double y, double z) =>
        $"/execute in {dimension} run tp {Target(player)} {N(x)} {N(y)} {N(z)}";

    /// <summary>
    /// <c>/effect give</c>: <paramref name="level"/> is the visible level (Speed II is 2), converted to
    /// the game's amplifier (level - 1). Seconds null means infinite. Hidden particles add <c>true</c>.
    /// </summary>
    public static string EffectGive(string? player, string effectId, int level, long? seconds, bool showParticles = true)
    {
        string duration = seconds is long s and >= 0 ? s.ToString(Inv) : "infinite";
        string cmd = $"/effect give {Target(player)} {EffectCatalog.NormalizeId(effectId)} {duration} {Math.Max(0, level - 1).ToString(Inv)}";
        return showParticles ? cmd : cmd + " true";
    }

    public static string EffectClear(string? player, string? effectId = null) =>
        effectId is null ? $"/effect clear {Target(player)}" : $"/effect clear {Target(player)} {EffectCatalog.NormalizeId(effectId)}";

    public static string XpLevels(string? player, long levels) => $"/xp set {Target(player)} {levels.ToString(Inv)} levels";

    /// <summary><c>/setworldspawn</c>; the optional rotation is yaw then pitch, as the command reads it.</summary>
    public static string SetWorldSpawn(long x, long y, long z, double? yaw = null, double? pitch = null) =>
        yaw is { } a ? $"/setworldspawn {x} {y} {z} {N(a, 1)} {N(pitch ?? 0, 1)}" : $"/setworldspawn {x} {y} {z}";

    public static string BorderSize(double size) => $"/worldborder set {N(size, 1)}";

    public static string BorderCenter(double x, double z) => $"/worldborder center {N(x, 2)} {N(z, 2)}";
}
