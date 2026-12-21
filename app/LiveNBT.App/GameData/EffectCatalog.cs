namespace LiveNBT.App.GameData;

public enum EffectKind { Beneficial, Harmful, Neutral }

public sealed record EffectInfo(string Id, string Name, EffectKind Kind, string Description)
{
    public string ShortId => Id.StartsWith("minecraft:") ? Id[10..] : Id;
    public override string ToString() => Name;
}

/// <summary>Status effects of 26.4.1 with their in-game names, plus level and duration formatting.</summary>
public static class EffectCatalog
{
    private static EffectInfo E(string id, string name, EffectKind kind, string desc) => new("minecraft:" + id, name, kind, desc);
    private const EffectKind Good = EffectKind.Beneficial, Bad = EffectKind.Harmful, Neutral = EffectKind.Neutral;

    public static IReadOnlyList<EffectInfo> All { get; } =
    [
        E("speed", "Speed", Good, "Move faster."),
        E("slowness", "Slowness", Bad, "Move slower."),
        E("haste", "Haste", Good, "Mine and attack faster."),
        E("mining_fatigue", "Mining Fatigue", Bad, "Mine and attack slower."),
        E("strength", "Strength", Good, "Melee attacks deal more damage."),
        E("instant_health", "Instant Health", Good, "Heals at once."),
        E("instant_damage", "Instant Damage", Bad, "Hurts at once."),
        E("jump_boost", "Jump Boost", Good, "Jump higher, take less fall damage."),
        E("nausea", "Nausea", Bad, "The screen wobbles."),
        E("regeneration", "Regeneration", Good, "Heals over time."),
        E("resistance", "Resistance", Good, "Take less damage."),
        E("fire_resistance", "Fire Resistance", Good, "Immune to fire and lava."),
        E("water_breathing", "Water Breathing", Good, "Breathe under water."),
        E("invisibility", "Invisibility", Good, "Mobs and players cannot see you."),
        E("blindness", "Blindness", Bad, "Can barely see. No sprinting."),
        E("night_vision", "Night Vision", Good, "See in the dark."),
        E("hunger", "Hunger", Bad, "Hunger drains faster."),
        E("weakness", "Weakness", Bad, "Melee attacks deal less damage."),
        E("poison", "Poison", Bad, "Hurts over time, never below half a heart."),
        E("wither", "Wither", Bad, "Hurts over time and can kill."),
        E("health_boost", "Health Boost", Good, "Extra maximum health."),
        E("absorption", "Absorption", Good, "Golden extra hearts that soak damage."),
        E("saturation", "Saturation", Good, "Refills hunger."),
        E("glowing", "Glowing", Neutral, "Outlined and visible through walls."),
        E("levitation", "Levitation", Bad, "Float upward."),
        E("luck", "Luck", Good, "Better loot from chests and fishing."),
        E("unluck", "Bad Luck", Bad, "Worse loot from chests and fishing."),
        E("slow_falling", "Slow Falling", Good, "Fall slowly and take no fall damage."),
        E("conduit_power", "Conduit Power", Good, "Breathe, see and mine fast under water."),
        E("dolphins_grace", "Dolphin's Grace", Good, "Swim much faster."),
        E("bad_omen", "Bad Omen", Neutral, "Turns into a raid or trial omen."),
        E("hero_of_the_village", "Hero of the Village", Good, "Villagers give discounts and gifts."),
        E("darkness", "Darkness", Bad, "The screen pulses dark."),
        E("trial_omen", "Trial Omen", Neutral, "Trial spawners become ominous."),
        E("raid_omen", "Raid Omen", Neutral, "A raid starts soon."),
        E("wind_charged", "Wind Charged", Bad, "Bursts with wind when killed."),
        E("weaving", "Weaving", Bad, "Leaves cobwebs when killed."),
        E("oozing", "Oozing", Bad, "Spawns slimes when killed."),
        E("infested", "Infested", Bad, "May spawn silverfish when hurt."),
        E("breath_of_the_nautilus", "Breath of the Nautilus", Good, "Air lasts longer under water."),
        E("freezing", "Freezing", Bad, "Freezes as if in powder snow."),
    ];

    private static readonly Dictionary<string, EffectInfo> ById = All.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);

    public static string NormalizeId(string id)
    {
        string s = id.Trim();
        return s.Contains(':') ? s : "minecraft:" + s;
    }

    /// <summary>The effect for an id ("speed" or "minecraft:speed"); unknown (modded) ids get a name from the id.</summary>
    public static EffectInfo Get(string id)
    {
        string full = NormalizeId(id);
        if (ById.TryGetValue(full, out var e)) return e;
        string path = full[(full.IndexOf(':') + 1)..];
        return new EffectInfo(full, GameRuleCatalog.Humanize(path), Neutral, "");
    }

    /// <summary>Finds an effect by name or id as typed ("night vision", "night_vision").</summary>
    public static EffectInfo? Find(string? text)
    {
        string s = (text ?? "").Trim();
        if (s.Length == 0) return null;
        return All.FirstOrDefault(e => string.Equals(e.Name, s, StringComparison.OrdinalIgnoreCase))
            ?? (ById.TryGetValue(NormalizeId(s.Replace(' ', '_').ToLowerInvariant()), out var byId) ? byId : null);
    }

    /// <summary>Effect level as the game shows it: amplifier 0 is level I.</summary>
    public static string Level(int amplifier)
    {
        int level = amplifier + 1;
        if (level is < 1 or > 10) return level.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new[] { "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X" }[level - 1];
    }

    /// <summary>Remaining time as the inventory screen shows it ("2:00", "1:02:09", "Infinite" for -1).</summary>
    public static string FormatDuration(int ticks) => ticks < 0 ? "Infinite" : TimeOfDay.Countdown(ticks);
}
