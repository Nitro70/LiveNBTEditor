using System.Text.Json;
using LiveNBT.Protocol;

namespace LiveNBT.App.GameData;

public enum GameRuleKind { Bool, Int }

/// <summary>
/// What the pages know about one game rule. <see cref="Default"/> is the vanilla default as text
/// ("true", "false" or a number), empty when unknown. <see cref="Unit"/> is shown next to number boxes.
/// </summary>
public sealed record GameRuleInfo(
    string Id, GameRuleKind Kind, string Category, string Name, string Description,
    string Default, int? Min = null, int? Max = null, string? Unit = null)
{
    public string Command => $"/gamerule {Id}";
}

/// <summary>
/// Readable names, categories and descriptions for the 26.4.1 game rules, plus the merge with what
/// the connected server reports. The live snapshot decides which rules exist; the agent's registry
/// reply (newer agents) overrides names and defaults; this built-in list fills the gaps so even an
/// old agent gets friendly labels.
/// </summary>
public static class GameRuleCatalog
{
    public const string Player = "Player", Mobs = "Mobs", Spawning = "Spawning", Drops = "Drops",
        Updates = "World updates", Chat = "Chat", Misc = "Misc";

    /// <summary>Display order of the categories.</summary>
    public static IReadOnlyList<string> Categories { get; } = [Player, Mobs, Spawning, Drops, Updates, Chat, Misc];

    private static GameRuleInfo B(string id, string cat, bool def, string name, string desc) =>
        new(id, GameRuleKind.Bool, cat, name, desc, def ? "true" : "false");

    private static GameRuleInfo I(string id, string cat, int def, int? min, int? max, string name, string desc, string? unit = null) =>
        new(id, GameRuleKind.Int, cat, name, desc, def.ToString(System.Globalization.CultureInfo.InvariantCulture), min, max, unit);

    /// <summary>Every vanilla 26.4.1 rule (ids, defaults and ranges read from the game's GameRules class).</summary>
    public static IReadOnlyList<GameRuleInfo> BuiltIn { get; } =
    [
        // Player
        B("keep_inventory", Player, false, "Keep inventory on death", "Players keep their items and experience when they die."),
        B("natural_health_regeneration", Player, true, "Regenerate health", "Health refills over time when the hunger bar is full enough."),
        B("immediate_respawn", Player, false, "Respawn immediately", "Skip the death screen and respawn straight away."),
        I("respawn_radius", Player, 10, 0, null, "Respawn area size", "How far from the world spawn point players can respawn, in blocks.", "blocks"),
        B("fall_damage", Player, true, "Fall damage", "Players get hurt when they fall."),
        B("fire_damage", Player, true, "Fire damage", "Players get hurt by fire and lava."),
        B("drowning_damage", Player, true, "Drowning damage", "Players get hurt when they run out of air under water."),
        B("freeze_damage", Player, true, "Freezing damage", "Players get hurt in powder snow."),
        B("pvp", Player, true, "Player versus player", "Players can damage each other."),
        B("limited_crafting", Player, false, "Only craft unlocked recipes", "Players can only craft recipes they have unlocked."),
        B("locator_bar", Player, true, "Locator bar", "Show a bar on screen pointing toward other players."),
        B("ender_pearls_vanish_on_death", Player, true, "Ender pearls vanish on death", "Ender pearls a player threw disappear when that player dies."),
        I("players_sleeping_percentage", Player, 100, 0, null, "Players needed to sleep", "Percent of players who must be in bed to skip the night.", "%"),
        I("players_nether_portal_default_delay", Player, 80, 0, null, "Portal wait (Survival)", "How long a non-creative player stands in a Nether portal before it takes them.", "ticks"),
        I("players_nether_portal_creative_delay", Player, 0, 0, null, "Portal wait (Creative)", "How long a creative player stands in a Nether portal before it takes them.", "ticks"),
        B("spectators_generate_chunks", Player, true, "Spectators load new terrain", "Players in Spectator mode can generate new chunks."),
        B("player_movement_check", Player, true, "Player speed check", "The server rubber-bands players who move too fast. Turn off for laggy servers or movement mods."),
        B("elytra_movement_check", Player, true, "Elytra speed check", "The server rubber-bands players who fly with elytra too fast."),

        // Mobs
        B("mob_griefing", Mobs, true, "Mobs can change the world", "Creepers break blocks, endermen pick blocks up, villagers farm and so on."),
        B("forgive_dead_players", Mobs, true, "Forgive dead players", "Angry neutral mobs calm down when the player they target dies nearby."),
        B("universal_anger", Mobs, false, "Universal anger", "Angry neutral mobs attack every nearby player, not just the one who angered them."),
        I("max_entity_cramming", Mobs, 24, 0, null, "Entity cramming limit", "How many mobs can share one space before they start taking suffocation damage. 0 turns it off.", "mobs"),
        B("raids", Mobs, true, "Raids", "Players with Bad Omen start raids when they enter a village."),

        // Spawning
        B("spawn_mobs", Spawning, true, "Spawn mobs", "Animals and monsters spawn naturally. Some mobs have their own rule below."),
        B("spawn_monsters", Spawning, true, "Spawn monsters", "Hostile mobs spawn naturally."),
        B("spawn_phantoms", Spawning, true, "Spawn phantoms", "Phantoms appear for players who have not slept for a few days."),
        B("spawn_patrols", Spawning, true, "Spawn pillager patrols", "Groups of pillagers roam the world."),
        B("spawn_wandering_traders", Spawning, true, "Spawn wandering traders", "The wandering trader and llamas visit now and then."),
        B("spawn_wardens", Spawning, true, "Spawn wardens", "Sculk shriekers can summon a warden."),

        // Drops
        B("block_drops", Drops, true, "Blocks drop items", "Broken blocks drop themselves or their loot, and experience."),
        B("mob_drops", Drops, true, "Mobs drop loot", "Killed mobs drop items and experience orbs."),
        B("entity_drops", Drops, true, "Entities drop items", "Minecarts, boats, item frames and similar drop as items when broken."),
        B("projectiles_can_break_blocks", Drops, true, "Projectiles break blocks", "Arrows and other projectiles can break blocks like decorated pots and chorus flowers."),
        B("block_explosion_drop_decay", Drops, true, "Block explosions lose some drops", "Blocks destroyed by beds or respawn anchors exploding only sometimes drop."),
        B("mob_explosion_drop_decay", Drops, true, "Mob explosions lose some drops", "Blocks destroyed by creepers and other mobs only sometimes drop."),
        B("tnt_explosion_drop_decay", Drops, false, "TNT explosions lose some drops", "Blocks destroyed by TNT only sometimes drop."),

        // World updates
        B("advance_time", Updates, true, "Daylight cycle", "Time of day moves forward. Turn off to freeze the sun and moon where they are."),
        B("advance_weather", Updates, true, "Weather cycle", "Weather changes on its own. Turn off to keep the current weather."),
        I("random_tick_speed", Updates, 3, 0, null, "Random tick speed", "How fast crops grow, leaves decay and fire spreads. 0 stops it, higher is faster.", "per section"),
        I("fire_spread_radius_around_player", Updates, 128, -1, null, "Fire spread radius", "Fire only spreads within this many blocks of a player. -1 means anywhere.", "blocks"),
        B("spread_vines", Updates, true, "Vines spread", "Regular vines grow onto nearby blocks."),
        B("water_source_conversion", Updates, true, "Water makes new sources", "Flowing water between two water sources becomes a source block."),
        B("lava_source_conversion", Updates, false, "Lava makes new sources", "Flowing lava between two lava sources becomes a source block."),
        I("max_snow_accumulation_height", Updates, 1, 0, 8, "Snow layer limit", "When it snows, layers pile up to at most this many.", "layers"),

        // Chat
        B("show_death_messages", Chat, true, "Death messages", "Show a chat message when a player dies."),
        B("show_advancement_messages", Chat, true, "Advancement messages", "Announce in chat when a player completes an advancement."),
        B("send_command_feedback", Chat, true, "Command feedback", "Show the result of commands in chat."),
        B("command_block_output", Chat, true, "Command block output", "Command blocks report what they did in chat."),
        B("log_admin_commands", Chat, true, "Tell operators about commands", "Operators see in chat when someone runs an admin command."),

        // Misc
        B("allow_entering_nether_using_portals", Misc, true, "Nether portals work", "Players can travel to the Nether through portals."),
        B("command_blocks_work", Misc, true, "Command blocks work", "Command blocks run their commands."),
        B("spawner_blocks_work", Misc, true, "Mob spawners work", "Monster spawner blocks spawn mobs."),
        B("tnt_explodes", Misc, true, "TNT explodes", "TNT can be lit and explodes."),
        B("global_sound_events", Misc, true, "World-wide sounds", "Some events, like a boss spawning, are heard everywhere."),
        B("reduced_debug_info", Misc, false, "Reduced debug screen", "Hide coordinates and other details from the F3 screen."),
        I("max_block_modifications", Misc, 32768, 1, null, "Blocks per command", "The most blocks a single command like /fill or /clone can change.", "blocks"),
        I("max_command_sequence_length", Misc, 65536, 0, null, "Command chain limit", "The most commands a function or command block chain can run in one go.", "commands"),
        I("max_command_forks", Misc, 65536, 0, null, "Command context limit", "The most contexts a command like /execute as can use.", "contexts"),
        I("max_minecart_speed", Misc, 8, 1, 1000, "Minecart top speed", "Top speed of a minecart on land (experimental minecart update).", "blocks/s"),
    ];

    private static readonly Dictionary<string, GameRuleInfo> ById =
        BuiltIn.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>"minecraft:keep_inventory" and "keep_inventory" are the same rule.</summary>
    public static string NormalizeId(string id) =>
        id.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase) ? id[10..] : id;

    public static GameRuleInfo? Find(string id) => ById.GetValueOrDefault(NormalizeId(id));

    /// <summary>Maps a server category word ("PLAYER", "minecraft:updates", "World Updates") to a display category.</summary>
    public static string CategoryName(string? raw)
    {
        string s = (raw ?? "").Trim();
        int colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[(colon + 1)..];
        int dot = s.LastIndexOf('.');
        if (dot >= 0) s = s[(dot + 1)..];
        return s.Replace("_", " ").ToLowerInvariant() switch
        {
            "player" => Player,
            "mobs" or "mob" => Mobs,
            "spawning" or "spawn" => Spawning,
            "drops" => Drops,
            "updates" or "world updates" or "world" => Updates,
            "chat" => Chat,
            _ => Misc,
        };
    }

    /// <summary>"max_entity_cramming" becomes "Max entity cramming".</summary>
    public static string Humanize(string id)
    {
        string s = NormalizeId(id).Replace('_', ' ').Trim();
        return s.Length == 0 ? id : char.ToUpperInvariant(s[0]) + s[1..];
    }

    /// <summary>
    /// Reads the optional <c>gamerules</c> array from a registry reply. Returns an empty list when
    /// the agent does not send one (older agents), so callers fall back to <see cref="BuiltIn"/>.
    /// </summary>
    public static List<GameRuleInfo> ParseRegistry(string? rawJson)
    {
        var list = new List<GameRuleInfo>();
        if (string.IsNullOrWhiteSpace(rawJson)) return list;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("gamerules", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || Text(e, "id") is not { Length: > 0 } rawId) continue;
                string id = NormalizeId(rawId);
                string type = (Text(e, "type") ?? "").ToLowerInvariant();
                GameRuleKind kind = type is "int" or "integer" ? GameRuleKind.Int : GameRuleKind.Bool;
                string? cat = Text(e, "category");
                list.Add(new GameRuleInfo(id, kind, string.IsNullOrWhiteSpace(cat) ? "" : CategoryName(cat),
                    Text(e, "name") ?? "", Text(e, "description") ?? "", NormalizeDefault(e, kind),
                    Whole(e, "min"), Whole(e, "max")));
            }
        }
        catch (JsonException) { list.Clear(); }
        return list;
    }

    private static string? Text(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            _ => null,
        } : null;

    private static int? Whole(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

    private static string NormalizeDefault(JsonElement e, GameRuleKind kind)
    {
        string? d = Text(e, "default");
        if (d is null) return "";
        if (kind == GameRuleKind.Bool)
            return d.Trim().ToLowerInvariant() switch { "true" or "1" => "true", "false" or "0" => "false", _ => "" };
        return long.TryParse(d.Trim(), System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out long n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
    }

    /// <summary>
    /// The rule list to show. <paramref name="live"/> (rule id to NBT type from the world snapshot)
    /// decides which rules exist; each takes the registry entry's fields first, then the built-in
    /// entry's, then a name made from the id. With no live list the registry, else the built-in list, is used.
    /// </summary>
    public static List<GameRuleInfo> Merge(IReadOnlyList<GameRuleInfo>? registry, IEnumerable<(string Id, NbtType Type)>? live)
    {
        var reg = (registry ?? []).GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var liveList = live?.ToList() ?? [];
        IEnumerable<(string Id, NbtType? Type)> ids = liveList.Count > 0
            ? liveList.Select(l => (NormalizeId(l.Id), (NbtType?)l.Type))
            : (reg.Count > 0 ? reg.Keys : BuiltIn.Select(b => b.Id)).Select(id => (id, (NbtType?)null));

        var result = new List<GameRuleInfo>();
        foreach (var (id, type) in ids)
        {
            reg.TryGetValue(id, out GameRuleInfo? r);
            ById.TryGetValue(id, out GameRuleInfo? b);
            GameRuleKind kind = type switch
            {
                NbtType.Byte => GameRuleKind.Bool,
                NbtType.Int or NbtType.Short or NbtType.Long => GameRuleKind.Int,
                _ => r?.Kind ?? b?.Kind ?? GameRuleKind.Bool,
            };
            result.Add(new GameRuleInfo(
                id, kind,
                !string.IsNullOrEmpty(r?.Category) ? r.Category : b?.Category ?? Misc,
                Pick(r?.Name, b?.Name) ?? Humanize(id),
                Pick(r?.Description, b?.Description) ?? "",
                Pick(r?.Default, b?.Kind == kind ? b.Default : null) ?? "",
                r?.Min ?? b?.Min, r?.Max ?? b?.Max, b?.Unit));
        }
        return result
            .OrderBy(x => IndexOf(Categories, x.Category))
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? Pick(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : !string.IsNullOrWhiteSpace(second) ? second : null;

    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return list.Count;
    }

    /// <summary>True when a rule's current value text differs from its default (unknown default never counts).</summary>
    public static bool IsChanged(GameRuleInfo rule, string? current) =>
        rule.Default.Length > 0 && current is not null && !string.Equals(rule.Default, current, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Names the rules had before Java 1.21.11 renamed them to snake_case. Most guides online still use
    /// these, so search accepts them. Read from the game jar's <c>lang/deprecated.json</c> rename table,
    /// plus the merged rules that table lists as removed (fire tick, the movement checks, raids).
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> LegacyNames { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["mob_griefing"] = ["mobGriefing"], ["keep_inventory"] = ["keepInventory"], ["spawn_mobs"] = ["doMobSpawning"],
        ["mob_drops"] = ["doMobLoot"], ["projectiles_can_break_blocks"] = ["projectilesCanBreakBlocks"],
        ["block_drops"] = ["doTileDrops"], ["entity_drops"] = ["doEntityDrops"], ["command_block_output"] = ["commandBlockOutput"],
        ["natural_health_regeneration"] = ["naturalRegeneration"], ["advance_time"] = ["doDaylightCycle"],
        ["log_admin_commands"] = ["logAdminCommands"], ["show_death_messages"] = ["showDeathMessages"],
        ["random_tick_speed"] = ["randomTickSpeed"], ["send_command_feedback"] = ["sendCommandFeedback"],
        ["reduced_debug_info"] = ["reducedDebugInfo"], ["spectators_generate_chunks"] = ["spectatorsGenerateChunks"],
        ["respawn_radius"] = ["spawnRadius"], ["max_entity_cramming"] = ["maxEntityCramming"], ["advance_weather"] = ["doWeatherCycle"],
        ["limited_crafting"] = ["doLimitedCrafting"], ["max_command_sequence_length"] = ["maxCommandChainLength"],
        ["max_command_forks"] = ["maxCommandForkCount"], ["max_block_modifications"] = ["commandModificationBlockLimit"],
        ["show_advancement_messages"] = ["announceAdvancements"], ["spawn_phantoms"] = ["doInsomnia"],
        ["immediate_respawn"] = ["doImmediateRespawn"], ["players_nether_portal_default_delay"] = ["playersNetherPortalDefaultDelay"],
        ["players_nether_portal_creative_delay"] = ["playersNetherPortalCreativeDelay"], ["drowning_damage"] = ["drowningDamage"],
        ["fall_damage"] = ["fallDamage"], ["fire_damage"] = ["fireDamage"], ["freeze_damage"] = ["freezeDamage"],
        ["spawn_patrols"] = ["doPatrolSpawning"], ["spawn_wandering_traders"] = ["doTraderSpawning"],
        ["spawn_wardens"] = ["doWardenSpawning"], ["forgive_dead_players"] = ["forgiveDeadPlayers"],
        ["universal_anger"] = ["universalAnger"], ["players_sleeping_percentage"] = ["playersSleepingPercentage"],
        ["block_explosion_drop_decay"] = ["blockExplosionDropDecay"], ["mob_explosion_drop_decay"] = ["mobExplosionDropDecay"],
        ["tnt_explosion_drop_decay"] = ["tntExplosionDropDecay"], ["max_snow_accumulation_height"] = ["snowAccumulationHeight"],
        ["water_source_conversion"] = ["waterSourceConversion"], ["lava_source_conversion"] = ["lavaSourceConversion"],
        ["global_sound_events"] = ["globalSoundEvents"], ["spread_vines"] = ["doVinesSpread"],
        ["ender_pearls_vanish_on_death"] = ["enderPearlsVanishOnDeath"], ["max_minecart_speed"] = ["minecartMaxSpeed"],
        ["tnt_explodes"] = ["tntExplodes"], ["locator_bar"] = ["locatorBar"],
        ["allow_entering_nether_using_portals"] = ["allowEnteringNetherUsingPortals"], ["spawn_monsters"] = ["spawnMonsters"],
        ["command_blocks_work"] = ["commandBlocksEnabled"], ["spawner_blocks_work"] = ["spawnerBlocksEnabled"],
        ["fire_spread_radius_around_player"] = ["doFireTick", "allowFireTicksAwayFromPlayer"],
        ["elytra_movement_check"] = ["disableElytraMovementCheck"], ["player_movement_check"] = ["disablePlayerMovementCheck"],
        ["raids"] = ["disableRaids"],
    };

    /// <summary>The pre-1.21.11 names of a rule (empty when it never had another name).</summary>
    public static IReadOnlyList<string> OldNames(string id) =>
        LegacyNames.TryGetValue(NormalizeId(id), out var names) ? names : [];

    /// <summary>Lower case with spaces, underscores, dashes and a namespace removed: "keepInventory" and "keep_inventory" meet.</summary>
    private static string Compact(string s) =>
        new(NormalizeId(s.Trim()).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// Case-insensitive search over name, id, old camelCase names, description and category; every
    /// word must match. A single word also matches ids and old names written without separators.
    /// </summary>
    public static bool Matches(GameRuleInfo rule, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var old = OldNames(rule.Id);
        string hay = $"{rule.Name} {rule.Id} {rule.Id.Replace('_', ' ')} {string.Join(' ', old)} {rule.Description} {rule.Category}";
        if (query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => hay.Contains(w, StringComparison.OrdinalIgnoreCase)))
            return true;
        string q = Compact(query);
        return q.Length >= 3 && (Compact(rule.Id).Contains(q) || old.Any(o => Compact(o).Contains(q)));
    }

    /// <summary>The old name the query found this rule by, so the row can say "was keepInventory"; null otherwise.</summary>
    public static string? MatchedOldName(GameRuleInfo rule, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = Compact(query);
        if (q.Length < 3 || Compact(rule.Id).Contains(q) || rule.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        return OldNames(rule.Id).FirstOrDefault(o => Compact(o).Contains(q));
    }
}
