using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using LiveNBT.App.GameData;
using LiveNBT.App.Services;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>One active status effect row.</summary>
public sealed class EffectRowViewModel : ViewModelBase
{
    private int _duration, _amplifier;
    private double _fraction = 1;

    public EffectRowViewModel(EffectInfo info) => Info = info;

    public EffectInfo Info { get; }
    public string Name => Info.Name;
    public string Id => Info.Id;
    public bool IsHarmful => Info.Kind == EffectKind.Harmful;
    public bool IsBeneficial => Info.Kind == EffectKind.Beneficial;
    public string KindText => Info.Kind switch { EffectKind.Beneficial => "Good", EffectKind.Harmful => "Bad", _ => "Neutral" };

    public int Amplifier { get => _amplifier; set { if (Set(ref _amplifier, value)) { Raise(nameof(LevelText)); Raise(nameof(Command)); } } }
    public string LevelText => EffectCatalog.Level(Amplifier);

    public int Duration
    {
        get => _duration;
        set { if (Set(ref _duration, value)) { Raise(nameof(RemainingText)); Raise(nameof(IsInfinite)); Raise(nameof(Command)); } }
    }

    public bool IsInfinite => Duration < 0;
    public string RemainingText => EffectCatalog.FormatDuration(Duration);

    /// <summary>Share of the longest duration seen for this effect, for a draining bar.</summary>
    public double Fraction { get => _fraction; set => Set(ref _fraction, value); }

    public bool ShowParticles { get; set; }
    public bool Ambient { get; set; }
    public string Tooltip => $"{Info.Name} {LevelText}: {Info.Description}\n{Info.Id}";

    /// <summary>Who has the effect (for the copied command).</summary>
    public string? Player { get; set; }

    /// <summary>The /effect give command that recreates this effect as it is now.</summary>
    public string Command => GameCommands.EffectGive(Player, Id, Amplifier + 1, IsInfinite ? null : Math.Max(1, Duration / 20), ShowParticles);
}

/// <summary>
/// Friendly, live view of one online player: game mode by name, health, hunger, experience,
/// abilities, position and status effects. Reads <c>player:&lt;name&gt;</c> every poll and writes
/// single paths (the agent's fast paths where they exist).
/// </summary>
public sealed class PlayerSettingsViewModel : LivePageViewModel
{
    private readonly PlayerWorldPrefs? _prefs;
    private string? _selectedPlayer;
    private NbtNode? _snapshot;
    private bool _playerGone;
    private string? _dimension;
    private double _health, _maxHealth = 20, _food, _saturation, _xpProgress, _air = 300, _fire = -20;
    private int _xpLevel, _maxHealthIndex = -1;
    private string? _gameModeNote, _effectsNote, _addEffectError;
    private string _addEffectText = "", _addEffectLevel = "1", _addEffectSeconds = "60";
    private bool _addEffectInfinite, _addEffectParticles = true;
    private readonly Dictionary<string, int> _longestSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string?>? _worldKeyFallback;
    private GameModeInfo? _previousMode;
    private (string Dimension, int X, int Y, int Z)? _lastDeath;
    private string? _worldName, _teleportTarget, _newSpotName;
    private bool _infoAsked;

    public const int MaxAir = 300;

    public PlayerSettingsViewModel(IServerSession session, PlayerWorldPrefs? prefs = null, Func<string?>? worldKeyFallback = null) : base(session)
    {
        _prefs = prefs;
        _worldKeyFallback = worldKeyFallback;

        GameMode = new LiveChoice<GameModeInfo>(GameModeCatalog.All, SetGameModeAsync);
        GameMode.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(GameMode.Selected)) RaiseHeader(); };

        // the game clamps health to the max health attribute, so validate against the live maximum
        HealthField = new LiveField("Health", text =>
                NumberInput.TryDecimal(text, 0, MaxHealth, out double hv, out string he)
                    ? FieldParse.Good(NumberInput.Format(hv, 2))
                    : FieldParse.Bad(he.StartsWith("Must be at most") ? he + " (the max health)" : he),
            v => SetAsync(Root, "Health", NbtValues.Float(Parse(v))), "half-hearts",
            "Current health. 20 is ten full hearts. Setting 0 kills the player.", HeartsHint)
        { Number = new NumberSpec(0, 1024, 1, 2) };
        MaxHealthField = new LiveField("Max health", FieldParse.Decimal(1, 1024, 2),
            v => SetMaxHealthAsync(Parse(v)), "half-hearts",
            "Base maximum health (the max_health attribute). 20 is the normal ten hearts.", HeartsHint)
        { Number = new NumberSpec(1, 1024, 2, 2) };
        FoodField = Num("Hunger", 0, 20, "foodLevel", NbtType.Int, "of 20",
            "The hunger bar. 20 is full, 6 or less stops sprinting.", v => $"{Parse(v) / 2:0.#} drumsticks", whole: true);
        SaturationField = Num("Saturation", 0, 20, "foodSaturationLevel", NbtType.Float, "points",
            "Hidden food buffer used up before the hunger bar drops. Never above the hunger value in normal play.");
        XpLevelField = Num("Level", 0, 21863, "XpLevel", NbtType.Int, "levels",
            "Experience level shown above the hotbar.", whole: true);
        XpProgressField = new LiveField("Progress", FieldParse.Decimal(0, 99.9, 1),
            v => SetAsync(Root, "XpP", NbtValues.Float(Parse(v) / 100)), "%",
            "How far the green bar is toward the next level.")
        { Number = new NumberSpec(0, 99.9, 1, 1) };
        XpTotalField = Num("Total points", 0, int.MaxValue, "XpTotal", NbtType.Int, "points",
            "All experience points collected. Mostly used for the score shown on death.", whole: true, step: 10);
        AirField = Num("Air", -20, MaxAir, "Air", NbtType.Short, "ticks",
            "Breath left under water. 300 is full (15 seconds).", TicksHint, whole: true, step: 20);
        FireField = Num("Fire", short.MinValue, short.MaxValue, "Fire", NbtType.Short, "ticks",
            "How long the player keeps burning. 0 or less means not on fire.", v => Parse(v) > 0 ? $"burns for {TimeOfDay.Duration((long)Parse(v))}" : "not burning", whole: true, step: 20);
        FlySpeedField = Num("Fly speed", 0, 1, "abilities.flySpeed", NbtType.Float, "",
            "Creative flight speed. Default 0.05.", v => SpeedHint(v, 0.05), step: 0.01);
        WalkSpeedField = Num("Walk speed", 0, 1, "abilities.walkSpeed", NbtType.Float, "",
            "Base walking speed. Default 0.1. Higher also changes the field of view.", v => SpeedHint(v, 0.1), step: 0.01);

        PosX = Pos("X", 0); PosY = Pos("Y", 1); PosZ = Pos("Z", 2);
        Yaw = new LiveField("Facing", FieldParse.Decimal(-1_000_000, 1_000_000, 1), _ => SendRotationAsync(), "deg",
            "Horizontal look direction. 0 faces south, 90 west, 180 north, -90 east.", CompassHint)
        { Number = new NumberSpec(-180, 180, 15, 1) };
        Pitch = new LiveField("Look up/down", FieldParse.Decimal(-90, 90, 1), _ => SendRotationAsync(), "deg",
            "Vertical look angle. -90 is straight up, 90 straight down.")
        { Number = new NumberSpec(-90, 90, 5, 1) };

        MayFly = Ability("mayfly", "Allow flying", "Lets the player fly by double-tapping jump, like Creative.");
        Flying = Ability("flying", "Flying now", "Whether the player is in the air flying right now.");
        Invulnerable = Ability("invulnerable", "Invulnerable", "Cannot take damage, except from the void and /kill.");
        InstaBuild = Ability("instabuild", "Instant build", "Break blocks instantly and place without using items up, like Creative.");
        MayBuild = Ability("mayBuild", "Can build", "Can place and break blocks. Off is what Adventure mode does.");
        foreach (var f in new[] { PosX, PosY, PosZ, Yaw, Pitch, AirField, FireField }) f.QuietUpdates = true;
        OnStateChanged();
    }

    // ===== player selection =====
    public ObservableCollection<string> Players { get; } = [];

    public string? SelectedPlayer
    {
        get => _selectedPlayer;
        set
        {
            if (!Set(ref _selectedPlayer, value)) return;
            ClearData();
            if (value is not null && _prefs is not null) { _prefs.LastPlayer = value; _prefs.Save(); }
            Raise(nameof(Root));
            UpdateTeleportTargets();
            RaiseHeader();
            RaiseAddEffect();
            OnStateChanged();
        }
    }

    public string Root => $"player:{SelectedPlayer}";
    public bool HasPlayers => Players.Count > 0;

    /// <summary>Feeds the list of roots (from the shell or a roots reply); keeps the selection when possible.</summary>
    public void SetRoots(IEnumerable<string> roots)
    {
        var names = roots.Where(r => r.StartsWith("player:")).Select(r => r[7..]).ToList();
        if (!names.SequenceEqual(Players))
        {
            Players.Clear();
            foreach (string n in names) Players.Add(n);
            Raise(nameof(HasPlayers));
        }
        if (SelectedPlayer is null || !names.Contains(SelectedPlayer))
        {
            string? pick = names.FirstOrDefault(n => n == _prefs?.LastPlayer) ?? names.FirstOrDefault();
            if (pick is not null) SelectedPlayer = pick;
            else if (SelectedPlayer is not null && HasData) _playerGone = true;   // keep the last values, greyed out
            else SelectedPlayer = null;
        }
        UpdateTeleportTargets();
        OnStateChanged();
    }

    public override string? Notice =>
        !IsConnected ? DisconnectedNotice
        : Players.Count == 0 ? "No player is online"
        : _playerGone ? $"{SelectedPlayer} left the game"
        : null;

    public override string? NoticeDetail =>
        !IsConnected ? DisconnectedDetail("player's settings")
        : Players.Count == 0 ? "Join the world, or wait for someone to join the server. The list refreshes by itself."
        : _playerGone ? "Pick another player above."
        : null;

    protected override bool HasTarget => SelectedPlayer is not null && Players.Count > 0 && !_playerGone;

    protected override void OnStateChanged()
    {
        base.OnStateChanged();
        bool on = CanEdit && !_playerGone;
        foreach (var f in AllFields) f.IsEnabled = on;
        foreach (var t in AllToggles) t.IsEnabled = on;
        GameMode.IsEnabled = on;
        MaxHealthField.IsEnabled = on && _maxHealthIndex >= 0;
        Raise(nameof(CanAct));
    }

    public bool CanAct => CanEdit && !_playerGone;

    // ===== header read-outs =====
    public string DisplayName => SelectedPlayer ?? "No player";
    public string Initial => string.IsNullOrEmpty(SelectedPlayer) ? "?" : SelectedPlayer[..1].ToUpperInvariant();
    public string? DimensionId => _dimension;
    public string DimensionText => DimensionName(_dimension);
    public GameModeInfo? CurrentMode => GameMode.Selected;
    public string GameModeText => GameMode.Selected?.Name ?? "Unknown mode";
    public string GameModeGlyph => GameMode.Selected?.Glyph ?? "\uE77B";

    public double Health { get => _health; private set => Set(ref _health, value); }
    public double MaxHealth { get => _maxHealth; private set => Set(ref _maxHealth, value); }
    public double Food { get => _food; private set => Set(ref _food, value); }
    public double Saturation { get => _saturation; private set => Set(ref _saturation, value); }
    public int XpLevel { get => _xpLevel; private set => Set(ref _xpLevel, value); }
    public double XpProgress { get => _xpProgress; private set => Set(ref _xpProgress, value); }
    public double Air { get => _air; private set => Set(ref _air, value); }
    public double Fire { get => _fire; private set => Set(ref _fire, value); }

    public string HealthText => $"{NumberInput.Format(Health, 1)} / {NumberInput.Format(MaxHealth, 1)}";
    public string FoodText => $"{NumberInput.Format(Food, 0)} / 20";
    public string XpText => $"Level {XpLevel}, {XpProgress * 100:0}% to next";
    public bool IsBurning => Fire > 0;
    public bool IsLowAir => Air < MaxAir;
    public string AirText => Air >= MaxAir ? "Full breath" : $"Air {NumberInput.Format(Math.Max(0, Air) / 20, 1)} s left";
    public string FireText => Fire > 0 ? $"On fire for {TimeOfDay.Duration((long)Fire)}" : "Not burning";
    public string PositionText => PosX.ServerText is null ? "" :
        $"{Short(PosX.ServerText)}, {Short(PosY.ServerText)}, {Short(PosZ.ServerText)}";

    private static string Short(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
        ? NumberInput.Format(d, 1) : "?";

    private void RaiseHeader()
    {
        foreach (string p in new[] { nameof(DisplayName), nameof(Initial), nameof(DimensionId), nameof(DimensionText),
                     nameof(CurrentMode), nameof(GameModeText), nameof(GameModeGlyph), nameof(HealthText), nameof(FoodText),
                     nameof(XpText), nameof(IsBurning), nameof(IsLowAir), nameof(AirText), nameof(FireText), nameof(PositionText),
                     nameof(CanTeleportToSpawn), nameof(TeleportToSpawnTip), nameof(PreviousMode), nameof(HasPreviousMode),
                     nameof(PreviousModeText), nameof(PreviousModeName), nameof(GameModeCommand), nameof(XpCommand), nameof(HasLastDeath), nameof(LastDeathText),
                     nameof(HasTeleportTargets), nameof(TpCommand) })
            Raise(p);
    }

    // ===== editable values =====
    public LiveChoice<GameModeInfo> GameMode { get; }
    public LiveField HealthField { get; }
    public LiveField MaxHealthField { get; }
    public LiveField FoodField { get; }
    public LiveField SaturationField { get; }
    public LiveField XpLevelField { get; }
    public LiveField XpProgressField { get; }
    public LiveField XpTotalField { get; }
    public LiveField AirField { get; }
    public LiveField FireField { get; }
    public LiveField FlySpeedField { get; }
    public LiveField WalkSpeedField { get; }
    public LiveField PosX { get; }
    public LiveField PosY { get; }
    public LiveField PosZ { get; }
    public LiveField Yaw { get; }
    public LiveField Pitch { get; }
    public LiveToggle MayFly { get; }
    public LiveToggle Flying { get; }
    public LiveToggle Invulnerable { get; }
    public LiveToggle InstaBuild { get; }
    public LiveToggle MayBuild { get; }

    /// <summary>Shown under the game-mode picker when the agent needed help to apply a mode.</summary>
    public string? GameModeNote { get => _gameModeNote; private set { if (Set(ref _gameModeNote, value)) Raise(nameof(HasGameModeNote)); } }
    public bool HasGameModeNote => _gameModeNote is not null;

    private IEnumerable<LiveField> AllFields =>
        [HealthField, MaxHealthField, FoodField, SaturationField, XpLevelField, XpProgressField, XpTotalField,
         AirField, FireField, FlySpeedField, WalkSpeedField, PosX, PosY, PosZ, Yaw, Pitch];

    private IEnumerable<LiveToggle> AllToggles => [MayFly, Flying, Invulnerable, InstaBuild, MayBuild];

    // ===== effects =====
    public ObservableCollection<EffectRowViewModel> Effects { get; } = [];
    public bool HasEffects => Effects.Count > 0;
    public IReadOnlyList<string> EffectNames { get; } = EffectCatalog.All.Select(e => e.Name).OrderBy(n => n).ToList();
    public string? EffectsNote { get => _effectsNote; private set { if (Set(ref _effectsNote, value)) Raise(nameof(HasEffectsNote)); } }
    public bool HasEffectsNote => _effectsNote is not null;

    public string AddEffectText { get => _addEffectText; set { if (Set(ref _addEffectText, value)) { AddEffectError = null; RaiseAddEffect(); } } }
    public string AddEffectLevel { get => _addEffectLevel; set { if (Set(ref _addEffectLevel, value)) { AddEffectError = null; RaiseAddEffect(); } } }
    public string AddEffectSeconds { get => _addEffectSeconds; set { if (Set(ref _addEffectSeconds, value)) { AddEffectError = null; RaiseAddEffect(); } } }
    public bool AddEffectInfinite { get => _addEffectInfinite; set { if (Set(ref _addEffectInfinite, value)) RaiseAddEffect(); } }
    public bool AddEffectParticles { get => _addEffectParticles; set { if (Set(ref _addEffectParticles, value)) RaiseAddEffect(); } }
    public string? AddEffectError { get => _addEffectError; private set { if (Set(ref _addEffectError, value)) Raise(nameof(HasAddEffectError)); } }
    public bool HasAddEffectError => _addEffectError is not null;

    /// <summary>"Speed II" under the level box, so the visible level and the stored amplifier never get mixed up.</summary>
    public string AddEffectLevelHint =>
        NumberInput.TryWhole(AddEffectLevel, 1, 256, out long lv, out _)
            ? $"{EffectCatalog.Find(AddEffectText)?.Name ?? "Level"} {EffectCatalog.Level((int)lv - 1)}"
            : "1 is level I";

    /// <summary>The /effect give command for what the add form holds (null until it is valid).</summary>
    public string? AddEffectCommand =>
        EffectCatalog.Find(AddEffectText) is { } info && NumberInput.TryWhole(AddEffectLevel, 1, 256, out long lv, out _)
        && (AddEffectInfinite || NumberInput.TryWhole(AddEffectSeconds, 1, 1_000_000, out _, out _))
            ? GameCommands.EffectGive(SelectedPlayer, info.Id, (int)lv,
                AddEffectInfinite ? null : long.Parse(AddEffectSeconds.Trim().Replace(",", "").Replace("_", ""), CultureInfo.InvariantCulture),
                AddEffectParticles)
            : null;

    private void RaiseAddEffect()
    {
        Raise(nameof(AddEffectLevelHint));
        Raise(nameof(AddEffectCommand));
    }

    // ===== previous game mode =====
    /// <summary>The mode before the last change (<c>previousPlayerGameType</c>), or null when there was none.</summary>
    public GameModeInfo? PreviousMode => _previousMode is { } p && p != GameMode.Selected ? p : null;
    public bool HasPreviousMode => PreviousMode is not null;
    public string PreviousModeText => PreviousMode is { } p ? $"was {p.Name}" : "";
    public string PreviousModeName => PreviousMode?.Name ?? "";

    /// <summary>One click back to the previous game mode.</summary>
    public async Task<bool> SwitchBackAsync()
    {
        if (PreviousMode is not { } p || !CanAct) return false;
        await GameMode.SelectAsync(p);
        return GameMode.Selected == p && !GameMode.HasError;
    }

    // ===== copy as command =====
    public string GameModeCommand => GameCommands.GameMode(SelectedPlayer, GameMode.Selected ?? GameModeCatalog.Survival);
    public string XpCommand => GameCommands.XpLevels(SelectedPlayer, XpLevel);

    /// <summary>A /tp command for the current position, for chat or command blocks.</summary>
    public string TpCommand =>
        $"/tp {SelectedPlayer} {PosX.ServerText ?? "~"} {PosY.ServerText ?? "~"} {PosZ.ServerText ?? "~"} {Yaw.ServerText ?? "~"} {Pitch.ServerText ?? "~"}";

    // ===== teleport panel =====
    /// <summary>Other online players to teleport to.</summary>
    public ObservableCollection<string> TeleportTargets { get; } = [];
    public bool HasTeleportTargets => TeleportTargets.Count > 0;
    public string? TeleportTarget { get => _teleportTarget; set => Set(ref _teleportTarget, value); }

    public bool HasLastDeath => _lastDeath is not null;
    public string LastDeathText => _lastDeath is { } d ? $"{d.X}, {d.Y}, {d.Z} in {DimensionName(d.Dimension)}" : "No death recorded";

    /// <summary>The world the saved spots belong to: the agent's world name when it reports one, else the connection.</summary>
    public string WorldKey => _worldName ?? (_worldKeyFallback?.Invoke() is { Length: > 0 } f ? f : "this world");

    public ObservableCollection<SavedSpot> Spots { get; } = [];
    public bool HasSpots => Spots.Count > 0;
    public string? NewSpotName { get => _newSpotName; set => Set(ref _newSpotName, value); }

    private void UpdateTeleportTargets()
    {
        var others = Players.Where(p => p != SelectedPlayer).ToList();
        if (!others.SequenceEqual(TeleportTargets))
        {
            TeleportTargets.Clear();
            foreach (string p in others) TeleportTargets.Add(p);
        }
        if (TeleportTarget is null || !others.Contains(TeleportTarget)) TeleportTarget = others.FirstOrDefault();
        Raise(nameof(HasTeleportTargets));
    }

    private void LoadSpots()
    {
        Spots.Clear();
        foreach (var s in _prefs?.Spots.Where(s => s.World == WorldKey) ?? []) Spots.Add(s);
        Raise(nameof(HasSpots));
    }

    /// <summary>Saves where the player stands now under a name. Only the app's own settings file is written.</summary>
    public bool SaveSpot()
    {
        if (_prefs is null || PosX.ServerText is null || _dimension is null) return false;
        string name = string.IsNullOrWhiteSpace(NewSpotName) ? $"Spot {Spots.Count + 1}" : NewSpotName.Trim();
        var spot = new SavedSpot(WorldKey, name, _dimension, Parse(PosX.ServerText), Parse(PosY.ServerText ?? "0"),
            Parse(PosZ.ServerText ?? "0"), Parse(Yaw.ServerText ?? "0"), Parse(Pitch.ServerText ?? "0"));
        _prefs.Spots.RemoveAll(s => s.World == spot.World && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        _prefs.Spots.Add(spot);
        _prefs.Save();
        NewSpotName = null;
        LoadSpots();
        Say($"Saved \"{name}\" ({DimensionName(spot.Dimension)} {NumberInput.Format(spot.X, 1)}, {NumberInput.Format(spot.Y, 1)}, {NumberInput.Format(spot.Z, 1)})", NotifyKind.Success);
        return true;
    }

    public void DeleteSpot(SavedSpot spot)
    {
        if (_prefs is null) return;
        _prefs.Spots.Remove(spot);
        _prefs.Save();
        LoadSpots();
        Say($"Removed \"{spot.Name}\"");
    }

    /// <summary>The command that takes the player to a spot, from any dimension.</summary>
    public string SpotCommand(SavedSpot s) => s.Dimension == _dimension
        ? GameCommands.Teleport(SelectedPlayer, s.X, s.Y, s.Z, s.Yaw, s.Pitch)
        : GameCommands.TeleportIn(s.Dimension, SelectedPlayer, s.X, s.Y, s.Z);

    public Task<bool> GoToSpotAsync(SavedSpot s) => TeleportToAsync(s.Dimension, s.X, s.Y, s.Z, $"\"{s.Name}\"", s.Yaw, s.Pitch);

    public Task<bool> GoToLastDeathAsync() => _lastDeath is { } d
        ? TeleportToAsync(d.Dimension, d.X + 0.5, d.Y, d.Z + 0.5, "the last death point")
        : Task.FromResult(false);

    /// <summary>Teleports to another online player (same dimension only: the agent cannot move between dimensions).</summary>
    public async Task<bool> GoToPlayerAsync()
    {
        if (TeleportTarget is not { } other) { Say("Pick a player to go to", NotifyKind.Warning); return false; }
        var (pos, err) = await GetAsync($"player:{other}", "Pos");
        var (dim, _) = await GetAsync($"player:{other}", "Dimension");
        if (pos?.Items is not { Count: 3 } xyz) { Say(err ?? $"Could not read where {other} is", NotifyKind.Error); return false; }
        return await TeleportToAsync(dim?.Scalar ?? _dimension ?? "minecraft:overworld",
            NbtValues.Num(xyz[0]) ?? 0, NbtValues.Num(xyz[1]) ?? 0, NbtValues.Num(xyz[2]) ?? 0, other);
    }

    /// <summary>Last refused cross-dimension teleport, so the page can offer the command instead.</summary>
    public string? CrossDimensionCommand
    {
        get => _crossDimensionCommand;
        private set { if (Set(ref _crossDimensionCommand, value)) Raise(nameof(HasCrossDimensionCommand)); }
    }

    public bool HasCrossDimensionCommand => _crossDimensionCommand is not null;
    private string? _crossDimensionCommand;

    private async Task<bool> TeleportToAsync(string dimension, double x, double y, double z, string what, double? yaw = null, double? pitch = null)
    {
        CrossDimensionCommand = null;
        if (!CanAct) return false;
        if (_dimension is not null && dimension != _dimension)
        {
            CrossDimensionCommand = GameCommands.TeleportIn(dimension, SelectedPlayer, x, y, z);
            Say($"{what[..1].ToUpperInvariant()}{what[1..]} is in {DimensionName(dimension)} and {SelectedPlayer} is in {DimensionName(_dimension)}. " +
                "LiveNBT cannot move players between dimensions; copy the command below and run it in game.", NotifyKind.Warning);
            return false;
        }
        PosX.Text = NumberInput.Format(x); PosY.Text = NumberInput.Format(y); PosZ.Text = NumberInput.Format(z);
        if (yaw is { } yw) { Yaw.Text = NumberInput.Format(yw, 1); Pitch.Text = NumberInput.Format(pitch ?? 0, 1); }
        if (await SendTeleportAsync() is { } e) { PosX.ShowError(e); Say(e, NotifyKind.Error); return false; }
        if (yaw is not null && await SendRotationAsync() is { } re) { Yaw.ShowError(re); }
        Say($"Teleported {SelectedPlayer} to {what}", NotifyKind.Success);
        return true;
    }

    /// <summary>Asks a newer agent for the world name once per connection (saved spots are kept per world).</summary>
    private async Task LoadWorldInfoAsync()
    {
        if (_infoAsked) return;
        _infoAsked = true;
        try
        {
            ServerMessage r = await Session.RequestAsync("info");
            if (r.Ok && r.RawValue is { } raw)
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("world", out var w)
                    && w.ValueKind == JsonValueKind.String && w.GetString() is { Length: > 0 } name)
                    _worldName = name;
            }
        }
        catch { /* older agents have no info op: spots are kept per connection instead */ }
        Raise(nameof(WorldKey));
        LoadSpots();
    }

    protected override void OnConnectionLost()
    {
        _infoAsked = false;
        _worldName = null;
    }

    // ===== field factories =====
    private LiveField Num(string label, double min, double max, string path, NbtType type, string unit, string tip,
        Func<string, string?>? hint = null, bool whole = false, double step = 1)
    {
        int decimals = whole ? 0 : type == NbtType.Float ? 3 : 2;
        return new(label, whole ? FieldParse.Whole((long)min, (long)max) : FieldParse.Decimal(min, max, decimals),
            v => SetAsync(Root, path, NbtValues.NumberLike(NbtValues.At(_snapshot, path), Parse(v), type)),
            unit, tip, hint)
        { Number = new NumberSpec(min, max, step, decimals) };
    }

    private LiveField Pos(string axis, int index) =>
        new(axis, FieldParse.Decimal(-30_000_000, 30_000_000, 3), _ => SendTeleportAsync(), "blocks",
            index == 1 ? "Height. Sea level is 63; the world goes from -64 to 320." : $"{axis} coordinate in blocks.")
        { Number = new NumberSpec(-30_000_000, 30_000_000, 1, 3) };

    private LiveToggle Ability(string key, string label, string desc) =>
        new(label, desc, v => SetAsync(Root, "abilities." + key, NbtValues.Byte(v)));

    private static double Parse(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;

    private static string? HeartsHint(string v) => v.Length == 0 ? null : $"{Parse(v) / 2:0.##} hearts";
    private static string? TicksHint(string v) => v.Length == 0 ? null : TimeOfDay.Duration(Math.Max(0, (long)Parse(v)));

    private static string? SpeedHint(string v, double def)
    {
        if (v.Length == 0) return null;
        double d = Parse(v);
        return Math.Abs(d - def) < 1e-6 ? "default" : $"{d / def:0.##}x default";
    }

    private static string? CompassHint(string v)
    {
        if (v.Length == 0) return null;
        double yaw = ((Parse(v) % 360) + 360) % 360;
        string[] dirs = ["south", "south-west", "west", "north-west", "north", "north-east", "east", "south-east"];
        return "facing " + dirs[(int)Math.Round(yaw / 45) % 8];
    }

    // ===== reading =====
    private void ClearData()
    {
        _snapshot = null;
        _playerGone = false;
        _dimension = null;
        _maxHealthIndex = -1;
        HasData = false;
        GameModeNote = null;
        EffectsNote = null;
        _previousMode = null;
        _lastDeath = null;
        CrossDimensionCommand = null;
        foreach (var f in AllFields) f.Reset();
        foreach (var t in AllToggles) t.Reset();
        GameMode.UpdateFromServer(null, DateTime.MaxValue);
        Effects.Clear();
        _longestSeen.Clear();
        Raise(nameof(HasEffects));
    }

    public override async Task RefreshListsAsync()
    {
        try
        {
            ServerMessage r = await Session.RequestAsync("roots");
            if (!r.Ok || r.RawValue is null) return;
            using var doc = JsonDocument.Parse(r.RawValue);
            var roots = new List<string>();
            if (doc.RootElement.TryGetProperty("players", out var pl))
                roots.AddRange(pl.EnumerateArray().Select(p => "player:" + p.GetString()));
            SetRoots(roots);
        }
        catch { /* the next poll retries */ }
        await LoadWorldInfoAsync();
    }

    public override async Task RefreshAsync()
    {
        if (SelectedPlayer is null || !IsConnected) return;
        DateTime started = DateTime.UtcNow;
        string root = Root;
        try
        {
            ServerMessage r = await Session.RequestAsync("get", root, "");
            if (root != Root) return;   // the user picked someone else meanwhile
            if (!r.Ok || r.Value is null)
            {
                if (HasData && ((r.Error ?? "").Contains("not online", StringComparison.OrdinalIgnoreCase)
                                || ErrorCode(r) is "player_offline" or "no_such_root"))
                {
                    _playerGone = true;
                    OnStateChanged();
                }
                return;
            }
            ApplySnapshot(r.Value, started);
        }
        catch { /* transient; next poll */ }
    }

    /// <summary>Maps a player snapshot onto every field. Public so tests can drive it without a server.</summary>
    public void ApplySnapshot(NbtNode snap, DateTime pollStartedUtc)
    {
        _snapshot = snap;
        _playerGone = false;
        _dimension = NbtValues.Str(snap, "Dimension") ?? _dimension;

        GameMode.UpdateFromServer(GameModeCatalog.ById(NbtValues.Long(snap, "playerGameType")), pollStartedUtc);
        _previousMode = GameModeCatalog.ById(NbtValues.Long(snap, "previousPlayerGameType"));
        _lastDeath = NbtValues.At(snap, "LastDeathLocation") is { } death && NbtValues.Str(death, "dimension") is { } deathDim
                     && NbtValues.At(death, "pos")?.Items is { Count: 3 } dp
            ? (deathDim, NbtValues.Int(dp[0], "") ?? 0, NbtValues.Int(dp[1], "") ?? 0, NbtValues.Int(dp[2], "") ?? 0)
            : null;

        // max health from the attribute list (26.x: attributes[{id, base, modifiers}])
        _maxHealthIndex = -1;
        if (NbtValues.At(snap, "attributes")?.Items is { } attrs)
            for (int i = 0; i < attrs.Count; i++)
                if (NbtValues.Str(attrs[i], "id") is "minecraft:max_health" or "max_health" or "minecraft:generic.max_health")
                { _maxHealthIndex = i; break; }
        double maxHealth = _maxHealthIndex >= 0 ? NbtValues.Num(snap, $"attributes[{_maxHealthIndex}].base") ?? 20 : 20;

        Health = NbtValues.Num(snap, "Health") ?? 0;
        MaxHealth = Math.Max(1, maxHealth);
        Food = NbtValues.Num(snap, "foodLevel") ?? 0;
        Saturation = NbtValues.Num(snap, "foodSaturationLevel") ?? 0;
        XpLevel = NbtValues.Int(snap, "XpLevel") ?? 0;
        XpProgress = Math.Clamp(NbtValues.Num(snap, "XpP") ?? 0, 0, 1);
        Air = NbtValues.Num(snap, "Air") ?? MaxAir;
        Fire = NbtValues.Num(snap, "Fire") ?? -20;

        Upd(HealthField, NbtValues.Num(snap, "Health"), 2, pollStartedUtc);
        Upd(MaxHealthField, _maxHealthIndex >= 0 ? maxHealth : null, 2, pollStartedUtc);
        Upd(FoodField, NbtValues.Num(snap, "foodLevel"), 0, pollStartedUtc);
        Upd(SaturationField, NbtValues.Num(snap, "foodSaturationLevel"), 3, pollStartedUtc);
        Upd(XpLevelField, NbtValues.Num(snap, "XpLevel"), 0, pollStartedUtc);
        Upd(XpProgressField, NbtValues.Num(snap, "XpP") is { } p ? p * 100 : null, 1, pollStartedUtc);
        Upd(XpTotalField, NbtValues.Num(snap, "XpTotal"), 0, pollStartedUtc);
        Upd(AirField, NbtValues.Num(snap, "Air"), 0, pollStartedUtc);
        Upd(FireField, NbtValues.Num(snap, "Fire"), 0, pollStartedUtc);
        Upd(FlySpeedField, NbtValues.Num(snap, "abilities.flySpeed"), 3, pollStartedUtc);
        Upd(WalkSpeedField, NbtValues.Num(snap, "abilities.walkSpeed"), 3, pollStartedUtc);
        Upd(PosX, NbtValues.Num(snap, "Pos[0]"), 3, pollStartedUtc);
        Upd(PosY, NbtValues.Num(snap, "Pos[1]"), 3, pollStartedUtc);
        Upd(PosZ, NbtValues.Num(snap, "Pos[2]"), 3, pollStartedUtc);
        Upd(Yaw, NbtValues.Num(snap, "Rotation[0]"), 1, pollStartedUtc);
        Upd(Pitch, NbtValues.Num(snap, "Rotation[1]"), 1, pollStartedUtc);

        MayFly.UpdateFromServer(NbtValues.Bool(snap, "abilities.mayfly"), pollStartedUtc);
        Flying.UpdateFromServer(NbtValues.Bool(snap, "abilities.flying"), pollStartedUtc);
        Invulnerable.UpdateFromServer(NbtValues.Bool(snap, "abilities.invulnerable"), pollStartedUtc);
        InstaBuild.UpdateFromServer(NbtValues.Bool(snap, "abilities.instabuild"), pollStartedUtc);
        MayBuild.UpdateFromServer(NbtValues.Bool(snap, "abilities.mayBuild"), pollStartedUtc);

        HealthField.Tooltip = $"Current health, 0 to {NumberInput.Format(MaxHealth, 1)}. 20 is ten full hearts. Setting 0 kills the player.";
        ApplyEffects(NbtValues.At(snap, "active_effects"));

        HasData = true;
        OnStateChanged();
        RaiseHeader();
    }

    private static void Upd(LiveField f, double? v, int decimals, DateTime started) =>
        f.UpdateFromServer(v is { } d ? NumberInput.Format(d, decimals) : null, started);

    private void ApplyEffects(NbtNode? list)
    {
        var items = list?.Items ?? [];
        var seen = new List<EffectRowViewModel>();
        foreach (NbtNode e in items)
        {
            string? id = NbtValues.Str(e, "id");
            if (id is null) continue;
            EffectInfo info = EffectCatalog.Get(id);
            EffectRowViewModel row = Effects.FirstOrDefault(r => r.Id == info.Id && !seen.Contains(r)) ?? new EffectRowViewModel(info);
            row.Amplifier = NbtValues.Int(e, "amplifier") ?? 0;
            row.Duration = NbtValues.Int(e, "duration") ?? 0;
            row.ShowParticles = NbtValues.Bool(e, "show_particles") ?? true;
            row.Ambient = NbtValues.Bool(e, "ambient") ?? false;
            row.Player = SelectedPlayer;
            int longest = Math.Max(_longestSeen.GetValueOrDefault(info.Id), row.Duration);
            _longestSeen[info.Id] = longest;
            row.Fraction = row.IsInfinite ? 1 : longest > 0 ? row.Duration / (double)longest : 0;
            seen.Add(row);
        }
        for (int i = Effects.Count - 1; i >= 0; i--)
            if (!seen.Contains(Effects[i])) Effects.RemoveAt(i);
        for (int i = 0; i < seen.Count; i++)
        {
            int at = Effects.IndexOf(seen[i]);
            if (at < 0) Effects.Insert(i, seen[i]);
            else if (at != i) Effects.Move(at, i);
        }
        Raise(nameof(HasEffects));
    }

    // ===== writing =====
    private async Task<string?> SetGameModeAsync(GameModeInfo mode)
    {
        if (await SetAsync(Root, "playerGameType", NbtValues.Int(mode.Id)) is { } err) return err;
        GameModeNote = null;

        // Feature check: an agent with live game-mode support updates the abilities with the mode.
        // Older agents only reload the saved value, so match the ability flags the way the game would.
        var (ab, _) = await GetAsync(Root, "abilities");
        if (ab is not null)
        {
            bool mayfly = NbtValues.Bool(ab, "mayfly") ?? false, insta = NbtValues.Bool(ab, "instabuild") ?? false,
                 invul = NbtValues.Bool(ab, "invulnerable") ?? false, build = NbtValues.Bool(ab, "mayBuild") ?? true;
            if (!GameModeCatalog.AbilitiesMatch(mode, mayfly, insta, invul, build))
            {
                var writes = new List<(string, NbtNode)>
                {
                    ("abilities.mayfly", NbtValues.Byte(mode.MayFly)),
                    ("abilities.instabuild", NbtValues.Byte(mode.InstaBuild)),
                    ("abilities.invulnerable", NbtValues.Byte(mode.Invulnerable)),
                    ("abilities.mayBuild", NbtValues.Byte(mode.MayBuild)),
                };
                if (!mode.MayFly) writes.Add(("abilities.flying", NbtValues.Byte(false)));
                if (mode == GameModeCatalog.Spectator) writes.Add(("abilities.flying", NbtValues.Byte(true)));
                await SetManyAsync(Root, writes);
                GameModeNote = "Saved. This agent version may only show the new mode on the player's screen after they rejoin; " +
                               "flying and building were switched to match it right away.";
            }
        }
        Say($"{SelectedPlayer} is now in {mode.Name} mode", NotifyKind.Success);
        return null;
    }

    private async Task<string?> SetMaxHealthAsync(double value)
    {
        if (_maxHealthIndex < 0) return "This player has no max health attribute to change.";
        return await SetAsync(Root, $"attributes[{_maxHealthIndex}].base", NbtValues.Double(value));
    }

    private async Task<string?> SendTeleportAsync()
    {
        string? x = PosX.CurrentValid(), y = PosY.CurrentValid(), z = PosZ.CurrentValid();
        if (x is null || y is null || z is null) return "Fix the coordinates first";
        string? err = await SetAsync(Root, "Pos", NbtValues.List([NbtValues.Double(Parse(x)), NbtValues.Double(Parse(y)), NbtValues.Double(Parse(z))]));
        if (err is not null) return err;
        foreach (var f in new[] { PosX, PosY, PosZ }) if (f.IsDirty) { f.AcceptCurrent(); f.NotifyApplied(); }
        RaiseHeader();
        return null;
    }

    private async Task<string?> SendRotationAsync()
    {
        string? yaw = Yaw.CurrentValid(), pitch = Pitch.CurrentValid();
        if (yaw is null || pitch is null) return "Fix the angles first";
        string? err = await SetAsync(Root, "Rotation", NbtValues.List([NbtValues.Float(Parse(yaw)), NbtValues.Float(Parse(pitch))]));
        if (err is null) foreach (var f in new[] { Yaw, Pitch }) if (f.IsDirty) { f.AcceptCurrent(); f.NotifyApplied(); }
        return err;
    }

    /// <summary>Teleports to the typed X/Y/Z (all three boxes together).</summary>
    public async Task<bool> TeleportAsync()
    {
        foreach (var f in new[] { PosX, PosY, PosZ })
            if (f.CurrentValid() is null) { f.ShowError("Enter a coordinate"); return false; }
        string? err = await SendTeleportAsync();
        if (err is not null) { PosX.ShowError(err); return false; }
        Say($"Teleported {SelectedPlayer} to {PositionText}", NotifyKind.Success);
        return true;
    }

    public bool CanTeleportToSpawn => CanAct && (_dimension is null or "minecraft:overworld");
    public string TeleportToSpawnTip => _dimension is null or "minecraft:overworld"
        ? "Move the player to the world spawn point (the centre of that block)."
        : "The world spawn is in the Overworld. Teleporting here only moves within the player's current dimension.";

    public async Task<bool> TeleportToSpawnAsync()
    {
        var (spawn, err) = await GetAsync("world:minecraft:overworld", "spawn");
        if (spawn is null) { Say(err ?? "Could not read the world spawn", NotifyKind.Error); return false; }
        int x = NbtValues.Int(spawn, "x") ?? 0, y = NbtValues.Int(spawn, "y") ?? 64, z = NbtValues.Int(spawn, "z") ?? 0;
        PosX.Text = NumberInput.Format(x + 0.5); PosY.Text = NumberInput.Format(y); PosZ.Text = NumberInput.Format(z + 0.5);
        if (await SendTeleportAsync() is { } e) { PosX.ShowError(e); Say(e, NotifyKind.Error); return false; }
        Say($"Teleported {SelectedPlayer} to the world spawn", NotifyKind.Success);
        return true;
    }

    public async Task HealAsync()
    {
        string? err = await SetAsync(Root, "Health", NbtValues.Float(MaxHealth));
        Report(err, $"Healed {SelectedPlayer} to full health", HealthField, NumberInput.Format(MaxHealth, 2));
    }

    public async Task FeedAsync()
    {
        string? err = await SetAsync(Root, "foodLevel", NbtValues.Int(20))
                      ?? await SetAsync(Root, "foodSaturationLevel", NbtValues.Float(20));
        Report(err, $"Fed {SelectedPlayer}: hunger and saturation full", FoodField, "20");
        if (err is null) SaturationField.AcceptCurrent("20");
    }

    public async Task ExtinguishAsync()
    {
        string? err = await SetAsync(Root, "Fire", NbtValues.Short(0));
        Report(err, $"Put out the fire on {SelectedPlayer}", FireField, "0");
    }

    public async Task RefillAirAsync()
    {
        string? err = await SetAsync(Root, "Air", NbtValues.Short(MaxAir));
        Report(err, "Breath refilled", AirField, MaxAir.ToString(CultureInfo.InvariantCulture));
    }

    public Task<bool> ResetFlySpeedAsync() => FlySpeedField.SetAndApplyAsync("0.05");
    public Task<bool> ResetWalkSpeedAsync() => WalkSpeedField.SetAndApplyAsync("0.1");

    private void Report(string? err, string ok, LiveField field, string value)
    {
        if (err is null) { field.AcceptCurrent(value); field.NotifyApplied(); Say(ok, NotifyKind.Success); }
        else { field.ShowError(err); Say(err, NotifyKind.Error); }
    }

    // ----- effects -----
    private async Task<List<NbtNode>?> FreshEffectsAsync()
    {
        var (list, _, code) = await GetWithCodeAsync(Root, "active_effects");
        if (list is not null) return list.Items ?? [];
        return code == "no_such_path" ? [] : null;   // no key = no effects (vanilla omits it when there are none)
    }

    private async Task<bool> WriteEffectsAsync(List<NbtNode> list, string okText, Func<List<NbtNode>, bool> verify)
    {
        string? err = await SetAsync(Root, "active_effects", NbtValues.List(list));
        if (err is not null) { EffectsNote = err; Say(err, NotifyKind.Error); return false; }
        // feature check: agents without live effect editing reload the player, which adds effects but never removes them
        List<NbtNode>? after = await FreshEffectsAsync();
        if (after is not null && !verify(after))
        {
            EffectsNote = "The connected agent can add effects but not remove them. Update the agent, or run the /effect clear command in game.";
            Say(EffectsNote, NotifyKind.Warning);
            await RefreshAsync();
            return false;
        }
        EffectsNote = null;
        Say(okText, NotifyKind.Success);
        await RefreshAsync();
        return true;
    }

    public async Task<bool> RemoveEffectAsync(EffectRowViewModel row)
    {
        List<NbtNode>? list = await FreshEffectsAsync();
        if (list is null) return false;
        int count = list.Count(e => EffectCatalog.NormalizeId(NbtValues.Str(e, "id") ?? "") == row.Id);
        list.RemoveAll(e => EffectCatalog.NormalizeId(NbtValues.Str(e, "id") ?? "") == row.Id);
        if (count == 0) { await RefreshAsync(); return true; }
        return await WriteEffectsAsync(list, $"Removed {row.Name}",
            after => after.All(e => EffectCatalog.NormalizeId(NbtValues.Str(e, "id") ?? "") != row.Id));
    }

    public async Task<bool> ClearEffectsAsync()
    {
        if (Effects.Count == 0) { Say("No effects to clear"); return true; }
        return await WriteEffectsAsync([], $"Cleared all effects from {SelectedPlayer}", after => after.Count == 0);
    }

    public async Task<bool> AddEffectAsync()
    {
        EffectInfo? info = EffectCatalog.Find(AddEffectText);
        if (info is null) { AddEffectError = "Pick an effect from the list"; return false; }
        if (!NumberInput.TryWhole(AddEffectLevel, 1, 256, out long level, out string e1)) { AddEffectError = "Level: " + e1; return false; }
        long ticks = -1;
        if (!AddEffectInfinite)
        {
            if (!NumberInput.TryWhole(AddEffectSeconds, 1, 1_000_000, out long secs, out string e2)) { AddEffectError = "Seconds: " + e2; return false; }
            ticks = secs * 20;
        }
        List<NbtNode>? list = await FreshEffectsAsync();
        if (list is null) { AddEffectError = "Could not read the current effects"; return false; }
        list.RemoveAll(e => EffectCatalog.NormalizeId(NbtValues.Str(e, "id") ?? "") == info.Id);
        list.Add(NbtValues.Compound(
            ("id", NbtValues.String(info.Id)),
            ("amplifier", NbtValues.Byte((int)level - 1)),
            ("duration", NbtValues.Int(ticks)),
            ("ambient", NbtValues.Byte(false)),
            ("show_particles", NbtValues.Byte(AddEffectParticles)),
            ("show_icon", NbtValues.Byte(true))));
        _longestSeen.Remove(info.Id);
        AddEffectError = null;
        return await WriteEffectsAsync(list, $"Gave {SelectedPlayer} {info.Name} {EffectCatalog.Level((int)level - 1)}",
            after => after.Any(e => EffectCatalog.NormalizeId(NbtValues.Str(e, "id") ?? "") == info.Id));
    }
}
