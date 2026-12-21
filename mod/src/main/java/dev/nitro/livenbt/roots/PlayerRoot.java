package dev.nitro.livenbt.roots;

import dev.nitro.livenbt.path.NbtPath;
import dev.nitro.livenbt.protocol.ErrorCode;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.ListTag;
import net.minecraft.nbt.NbtOps;
import net.minecraft.nbt.Tag;
import net.minecraft.network.protocol.game.ClientboundSetExperiencePacket;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.util.ProblemReporter;
import net.minecraft.world.effect.MobEffectInstance;
import net.minecraft.world.level.GameType;
import net.minecraft.world.level.storage.TagValueInput;
import net.minecraft.world.level.storage.TagValueOutput;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.util.List;
import java.util.Set;

/**
 * Live player data. Reads serialize the living entity; generic writes
 * snapshot -> path-edit -> reload; hot fields use direct game APIs instead
 * (reload has side effects for them).
 */
public final class PlayerRoot implements RootAdapter {
    private static final Logger LOG = LoggerFactory.getLogger("livenbt");
    private final MinecraftServer server;
    private final String playerName;

    public PlayerRoot(MinecraftServer server, String playerName) {
        this.server = server;
        this.playerName = playerName;
    }

    private ServerPlayer player() throws RootException {
        ServerPlayer p = server.getPlayerList().getPlayerByName(playerName);
        if (p == null) throw new RootException(ErrorCode.PLAYER_OFFLINE, RootRef.offlineMessage(playerName));
        return p;
    }

    @Override
    public CompoundTag snapshot() throws RootException {
        return snapshotOf(player());
    }

    private CompoundTag snapshotOf(ServerPlayer p) {
        TagValueOutput out = TagValueOutput.createWithContext(ProblemReporter.DISCARDING, server.registryAccess());
        p.saveWithoutId(out);
        return out.buildResult();
    }

    @Override
    public void set(String path, Tag value) throws RootException, NbtPath.PathException {
        ServerPlayer p = player();
        if (applyFastPath(p, path, value)) return;
        genericEdit(p, tag -> NbtPath.set(tag, path, value));
    }

    @Override
    public void add(String path, Tag value) throws RootException, NbtPath.PathException {
        genericEdit(player(), tag -> NbtPath.add(tag, path, value));
    }

    @Override
    public void delete(String path) throws RootException, NbtPath.PathException {
        genericEdit(player(), tag -> NbtPath.delete(tag, path));
    }

    @FunctionalInterface
    private interface Edit { void apply(CompoundTag tag) throws NbtPath.PathException; }

    private void genericEdit(ServerPlayer p, Edit edit) throws RootException, NbtPath.PathException {
        CompoundTag before = snapshotOf(p);
        CompoundTag edited = before.copy();
        edit.apply(edited);
        try {
            p.load(TagValueInput.create(ProblemReporter.DISCARDING, server.registryAccess(), edited));
        } catch (Exception e) {
            // restore pre-edit state; never leave a half-loaded player
            try {
                p.load(TagValueInput.create(ProblemReporter.DISCARDING, server.registryAccess(), before));
            } catch (Exception restoreFailure) {
                e.addSuppressed(restoreFailure);
                LOG.error("LiveNBT: an edit to {} failed and putting the player back also failed; they may be"
                        + " in a broken state until they rejoin", playerName, e);
                throw new RootException(ErrorCode.INTERNAL, "The edit failed and putting " + playerName
                        + " back as before also failed, so the player may be in a broken state. Ask them to"
                        + " rejoin the game to reload their saved data. Details: " + e, e);
            }
            LOG.warn("LiveNBT: Minecraft refused an edit to {}; the player was put back as before", playerName, e);
            throw new RootException(ErrorCode.BAD_VALUE, "Minecraft refused that value, so nothing was changed ("
                    + playerName + " was put back as before). Check the value's type and range. Details: " + e, e);
        }
    }

    /** Returns true if the path was handled by a dedicated game API. */
    private boolean applyFastPath(ServerPlayer p, String path, Tag value) throws RootException {
        switch (path) {
            case "Health" -> { p.setHealth(requireFloat(value, path)); return true; }
            case "foodLevel" -> { p.getFoodData().setFoodLevel(requireInt(value, path)); return true; }
            case "foodSaturationLevel" -> {
                p.getFoodData().setSaturation(LiveFields.requireNonNegative(requireFloat(value, path), path));
                return true;
            }
            case "XpLevel" -> { p.setExperienceLevels(requireInt(value, path)); return true; }
            case "XpP" -> {
                // vanilla has no float setter (setExperiencePoints quantizes to whole points), so write
                // the public field exactly and push the same packet the tick would send
                p.experienceProgress = LiveFields.requireXpProgress(requireFloat(value, path));
                sendExperience(p);
                return true;
            }
            case "XpTotal" -> {
                p.totalExperience = LiveFields.requireNonNegative(requireInt(value, path), path);
                sendExperience(p);
                return true;
            }
            case "Air" -> { p.setAirSupply(LiveFields.requireShortRange(requireInt(value, path), path)); return true; }
            case "Fire" -> { p.setRemainingFireTicks(LiveFields.requireShortRange(requireInt(value, path), path)); return true; }
            case "playerGameType" -> {
                // same call /gamemode makes: tells the client, updates abilities and spectator state.
                // Returns false when the player is already in that mode, which is fine (no-op).
                p.setGameMode(GameType.byId(LiveFields.requireGameModeId(requireInt(value, path))));
                return true;
            }
            case "active_effects" -> { setEffects(p, value, path); return true; }
            case "Pos" -> {
                double[] xyz = requireDoubles(value, 3, path);
                p.teleportTo(xyz[0], xyz[1], xyz[2]);
                return true;
            }
            case "Pos[0]", "Pos[1]", "Pos[2]" -> {
                int axis = path.charAt(4) - '0';
                double[] xyz = {p.getX(), p.getY(), p.getZ()};
                xyz[axis] = requireDouble(value, path);
                p.teleportTo(xyz[0], xyz[1], xyz[2]);
                return true;
            }
            case "Rotation" -> {
                double[] rot = requireDoubles(value, 2, path);
                p.teleportTo((ServerLevel) p.level(), p.getX(), p.getY(), p.getZ(),
                        Set.of(), (float) rot[0], (float) rot[1], false);
                return true;
            }
            default -> {
                if (path.startsWith("abilities.")) return applyAbility(p, path.substring(10), value, path);
                return false;
            }
        }
    }

    private static void sendExperience(ServerPlayer p) {
        p.connection.send(new ClientboundSetExperiencePacket(p.experienceProgress, p.totalExperience, p.experienceLevel));
    }

    /**
     * Replaces the whole effect list the way /effect does it: {@code /effect clear} (removeAllEffects)
     * then {@code /effect give} for each entry (addEffect). Entries are decoded with the same codec
     * the player NBT uses, so every field the snapshot shows round-trips. The list is fully decoded
     * before anything is removed, so a bad entry leaves the current effects untouched.
     */
    private void setEffects(ServerPlayer p, Tag value, String path) throws RootException {
        if (!(value instanceof ListTag)) throw typeError("list of effect compounds", path);
        List<MobEffectInstance> effects = MobEffectInstance.CODEC.listOf()
                .parse(server.registryAccess().createSerializationContext(NbtOps.INSTANCE), value)
                .getOrThrow(msg -> new RootException(ErrorCode.BAD_VALUE, "These effects are not valid, so nothing"
                        + " was changed: " + msg + ". Each entry needs at least an id such as minecraft:speed."));
        p.removeAllEffects();
        for (MobEffectInstance e : effects) p.addEffect(e, null);
    }

    private boolean applyAbility(ServerPlayer p, String key, Tag value, String path) throws RootException {
        var ab = p.getAbilities();
        switch (key) {
            case "invulnerable" -> ab.invulnerable = requireBool(value, path);
            case "flying" -> ab.flying = requireBool(value, path);
            case "mayfly" -> ab.mayfly = requireBool(value, path);
            case "instabuild" -> ab.instabuild = requireBool(value, path);
            case "mayBuild" -> ab.mayBuild = requireBool(value, path);
            case "flySpeed" -> ab.setFlyingSpeed(requireFloat(value, path));
            case "walkSpeed" -> ab.setWalkingSpeed(requireFloat(value, path));
            default -> { return false; } // unknown ability key: fall through to generic edit
        }
        p.onUpdateAbilities();
        return true;
    }

    // ---- value coercion helpers ----

    private static float requireFloat(Tag v, String path) throws RootException {
        float f = v.asFloat().orElseThrow(() -> typeError("float", path));
        if (!Float.isFinite(f)) throw typeError("finite float", path);
        return f;
    }

    private static int requireInt(Tag v, String path) throws RootException {
        return v.asInt().orElseThrow(() -> typeError("int", path));
    }

    private static double requireDouble(Tag v, String path) throws RootException {
        double d = v.asDouble().orElseThrow(() -> typeError("double", path));
        if (!Double.isFinite(d)) throw typeError("finite double", path);
        return d;
    }

    private static boolean requireBool(Tag v, String path) throws RootException {
        return v.asBoolean().orElseThrow(() -> typeError("byte 0/1", path));
    }

    private static double[] requireDoubles(Tag v, int n, String path) throws RootException {
        if (!(v instanceof ListTag list) || list.size() != n) throw typeError("list of " + n + " numbers", path);
        double[] out = new double[n];
        for (int i = 0; i < n; i++) {
            out[i] = list.get(i).asDouble().orElseThrow(() -> typeError("list of " + n + " numbers", path));
            if (!Double.isFinite(out[i])) throw typeError("list of " + n + " finite numbers", path);
        }
        return out;
    }

    private static RootException typeError(String expected, String path) {
        return new RootException(ErrorCode.BAD_VALUE, "Wrong kind of value for " + path + ": it needs "
                + ("aeiou".indexOf(expected.charAt(0)) >= 0 ? "an " : "a ") + expected + ".");
    }
}
