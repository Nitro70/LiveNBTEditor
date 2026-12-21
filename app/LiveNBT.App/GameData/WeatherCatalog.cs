using LiveNBT.Protocol;

namespace LiveNBT.App.GameData;

public enum WeatherKind { Clear, Rain, Thunder }

public sealed record WeatherInfo(WeatherKind Kind, string Key, string Name, string Glyph, string Description)
{
    public override string ToString() => Name;
}

/// <summary>A weather duration choice; null ticks means the game picks a random length, like /weather without a time.</summary>
public sealed record WeatherDuration(string Name, int? Ticks)
{
    public override string ToString() => Name;
}

/// <summary>
/// Weather names and the writes that change it. Prefers the agent's <c>weather.state</c> path and
/// falls back to the raw timers, set the same way vanilla's /weather command sets them
/// (<c>ServerLevel.setWeatherParameters</c>).
/// </summary>
public static class WeatherCatalog
{
    public static IReadOnlyList<WeatherInfo> All { get; } =
    [
        new(WeatherKind.Clear, "clear", "Clear", "\uE706", "Sunny skies. Same as /weather clear."),
        new(WeatherKind.Rain, "rain", "Rain", "\uE753", "Rain (snow in cold biomes). Same as /weather rain."),
        new(WeatherKind.Thunder, "thunder", "Thunder", "\uE945", "A thunderstorm: lightning, and monsters can spawn in daylight. Same as /weather thunder."),
    ];

    public static IReadOnlyList<WeatherDuration> Durations { get; } =
    [
        new("Game decides", null),
        new("5 minutes", 5 * 60 * 20),
        new("20 minutes (one day)", 24000),
        new("1 hour", 60 * 60 * 20),
        new("6 hours", 6 * 60 * 60 * 20),
        new("1 week of play", 7 * 24 * 60 * 60 * 20),
    ];

    public static WeatherInfo Info(WeatherKind kind) => All.First(w => w.Kind == kind);

    public static WeatherInfo? Find(string? key) =>
        All.FirstOrDefault(w => string.Equals(w.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static WeatherKind Current(bool raining, bool thundering) =>
        raining && thundering ? WeatherKind.Thunder : raining ? WeatherKind.Rain : WeatherKind.Clear;

    // vanilla ranges used by /weather when no duration is given (ServerLevel RAIN_DELAY etc.)
    public static (int Min, int Max) DefaultRange(WeatherKind kind) => kind switch
    {
        WeatherKind.Clear => (12000, 180000),
        WeatherKind.Rain => (12000, 24000),
        _ => (3600, 15600),
    };

    /// <summary>
    /// The timer writes vanilla's /weather makes, in an order that sticks: clearWeatherTime first
    /// (while it is above zero the game forces rain off every tick), then the timers, then the flags.
    /// </summary>
    public static IReadOnlyList<(string Path, NbtNode Value)> FallbackWrites(WeatherKind kind, int? ticks, Random? rng = null)
    {
        (int min, int max) = DefaultRange(kind);
        int duration = ticks ?? (rng ?? Random.Shared).Next(min, max + 1);
        int clear = kind == WeatherKind.Clear ? duration : 0;
        int weather = kind == WeatherKind.Clear ? 0 : duration;
        return
        [
            ("weather.clearWeatherTime", NbtValues.Int(clear)),
            ("weather.rainTime", NbtValues.Int(weather)),
            ("weather.thunderTime", NbtValues.Int(weather)),
            ("weather.raining", NbtValues.Byte(kind != WeatherKind.Clear)),
            ("weather.thundering", NbtValues.Byte(kind == WeatherKind.Thunder)),
        ];
    }

    /// <summary>
    /// Writes for agents with <c>weather.state</c>: the state itself, then the length if one was picked
    /// (through <c>weather.duration</c> when the agent has it, else the raw timers).
    /// </summary>
    public static IReadOnlyList<(string Path, NbtNode Value)> StateWrites(WeatherKind kind, int? ticks, bool hasDuration = false)
    {
        var writes = new List<(string, NbtNode)> { ("weather.state", NbtValues.String(Info(kind).Key)) };
        if (ticks is int t)
        {
            if (hasDuration) writes.Add(("weather.duration", NbtValues.Int(Math.Max(1, t))));
            else if (kind == WeatherKind.Clear) writes.Add(("weather.clearWeatherTime", NbtValues.Int(t)));
            else
            {
                writes.Add(("weather.rainTime", NbtValues.Int(t)));
                writes.Add(("weather.thunderTime", NbtValues.Int(t)));
            }
        }
        return writes;
    }

    /// <summary>
    /// Ticks until the current weather ends on its own, worked out from the raw timers the way the
    /// agent's <c>weather.duration</c> does (forced clear time, else the countdown to the next change).
    /// </summary>
    public static int Remaining(WeatherKind kind, int clearWeatherTime, int rainTime, int thunderTime) => kind switch
    {
        WeatherKind.Clear => clearWeatherTime > 0 ? clearWeatherTime : rainTime,
        WeatherKind.Rain => rainTime,
        _ => Math.Min(rainTime, thunderTime),
    };

    /// <summary>
    /// One line on what the sky does next with a live m:ss countdown ("Raining, stops in 4:05").
    /// <paramref name="cycleOn"/> false means the advance_weather rule froze it.
    /// </summary>
    public static string Summary(WeatherKind kind, int remainingTicks, bool forcedClear, bool cycleOn)
    {
        string now = kind switch { WeatherKind.Clear => "Clear", WeatherKind.Rain => "Raining", _ => "Thunderstorm" };
        if (!cycleOn) return $"{now}. The weather cycle is off, so it stays like this.";
        if (remainingTicks <= 0) return kind == WeatherKind.Clear ? "Clear" : $"{now}, ending soon";
        string left = TimeOfDay.Countdown(remainingTicks);
        return kind switch
        {
            WeatherKind.Clear when forcedClear => $"Clear for {left}, then the normal cycle resumes",
            WeatherKind.Clear => $"Clear, rain may start in {left}",
            WeatherKind.Rain => $"Raining, stops in {left}",
            _ => $"Thunderstorm, ends in {left}",
        };
    }

    /// <summary>One line on what the sky will do next, from the raw timers.</summary>
    public static string Describe(int clearWeatherTime, bool raining, int rainTime, bool thundering, int thunderTime)
    {
        if (clearWeatherTime > 0)
            return $"Clear for {TimeOfDay.Duration(clearWeatherTime)}, then the normal cycle resumes";
        if (raining && thundering)
            return Math.Min(rainTime, thunderTime) > 0 ? $"Thunderstorm, ends in about {TimeOfDay.Duration(Math.Min(rainTime, thunderTime))}" : "Thunderstorm, ending soon";
        if (raining)
            return rainTime > 0 ? $"Raining, stops in about {TimeOfDay.Duration(rainTime)}" : "Raining, stopping soon";
        return rainTime > 0 ? $"Clear, rain may start in about {TimeOfDay.Duration(rainTime)}" : "Clear";
    }
}
