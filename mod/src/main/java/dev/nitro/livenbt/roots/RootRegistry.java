package dev.nitro.livenbt.roots;

import com.google.gson.JsonArray;
import com.google.gson.JsonObject;
import net.minecraft.core.Registry;
import net.minecraft.core.registries.Registries;
import net.minecraft.locale.Language;
import net.minecraft.network.chat.contents.TranslatableContents;
import net.minecraft.resources.ResourceKey;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.level.gamerules.GameRule;
import net.minecraft.world.level.gamerules.GameRuleCategory;
import net.minecraft.world.level.gamerules.GameRuleType;

import java.util.Comparator;
import java.util.function.IntPredicate;

/** Resolves root ids to adapters and lists available roots. Server thread only. */
public final class RootRegistry {
    private final MinecraftServer server;

    public RootRegistry(MinecraftServer server) { this.server = server; }

    public RootAdapter resolve(String rootId) throws RootException {
        RootRef ref = RootRef.parse(rootId);
        return switch (ref.kind()) {
            case PLAYER -> new PlayerRoot(server, ref.name());
            case WORLD -> new WorldRoot(server, ref.name());
            case INVENTORY -> new InventoryRoot(server, ref.name());
        };
    }

    public JsonObject listRoots() {
        JsonObject o = new JsonObject();
        JsonArray players = new JsonArray();
        for (ServerPlayer p : server.getPlayerList().getPlayers()) players.add(p.getName().getString());
        JsonArray worlds = new JsonArray();
        for (ServerLevel level : server.getAllLevels()) worlds.add(level.dimension().identifier().toString());
        o.add("players", players);
        o.add("worlds", worlds);
        return o;
    }

    /** Item + enchantment ids and the gamerule catalog for the app's dropdowns. Server thread only. */
    public JsonObject listRegistries() {
        JsonObject o = new JsonObject();
        o.add("items", idsOf(Registries.ITEM));
        o.add("enchantments", idsOf(Registries.ENCHANTMENT));
        o.add("gamerules", gamerules());
        return o;
    }

    /**
     * Every gamerule the running server has enabled (feature-gated rules only when their feature
     * is on), sorted by id. Names and descriptions come from the game's own en_us table with its
     * deprecated-key renames applied (Language.DEFAULT_INSTANCE, the same lookup the vanilla
     * gamerule screen resolves through); a key the table lacks is left out so the app falls back.
     */
    private JsonArray gamerules() {
        JsonArray a = new JsonArray();
        Language lang = Language.DEFAULT_INSTANCE;
        server.getGlobalGameRules().availableRules()
                .sorted(Comparator.comparing((GameRule<?> r) -> r.id()))
                .forEach(rule -> {
                    Integer min = null, max = null;
                    if (rule.gameRuleType() == GameRuleType.INT && rule.defaultValue() instanceof Integer def) {
                        // the bounds live in a private IntegerArgument; the rule's own parser enforces them
                        IntPredicate accepts = v -> rule.deserialize(Integer.toString(v)).result().isPresent();
                        min = LiveFields.lowerBound(accepts, def);
                        max = LiveFields.upperBound(accepts, def);
                    }
                    String key = rule.getDescriptionId();
                    a.add(LiveFields.gameruleEntry(
                            rule.id(),
                            rule.gameRuleType() == GameRuleType.BOOL,
                            rule.category().id().toShortString(),
                            categoryName(lang, rule.category()),
                            translated(lang, key),
                            translated(lang, key + ".description"),
                            rule.defaultValue(),
                            min, max));
                });
        return a;
    }

    private static String categoryName(Language lang, GameRuleCategory category) {
        if (category.label().getContents() instanceof TranslatableContents t) {
            String s = translated(lang, t.getKey());
            if (s != null) return s;
        }
        return translated(lang, "gamerule.category." + category.id().getPath());
    }

    private static String translated(Language lang, String key) {
        return lang.has(key) ? lang.getOrDefault(key) : null;
    }

    private JsonArray idsOf(ResourceKey<? extends Registry<?>> registry) {
        JsonArray a = new JsonArray();
        server.registryAccess().lookupOrThrow(registry).listElements()
                .forEach(ref -> a.add(ref.key().identifier().toString()));
        return a;
    }
}
