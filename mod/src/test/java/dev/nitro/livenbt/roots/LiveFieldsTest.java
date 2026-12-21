package dev.nitro.livenbt.roots;

import com.google.gson.JsonObject;
import org.junit.jupiter.api.Test;

import static org.junit.jupiter.api.Assertions.*;

class LiveFieldsTest {

    @Test
    void gameModeIdsMatchVanillaOrder() throws Exception {
        assertArrayEquals(new String[]{"survival", "creative", "adventure", "spectator"}, LiveFields.GAME_MODES);
        for (int i = 0; i < 4; i++) assertEquals(i, LiveFields.requireGameModeId(i));
    }

    @Test
    void gameModeOutOfRangeIsRejectedWithTheValidRange() {
        RootException e = assertThrows(RootException.class, () -> LiveFields.requireGameModeId(4));
        assertTrue(e.getMessage().contains("0 survival"), e.getMessage());
        assertThrows(RootException.class, () -> LiveFields.requireGameModeId(-1));
    }

    @Test
    void xpProgressBounds() throws Exception {
        assertEquals(0f, LiveFields.requireXpProgress(0f));
        assertEquals(0.5f, LiveFields.requireXpProgress(0.5f));
        assertEquals(1f, LiveFields.requireXpProgress(1f));
        assertThrows(RootException.class, () -> LiveFields.requireXpProgress(1.01f));
        assertThrows(RootException.class, () -> LiveFields.requireXpProgress(-0.1f));
        assertThrows(RootException.class, () -> LiveFields.requireXpProgress(Float.NaN));
    }

    @Test
    void shortRangeAndNonNegative() throws Exception {
        assertEquals(300, LiveFields.requireShortRange(300, "Air"));
        assertEquals(-20, LiveFields.requireShortRange(-20, "Fire"));
        assertThrows(RootException.class, () -> LiveFields.requireShortRange(40000, "Fire"));
        assertThrows(RootException.class, () -> LiveFields.requireNonNegative(-1, "XpTotal"));
        assertThrows(RootException.class, () -> LiveFields.requireNonNegative(-0.5f, "foodSaturationLevel"));
        assertEquals(5f, LiveFields.requireNonNegative(5f, "foodSaturationLevel"));
    }

    @Test
    void timeOfDayFollowsTheDayTimelinePeriod() {
        assertEquals(6000, LiveFields.timeOfDay(6000, 24000));
        assertEquals(1000, LiveFields.timeOfDay(3 * 24000 + 1000, 24000));
        assertEquals(3, LiveFields.dayCount(3 * 24000 + 1000, 24000));
        assertEquals(0, LiveFields.dayCount(23999, 24000));
        // a clock without a day timeline (the end): the raw total, like /time query time
        assertEquals(123456, LiveFields.timeOfDay(123456, 0));
        assertEquals(0, LiveFields.dayCount(123456, 0));
    }

    @Test
    void dayTimeMustNotBeNegative() throws Exception {
        assertEquals(0, LiveFields.requireDayTime(0));
        assertThrows(RootException.class, () -> LiveFields.requireDayTime(-1));
    }

    @Test
    void weatherParsing() throws Exception {
        assertEquals(LiveFields.Weather.CLEAR, LiveFields.Weather.parse("clear"));
        assertEquals(LiveFields.Weather.RAIN, LiveFields.Weather.parse(" Rain "));
        assertEquals(LiveFields.Weather.THUNDER, LiveFields.Weather.parse("THUNDER"));
        assertThrows(RootException.class, () -> LiveFields.Weather.parse("snow"));
        assertThrows(RootException.class, () -> LiveFields.Weather.parse(null));
        assertEquals("thunder", LiveFields.Weather.THUNDER.id());
    }

    @Test
    void weatherStateNeedsRainForThunder() {
        assertEquals(LiveFields.Weather.CLEAR, LiveFields.weatherState(false, false));
        assertEquals(LiveFields.Weather.CLEAR, LiveFields.weatherState(false, true));
        assertEquals(LiveFields.Weather.RAIN, LiveFields.weatherState(true, false));
        assertEquals(LiveFields.Weather.THUNDER, LiveFields.weatherState(true, true));
    }

    @Test
    void weatherParamsMatchWeatherCommand() {
        assertEquals(new LiveFields.WeatherParams(600, 0, false, false), LiveFields.weatherParams(LiveFields.Weather.CLEAR, 600));
        assertEquals(new LiveFields.WeatherParams(0, 600, true, false), LiveFields.weatherParams(LiveFields.Weather.RAIN, 600));
        assertEquals(new LiveFields.WeatherParams(0, 600, true, true), LiveFields.weatherParams(LiveFields.Weather.THUNDER, 600));
    }

    @Test
    void weatherDurationReadsTheCountdownOfTheCurrentState() {
        assertEquals(500, LiveFields.weatherDuration(LiveFields.Weather.CLEAR, 500, 1, 1));
        assertEquals(9000, LiveFields.weatherDuration(LiveFields.Weather.CLEAR, 0, 9000, 77));
        assertEquals(300, LiveFields.weatherDuration(LiveFields.Weather.RAIN, 0, 300, 5000));
        assertEquals(200, LiveFields.weatherDuration(LiveFields.Weather.THUNDER, 0, 400, 200));
        // a command-set state reads back the duration it was given
        for (LiveFields.Weather w : LiveFields.Weather.values()) {
            LiveFields.WeatherParams p = LiveFields.weatherParams(w, 1234);
            int rain = p.weatherTime(), thunder = p.weatherTime();
            assertEquals(1234, LiveFields.weatherDuration(w, p.clearTime(), rain, thunder), w.id());
        }
    }

    @Test
    void weatherDurationMustBePositive() throws Exception {
        assertEquals(1, LiveFields.requireWeatherDuration(1));
        assertThrows(RootException.class, () -> LiveFields.requireWeatherDuration(0));
    }

    @Test
    void boundsAreFoundFromTheParser() {
        assertEquals(0, LiveFields.lowerBound(v -> v >= 0 && v <= 8, 1));
        assertEquals(8, LiveFields.upperBound(v -> v >= 0 && v <= 8, 1));
        assertEquals(-1, LiveFields.lowerBound(v -> v >= -1, 128));
        assertNull(LiveFields.upperBound(v -> v >= -1, 128));
        assertNull(LiveFields.lowerBound(v -> true, 0));
        assertEquals(5, LiveFields.lowerBound(v -> v == 5, 5));
        assertEquals(5, LiveFields.upperBound(v -> v == 5, 5));
        assertEquals(Integer.MIN_VALUE + 1, LiveFields.lowerBound(v -> v != Integer.MIN_VALUE, 0));
        assertEquals(Integer.MAX_VALUE - 1, LiveFields.upperBound(v -> v != Integer.MAX_VALUE, 0));
    }

    @Test
    void gameruleEntryShape() {
        JsonObject bool = LiveFields.gameruleEntry("keep_inventory", true, "player", "Player",
                "Keep inventory after death", null, false, null, null);
        assertEquals("keep_inventory", bool.get("id").getAsString());
        assertEquals("bool", bool.get("type").getAsString());
        assertEquals("player", bool.get("category").getAsString());
        assertEquals("Player", bool.get("categoryName").getAsString());
        assertEquals("Keep inventory after death", bool.get("name").getAsString());
        assertFalse(bool.has("description"));
        assertFalse(bool.get("default").getAsBoolean());
        assertFalse(bool.has("min"));
        assertFalse(bool.has("max"));

        JsonObject num = LiveFields.gameruleEntry("max_snow_accumulation_height", false, "updates", null,
                null, null, 1, 0, 8);
        assertEquals("int", num.get("type").getAsString());
        assertEquals(1, num.get("default").getAsInt());
        assertEquals(0, num.get("min").getAsInt());
        assertEquals(8, num.get("max").getAsInt());
        assertFalse(num.has("name"));

        JsonObject open = LiveFields.gameruleEntry("random_tick_speed", false, "updates", null,
                null, null, 3, 0, Integer.MAX_VALUE);
        assertEquals(0, open.get("min").getAsInt());
        assertFalse(open.has("max"), "an unbounded max is left out");
    }
}
