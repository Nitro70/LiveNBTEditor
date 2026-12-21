package dev.nitro.livenbt.roots;

import com.google.gson.JsonObject;

import java.util.Locale;

/**
 * Pure helpers behind the friendly virtual fields (gamemode, time of day, weather state, the
 * gamerule catalog). Kept free of game state so the rules can be unit tested without a server.
 * Every rule here mirrors what the matching vanilla 26.4.1 command does.
 */
public final class LiveFields {
    private LiveFields() {}

    // ---- gamemode (ServerPlayer.setGameMode, same ids as GameType.getId) ----

    /** Vanilla GameType ids in order: survival, creative, adventure, spectator. */
    public static final String[] GAME_MODES = {"survival", "creative", "adventure", "spectator"};

    /** Validates a playerGameType id. GameType.byId silently maps unknown ids to survival, so check first. */
    public static int requireGameModeId(int id) throws RootException {
        if (id < 0 || id >= GAME_MODES.length) {
            throw new RootException("invalid game mode " + id
                    + " for playerGameType (0 survival, 1 creative, 2 adventure, 3 spectator)");
        }
        return id;
    }

    // ---- experience / air / fire ----

    /** XpP is the progress bar fraction. Vanilla keeps it in [0, 1); 1 is accepted as "full". */
    public static float requireXpProgress(float p) throws RootException {
        if (!(p >= 0f && p <= 1f)) throw new RootException("XpP must be between 0 and 1, got " + p);
        return p;
    }

    public static int requireNonNegative(int v, String path) throws RootException {
        if (v < 0) throw new RootException(path + " must be 0 or more, got " + v);
        return v;
    }

    public static float requireNonNegative(float v, String path) throws RootException {
        if (!(v >= 0f)) throw new RootException(path + " must be 0 or more, got " + v);
        return v;
    }

    /** Air and Fire are saved as NBT shorts; refuse values the save would silently truncate. */
    public static int requireShortRange(int v, String path) throws RootException {
        if (v < Short.MIN_VALUE || v > Short.MAX_VALUE) {
            throw new RootException(path + " must fit in a short (" + Short.MIN_VALUE + ".." + Short.MAX_VALUE + "), got " + v);
        }
        return v;
    }

    // ---- time (26.x world clocks, mirrors TimeCommand) ----

    /**
     * Time of day shown for a clock: the clock's total ticks modulo the day timeline's period
     * (what {@code /time query minecraft:day} prints), or the raw total when the clock has no day
     * timeline (period empty or not positive), which is what {@code /time query time} prints.
     */
    public static long timeOfDay(long totalTicks, int periodTicks) {
        return periodTicks > 0 ? totalTicks % periodTicks : totalTicks;
    }

    /** Whole days elapsed (what {@code /time query minecraft:day repetition} prints). */
    public static long dayCount(long totalTicks, int periodTicks) {
        return periodTicks > 0 ? totalTicks / periodTicks : 0;
    }

    /** {@code /time set <n>} takes TimeArgument.time(0): no negative values. */
    public static long requireDayTime(long ticks) throws RootException {
        if (ticks < 0) throw new RootException("time.dayTime must be 0 or more, got " + ticks);
        return ticks;
    }

    // ---- weather (mirrors WeatherCommand) ----

    public enum Weather {
        CLEAR, RAIN, THUNDER;

        public String id() { return name().toLowerCase(Locale.ROOT); }

        public static Weather parse(String s) throws RootException {
            if (s != null) {
                switch (s.trim().toLowerCase(Locale.ROOT)) {
                    case "clear": return CLEAR;
                    case "rain": return RAIN;
                    case "thunder": return THUNDER;
                    default: break;
                }
            }
            throw new RootException("Unknown weather '" + s + "'. Use clear, rain or thunder.");
        }
    }

    /** The state players see: thunder needs rain, as in Level.isThundering. */
    public static Weather weatherState(boolean raining, boolean thundering) {
        if (!raining) return Weather.CLEAR;
        return thundering ? Weather.THUNDER : Weather.RAIN;
    }

    /**
     * Ticks until the current state ends on its own. Clear: the forced clear time if one is set
     * (by {@code /weather clear}), otherwise the natural countdown to the next rain. Rain: the rain
     * countdown. Thunder: whichever of the rain or thunder countdown runs out first.
     */
    public static int weatherDuration(Weather state, int clearWeatherTime, int rainTime, int thunderTime) {
        return switch (state) {
            case CLEAR -> clearWeatherTime > 0 ? clearWeatherTime : rainTime;
            case RAIN -> rainTime;
            case THUNDER -> Math.min(rainTime, thunderTime);
        };
    }

    /** {@code /weather <state> [duration]} takes TimeArgument.time(1). */
    public static int requireWeatherDuration(int ticks) throws RootException {
        if (ticks < 1) throw new RootException("weather.duration must be 1 or more ticks, got " + ticks);
        return ticks;
    }

    /** Arguments for MinecraftServer.setWeatherParameters(clearTime, weatherTime, raining, thundering). */
    public record WeatherParams(int clearTime, int weatherTime, boolean raining, boolean thundering) {}

    /** Exactly what WeatherCommand.setClear / setRain / setThunder pass for a resolved duration. */
    public static WeatherParams weatherParams(Weather w, int duration) {
        return switch (w) {
            case CLEAR -> new WeatherParams(duration, 0, false, false);
            case RAIN -> new WeatherParams(0, duration, true, false);
            case THUNDER -> new WeatherParams(0, duration, true, true);
        };
    }

    // ---- gamerule catalog (registry reply) ----

    /**
     * Lowest value {@code accepts} allows, searching down from {@code known} (a value it accepts,
     * such as the rule's default), or null when even Integer.MIN_VALUE is accepted (no lower bound).
     * Integer gamerules keep their bounds private, so they are found by asking the rule's own
     * parser, which rejects out-of-range values; acceptance must be a contiguous range.
     */
    public static Integer lowerBound(java.util.function.IntPredicate accepts, int known) {
        if (accepts.test(Integer.MIN_VALUE)) return null;
        long bad = Integer.MIN_VALUE, good = known;   // invariant: bad rejected, good accepted
        while (good - bad > 1) {
            long mid = bad + (good - bad) / 2;
            if (accepts.test((int) mid)) good = mid; else bad = mid;
        }
        return (int) good;
    }

    /** Highest accepted value searching up from {@code known}, or null when unbounded. */
    public static Integer upperBound(java.util.function.IntPredicate accepts, int known) {
        if (accepts.test(Integer.MAX_VALUE)) return null;
        long good = known, bad = Integer.MAX_VALUE;
        while (bad - good > 1) {
            long mid = good + (bad - good) / 2;
            if (accepts.test((int) mid)) good = mid; else bad = mid;
        }
        return (int) good;
    }

    /**
     * One entry of the registry reply's {@code gamerules} list. {@code name}, {@code description},
     * {@code categoryName}, {@code min} and {@code max} are left out when null.
     */
    public static JsonObject gameruleEntry(String id, boolean isBool, String category, String categoryName,
                                           String name, String description, Object defaultValue,
                                           Integer min, Integer max) {
        JsonObject o = new JsonObject();
        o.addProperty("id", id);
        o.addProperty("type", isBool ? "bool" : "int");
        o.addProperty("category", category);
        if (categoryName != null) o.addProperty("categoryName", categoryName);
        if (name != null) o.addProperty("name", name);
        if (description != null) o.addProperty("description", description);
        if (defaultValue instanceof Boolean b) o.addProperty("default", b);
        else if (defaultValue instanceof Number n) o.addProperty("default", n);
        else if (defaultValue != null) o.addProperty("default", defaultValue.toString());
        if (min != null && min != Integer.MIN_VALUE) o.addProperty("min", min);
        if (max != null && max != Integer.MAX_VALUE) o.addProperty("max", max);
        return o;
    }
}
