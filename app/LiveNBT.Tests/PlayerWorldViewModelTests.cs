using System.Text.Json;
using LiveNBT.App.GameData;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>A scripted server: answers get/roots/registry from a table, records every request.</summary>
internal sealed class ScriptedSession : IServerSession
{
    public readonly List<(string Op, string? Root, string? Path, NbtNode? Value)> Sent = [];
    public readonly Dictionary<(string Root, string Path), NbtNode> Values = new();
    public string? RegistryJson = null;
    public string? RootsJson;
    public string? InfoJson;   // null: the agent has no info op (older agents)
    public Func<string, string?, NbtNode?, string?>? OnSet = null;   // returns an error, or null to accept
    public readonly HashSet<string> AcceptWithoutStoring = [];
    /// <summary>Answer like the round 2 agent: plain sentences with a machine code.</summary>
    public bool CodedErrors;

    public Task<ServerMessage> RequestAsync(string op, string? root = null, string? path = null, NbtNode? value = null)
    {
        Sent.Add((op, root, path, value));
        ServerMessage reply = op switch
        {
            "get" when root is not null && Values.TryGetValue((root, path ?? ""), out var v) => new ServerMessage { Ok = true, Value = v },
            "get" when CodedErrors => new ServerMessage { Ok = false, Code = "no_such_path", Error = $"There is nothing at {path} in {root}. Refresh to see what is there now." },
            "get" => new ServerMessage { Ok = false, Error = $"no such path: {path}" },
            "set" when OnSet?.Invoke(path ?? "", root, value) is { } err => new ServerMessage { Ok = false, Error = err },
            "set" when AcceptWithoutStoring.Contains(path ?? "") => new ServerMessage { Ok = true },
            "set" => Store(root!, path!, value!),
            "registry" => new ServerMessage { Ok = true, RawValue = RegistryJson ?? """{"items":[],"enchantments":[]}""" },
            "roots" => new ServerMessage { Ok = true, RawValue = RootsJson ?? """{"players":["Steve"],"worlds":["minecraft:overworld"]}""" },
            "info" when InfoJson is null => new ServerMessage { Ok = false, Error = "unknown op: info" },
            "info" => new ServerMessage { Ok = true, RawValue = InfoJson },
            _ => new ServerMessage { Ok = true },
        };
        return Task.FromResult(reply);
    }

    private ServerMessage Store(string root, string path, NbtNode value)
    {
        Values[(root, path)] = value;
        return new ServerMessage { Ok = true };
    }

    public IEnumerable<(string Path, string? Scalar)> Sets() =>
        Sent.Where(s => s.Op == "set").Select(s => (s.Path!, s.Value?.Scalar));

    public static NbtNode Node(string json) => NbtNodeJson.Parse(JsonDocument.Parse(json).RootElement);
}

public class PlayerSettingsViewModelTests
{
    private const string Steve = """
        {"t":"compound","v":{
          "Health":{"t":"float","v":17.0},"foodLevel":{"t":"int","v":18},"foodSaturationLevel":{"t":"float","v":3.2},
          "XpLevel":{"t":"int","v":12},"XpP":{"t":"float","v":0.42},"XpTotal":{"t":"int","v":240},
          "playerGameType":{"t":"int","v":0},"Air":{"t":"short","v":300},"Fire":{"t":"short","v":-20},
          "Dimension":{"t":"string","v":"minecraft:overworld"},
          "Pos":{"t":"list","v":[{"t":"double","v":"120.5"},{"t":"double","v":"64.0"},{"t":"double","v":"-12.5"}]},
          "Rotation":{"t":"list","v":[{"t":"float","v":90.0},{"t":"float","v":12.0}]},
          "abilities":{"t":"compound","v":{"flying":{"t":"byte","v":0},"instabuild":{"t":"byte","v":0},"invulnerable":{"t":"byte","v":0},
             "mayBuild":{"t":"byte","v":1},"mayfly":{"t":"byte","v":0},"flySpeed":{"t":"float","v":0.05000000074505806},"walkSpeed":{"t":"float","v":0.1}}},
          "active_effects":{"t":"list","v":[
             {"t":"compound","v":{"id":{"t":"string","v":"minecraft:speed"},"amplifier":{"t":"byte","v":1},"duration":{"t":"int","v":2400}}},
             {"t":"compound","v":{"id":{"t":"string","v":"minecraft:night_vision"},"amplifier":{"t":"byte","v":0},"duration":{"t":"int","v":-1}}}]},
          "attributes":{"t":"list","v":[
             {"t":"compound","v":{"id":{"t":"string","v":"minecraft:movement_speed"},"base":{"t":"double","v":"0.1"}}},
             {"t":"compound","v":{"id":{"t":"string","v":"minecraft:max_health"},"base":{"t":"double","v":"30.0"}}}]}
        }}
        """;

    private static (PlayerSettingsViewModel Vm, ScriptedSession S) Make()
    {
        var s = new ScriptedSession();
        s.Values[("player:Steve", "")] = ScriptedSession.Node(Steve);
        var vm = new PlayerSettingsViewModel(s) { IsConnected = true };
        vm.SetRoots(["player:Steve", "world:minecraft:overworld"]);
        return (vm, s);
    }

    [Fact]
    public async Task SnapshotMapsToFriendlyValues()
    {
        var (vm, _) = Make();
        await vm.RefreshAsync();
        Assert.True(vm.CanEdit);
        Assert.Null(vm.Notice);
        Assert.Equal("Survival", vm.GameModeText);
        Assert.Equal("Overworld", vm.DimensionText);
        Assert.Equal(30, vm.MaxHealth);                       // from the max_health attribute, not a fixed 20
        Assert.Equal("17 / 30", vm.HealthText);
        Assert.Equal("17", vm.HealthField.Text);
        Assert.Equal("42", vm.XpProgressField.Text);          // shown as percent
        Assert.Equal("0.05", vm.FlySpeedField.Text);          // float noise trimmed
        Assert.Equal("120.5, 64, -12.5", vm.PositionText);
        Assert.False(vm.MayFly.Value);
        Assert.True(vm.MayBuild.Value);
        Assert.Equal(2, vm.Effects.Count);
        Assert.Equal("Speed", vm.Effects[0].Name);
        Assert.Equal("II", vm.Effects[0].LevelText);
        Assert.Equal("2:00", vm.Effects[0].RemainingText);
        Assert.Equal("Infinite", vm.Effects[1].RemainingText);
    }

    [Fact]
    public void NoticesExplainWhyNothingIsEditable()
    {
        var vm = new PlayerSettingsViewModel(new ScriptedSession());
        Assert.Equal("Not connected to a game", vm.Notice);
        Assert.True(vm.ShowConnectActions);
        vm.IsConnected = true;
        vm.SetRoots([]);
        Assert.Equal("No player is online", vm.Notice);
        Assert.False(vm.HealthField.IsEnabled);
    }

    [Fact]
    public async Task GameModeWritesTheNumberAndMatchesAbilitiesOnOldAgents()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        s.Values[("player:Steve", "abilities")] = ScriptedSession.Node(Steve).Child("abilities")!;   // agent did not touch abilities
        await vm.GameMode.SelectAsync(GameModeCatalog.Creative);
        var sets = s.Sets().ToList();
        Assert.Equal(("playerGameType", "1"), sets[0]);
        Assert.Contains(("abilities.mayfly", "1"), sets);
        Assert.Contains(("abilities.instabuild", "1"), sets);
        Assert.Contains(("abilities.invulnerable", "1"), sets);
        Assert.NotNull(vm.GameModeNote);
    }

    [Fact]
    public async Task GameModeLeavesAbilitiesAloneWhenTheAgentAppliedTheMode()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        s.Values[("player:Steve", "abilities")] = ScriptedSession.Node("""
            {"t":"compound","v":{"mayfly":{"t":"byte","v":1},"instabuild":{"t":"byte","v":1},"invulnerable":{"t":"byte","v":1},"mayBuild":{"t":"byte","v":1}}}
            """);
        await vm.GameMode.SelectAsync(GameModeCatalog.Creative);
        Assert.Equal([("playerGameType", "1")], s.Sets());
        Assert.Null(vm.GameModeNote);
        Assert.Equal("Creative", vm.GameModeText);
    }

    [Fact]
    public async Task HealUsesTheRealMaximumAndFeedFillsBoth()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        await vm.HealAsync();
        await vm.FeedAsync();
        Assert.Equal([("Health", "30"), ("foodLevel", "20"), ("foodSaturationLevel", "20")], s.Sets());
        Assert.Equal("30", vm.HealthField.Text);
    }

    [Fact]
    public async Task HealthIsValidatedAgainstMaxHealth()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        vm.HealthField.Text = "31";
        Assert.False(await vm.HealthField.ApplyAsync());
        Assert.Contains("max health", vm.HealthField.Error);
        Assert.Empty(s.Sets());
    }

    [Fact]
    public async Task EditingOneCoordinateTeleportsWithAllThree()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        vm.PosY.Text = "200";
        Assert.True(await vm.PosY.ApplyAsync());
        var set = s.Sent.Single(x => x.Op == "set");
        Assert.Equal("Pos", set.Path);
        Assert.Equal(["120.5", "200", "-12.5"], set.Value!.Items!.Select(i => i.Scalar));
        Assert.All(set.Value.Items!, i => Assert.Equal(NbtType.Double, i.Type));
    }

    [Fact]
    public async Task ShortValuesKeepTheirType()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        await vm.ExtinguishAsync();
        vm.AirField.Text = "100";
        await vm.AirField.ApplyAsync();
        Assert.All(s.Sent.Where(x => x.Op == "set"), x => Assert.Equal(NbtType.Short, x.Value!.Type));
    }

    [Fact]
    public async Task AddEffectReplacesTheSameEffect()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        s.Values[("player:Steve", "active_effects")] = ScriptedSession.Node(Steve).Child("active_effects")!;
        vm.AddEffectText = "speed";
        vm.AddEffectLevel = "3";
        vm.AddEffectSeconds = "30";
        Assert.True(await vm.AddEffectAsync());
        var list = s.Sent.Last(x => x.Op == "set").Value!;
        Assert.Equal(2, list.Items!.Count);
        var speed = list.Items.Single(e => e.Child("id")!.Scalar == "minecraft:speed");
        Assert.Equal("2", speed.Child("amplifier")!.Scalar);
        Assert.Equal("600", speed.Child("duration")!.Scalar);
    }

    [Fact]
    public async Task AddEffectToAPlayerWithNoEffects_WorksWithTheRealAgentsCodedError()
    {
        // found against a real 26.4.1 server: vanilla omits active_effects when there are none, and the
        // round 2 agent answers that read with code no_such_path and a plain sentence; the page used to
        // match the old text only, said "Could not read the current effects" and added nothing
        var (vm, s) = Make();
        s.CodedErrors = true;
        await vm.RefreshAsync();
        vm.AddEffectText = "Speed";
        vm.AddEffectLevel = "2";
        vm.AddEffectSeconds = "60";
        s.OnSet = (path, root, value) =>
        {
            if (path == "active_effects") s.Values[(root!, "active_effects")] = value!;   // the game now has the key
            return null;
        };
        Assert.True(await vm.AddEffectAsync(), vm.AddEffectError ?? vm.EffectsNote);
        var list = s.Sent.Last(x => x.Op == "set").Value!;
        Assert.Equal("minecraft:speed", Assert.Single(list.Items!).Child("id")!.Scalar);
    }

    [Fact]
    public async Task AddEffectValidatesInput()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        vm.AddEffectText = "flying";
        Assert.False(await vm.AddEffectAsync());
        Assert.Equal("Pick an effect from the list", vm.AddEffectError);
        vm.AddEffectText = "Speed";
        vm.AddEffectLevel = "0";
        Assert.False(await vm.AddEffectAsync());
        Assert.StartsWith("Level:", vm.AddEffectError);
        Assert.Empty(s.Sets());
    }

    [Fact]
    public async Task ClearEffectsWarnsWhenTheAgentCannotRemove()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        s.Values[("player:Steve", "active_effects")] = ScriptedSession.Node(Steve).Child("active_effects")!;
        s.AcceptWithoutStoring.Add("active_effects");   // old agents reply ok but never remove an effect
        Assert.False(await vm.ClearEffectsAsync());
        Assert.Contains("not remove", vm.EffectsNote);
    }

    [Fact]
    public async Task ClearEffectsSucceedsWhenTheListEmpties()
    {
        var (vm, s) = Make();
        await vm.RefreshAsync();
        Assert.True(await vm.ClearEffectsAsync());
        Assert.Empty(s.Values[("player:Steve", "active_effects")].Items!);
        Assert.Null(vm.EffectsNote);
    }

    [Fact]
    public void TpCommandUsesTheGameValues()
    {
        var (vm, _) = Make();
        vm.ApplySnapshot(ScriptedSession.Node(Steve), DateTime.UtcNow);
        Assert.Equal("/tp Steve 120.5 64 -12.5 90 12", vm.TpCommand);
    }
}

public class WorldSettingsViewModelTests
{
    private static NbtNode Overworld(bool newAgent)
    {
        string extra = newAgent ? ""","dayTime":{"t":"long","v":"8175"},"day":{"t":"long","v":"12"},"clock":{"t":"string","v":"minecraft:overworld"}""" : "";
        string weatherExtra = newAgent ? ""","state":{"t":"string","v":"rain"},"duration":{"t":"int","v":1200}""" : "";
        return ScriptedSession.Node("""
            {"t":"compound","v":{
              "gamerules":{"t":"compound","v":{"keep_inventory":{"t":"byte","v":1},"advance_time":{"t":"byte","v":1},"random_tick_speed":{"t":"int","v":3}}},
              "time":{"t":"compound","v":{"gameTime":{"t":"long","v":"296175"},"clocks":{"t":"compound","v":{
                  "minecraft:overworld":{"t":"compound","v":{"totalTicks":{"t":"long","v":"296175"}}},
                  "minecraft:the_end":{"t":"compound","v":{"totalTicks":{"t":"long","v":"296175"}}}}}@EXTRA@}},
              "weather":{"t":"compound","v":{"clearWeatherTime":{"t":"int","v":0},"raining":{"t":"byte","v":1},"rainTime":{"t":"int","v":1200},
                  "thundering":{"t":"byte","v":0},"thunderTime":{"t":"int","v":500}@WEATHER@}},
              "spawn":{"t":"compound","v":{"x":{"t":"int","v":0},"y":{"t":"int","v":-60},"z":{"t":"int","v":0},"yaw":{"t":"float","v":0.0},"pitch":{"t":"float","v":0.0}}},
              "worldborder":{"t":"compound","v":{"size":{"t":"double","v":"5.9999968E7"},"centerX":{"t":"double","v":"0.0"},"centerZ":{"t":"double","v":"0.0"},
                  "damagePerBlock":{"t":"double","v":"0.2"},"safeZone":{"t":"double","v":"5.0"},"warningBlocks":{"t":"int","v":5},"warningTime":{"t":"int","v":300}}},
              "difficulty":{"t":"string","v":"easy"},"difficultyLocked":{"t":"byte","v":0}}}
            """.Replace("@EXTRA@", extra).Replace("@WEATHER@", weatherExtra));
    }

    private static (WorldSettingsViewModel Vm, ScriptedSession S) Make(bool newAgent, string dimension = "minecraft:overworld")
    {
        var s = new ScriptedSession();
        NbtNode snap = Overworld(newAgent);
        s.Values[($"world:{dimension}", "")] = snap;
        s.Values[($"world:{dimension}", "time.clocks.minecraft:overworld.totalTicks")] =
            snap.Child("time")!.Child("clocks")!.Child("minecraft:overworld")!.Child("totalTicks")!;
        var vm = new WorldSettingsViewModel(s) { IsConnected = true };
        vm.SetRoots(["player:Steve", "world:minecraft:overworld", "world:minecraft:the_nether"]);
        vm.SelectedDimension = dimension;
        vm.ApplySnapshot(snap, DateTime.UtcNow.AddSeconds(-10));
        return (vm, s);
    }

    [Fact]
    public void ReadsTimeWeatherDifficultyAndRules()
    {
        var (vm, _) = Make(newAgent: false);
        Assert.Equal(8175, vm.DayTime);
        Assert.Equal(12, vm.DayNumber);
        Assert.Equal("14:10", vm.ClockText);
        Assert.Equal("Rain", vm.Weather.Selected!.Name);
        Assert.Equal("Easy", vm.Difficulty.Selected!.Name);
        Assert.True(vm.DaylightCycle.Value);
        Assert.Equal(3, vm.RuleGroups.Sum(g => g.Rows.Count));
        Assert.Equal(1, vm.ChangedCount);                     // keep_inventory on, default off
        Assert.Equal("59999968", vm.BorderSize.Text);
        Assert.Equal("-60", vm.SpawnY.Text);
        Assert.False(vm.HasDayTimePath);
    }

    [Fact]
    public async Task OldAgentsSetTimeThroughTheClockAndKeepTheDay()
    {
        var (vm, s) = Make(newAgent: false);
        Assert.True(await vm.SetPresetAsync(TimeOfDay.FindPreset("noon")!));
        var set = s.Sent.Single(x => x.Op == "set");
        Assert.Equal("time.clocks.minecraft:overworld.totalTicks", set.Path);
        Assert.Equal((12 * 24000 + 6000).ToString(), set.Value!.Scalar);
        Assert.Equal(NbtType.Long, set.Value.Type);
    }

    [Fact]
    public async Task NewAgentsAlsoKeepTheDayCountWhenSettingTheTime()
    {
        // regression: time.dayTime works like /time set and would reset the day count and moon phase
        var (vm, s) = Make(newAgent: true);
        Assert.True(vm.HasDayTimePath);
        Assert.True(await vm.SetPresetAsync(TimeOfDay.FindPreset("midnight")!));
        Assert.Equal([("time.clocks.minecraft:overworld.totalTicks", (12 * 24000 + 18000).ToString())], s.Sets());
        Assert.DoesNotContain(s.Sets(), x => x.Path == "time.dayTime");
    }

    [Fact]
    public async Task TypedClockTimesAreAccepted()
    {
        var (vm, s) = Make(newAgent: true);
        vm.DayTimeField.Text = "6:30 pm";
        Assert.True(await vm.DayTimeField.ApplyAsync());
        Assert.Equal([("time.clocks.minecraft:overworld.totalTicks", (12 * 24000 + 12500).ToString())], s.Sets());
        Assert.Equal("12500", vm.DayTimeField.Text);
    }

    [Fact]
    public async Task NudgeWrapsWithinTheDay()
    {
        var (vm, s) = Make(newAgent: true);
        await vm.DayTimeField.SetAndApplyAsync("23500");
        await vm.NudgeHoursAsync(1);
        Assert.Equal((12 * 24000 + 500).ToString(), s.Sets().Last().Scalar);
    }

    [Fact]
    public async Task WeatherFallsBackToTheTimers()
    {
        var (vm, s) = Make(newAgent: false);
        await vm.Weather.SelectAsync(WeatherCatalog.Find("clear")!);
        var paths = s.Sets().Select(x => x.Path).ToList();
        Assert.Equal(["weather.clearWeatherTime", "weather.rainTime", "weather.thunderTime", "weather.raining", "weather.thundering"], paths);
    }

    [Fact]
    public async Task WeatherUsesStateWhenTheAgentHasIt()
    {
        var (vm, s) = Make(newAgent: true);
        await vm.Weather.SelectAsync(WeatherCatalog.Find("thunder")!);
        Assert.Equal([("weather.state", "thunder")], s.Sets());
    }

    [Fact]
    public async Task RulesWriteTheRightTypeAndTrackChanges()
    {
        var (vm, s) = Make(newAgent: false);
        var keep = vm.RuleGroups.SelectMany(g => g.Rows).Single(r => r.Id == "keep_inventory");
        var ticks = vm.RuleGroups.SelectMany(g => g.Rows).Single(r => r.Id == "random_tick_speed");
        Assert.True(keep.IsChanged);
        await keep.ResetAsync();
        Assert.False(keep.IsChanged);
        ticks.Field!.Text = "10";
        await ticks.Field.ApplyAsync();
        Assert.True(ticks.IsChanged);
        var sets = s.Sent.Where(x => x.Op == "set").ToList();
        Assert.Equal(("gamerules.keep_inventory", NbtType.Byte, "0"), (sets[0].Path, sets[0].Value!.Type, sets[0].Value!.Scalar));
        Assert.Equal(("gamerules.random_tick_speed", NbtType.Int, "10"), (sets[1].Path, sets[1].Value!.Type, sets[1].Value!.Scalar));
        Assert.Equal(1, vm.ChangedCount);
    }

    [Fact]
    public void SearchAndOnlyChangedFilterRows()
    {
        var (vm, _) = Make(newAgent: false);
        vm.RuleSearch = "tick";
        var visible = vm.RuleGroups.SelectMany(g => g.Rows).Where(r => r.IsVisible).Select(r => r.Id).ToList();
        Assert.Equal(["random_tick_speed"], visible);
        vm.RuleSearch = "";
        vm.OnlyChanged = true;
        visible = vm.RuleGroups.SelectMany(g => g.Rows).Where(r => r.IsVisible).Select(r => r.Id).ToList();
        Assert.Equal(["keep_inventory"], visible);
        vm.RuleSearch = "zzz";
        Assert.True(vm.NoRulesMatch);
    }

    [Fact]
    public void RegistryNamesReplaceBuiltInOnes()
    {
        var (vm, _) = Make(newAgent: true);
        vm.ApplyRegistry("""{"gamerules":[{"id":"minecraft:keep_inventory","type":"bool","category":"PLAYER","name":"Keep everything","default":false}]}""");
        Assert.True(vm.HasRegistryRules);
        Assert.Equal("Keep everything", vm.RuleGroups.SelectMany(g => g.Rows).Single(r => r.Id == "keep_inventory").Name);
    }

    [Fact]
    public void ClockChoice()
    {
        Assert.Equal("minecraft:the_end", WorldSettingsViewModel.ClockFor("minecraft:the_end", ["minecraft:overworld", "minecraft:the_end"]));
        Assert.Equal("minecraft:overworld", WorldSettingsViewModel.ClockFor("minecraft:the_nether", ["minecraft:overworld", "minecraft:the_end"]));
        Assert.Null(WorldSettingsViewModel.ClockFor("x", []));
    }

    [Fact]
    public void ScopeNoteNamesTheDimension()
    {
        var (vm, _) = Make(newAgent: false, dimension: "minecraft:the_nether");
        Assert.Contains("The Nether", vm.ScopeNote);
        Assert.Contains("shared by every dimension", vm.ScopeNote);
    }

    [Fact]
    public async Task DifficultyAndLock()
    {
        var (vm, s) = Make(newAgent: false);
        await vm.Difficulty.SelectAsync(DifficultyCatalog.Find("hard")!);
        vm.RequestLock();
        Assert.True(vm.ConfirmingLock);
        await vm.SetLockedAsync(true);
        Assert.False(vm.ConfirmingLock);
        Assert.True(vm.DifficultyLocked);
        Assert.Equal([("difficulty", "hard"), ("difficultyLocked", "1")], s.Sets());
    }
}
