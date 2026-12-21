using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using LiveNBT.App.GameData;
using LiveNBT.App.Services;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>One game rule row: a switch for on/off rules, a number box for number rules.</summary>
public sealed class GameRuleRowViewModel : ViewModelBase
{
    private string? _current;
    private bool _isVisible = true;

    public GameRuleRowViewModel(GameRuleInfo info, Func<GameRuleInfo, string, Task<string?>> commit)
    {
        Info = info;
        if (info.Kind == GameRuleKind.Bool)
            Toggle = new LiveToggle(info.Name, info.Description, v => commit(info, v ? "true" : "false"));
        else
            Field = new LiveField(info.Name, FieldParse.Whole(info.Min ?? int.MinValue, info.Max ?? int.MaxValue),
                v => commit(info, v), info.Unit ?? "", Tooltip,
                v => info.Unit == "ticks" && long.TryParse(v, out long t) ? TimeOfDay.Duration(t) : null)
            { Number = new NumberSpec(info.Min ?? int.MinValue, info.Max ?? int.MaxValue, info.Unit == "ticks" ? 20 : 1) };
    }

    public GameRuleInfo Info { get; }
    public string Name => Info.Name;
    public string Id => Info.Id;
    public string Description => Info.Description;
    public bool IsBool => Info.Kind == GameRuleKind.Bool;
    public LiveToggle? Toggle { get; }
    public LiveField? Field { get; }

    /// <summary>The name the rule had before 1.21.11 (keepInventory), or null.</summary>
    public string? OldName => GameRuleCatalog.OldNames(Info.Id).FirstOrDefault();

    public string Tooltip => (Info.Description.Length > 0 ? Info.Description + "\n" : "") + Info.Command +
                             (OldName is { } old ? $"\nBefore 1.21.11: {old}" : "") +
                             (Info.Min is not null || Info.Max is not null ? $"\nAllowed: {Info.Min?.ToString() ?? "any"} to {Info.Max?.ToString() ?? "any"}" : "");

    /// <summary>The /gamerule command that sets the rule to its current value.</summary>
    public string Command => GameCommands.GameRule(Info.Id, Current ?? Info.Default);

    private string? _matchedOldName;

    /// <summary>"was keepInventory" when the search found this row by its old name.</summary>
    public string? MatchedOldName { get => _matchedOldName; set { if (Set(ref _matchedOldName, value)) Raise(nameof(MatchedOldText)); } }
    public string MatchedOldText => MatchedOldName is { } o ? $"was {o}" : "";

    /// <summary>Server value as text ("true", "false", "3").</summary>
    public string? Current { get => _current; private set { if (Set(ref _current, value)) { Raise(nameof(IsChanged)); Raise(nameof(CurrentText)); Raise(nameof(Command)); } } }
    public bool IsChanged => GameRuleCatalog.IsChanged(Info, Current);
    public string CurrentText => IsBool ? (Current == "true" ? "On" : "Off") : Current ?? "";

    public string DefaultText => Info.Default.Length == 0 ? ""
        : IsBool ? $"Default: {(Info.Default == "true" ? "on" : "off")}" : $"Default: {Info.Default}";

    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }

    public void Update(NbtNode? node, DateTime pollStartedUtc)
    {
        if (node?.Scalar is null) return;
        if (IsBool)
        {
            bool v = node.Scalar != "0" && !node.Scalar.Equals("false", StringComparison.OrdinalIgnoreCase);
            Toggle!.UpdateFromServer(v, pollStartedUtc);
            if (pollStartedUtc >= Toggle.LastWriteUtc) Current = v ? "true" : "false";
        }
        else
        {
            Field!.UpdateFromServer(node.Scalar, pollStartedUtc);
            if (pollStartedUtc >= Field.LastWriteUtc) Current = node.Scalar;
        }
    }

    /// <summary>Called after our own write succeeded, so the changed marker updates at once.</summary>
    public void MarkApplied(string value) => Current = value;

    public async Task ResetAsync()
    {
        if (Info.Default.Length == 0) return;
        if (IsBool) await Toggle!.SetAsync(Info.Default == "true");
        else await Field!.SetAndApplyAsync(Info.Default);
    }
}

public sealed class GameRuleGroupViewModel : ViewModelBase
{
    private bool _isVisible = true;
    private int _changedCount;

    public GameRuleGroupViewModel(string name) => Name = name;
    public string Name { get; }
    public ObservableCollection<GameRuleRowViewModel> Rows { get; } = [];
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }
    public int ChangedCount { get => _changedCount; set { if (Set(ref _changedCount, value)) Raise(nameof(CountText)); } }
    public string CountText => ChangedCount == 0 ? $"{Rows.Count}" : $"{Rows.Count}, {ChangedCount} changed";
}

/// <summary>
/// Friendly, live view of one dimension: time of day, weather, difficulty, game rules, world border
/// and spawn. Uses newer agent paths (<c>time.dayTime</c>, <c>weather.state</c>, registry game rule
/// info) when the connected agent has them and falls back to the raw values otherwise.
/// </summary>
public sealed class WorldSettingsViewModel : LivePageViewModel
{
    private readonly PlayerWorldPrefs? _prefs;
    private string? _selectedDimension, _selectedPlayer, _ruleSearch, _ruleIdsKey, _clockId;
    private NbtNode? _snapshot;
    private bool _hasDayTime, _hasWeatherState, _hasWeatherDuration, _registryLoaded, _onlyChanged, _difficultyLocked, _confirmingLock;
    private long _gameTime, _dayNumber, _moonDay;
    private int _dayTime, _weatherRemaining;
    private string _weatherSummary = "";
    private WeatherDuration _duration;
    private List<GameRuleInfo> _registryRules = [];
    private readonly Dictionary<string, GameRuleRowViewModel> _rows = new(StringComparer.OrdinalIgnoreCase);

    public WorldSettingsViewModel(IServerSession session, PlayerWorldPrefs? prefs = null) : base(session)
    {
        _prefs = prefs;
        _duration = WeatherCatalog.Durations.FirstOrDefault(d => d.Name == prefs?.LastWeatherDuration) ?? WeatherCatalog.Durations[0];

        DayTimeField = new LiveField("Exact time", TimeParse, v => SetDayTimeAsync(int.Parse(v, CultureInfo.InvariantCulture)), "ticks",
            "Ticks into the day, 0 to 23999. You can also type a clock time like 18:30 or 7am, or a name like noon or midnight.\n" +
            "Up and Down arrows move 100 ticks (6 in-game minutes), Shift 1000 (one hour).",
            v => int.TryParse(v, out int t) ? $"{TimeOfDay.ToClock(t)}, {TimeOfDay.Phase(t).ToLowerInvariant()}" : null)
        { SliderDecimals = 0, QuietUpdates = true, Number = new NumberSpec(0, TimeOfDay.TicksPerDay - 1, 100) };

        DaylightCycle = new LiveToggle("Daylight cycle", "Time moves forward. Turn off to freeze the sun and moon.",
            v => SetRuleAsync("advance_time", v ? "true" : "false"));
        WeatherCycle = new LiveToggle("Weather cycle", "Weather changes on its own. Turn off to keep the current weather.",
            v => SetRuleAsync("advance_weather", v ? "true" : "false"));

        Weather = new LiveChoice<WeatherInfo>(WeatherCatalog.All, SetWeatherAsync);
        Difficulty = new LiveChoice<DifficultyInfo>(DifficultyCatalog.All, SetDifficultyAsync);
        Weather.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Weather.Selected)) Raise(nameof(WeatherCommand)); };
        Difficulty.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(Difficulty.Selected)) return;
            Raise(nameof(DifficultyCommand));
            Raise(nameof(DifficultyNote));
        };

        BorderSize = Border("Size", 1, WorldBorderCatalog.DefaultSize, "size", "blocks",
            "Width of the square border, in blocks. The centre is in the middle.", v => WorldBorderCatalog.Describe(P(v)), 1, 16);
        BorderCenterX = Border("Centre X", -WorldBorderCatalog.MaxCenter, WorldBorderCatalog.MaxCenter, "centerX", "blocks", "X of the border's centre.", null, 2, 1);
        BorderCenterZ = Border("Centre Z", -WorldBorderCatalog.MaxCenter, WorldBorderCatalog.MaxCenter, "centerZ", "blocks", "Z of the border's centre.", null, 2, 1);
        BorderDamage = Border("Damage", 0, 1000, "damagePerBlock", "per block/s",
            "Damage per second for each block a player is past the safe zone outside the border. Default 0.2.", null, 3, 0.1);
        BorderSafeZone = Border("Safe zone", 0, WorldBorderCatalog.DefaultSize, "safeZone", "blocks",
            "How far outside the border a player can be before taking damage. Default 5.", null, 2, 1);
        BorderWarningBlocks = BorderInt("Warning distance", "warningBlocks", "blocks",
            "The screen tints red when a player is this close to the border. Default 5.");
        BorderWarningTime = BorderInt("Warning time", "warningTime", "s",
            "The screen tints red this many seconds before a shrinking border reaches the player. Default 300.");

        SpawnX = SpawnInt("X", "x"); SpawnY = SpawnInt("Y", "y"); SpawnZ = SpawnInt("Z", "z");
        SpawnAngle = new LiveField("Facing", FieldParse.Decimal(-180, 180, 1), v => SetAsync(Root, "spawn.yaw", NbtValues.Float(P(v))), "deg",
            "Which way players face when they spawn. 0 is south, 90 west, 180 north, -90 east.")
        { Number = new NumberSpec(-180, 180, 15, 1) };
        foreach (var f in new[] { BorderSize, BorderCenterX, BorderCenterZ, SpawnX, SpawnY, SpawnZ, SpawnAngle })
            f.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LiveField.ServerText)) { Raise(nameof(SpawnCommand)); Raise(nameof(BorderCommand)); } };
        OnStateChanged();
    }

    private static double P(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;

    private static FieldParse TimeParse(string text) =>
        TimeOfDay.TryParse(text, out int t, out string e) ? FieldParse.Good(t.ToString(CultureInfo.InvariantCulture)) : FieldParse.Bad(e);

    private LiveField Border(string label, double min, double max, string key, string unit, string tip, Func<string, string?>? hint, int decimals, double step) =>
        new(label, FieldParse.Decimal(min, max, decimals), v => SetAsync(Root, "worldborder." + key, NbtValues.Double(P(v))), unit, tip, hint)
        { Number = new NumberSpec(min, max, step, decimals) };

    private LiveField BorderInt(string label, string key, string unit, string tip) =>
        new(label, FieldParse.Whole(0, int.MaxValue), v => SetAsync(Root, "worldborder." + key, NbtValues.Int((long)P(v))), unit, tip)
        { Number = new NumberSpec(0, int.MaxValue, 1) };

    private LiveField SpawnInt(string label, string key) =>
        new(label, FieldParse.Whole(-30_000_000, 30_000_000), v => SetAsync(Root, "spawn." + key, NbtValues.Int((long)P(v))), "blocks",
            key == "y" ? "Spawn height. Players are placed on the first safe block." : $"Spawn {label} in blocks.")
        { Number = new NumberSpec(-30_000_000, 30_000_000, 1) };

    // ===== selection =====
    public ObservableCollection<string> Dimensions { get; } = [];
    public ObservableCollection<string> Players { get; } = [];

    public string? SelectedDimension
    {
        get => _selectedDimension;
        set
        {
            if (!Set(ref _selectedDimension, value)) return;
            ClearData();
            if (value is not null && _prefs is not null) { _prefs.LastDimension = value; _prefs.Save(); }
            Raise(nameof(Root));
            Raise(nameof(DimensionText));
            Raise(nameof(ScopeNote));
            OnStateChanged();
        }
    }

    /// <summary>Player whose position "Use my position" and "Centre on player" take.</summary>
    public string? SelectedPlayer { get => _selectedPlayer; set => Set(ref _selectedPlayer, value); }
    public bool HasPlayers => Players.Count > 0;

    public string Root => $"world:{SelectedDimension}";
    public string DimensionText => DimensionName(SelectedDimension);
    public string ScopeNote => $"Time, weather, difficulty and game rules are shared by every dimension. " +
                               $"Only the world border belongs to {DimensionText} alone.";

    public void SetRoots(IEnumerable<string> roots)
    {
        var list = roots.ToList();
        var dims = list.Where(r => r.StartsWith("world:")).Select(r => r[6..]).ToList();
        var players = list.Where(r => r.StartsWith("player:")).Select(r => r[7..]).ToList();
        if (!dims.SequenceEqual(Dimensions)) { Dimensions.Clear(); foreach (var d in dims) Dimensions.Add(d); }
        if (!players.SequenceEqual(Players)) { Players.Clear(); foreach (var p in players) Players.Add(p); Raise(nameof(HasPlayers)); }
        if (SelectedDimension is null || !dims.Contains(SelectedDimension))
            SelectedDimension = dims.FirstOrDefault(d => d == _prefs?.LastDimension)
                                ?? dims.FirstOrDefault(d => d == "minecraft:overworld") ?? dims.FirstOrDefault();
        if (SelectedPlayer is null || !players.Contains(SelectedPlayer))
            SelectedPlayer = players.FirstOrDefault(p => p == _prefs?.LastPlayer) ?? players.FirstOrDefault();
        OnStateChanged();
    }

    public override string? Notice =>
        !IsConnected ? DisconnectedNotice
        : Dimensions.Count == 0 ? "No world is loaded"
        : null;

    public override string? NoticeDetail =>
        !IsConnected ? DisconnectedDetail("world's settings")
        : Dimensions.Count == 0 ? "Open a world in Minecraft. The page refreshes by itself."
        : null;

    protected override bool HasTarget => SelectedDimension is not null && Dimensions.Count > 0;

    protected override void OnStateChanged()
    {
        base.OnStateChanged();
        bool on = CanEdit;
        foreach (var f in AllFields) f.IsEnabled = on;
        DaylightCycle.IsEnabled = on && _rows.ContainsKey("advance_time");
        WeatherCycle.IsEnabled = on && _rows.ContainsKey("advance_weather");
        Weather.IsEnabled = on;
        Difficulty.IsEnabled = on;
        foreach (var r in _rows.Values) { if (r.Toggle is { } t) t.IsEnabled = on; if (r.Field is { } f) f.IsEnabled = on; }
    }

    private IEnumerable<LiveField> AllFields =>
        [DayTimeField, BorderSize, BorderCenterX, BorderCenterZ, BorderDamage, BorderSafeZone, BorderWarningBlocks,
         BorderWarningTime, SpawnX, SpawnY, SpawnZ, SpawnAngle];

    // ===== time =====
    public LiveField DayTimeField { get; }
    public LiveToggle DaylightCycle { get; }
    public IReadOnlyList<TimePreset> TimePresets => TimeOfDay.Presets;

    public int DayTime { get => _dayTime; private set { if (Set(ref _dayTime, value)) { RaiseTime(); Raise(nameof(TimeCommand)); } } }
    public long DayNumber { get => _dayNumber; private set { if (Set(ref _dayNumber, value)) RaiseTime(); } }
    public long GameTime { get => _gameTime; private set { if (Set(ref _gameTime, value)) Raise(nameof(GameTimeText)); } }
    public string ClockText => TimeOfDay.ToClock(DayTime);
    public string PhaseText => TimeOfDay.Phase(DayTime);
    public bool IsNight => TimeOfDay.IsNight(DayTime);
    public string DayText => $"Day {NumberInput.Grouped(DayNumber)}";
    public string NightText => IsNight ? "Monsters can spawn in the open" : "Too bright for monsters outside";
    public string GameTimeText => $"World age {TimeOfDay.Duration(GameTime)} ({NumberInput.Grouped(GameTime)} ticks)";

    /// <summary>Day count of the overworld clock, which drives the moon in every dimension.</summary>
    public long MoonDay { get => _moonDay; private set { if (Set(ref _moonDay, value)) RaiseTime(); } }
    public int MoonPhase => TimeOfDay.MoonPhase(MoonDay);
    public string MoonPhaseText => TimeOfDay.MoonPhaseName(MoonDay);
    public string MoonTip => MoonPhase == 0
        ? "Full moon: the most slimes spawn in swamps, and local difficulty is at its highest."
        : $"The moon changes phase every day: a full moon comes back in {8 - MoonPhase} day(s).";

    /// <summary>/time set for the clock time shown. The command resets the day count; this page does not.</summary>
    public string TimeCommand => GameCommands.TimeSet(DayTime);

    /// <summary>Where the time comes from, for the tooltip next to the clock.</summary>
    public string TimeSourceNote =>
        $"Read from the {DimensionName(_clockId)} clock. Changing the time here keeps the day count and the moon phase " +
        "(the /time set command would reset both).";

    public bool HasDayTimePath => _hasDayTime;

    /// <summary>Shown in dimensions without their own day: whose clock the card is showing.</summary>
    public string? TimeDimensionNote => SelectedDimension is null or "minecraft:overworld" ? null
        : $"{DimensionText} has no day and night of its own. This is the {DimensionName(_clockId ?? "minecraft:overworld")} clock, shared with it.";

    private void RaiseTime()
    {
        foreach (string p in new[] { nameof(ClockText), nameof(PhaseText), nameof(IsNight), nameof(DayText), nameof(NightText),
                     nameof(MoonPhase), nameof(MoonPhaseText), nameof(MoonTip) }) Raise(p);
    }

    public Task<bool> SetPresetAsync(TimePreset preset) =>
        DayTimeField.SetAndApplyAsync(preset.Ticks.ToString(CultureInfo.InvariantCulture));

    /// <summary>Moves the clock by whole in-game hours (1000 ticks each), staying on the same day.</summary>
    public Task<bool> NudgeHoursAsync(int hours) =>
        DayTimeField.SetAndApplyAsync(TimeOfDay.DayTimeOf(DayTime + hours * 1000L).ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Sets the time of day on the same day. Always writes the clock's total ticks as
    /// <c>day * 24000 + time</c>: the agent's <c>time.dayTime</c> behaves like <c>/time set</c> and would
    /// reset the day count and moon phase, which is rarely what someone picking "Noon" wants.
    /// </summary>
    private async Task<string?> SetDayTimeAsync(int dayTime)
    {
        string clock = _clockId ?? "minecraft:overworld";
        string path = $"time.clocks.{clock}.totalTicks";
        var (node, getErr) = await GetAsync(Root, path);
        if (NbtValues.Long(node) is not long total) return getErr ?? "Could not read the world clock";
        string? err = await SetAsync(Root, path, NbtValues.LongNode(TimeOfDay.WithDayTime(total, dayTime)));
        if (err is null)
        {
            DayTime = dayTime;
            Say($"Time set to {TimeOfDay.ToClock(dayTime)} ({PhaseText.ToLowerInvariant()})", NotifyKind.Success);
        }
        return err;
    }

    // ===== weather =====
    public LiveChoice<WeatherInfo> Weather { get; }
    public LiveToggle WeatherCycle { get; }
    public IReadOnlyList<WeatherDuration> Durations => WeatherCatalog.Durations;

    /// <summary>How long a weather change lasts. Picking a new length re-applies the current weather.</summary>
    public WeatherDuration SelectedDuration
    {
        get => _duration;
        set
        {
            if (value is null || !Set(ref _duration, value)) return;
            Raise(nameof(WeatherCommand));
            if (_prefs is not null) { _prefs.LastWeatherDuration = value.Name; _prefs.Save(); }
            if (CanEdit && Weather.Selected is { } w) _ = ReapplyWeatherAsync(w);
        }
    }

    private async Task ReapplyWeatherAsync(WeatherInfo w)
    {
        if (await SetWeatherAsync(w) is { } err) { Weather.Error = err; Say(err, NotifyKind.Error); }
    }

    public string WeatherSummary { get => _weatherSummary; private set => Set(ref _weatherSummary, value); }

    /// <summary>Ticks until the weather changes on its own (counts down live on every poll).</summary>
    public int WeatherRemaining { get => _weatherRemaining; private set { if (Set(ref _weatherRemaining, value)) Raise(nameof(WeatherCountdown)); } }
    public string WeatherCountdown => WeatherRemaining > 0 ? TimeOfDay.Countdown(WeatherRemaining) : "";

    public string WeatherCommand => GameCommands.Weather(Weather.Selected?.Kind ?? WeatherKind.Clear, SelectedDuration.Ticks);

    private async Task<string?> SetWeatherAsync(WeatherInfo w)
    {
        int? ticks = SelectedDuration.Ticks;
        var writes = _hasWeatherState ? WeatherCatalog.StateWrites(w.Kind, ticks, _hasWeatherDuration) : WeatherCatalog.FallbackWrites(w.Kind, ticks);
        if (await SetManyAsync(Root, writes) is { } err) return err;
        Say(ticks is null ? $"Weather set to {w.Name.ToLowerInvariant()}" : $"Weather set to {w.Name.ToLowerInvariant()} for {TimeOfDay.Duration(ticks.Value)}",
            NotifyKind.Success);
        return null;
    }

    // ===== difficulty =====
    public LiveChoice<DifficultyInfo> Difficulty { get; }
    public string DifficultyCommand => GameCommands.Difficulty(Difficulty.Selected ?? DifficultyCatalog.All[2]);

    /// <summary>The gotcha worth knowing before clicking: Peaceful removes hostile mobs at once.</summary>
    public string? DifficultyNote => Difficulty.Selected?.Key == "peaceful"
        ? "On Peaceful every hostile mob already in the world disappears right away. Switching back does not bring them back."
        : null;
    public bool DifficultyLocked { get => _difficultyLocked; private set { if (Set(ref _difficultyLocked, value)) Raise(nameof(LockText)); } }
    public bool ConfirmingLock { get => _confirmingLock; private set => Set(ref _confirmingLock, value); }
    public string LockText => DifficultyLocked ? "Locked. Players cannot change it from the game menu." : "Unlocked. Operators can change it in the game menu.";

    private async Task<string?> SetDifficultyAsync(DifficultyInfo d)
    {
        string? err = await SetAsync(Root, "difficulty", NbtValues.String(d.Key));
        if (err is null) Say($"Difficulty set to {d.Name}", NotifyKind.Success);
        return err;
    }

    public void RequestLock() => ConfirmingLock = true;
    public void CancelLock() => ConfirmingLock = false;

    public async Task SetLockedAsync(bool locked)
    {
        ConfirmingLock = false;
        string? err = await SetAsync(Root, "difficultyLocked", NbtValues.Byte(locked));
        if (err is null) { DifficultyLocked = locked; Say(locked ? "Difficulty locked" : "Difficulty unlocked", NotifyKind.Success); }
        else Say(err, NotifyKind.Error);
    }

    // ===== game rules =====
    public ObservableCollection<GameRuleGroupViewModel> RuleGroups { get; } = [];
    public bool HasRegistryRules => _registryRules.Count > 0;

    public string? RuleSearch { get => _ruleSearch; set { if (Set(ref _ruleSearch, value)) FilterRules(); } }
    public bool OnlyChanged { get => _onlyChanged; set { if (Set(ref _onlyChanged, value)) FilterRules(); } }
    public int ChangedCount => _rows.Values.Count(r => r.IsChanged);
    public string RulesSummary => _rows.Count == 0 ? "" :
        ChangedCount == 0 ? $"{_rows.Count} rules, all at their defaults" : $"{_rows.Count} rules, {ChangedCount} changed from default";
    public bool NoRulesMatch => _rows.Count > 0 && RuleGroups.All(g => !g.IsVisible);

    private async Task<string?> SetRuleAsync(string id, string value)
    {
        _rows.TryGetValue(id, out GameRuleRowViewModel? row);
        bool isBool = row?.IsBool ?? value is "true" or "false";
        NbtNode node = isBool ? NbtValues.Byte(value == "true") : NbtValues.Int((long)P(value));
        string? err = await SetAsync(Root, "gamerules." + id, node);
        if (err is null && row is not null)
        {
            row.MarkApplied(value);
            if (row.Toggle is { } t && t.Value != (value == "true")) t.UpdateFromServer(value == "true", DateTime.MaxValue);
            if (id == "advance_time") DaylightCycle.UpdateFromServer(value == "true", DateTime.MaxValue);
            if (id == "advance_weather") WeatherCycle.UpdateFromServer(value == "true", DateTime.MaxValue);
            UpdateRuleCounts();
            Say($"{row.Name}: {row.CurrentText.ToLowerInvariant()}", NotifyKind.Success);
        }
        return err;
    }

    private void BuildRules(NbtNode? rules)
    {
        var live = (rules?.Children ?? []).Select(kv => (kv.Key, kv.Value.Type)).ToList();
        string key = string.Join(",", live.Select(l => l.Key)) + "|" + _registryRules.Count;
        if (key == _ruleIdsKey) return;
        _ruleIdsKey = key;
        _rows.Clear();
        RuleGroups.Clear();
        foreach (var info in GameRuleCatalog.Merge(_registryRules, live))
        {
            var row = new GameRuleRowViewModel(info, (i, v) => SetRuleAsync(i.Id, v));
            _rows[info.Id] = row;
            GameRuleGroupViewModel? group = RuleGroups.FirstOrDefault(g => g.Name == info.Category);
            if (group is null) RuleGroups.Add(group = new GameRuleGroupViewModel(info.Category));
            group.Rows.Add(row);
        }
        FilterRules();
    }

    private void FilterRules()
    {
        foreach (var g in RuleGroups)
        {
            bool any = false;
            foreach (var r in g.Rows)
            {
                r.IsVisible = GameRuleCatalog.Matches(r.Info, RuleSearch) && (!OnlyChanged || r.IsChanged);
                r.MatchedOldName = r.IsVisible ? GameRuleCatalog.MatchedOldName(r.Info, RuleSearch) : null;
                any |= r.IsVisible;
            }
            g.IsVisible = any;
        }
        Raise(nameof(NoRulesMatch));
    }

    private void UpdateRuleCounts()
    {
        foreach (var g in RuleGroups) g.ChangedCount = g.Rows.Count(r => r.IsChanged);
        Raise(nameof(ChangedCount));
        Raise(nameof(RulesSummary));
        if (OnlyChanged) FilterRules();
    }

    /// <summary>Puts every changed rule back to its default.</summary>
    public async Task ResetAllRulesAsync()
    {
        int n = 0;
        foreach (var r in _rows.Values.Where(r => r.IsChanged).ToList()) { await r.ResetAsync(); n++; }
        Say(n == 0 ? "Every rule is already at its default" : $"Reset {n} rule(s) to default", NotifyKind.Success);
    }

    // ===== border and spawn =====
    public LiveField BorderSize { get; }
    public LiveField BorderCenterX { get; }
    public LiveField BorderCenterZ { get; }
    public LiveField BorderDamage { get; }
    public LiveField BorderSafeZone { get; }
    public LiveField BorderWarningBlocks { get; }
    public LiveField BorderWarningTime { get; }
    public IReadOnlyList<BorderPreset> BorderPresets => WorldBorderCatalog.Presets;

    public LiveField SpawnX { get; }
    public LiveField SpawnY { get; }
    public LiveField SpawnZ { get; }
    public LiveField SpawnAngle { get; }

    public string SpawnCommand => GameCommands.SetWorldSpawn((long)P(SpawnX.ServerText ?? "0"), (long)P(SpawnY.ServerText ?? "0"),
        (long)P(SpawnZ.ServerText ?? "0"), P(SpawnAngle.ServerText ?? "0"), NbtValues.Num(_snapshot, "spawn.pitch") ?? 0);

    /// <summary>Both border commands, one per line: size, then centre.</summary>
    public string BorderCommand => GameCommands.BorderSize(P(BorderSize.ServerText ?? "0")) + "\n" +
                                   GameCommands.BorderCenter(P(BorderCenterX.ServerText ?? "0"), P(BorderCenterZ.ServerText ?? "0"));

    public Task<bool> SetBorderPresetAsync(BorderPreset p) =>
        BorderSize.SetAndApplyAsync(p.Size.ToString("R", CultureInfo.InvariantCulture));

    private async Task<(double X, double Y, double Z, string Dim)?> PlayerPosAsync()
    {
        if (SelectedPlayer is null) { Say("Pick a player first", NotifyKind.Warning); return null; }
        var (snapPos, err) = await GetAsync($"player:{SelectedPlayer}", "Pos");
        var (dim, _) = await GetAsync($"player:{SelectedPlayer}", "Dimension");
        if (snapPos?.Items is not { Count: 3 } xyz) { Say(err ?? $"Could not read {SelectedPlayer}'s position", NotifyKind.Error); return null; }
        return (NbtValues.Num(xyz[0]) ?? 0, NbtValues.Num(xyz[1]) ?? 0, NbtValues.Num(xyz[2]) ?? 0, dim?.Scalar ?? "minecraft:overworld");
    }

    public async Task<bool> SpawnAtPlayerAsync()
    {
        if (await PlayerPosAsync() is not { } p) return false;
        if (p.Dim != "minecraft:overworld")
        {
            Say($"{SelectedPlayer} is in {DimensionName(p.Dim)}. The world spawn must be in the Overworld.", NotifyKind.Warning);
            return false;
        }
        long x = (long)Math.Floor(p.X), y = (long)Math.Floor(p.Y), z = (long)Math.Floor(p.Z);
        string? err = await SetManyAsync(Root, [("spawn.x", NbtValues.Int(x)), ("spawn.y", NbtValues.Int(y)), ("spawn.z", NbtValues.Int(z))]);
        if (err is not null) { SpawnX.ShowError(err); Say(err, NotifyKind.Error); return false; }
        foreach (var (f, v) in new[] { (SpawnX, x), (SpawnY, y), (SpawnZ, z) }) { f.AcceptCurrent(v.ToString(CultureInfo.InvariantCulture)); f.NotifyApplied(); }
        Say($"World spawn moved to {SelectedPlayer}: {x}, {y}, {z}", NotifyKind.Success);
        return true;
    }

    public async Task<bool> CenterBorderOnPlayerAsync()
    {
        if (await PlayerPosAsync() is not { } p) return false;
        if (p.Dim != SelectedDimension)
        {
            Say($"{SelectedPlayer} is in {DimensionName(p.Dim)}, not {DimensionText}.", NotifyKind.Warning);
            return false;
        }
        double x = Math.Floor(p.X) + 0.5, z = Math.Floor(p.Z) + 0.5;
        string? err = await SetManyAsync(Root, [("worldborder.centerX", NbtValues.Double(x)), ("worldborder.centerZ", NbtValues.Double(z))]);
        if (err is not null) { BorderCenterX.ShowError(err); Say(err, NotifyKind.Error); return false; }
        BorderCenterX.AcceptCurrent(NumberInput.Format(x, 2)); BorderCenterX.NotifyApplied();
        BorderCenterZ.AcceptCurrent(NumberInput.Format(z, 2)); BorderCenterZ.NotifyApplied();
        Say($"Border centred on {SelectedPlayer}", NotifyKind.Success);
        return true;
    }

    // ===== reading =====
    private void ClearData()
    {
        _snapshot = null;
        HasData = false;
        foreach (var f in AllFields) f.Reset();
        Weather.UpdateFromServer(null, DateTime.MaxValue);
        Difficulty.UpdateFromServer(null, DateTime.MaxValue);
    }

    public override async Task RefreshListsAsync()
    {
        try
        {
            ServerMessage r = await Session.RequestAsync("roots");
            if (!r.Ok || r.RawValue is null) return;
            using var doc = JsonDocument.Parse(r.RawValue);
            var roots = new List<string>();
            if (doc.RootElement.TryGetProperty("players", out var pl)) roots.AddRange(pl.EnumerateArray().Select(p => "player:" + p.GetString()));
            if (doc.RootElement.TryGetProperty("worlds", out var wl)) roots.AddRange(wl.EnumerateArray().Select(w => "world:" + w.GetString()));
            SetRoots(roots);
        }
        catch { /* next poll */ }
        if (!_registryLoaded) await LoadRegistryAsync();
    }

    /// <summary>Asks for the registry once per connection; newer agents include game rule names there.</summary>
    public async Task LoadRegistryAsync()
    {
        _registryLoaded = true;
        try
        {
            ServerMessage r = await Session.RequestAsync("registry");
            if (r.Ok) ApplyRegistry(r.RawValue);
        }
        catch { /* the built-in catalog covers it */ }
    }

    public void ApplyRegistry(string? rawJson)
    {
        _registryRules = GameRuleCatalog.ParseRegistry(rawJson);
        Raise(nameof(HasRegistryRules));
        if (_snapshot is not null) { _ruleIdsKey = null; BuildRules(NbtValues.At(_snapshot, "gamerules")); ApplyRules(_snapshot, DateTime.UtcNow); }
    }

    protected override void OnConnectionLost() => _registryLoaded = false;

    public override async Task RefreshAsync()
    {
        if (SelectedDimension is null || !IsConnected) return;
        DateTime started = DateTime.UtcNow;
        string root = Root;
        try
        {
            ServerMessage r = await Session.RequestAsync("get", root, "");
            if (root != Root || !r.Ok || r.Value is null) return;
            ApplySnapshot(r.Value, started);
        }
        catch { /* next poll */ }
    }

    /// <summary>Picks the clock that drives this dimension's time when the agent has no day-time path.</summary>
    public static string? ClockFor(string? dimension, IEnumerable<string> clocks)
    {
        var list = clocks.ToList();
        return list.FirstOrDefault(c => c == dimension) ?? list.FirstOrDefault(c => c == "minecraft:overworld") ?? list.FirstOrDefault();
    }

    public void ApplySnapshot(NbtNode snap, DateTime started)
    {
        _snapshot = snap;

        // ---- time ----
        _hasDayTime = NbtValues.At(snap, "time.dayTime") is not null;
        var clocks = (NbtValues.At(snap, "time.clocks")?.Children ?? []).Select(kv => kv.Key).ToList();
        _clockId = NbtValues.Str(snap, "time.clock") is { } named && clocks.Contains(named) ? named : ClockFor(SelectedDimension, clocks);
        long? clockTotal = _clockId is null ? null : NbtValues.Long(snap, $"time.clocks.{_clockId}.totalTicks");
        long? dayTimeRaw = NbtValues.Long(snap, "time.dayTime");
        long rawForDay = dayTimeRaw ?? clockTotal ?? 0;
        if (started >= DayTimeField.LastWriteUtc) DayTime = TimeOfDay.DayTimeOf(rawForDay);
        DayNumber = NbtValues.Long(snap, "time.day") ?? TimeOfDay.DayNumberOf(clockTotal ?? rawForDay);
        MoonDay = NbtValues.Long(snap, "time.clocks.minecraft:overworld.totalTicks") is long ow ? TimeOfDay.DayNumberOf(ow) : DayNumber;
        GameTime = NbtValues.Long(snap, "time.gameTime") ?? 0;
        DayTimeField.UpdateFromServer(DayTime.ToString(CultureInfo.InvariantCulture), started);
        Raise(nameof(TimeSourceNote));
        Raise(nameof(HasDayTimePath));
        Raise(nameof(TimeDimensionNote));

        // ---- weather ----
        _hasWeatherState = NbtValues.At(snap, "weather.state") is not null;
        _hasWeatherDuration = NbtValues.At(snap, "weather.duration") is not null;
        bool raining = NbtValues.Bool(snap, "weather.raining") ?? false, thundering = NbtValues.Bool(snap, "weather.thundering") ?? false;
        WeatherInfo current = WeatherCatalog.Find(NbtValues.Str(snap, "weather.state")) ?? WeatherCatalog.Info(WeatherCatalog.Current(raining, thundering));
        Weather.UpdateFromServer(current, started);
        int clearTime = NbtValues.Int(snap, "weather.clearWeatherTime") ?? 0;
        WeatherRemaining = NbtValues.Int(snap, "weather.duration")
                           ?? WeatherCatalog.Remaining(current.Kind, clearTime, NbtValues.Int(snap, "weather.rainTime") ?? 0, NbtValues.Int(snap, "weather.thunderTime") ?? 0);
        WeatherSummary = WeatherCatalog.Summary(current.Kind, WeatherRemaining, clearTime > 0,
            NbtValues.Bool(snap, "gamerules.advance_weather") ?? true);

        // ---- difficulty ----
        Difficulty.UpdateFromServer(DifficultyCatalog.Find(NbtValues.Str(snap, "difficulty")), started);
        DifficultyLocked = NbtValues.Bool(snap, "difficultyLocked") ?? false;

        // ---- rules ----
        BuildRules(NbtValues.At(snap, "gamerules"));
        ApplyRules(snap, started);

        // ---- border and spawn ----
        U(BorderSize, NbtValues.Num(snap, "worldborder.size"), 1, started);
        U(BorderCenterX, NbtValues.Num(snap, "worldborder.centerX"), 2, started);
        U(BorderCenterZ, NbtValues.Num(snap, "worldborder.centerZ"), 2, started);
        U(BorderDamage, NbtValues.Num(snap, "worldborder.damagePerBlock"), 3, started);
        U(BorderSafeZone, NbtValues.Num(snap, "worldborder.safeZone"), 2, started);
        U(BorderWarningBlocks, NbtValues.Num(snap, "worldborder.warningBlocks"), 0, started);
        U(BorderWarningTime, NbtValues.Num(snap, "worldborder.warningTime"), 0, started);
        U(SpawnX, NbtValues.Num(snap, "spawn.x"), 0, started);
        U(SpawnY, NbtValues.Num(snap, "spawn.y"), 0, started);
        U(SpawnZ, NbtValues.Num(snap, "spawn.z"), 0, started);
        U(SpawnAngle, NbtValues.Num(snap, "spawn.yaw"), 1, started);

        HasData = true;
        OnStateChanged();
    }

    private void ApplyRules(NbtNode snap, DateTime started)
    {
        foreach (var (id, row) in _rows) row.Update(NbtValues.At(snap, "gamerules." + id), started);
        DaylightCycle.UpdateFromServer(NbtValues.Bool(snap, "gamerules.advance_time"), started);
        WeatherCycle.UpdateFromServer(NbtValues.Bool(snap, "gamerules.advance_weather"), started);
        UpdateRuleCounts();
    }

    private static void U(LiveField f, double? v, int decimals, DateTime started) =>
        f.UpdateFromServer(v is { } d ? NumberInput.Format(d, decimals) : null, started);
}
