using System.Globalization;
using System.Text.RegularExpressions;

namespace LiveNBT.App.GameData;

/// <summary>A named time of day. <see cref="Command"/> is the vanilla /time set word when one exists.</summary>
public sealed record TimePreset(string Key, string Name, int Ticks, string Glyph, string Description, string? Command = null)
{
    public string Clock => TimeOfDay.ToClock(Ticks);
    public override string ToString() => Name;
}

/// <summary>
/// Minecraft day-time math. A day is 24000 ticks (20 minutes at 20 ticks a second); tick 0 is
/// 06:00 in the morning, 6000 is noon, 18000 is midnight. "Day time" is the position inside the
/// current day (0 to 23999); the total clock keeps counting days on top of that.
/// </summary>
public static partial class TimeOfDay
{
    public const int TicksPerDay = 24000;
    public const int TicksPerSecond = 20;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Presets in the order the day goes. Day, Noon, Night and Midnight match /time set.</summary>
    public static IReadOnlyList<TimePreset> Presets { get; } =
    [
        new("sunrise", "Sunrise", 23000, "\uED39", "The sun comes up. Mobs still about start to burn.", null),
        new("day", "Day", 1000, "\uE706", "Morning, same as /time set day.", "day"),
        new("noon", "Noon", 6000, "\uE706", "Sun at its highest, same as /time set noon.", "noon"),
        new("sunset", "Sunset", 12000, "\uED39", "Evening. Beds can be used soon.", null),
        new("night", "Night", 13000, "\uE708", "Dark enough for monsters, same as /time set night.", "night"),
        new("midnight", "Midnight", 18000, "\uE708", "Moon at its highest, same as /time set midnight.", "midnight"),
    ];

    public static TimePreset? FindPreset(string? text)
    {
        string s = (text ?? "").Trim();
        return Presets.FirstOrDefault(p => string.Equals(p.Key, s, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(p.Name, s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Position inside the day (0 to 23999), also correct for negative clocks.</summary>
    public static int DayTimeOf(long totalTicks) => (int)(((totalTicks % TicksPerDay) + TicksPerDay) % TicksPerDay);

    /// <summary>Whole days elapsed (what /time query day reports).</summary>
    public static long DayNumberOf(long totalTicks) => (long)Math.Floor(totalTicks / (double)TicksPerDay);

    /// <summary>The total tick count that has <paramref name="dayTime"/> on the same day as <paramref name="totalTicks"/>.</summary>
    public static long WithDayTime(long totalTicks, int dayTime) =>
        DayNumberOf(totalTicks) * TicksPerDay + DayTimeOf(dayTime);

    /// <summary>24-hour clock text ("06:00" for tick 0, "18:30" for 12500).</summary>
    public static string ToClock(int dayTime)
    {
        int t = DayTimeOf(dayTime);
        int hour = (t / 1000 + 6) % 24;
        int minute = (int)Math.Floor(t % 1000 * 60 / 1000.0);
        return $"{hour:00}:{minute:00}";
    }

    /// <summary>Ticks for a clock time: the first tick that <see cref="ToClock"/> shows as that minute.</summary>
    public static int FromClock(int hour, int minute)
    {
        int h = ((hour - 6) % 24 + 24) % 24;
        return DayTimeOf(h * 1000 + (int)Math.Ceiling(minute * 1000 / 60.0));
    }

    [GeneratedRegex(@"^(\d{1,2}):(\d{2})\s*(am|pm)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ClockPattern();

    [GeneratedRegex(@"^(\d{1,2})\s*(am|pm)$", RegexOptions.IgnoreCase)]
    private static partial Regex HourPattern();

    /// <summary>
    /// Reads a time of day as people write it: a tick count (0 to 23999), a clock time ("18:30",
    /// "6:30 pm", "7am") or a preset name ("noon").
    /// </summary>
    public static bool TryParse(string? text, out int dayTime, out string error)
    {
        dayTime = 0;
        string s = (text ?? "").Trim();
        if (s.Length == 0) { error = "Enter ticks (0 to 23999), a time like 18:30, or a name like noon"; return false; }
        if (FindPreset(s) is { } p) { dayTime = p.Ticks; error = ""; return true; }

        Match m = ClockPattern().Match(s);
        Match h = HourPattern().Match(s);
        if (m.Success || h.Success)
        {
            int hour = int.Parse(m.Success ? m.Groups[1].Value : h.Groups[1].Value, Inv);
            int minute = m.Success ? int.Parse(m.Groups[2].Value, Inv) : 0;
            string ampm = (m.Success ? m.Groups[3].Value : h.Groups[2].Value).ToLowerInvariant();
            if (ampm.Length > 0)
            {
                if (hour < 1 || hour > 12) { error = "With am/pm the hour is 1 to 12"; return false; }
                hour = hour % 12 + (ampm == "pm" ? 12 : 0);
            }
            if (hour > 23 || minute > 59) { error = "That is not a time of day"; return false; }
            dayTime = FromClock(hour, minute);
            error = "";
            return true;
        }

        if (!NumberInput.TryWhole(s, 0, TicksPerDay - 1, out long ticks, out error))
        {
            if (error.StartsWith("That is not")) error = "Enter ticks (0 to 23999), a time like 18:30, or a name like noon";
            return false;
        }
        dayTime = (int)ticks;
        return true;
    }

    /// <summary>A plain word for the part of the day.</summary>
    public static string Phase(int dayTime)
    {
        int t = DayTimeOf(dayTime);
        return t switch
        {
            < 1000 => "Early morning",
            < 5000 => "Morning",
            < 7000 => "Midday",
            < 11000 => "Afternoon",
            < 12500 => "Sunset",
            < 13000 => "Dusk",
            < 17000 => "Night",
            < 19000 => "Midnight",
            < 23000 => "Late night",
            _ => "Sunrise",
        };
    }

    /// <summary>Hostile mobs can spawn in the open (sky light low enough) between about 13188 and 22812.</summary>
    public static bool IsNight(int dayTime)
    {
        int t = DayTimeOf(dayTime);
        return t >= 13188 && t < 22812;
    }

    /// <summary>Real time for a tick count: "50 s", "5 min", "1 h 20 min".</summary>
    public static string Duration(long ticks)
    {
        if (ticks < 0) return "forever";
        long seconds = (long)Math.Round(ticks / (double)TicksPerSecond);
        if (seconds < 60) return $"{seconds} s";
        long minutes = seconds / 60, s = seconds % 60;
        if (minutes < 60) return s == 0 ? $"{minutes} min" : $"{minutes} min {s} s";
        long hours = minutes / 60, min = minutes % 60;
        if (hours < 48) return min == 0 ? $"{hours} h" : $"{hours} h {min} min";
        return $"{hours / 24} days";
    }

    /// <summary>Count-down style text: "4:05", "1:02:09".</summary>
    public static string Countdown(long ticks)
    {
        if (ticks < 0) return "forever";
        long total = ticks / TicksPerSecond;
        long h = total / 3600, m = total / 60 % 60, sec = total % 60;
        return h > 0 ? $"{h}:{m:00}:{sec:00}" : $"{m}:{sec:00}";
    }

    private static readonly string[] MoonNames =
        ["Full moon", "Waning gibbous", "Last quarter", "Waning crescent", "New moon", "Waxing crescent", "First quarter", "Waxing gibbous"];

    /// <summary>Moon phase 0 to 7 for a day number (the game cycles one phase a day; 0 is a full moon).</summary>
    public static int MoonPhase(long day) => (int)(((day % 8) + 8) % 8);

    /// <summary>"Full moon", "Waxing crescent" and so on for a day number.</summary>
    public static string MoonPhaseName(long day) => MoonNames[MoonPhase(day)];

    /// <summary>How much of the moon is lit, 0 (new) to 1 (full), for drawing it.</summary>
    public static double MoonLit(int phase) => (Math.Cos(MoonPhase(phase) * Math.PI / 4) + 1) / 2;
}
