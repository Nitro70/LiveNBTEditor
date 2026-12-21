package dev.nitro.livenbt.roots;

import dev.nitro.livenbt.path.NbtPath;
import dev.nitro.livenbt.protocol.ErrorCode;
import net.minecraft.core.BlockPos;
import net.minecraft.core.Holder;
import net.minecraft.core.registries.Registries;
import net.minecraft.nbt.ByteTag;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.IntTag;
import net.minecraft.nbt.StringTag;
import net.minecraft.nbt.Tag;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.world.Difficulty;
import net.minecraft.world.clock.WorldClock;
import net.minecraft.world.level.border.WorldBorder;
import net.minecraft.world.level.gamerules.GameRule;
import net.minecraft.world.level.gamerules.GameRules;
import net.minecraft.world.level.saveddata.WeatherData;
import net.minecraft.world.level.storage.LevelData;
import net.minecraft.world.level.storage.ServerLevelData;
import net.minecraft.util.valueproviders.IntProvider;
import net.minecraft.world.timeline.Timeline;
import net.minecraft.world.timeline.Timelines;

import java.util.Locale;
import java.util.Optional;

/**
 * Virtual NBT tree over live world state. Every leaf maps to a real
 * getter/setter; nothing here is read from or written to level.dat.
 */
public final class WorldRoot implements RootAdapter {
    private final MinecraftServer server;
    private final String dimensionId;

    public WorldRoot(MinecraftServer server, String dimensionId) {
        this.server = server;
        this.dimensionId = dimensionId;
    }

    private ServerLevel level() throws RootException {
        for (ServerLevel l : server.getAllLevels()) {
            if (l.dimension().identifier().toString().equals(dimensionId)) return l;
        }
        throw new RootException(ErrorCode.NO_SUCH_ROOT, "There is no dimension " + dimensionId
                + " in this world. Refresh the list of worlds to see the ones that exist.");
    }

    @Override
    public CompoundTag snapshot() throws RootException {
        ServerLevel level = level();
        CompoundTag root = new CompoundTag();

        CompoundTag rules = new CompoundTag();
        GameRules gr = level.getGameRules();
        gr.availableRules().forEach(rule -> rules.put(rule.id(), ruleValue(gr, rule)));
        root.put("gamerules", rules);

        CompoundTag time = new CompoundTag();
        time.putLong("gameTime", level.getLevelData().getGameTime());
        CompoundTag clocks = new CompoundTag();
        server.registryAccess().lookupOrThrow(Registries.WORLD_CLOCK).listElements().forEach(ref -> {
            CompoundTag c = new CompoundTag();
            c.putLong("totalTicks", level.clockManager().getInstance(ref).totalTicks());
            clocks.put(ref.key().identifier().toString(), c);
        });
        time.put("clocks", clocks);
        // time.dayTime / time.day / time.clock only exist where vanilla /time works: dimensions whose
        // type names a default clock (overworld, the end). The nether has none, so they are absent.
        defaultClock(level).ifPresent(clock -> {
            long total = server.clockManager().getInstance(clock).totalTicks();
            int period = dayPeriod(clock);
            time.putString("clock", clock.getRegisteredName());
            time.putLong("dayTime", LiveFields.timeOfDay(total, period));
            if (period > 0) time.putLong("day", LiveFields.dayCount(total, period));
        });
        root.put("time", time);

        WeatherData w = level.getWeatherData();
        CompoundTag weather = new CompoundTag();
        weather.putInt("clearWeatherTime", w.getClearWeatherTime());
        weather.putBoolean("raining", w.isRaining());
        weather.putInt("rainTime", w.getRainTime());
        weather.putBoolean("thundering", w.isThundering());
        weather.putInt("thunderTime", w.getThunderTime());
        LiveFields.Weather state = LiveFields.weatherState(w.isRaining(), w.isThundering());
        weather.putString("state", state.id());
        weather.putInt("duration", LiveFields.weatherDuration(state, w.getClearWeatherTime(), w.getRainTime(), w.getThunderTime()));
        root.put("weather", weather);

        LevelData.RespawnData rd = level.getRespawnData();
        CompoundTag spawn = new CompoundTag();
        spawn.putInt("x", rd.pos().getX());
        spawn.putInt("y", rd.pos().getY());
        spawn.putInt("z", rd.pos().getZ());
        spawn.putFloat("yaw", rd.yaw());
        spawn.putFloat("pitch", rd.pitch());
        root.put("spawn", spawn);

        WorldBorder b = level.getWorldBorder();
        CompoundTag border = new CompoundTag();
        border.putDouble("centerX", b.getCenterX());
        border.putDouble("centerZ", b.getCenterZ());
        border.putDouble("size", b.getSize());
        border.putDouble("damagePerBlock", b.getDamagePerBlock());
        border.putInt("warningBlocks", b.getWarningBlocks());
        border.putInt("warningTime", b.getWarningTime());
        border.putDouble("safeZone", b.getSafeZone());
        root.put("worldborder", border);

        root.putString("difficulty", level.getLevelData().getDifficulty().name().toLowerCase(Locale.ROOT));
        root.putBoolean("difficultyLocked", level.getLevelData().isDifficultyLocked());
        return root;
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private static Tag ruleValue(GameRules gr, GameRule<?> rule) {
        Object v = gr.get((GameRule) rule);
        if (v instanceof Boolean bool) return ByteTag.valueOf(bool ? (byte) 1 : (byte) 0);
        if (v instanceof Integer i) return IntTag.valueOf(i);
        return StringTag.valueOf(((GameRule<Object>) rule).serialize(v));
    }

    @Override
    public void set(String path, Tag value) throws RootException {
        ServerLevel level = level();
        if (path.startsWith("gamerules.")) { setRule(level, path.substring(10), value); return; }
        switch (path) {
            // game time is server-global; non-overworld levels wrap it in DerivedLevelData
            // whose setGameTime is a no-op, so always write through the overworld's data
            case "time.gameTime" -> ((ServerLevelData) server.overworld().getLevelData()).setGameTime(requireLong(value, path));
            case "weather.clearWeatherTime" -> editWeather(level, w -> w.setClearWeatherTime(requireInt(value, path)));
            case "weather.raining" -> editWeather(level, w -> w.setRaining(requireBool(value, path)));
            case "weather.rainTime" -> editWeather(level, w -> w.setRainTime(requireInt(value, path)));
            case "weather.thundering" -> editWeather(level, w -> w.setThundering(requireBool(value, path)));
            case "weather.thunderTime" -> editWeather(level, w -> w.setThunderTime(requireInt(value, path)));
            case "weather.state" -> setWeather(level, LiveFields.Weather.parse(requireString(value, path)), -1);
            case "weather.duration" -> {
                WeatherData w = level.getWeatherData();
                setWeather(level, LiveFields.weatherState(w.isRaining(), w.isThundering()),
                        LiveFields.requireWeatherDuration(requireInt(value, path)));
            }
            case "time.dayTime" -> {
                Holder<WorldClock> clock = defaultClock(level).orElseThrow(() -> new RootException(ErrorCode.UNSUPPORTED,
                        "dimension " + dimensionId + " has no default clock, so it has no time of day"
                                + " (vanilla /time fails there too); use time.clocks.<clock-id>.totalTicks"));
                server.clockManager().setTotalTicks(clock, LiveFields.requireDayTime(requireLong(value, path)));
            }
            case "time.day" -> throw new RootException(ErrorCode.READ_ONLY, "time.day is read-only: it is counted"
                    + " from the clock. To change the day, set time.clocks.<clock-id>.totalTicks to day * 24000 + time of day.");
            case "time.clock" -> throw new RootException(ErrorCode.READ_ONLY,
                    "time.clock is read-only: it names the clock this dimension uses.");
            case "spawn.x", "spawn.y", "spawn.z", "spawn.yaw", "spawn.pitch" -> setSpawn(level, path, value);
            case "worldborder.centerX" -> level.getWorldBorder().setCenter(requireDouble(value, path), level.getWorldBorder().getCenterZ());
            case "worldborder.centerZ" -> level.getWorldBorder().setCenter(level.getWorldBorder().getCenterX(), requireDouble(value, path));
            case "worldborder.size" -> level.getWorldBorder().setSize(requireDouble(value, path));
            case "worldborder.damagePerBlock" -> level.getWorldBorder().setDamagePerBlock(requireDouble(value, path));
            case "worldborder.warningBlocks" -> level.getWorldBorder().setWarningBlocks(requireInt(value, path));
            case "worldborder.warningTime" -> level.getWorldBorder().setWarningTime(requireInt(value, path));
            case "worldborder.safeZone" -> level.getWorldBorder().setSafeZone(requireDouble(value, path));
            case "difficulty" -> {
                Difficulty d = Difficulty.byName(requireString(value, path));
                if (d == null) throw new RootException(ErrorCode.BAD_VALUE,
                        "Unknown difficulty. Use peaceful, easy, normal or hard.");
                server.setDifficulty(d, true);
            }
            case "difficultyLocked" -> server.setDifficultyLocked(requireBool(value, path));
            default -> {
                if (path.startsWith("time.clocks.") && path.endsWith(".totalTicks")
                        && path.length() > "time.clocks.".length() + ".totalTicks".length()) {
                    setClock(level, path.substring("time.clocks.".length(), path.length() - ".totalTicks".length()),
                            requireLong(value, path));
                    return;
                }
                throw notEditable(path);
            }
        }
    }

    /**
     * The error for a set on a path the world tree cannot change: {@code read_only} when the path is
     * in the tree (a container such as {@code weather}, or a value shown for information), else
     * {@code no_such_path}. Both keep the old "path is not editable on world roots" wording first,
     * which apps from before error codes look for.
     */
    private RootException notEditable(String path) throws RootException {
        boolean exists;
        try {
            exists = NbtPath.get(snapshot(), path) != null;
        } catch (NbtPath.PathException e) {
            exists = false;
        }
        if (exists) {
            return new RootException(ErrorCode.READ_ONLY, "Path is not editable on world roots: " + path
                    + " is shown for information only. Change one of the values inside it, or see docs/protocol.md"
                    + " for the values that can be set.");
        }
        return new RootException(ErrorCode.NO_SUCH_PATH, "Path is not editable on world roots: " + path
                + " does not exist in the world tree. See docs/protocol.md for the values that can be set.");
    }

    @Override
    public void add(String path, Tag value) throws RootException {
        throw new RootException(ErrorCode.UNSUPPORTED,
                "World roots do not support add: their tree is fixed. Use set on an existing value instead.");
    }

    @Override
    public void delete(String path) throws RootException {
        throw new RootException(ErrorCode.UNSUPPORTED,
                "World roots do not support delete: their tree is fixed. Use set on an existing value instead.");
    }

    @FunctionalInterface
    private interface WeatherEdit { void apply(WeatherData w) throws RootException; }

    private static void editWeather(ServerLevel level, WeatherEdit edit) throws RootException {
        WeatherData w = level.getWeatherData();
        edit.apply(w);
        w.setDirty();
    }

    /**
     * Mirrors WeatherCommand: duration -1 samples the command's default distribution
     * (clear RAIN_DELAY, rain RAIN_DURATION, thunder THUNDER_DURATION) from the level's random,
     * then calls MinecraftServer.setWeatherParameters with the same arguments the command does.
     */
    private void setWeather(ServerLevel level, LiveFields.Weather state, int duration) {
        int d = duration;
        if (d == -1) {
            IntProvider dist = switch (state) {
                case CLEAR -> ServerLevel.RAIN_DELAY;
                case RAIN -> ServerLevel.RAIN_DURATION;
                case THUNDER -> ServerLevel.THUNDER_DURATION;
            };
            d = dist.sample(level.getRandom());
        }
        LiveFields.WeatherParams p = LiveFields.weatherParams(state, d);
        server.setWeatherParameters(p.clearTime(), p.weatherTime(), p.raining(), p.thundering());
        server.getWeatherData().setDirty();
    }

    /** The clock /time uses in this dimension (DimensionType.defaultClock), if it has one. */
    private static Optional<Holder<WorldClock>> defaultClock(ServerLevel level) {
        return level.dimensionTypeRegistration().value().defaultClock();
    }

    /** Period of the overworld day timeline when it runs on this clock, else 0 (no day cycle). */
    private int dayPeriod(Holder<WorldClock> clock) {
        return server.registryAccess().lookupOrThrow(Registries.TIMELINE).get(Timelines.OVERWORLD_DAY)
                .map(Holder::value)
                .filter(t -> t.clock().equals(clock))
                .flatMap(Timeline::periodTicks)
                .orElse(0);
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private void setRule(ServerLevel level, String ruleId, Tag value) throws RootException {
        GameRules gr = level.getGameRules();
        GameRule<?> rule = gr.availableRules()
                .filter(r -> r.id().equals(ruleId))
                .findFirst()
                .orElseThrow(() -> new RootException(ErrorCode.NO_SUCH_PATH, "There is no gamerule called " + ruleId
                        + " on this server. The registry op lists every rule (names are snake_case, like keep_inventory)."));
        String s;
        if (rule.valueClass() == Boolean.class) {
            s = String.valueOf(requireBool(value, "gamerules." + ruleId));
        } else if (rule.valueClass() == Integer.class) {
            s = String.valueOf(requireInt(value, "gamerules." + ruleId));
        } else {
            s = requireString(value, "gamerules." + ruleId);
        }
        Optional<?> parsed = rule.deserialize(s).result();
        if (parsed.isEmpty()) throw new RootException(ErrorCode.BAD_VALUE, "'" + s + "' is not allowed for gamerule "
                + ruleId + ". The registry op lists each rule's type and its min and max.");
        gr.set((GameRule) rule, parsed.get(), server);
    }

    private void setClock(ServerLevel level, String clockId, long ticks) throws RootException {
        Holder<WorldClock> clock = server.registryAccess().lookupOrThrow(Registries.WORLD_CLOCK)
                .listElements()
                .filter(ref -> ref.key().identifier().toString().equals(clockId))
                .findFirst()
                .map(ref -> (Holder<WorldClock>) ref)
                .orElseThrow(() -> new RootException(ErrorCode.NO_SUCH_PATH, "There is no clock called " + clockId
                        + ". The world tree lists the clocks under time.clocks."));
        level.clockManager().setTotalTicks(clock, ticks);
    }

    private void setSpawn(ServerLevel level, String path, Tag value) throws RootException {
        LevelData.RespawnData rd = level.getRespawnData();
        BlockPos pos = rd.pos();
        float yaw = rd.yaw(), pitch = rd.pitch();
        switch (path) {
            case "spawn.x" -> pos = new BlockPos(requireInt(value, path), pos.getY(), pos.getZ());
            case "spawn.y" -> pos = new BlockPos(pos.getX(), requireInt(value, path), pos.getZ());
            case "spawn.z" -> pos = new BlockPos(pos.getX(), pos.getY(), requireInt(value, path));
            case "spawn.yaw" -> yaw = requireFloat(value, path);
            case "spawn.pitch" -> pitch = requireFloat(value, path);
        }
        level.setRespawnData(LevelData.RespawnData.of(rd.dimension(), pos, yaw, pitch));
    }

    // ---- value coercion helpers ----

    private static int requireInt(Tag v, String path) throws RootException {
        return v.asInt().orElseThrow(() -> typeError("int", path));
    }

    private static long requireLong(Tag v, String path) throws RootException {
        return v.asLong().orElseThrow(() -> typeError("long", path));
    }

    private static float requireFloat(Tag v, String path) throws RootException {
        float f = v.asFloat().orElseThrow(() -> typeError("float", path));
        if (!Float.isFinite(f)) throw typeError("finite float", path);
        return f;
    }

    private static double requireDouble(Tag v, String path) throws RootException {
        double d = v.asDouble().orElseThrow(() -> typeError("double", path));
        if (!Double.isFinite(d)) throw typeError("finite double", path);
        return d;
    }

    private static boolean requireBool(Tag v, String path) throws RootException {
        return v.asBoolean().orElseThrow(() -> typeError("byte 0/1", path));
    }

    private static String requireString(Tag v, String path) throws RootException {
        return v.asString().orElseThrow(() -> typeError("string", path));
    }

    private static RootException typeError(String expected, String path) {
        return new RootException(ErrorCode.BAD_VALUE, "Wrong kind of value for " + path + ": it needs "
                + ("aeiou".indexOf(expected.charAt(0)) >= 0 ? "an " : "a ") + expected + ".");
    }
}
