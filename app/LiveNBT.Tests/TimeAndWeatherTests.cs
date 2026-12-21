using LiveNBT.App.GameData;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

public class TimeOfDayTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(23999, 23999)]
    [InlineData(24000, 0)]
    [InlineData(296175, 8175)]
    [InlineData(-1, 23999)]
    public void DayTimeWrapsIntoTheDay(long total, int dayTime) => Assert.Equal(dayTime, TimeOfDay.DayTimeOf(total));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(23999, 0)]
    [InlineData(24000, 1)]
    [InlineData(296175, 12)]
    [InlineData(-1, -1)]
    public void DayNumber(long total, long day) => Assert.Equal(day, TimeOfDay.DayNumberOf(total));

    [Fact]
    public void SettingATimeKeepsTheDayCount()
    {
        // day 12 at 08175 -> noon of day 12, never back to day 0 like an absolute /time set would
        Assert.Equal(12 * 24000 + 6000, TimeOfDay.WithDayTime(296175, 6000));
        Assert.Equal(12 * 24000 + 23000, TimeOfDay.WithDayTime(296175, 23000));
        Assert.Equal(1000, TimeOfDay.WithDayTime(5, 1000));
    }

    [Theory]
    [InlineData(0, "06:00")]
    [InlineData(1000, "07:00")]
    [InlineData(6000, "12:00")]
    [InlineData(12500, "18:30")]
    [InlineData(18000, "00:00")]
    [InlineData(23999, "05:59")]
    public void Clock(int ticks, string clock) => Assert.Equal(clock, TimeOfDay.ToClock(ticks));

    [Fact]
    public void ClockRoundTripsEveryMinute()
    {
        for (int h = 0; h < 24; h++)
            for (int m = 0; m < 60; m++)
                Assert.Equal($"{h:00}:{m:00}", TimeOfDay.ToClock(TimeOfDay.FromClock(h, m)));
    }

    [Theory]
    [InlineData("6000", 6000)]
    [InlineData("noon", 6000)]
    [InlineData("Midnight", 18000)]
    [InlineData("sunrise", 23000)]
    [InlineData("18:30", 12500)]
    [InlineData("6:30 pm", 12500)]
    [InlineData("7am", 1000)]
    [InlineData("12am", 18000)]
    [InlineData("12:00 pm", 6000)]
    [InlineData("06:00", 0)]
    [InlineData("23,999", 23999)]
    public void ParsesWhatPeopleType(string text, int ticks)
    {
        Assert.True(TimeOfDay.TryParse(text, out int t, out string e), e);
        Assert.Equal(ticks, t);
    }

    [Theory]
    [InlineData("")]
    [InlineData("24000")]
    [InlineData("-5")]
    [InlineData("25:00")]
    [InlineData("13pm")]
    [InlineData("teatime")]
    public void RejectsWithAMessage(string text)
    {
        Assert.False(TimeOfDay.TryParse(text, out _, out string e));
        Assert.False(string.IsNullOrWhiteSpace(e));
    }

    [Fact]
    public void PresetsMatchVanillaTimeSetWords()
    {
        // /time set day|noon|night|midnight
        Assert.Equal(1000, TimeOfDay.FindPreset("day")!.Ticks);
        Assert.Equal(6000, TimeOfDay.FindPreset("noon")!.Ticks);
        Assert.Equal(13000, TimeOfDay.FindPreset("night")!.Ticks);
        Assert.Equal(18000, TimeOfDay.FindPreset("midnight")!.Ticks);
        Assert.Equal(12000, TimeOfDay.FindPreset("Sunset")!.Ticks);
        Assert.All(TimeOfDay.Presets.Where(p => p.Command is not null), p => Assert.Equal(p.Key, p.Command));
    }

    [Fact]
    public void PresetsAreInDayOrder()
    {
        var order = TimeOfDay.Presets.Select(p => (p.Ticks + 1000) % 24000).ToList();   // sunrise (23000) first
        Assert.Equal(order.OrderBy(x => x), order);
    }

    [Theory]
    [InlineData(6000, false)]
    [InlineData(13000, false)]
    [InlineData(13188, true)]
    [InlineData(18000, true)]
    [InlineData(22812, false)]
    public void NightMeansMonsters(int t, bool night) => Assert.Equal(night, TimeOfDay.IsNight(t));

    [Theory]
    [InlineData(0, "Early morning")]
    [InlineData(6000, "Midday")]
    [InlineData(12000, "Sunset")]
    [InlineData(18000, "Midnight")]
    [InlineData(23500, "Sunrise")]
    public void Phases(int t, string phase) => Assert.Equal(phase, TimeOfDay.Phase(t));

    [Theory]
    [InlineData(20, "1 s")]
    [InlineData(1200, "1 min")]
    [InlineData(1300, "1 min 5 s")]
    [InlineData(72000, "1 h")]
    [InlineData(78000, "1 h 5 min")]
    [InlineData(-1, "forever")]
    public void Durations(long ticks, string text) => Assert.Equal(text, TimeOfDay.Duration(ticks));
}

public class WeatherCatalogTests
{
    private static Dictionary<string, string> Map(IEnumerable<(string Path, NbtNode Value)> writes) =>
        writes.ToDictionary(w => w.Path, w => w.Value.Scalar!);

    [Fact]
    public void FallbackClearMatchesWeatherClear()
    {
        var w = WeatherCatalog.FallbackWrites(WeatherKind.Clear, 6000);
        Assert.Equal("weather.clearWeatherTime", w[0].Path);   // first, or the game re-forces rain off/on
        var m = Map(w);
        Assert.Equal("6000", m["weather.clearWeatherTime"]);
        Assert.Equal("0", m["weather.rainTime"]);
        Assert.Equal("0", m["weather.raining"]);
        Assert.Equal("0", m["weather.thundering"]);
    }

    [Fact]
    public void FallbackRainAndThunder()
    {
        var rain = Map(WeatherCatalog.FallbackWrites(WeatherKind.Rain, 1200));
        Assert.Equal("0", rain["weather.clearWeatherTime"]);
        Assert.Equal("1200", rain["weather.rainTime"]);
        Assert.Equal("1", rain["weather.raining"]);
        Assert.Equal("0", rain["weather.thundering"]);

        var thunder = Map(WeatherCatalog.FallbackWrites(WeatherKind.Thunder, 1200));
        Assert.Equal("1", thunder["weather.raining"]);
        Assert.Equal("1", thunder["weather.thundering"]);
        Assert.Equal("1200", thunder["weather.thunderTime"]);
    }

    [Theory]
    [InlineData(WeatherKind.Clear, "weather.clearWeatherTime")]
    [InlineData(WeatherKind.Rain, "weather.rainTime")]
    [InlineData(WeatherKind.Thunder, "weather.thunderTime")]
    public void GameDecidesPicksFromVanillaRanges(WeatherKind kind, string path)
    {
        var (min, max) = WeatherCatalog.DefaultRange(kind);
        var rng = new Random(7);
        for (int i = 0; i < 50; i++)
        {
            int v = int.Parse(Map(WeatherCatalog.FallbackWrites(kind, null, rng))[path]);
            Assert.InRange(v, min, max);
        }
    }

    [Fact]
    public void StateWritesSendTheStateThenTheLength()
    {
        var w = WeatherCatalog.StateWrites(WeatherKind.Thunder, 2400);
        Assert.Equal(("weather.state", "thunder"), (w[0].Path, w[0].Value.Scalar));
        Assert.Contains(w, x => x.Path == "weather.thunderTime" && x.Value.Scalar == "2400");
        Assert.Single(WeatherCatalog.StateWrites(WeatherKind.Clear, null));
    }

    [Fact]
    public void CurrentAndDescribe()
    {
        Assert.Equal(WeatherKind.Thunder, WeatherCatalog.Current(true, true));
        Assert.Equal(WeatherKind.Clear, WeatherCatalog.Current(false, true));   // thunder without rain is just clear
        Assert.StartsWith("Clear for 5 min", WeatherCatalog.Describe(6000, false, 0, false, 0));
        Assert.Equal("Raining, stops in about 1 min", WeatherCatalog.Describe(0, true, 1200, false, 0));
        Assert.Equal("Clear", WeatherCatalog.Describe(0, false, 0, false, 0));
    }
}
