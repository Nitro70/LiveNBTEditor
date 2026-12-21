using System.IO;
using LiveNBT.App.GameData;
using LiveNBT.App.ViewModels;
using LiveNBT.App.Views;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>Round 2 details of the Player and World pages: commands, old rule names, moon, countdowns, nudging.</summary>
public class GameCommandTests
{
    [Fact]
    public void GameModeTimeWeatherDifficulty()
    {
        Assert.Equal("/gamemode creative Steve", GameCommands.GameMode("Steve", GameModeCatalog.Creative));
        Assert.Equal("/gamemode survival @s", GameCommands.GameMode(null, GameModeCatalog.Survival));
        Assert.Equal("/time set 6000", GameCommands.TimeSet(6000));
        Assert.Equal("/time set 500", GameCommands.TimeSet(24500));
        Assert.Equal("/weather rain 6000", GameCommands.Weather(WeatherKind.Rain, 6000));
        Assert.Equal("/weather clear", GameCommands.Weather(WeatherKind.Clear, null));
        Assert.Equal("/difficulty hard", GameCommands.Difficulty(DifficultyCatalog.Find("hard")!));
    }

    [Fact]
    public void GameRuleUsesTheNewIdAndLowerCaseValues()
    {
        Assert.Equal("/gamerule keep_inventory true", GameCommands.GameRule("minecraft:keep_inventory", "True"));
        Assert.Equal("/gamerule random_tick_speed 3", GameCommands.GameRule("random_tick_speed", "3"));
    }

    [Fact]
    public void TeleportsKeepDecimalsInvariant()
    {
        Assert.Equal("/tp Steve 10.5 64 -3.25", GameCommands.Teleport("Steve", 10.5, 64, -3.25));
        Assert.Equal("/tp Steve 1 2 3 90 -12.5", GameCommands.Teleport("Steve", 1, 2, 3, 90, -12.5));
        Assert.Equal("/execute in minecraft:the_nether run tp Steve 1 70 2", GameCommands.TeleportIn("minecraft:the_nether", "Steve", 1, 70, 2));
    }

    [Fact]
    public void EffectGiveConvertsTheVisibleLevelToTheAmplifier()
    {
        Assert.Equal("/effect give Steve minecraft:speed 30 1", GameCommands.EffectGive("Steve", "speed", 2, 30));
        Assert.Equal("/effect give Steve minecraft:night_vision infinite 0", GameCommands.EffectGive("Steve", "minecraft:night_vision", 1, null));
        Assert.Equal("/effect give Steve minecraft:speed 30 1 true", GameCommands.EffectGive("Steve", "speed", 2, 30, showParticles: false));
    }

    [Fact]
    public void XpSpawnAndBorder()
    {
        Assert.Equal("/xp set Steve 30 levels", GameCommands.XpLevels("Steve", 30));
        Assert.Equal("/setworldspawn 0 -60 0", GameCommands.SetWorldSpawn(0, -60, 0));
        Assert.Equal("/setworldspawn 0 64 0 90 0", GameCommands.SetWorldSpawn(0, 64, 0, 90));
        Assert.Equal("/worldborder set 1000", GameCommands.BorderSize(1000));
        Assert.Equal("/worldborder center 0.5 -10.5", GameCommands.BorderCenter(0.5, -10.5));
    }
}

public class OldGameRuleNameTests
{
    private static GameRuleInfo Rule(string id) => GameRuleCatalog.Find(id)!;

    [Theory]
    [InlineData("keepInventory", "keep_inventory")]
    [InlineData("doDaylightCycle", "advance_time")]
    [InlineData("doMobSpawning", "spawn_mobs")]
    [InlineData("mobGriefing", "mob_griefing")]
    [InlineData("doWeatherCycle", "advance_weather")]
    [InlineData("doFireTick", "fire_spread_radius_around_player")]
    [InlineData("randomtickspeed", "random_tick_speed")]
    [InlineData("KEEPINVENTORY", "keep_inventory")]
    public void SearchFindsRulesByTheirPre12111Names(string query, string id)
    {
        Assert.True(GameRuleCatalog.Matches(Rule(id), query));
        // and only the right rule (or a handful), never everything
        Assert.InRange(GameRuleCatalog.BuiltIn.Count(r => GameRuleCatalog.Matches(r, query)), 1, 3);
    }

    [Fact]
    public void EveryBuiltInRuleWithARenameHasItsOldName()
    {
        foreach (string id in GameRuleCatalog.LegacyNames.Keys)
            Assert.NotNull(GameRuleCatalog.Find(id));
        Assert.Equal(["doDaylightCycle"], GameRuleCatalog.OldNames("minecraft:advance_time"));
        Assert.Empty(GameRuleCatalog.OldNames("pvp_unknown"));
    }

    [Fact]
    public void TheRowSaysWhichOldNameMatched()
    {
        Assert.Equal("doDaylightCycle", GameRuleCatalog.MatchedOldName(Rule("advance_time"), "doDaylightCycle"));
        Assert.Equal("doMobSpawning", GameRuleCatalog.MatchedOldName(Rule("spawn_mobs"), "domobspawn"));
        Assert.Null(GameRuleCatalog.MatchedOldName(Rule("keep_inventory"), "keepInventory"));   // the id already shows it
        Assert.Null(GameRuleCatalog.MatchedOldName(Rule("advance_time"), "daylight"));        // found by its name
        Assert.Null(GameRuleCatalog.MatchedOldName(Rule("advance_time"), ""));
    }

    [Fact]
    public void WorldPageSearchShowsTheOldName()
    {
        var s = new ScriptedSession();
        var snap = ScriptedSession.Node("""
            {"t":"compound","v":{"gamerules":{"t":"compound","v":{"keep_inventory":{"t":"byte","v":0},"advance_time":{"t":"byte","v":1},"spawn_mobs":{"t":"byte","v":1}}}}}
            """);
        var vm = new WorldSettingsViewModel(s) { IsConnected = true };
        vm.SetRoots(["world:minecraft:overworld"]);
        vm.ApplySnapshot(snap, DateTime.UtcNow);
        vm.RuleSearch = "doDaylightCycle";
        var visible = vm.RuleGroups.SelectMany(g => g.Rows).Where(r => r.IsVisible).ToList();
        Assert.Equal(["advance_time"], visible.Select(r => r.Id));
        Assert.Equal("was doDaylightCycle", visible[0].MatchedOldText);
        Assert.Contains("doDaylightCycle", visible[0].Tooltip);
        vm.RuleSearch = "";
        Assert.All(vm.RuleGroups.SelectMany(g => g.Rows), r => Assert.Equal("", r.MatchedOldText));
    }
}

public class MoonAndWeatherTests
{
    [Theory]
    [InlineData(0, "Full moon")]
    [InlineData(1, "Waning gibbous")]
    [InlineData(2, "Last quarter")]
    [InlineData(4, "New moon")]
    [InlineData(6, "First quarter")]
    [InlineData(8, "Full moon")]
    [InlineData(-1, "Waxing gibbous")]
    public void MoonPhaseFollowsTheDay(long day, string name) => Assert.Equal(name, TimeOfDay.MoonPhaseName(day));

    [Fact]
    public void MoonLightGoesFromFullToNewAndBack()
    {
        Assert.Equal(1, TimeOfDay.MoonLit(0), 3);
        Assert.Equal(0, TimeOfDay.MoonLit(4), 3);
        Assert.Equal(0.5, TimeOfDay.MoonLit(2), 3);
        Assert.Equal(TimeOfDay.MoonLit(1), TimeOfDay.MoonLit(7), 3);
    }

    [Fact]
    public void RemainingMatchesTheAgentsDuration()
    {
        Assert.Equal(6000, WeatherCatalog.Remaining(WeatherKind.Clear, 6000, 100, 100));
        Assert.Equal(100, WeatherCatalog.Remaining(WeatherKind.Clear, 0, 100, 50));
        Assert.Equal(100, WeatherCatalog.Remaining(WeatherKind.Rain, 0, 100, 50));
        Assert.Equal(50, WeatherCatalog.Remaining(WeatherKind.Thunder, 0, 100, 50));
    }

    [Fact]
    public void SummaryIsALiveCountdown()
    {
        Assert.Equal("Raining, stops in 4:05", WeatherCatalog.Summary(WeatherKind.Rain, (4 * 60 + 5) * 20, false, true));
        Assert.Equal("Clear for 1:02:09, then the normal cycle resumes", WeatherCatalog.Summary(WeatherKind.Clear, (3600 + 129) * 20, true, true));
        Assert.Equal("Clear, rain may start in 0:59", WeatherCatalog.Summary(WeatherKind.Clear, 59 * 20, false, true));
        Assert.Equal("Thunderstorm, ending soon", WeatherCatalog.Summary(WeatherKind.Thunder, 0, false, true));
        Assert.StartsWith("Raining. The weather cycle is off", WeatherCatalog.Summary(WeatherKind.Rain, 500, false, false));
    }

    [Fact]
    public void StateWritesUseTheDurationPathWhenTheAgentHasIt()
    {
        var w = WeatherCatalog.StateWrites(WeatherKind.Rain, 6000, hasDuration: true);
        Assert.Equal(["weather.state", "weather.duration"], w.Select(x => x.Path));
        Assert.Equal("6000", w[1].Value.Scalar);
        Assert.Equal(NbtType.Int, w[1].Value.Type);
    }
}

public class NudgeAndScrubTests
{
    private static LiveField Field(NumberSpec spec, string start = "10")
    {
        var f = new LiveField("x", FieldParse.Decimal(spec.Min, spec.Max, Math.Max(0, spec.Decimals)), _ => Task.FromResult<string?>(null)) { Number = spec };
        f.UpdateFromServer(start, DateTime.UtcNow);
        return f;
    }

    [Fact]
    public void ArrowKeysNudgeByTheStepShiftTenCtrlATenth()
    {
        var f = Field(new NumberSpec(0, 100, 1, 2));
        Assert.True(f.Nudge(1));
        Assert.Equal("11", f.Text);
        Assert.True(f.IsDirty);                     // an edit: Enter applies, Esc reverts
        f.Nudge(1, shift: true);
        Assert.Equal("21", f.Text);
        f.Nudge(-1, ctrl: true);
        Assert.Equal("20.9", f.Text);
        f.Revert();
        Assert.Equal("10", f.Text);
    }

    [Fact]
    public void NudgeClampsToTheRangeAndWholeNumbersNeverGoBelowOne()
    {
        var f = Field(new NumberSpec(0, 20, 1, 0), "19");
        f.Nudge(1, shift: true);
        Assert.Equal("20", f.Text);
        f.Nudge(-1, ctrl: true);                   // a tenth of a whole step is still one
        Assert.Equal("19", f.Text);
    }

    [Fact]
    public void BoxesWithoutANumberSpecIgnoreArrows()
    {
        var f = new LiveField("t", FieldParse.Whole(0, 10), _ => Task.FromResult<string?>(null));
        f.UpdateFromServer("5", DateTime.UtcNow);
        Assert.False(f.Nudge(1));
        Assert.Equal("5", f.Text);
    }

    [Fact]
    public void ScrubbingMovesOneStepEverySixPixels()
    {
        var n = new NumberSpec(-100, 100, 1, 0);
        Assert.Equal(10, PwFx.ScrubValue(10, 5, n, false, false));
        Assert.Equal(12, PwFx.ScrubValue(10, 13, n, false, false));
        Assert.Equal(-20, PwFx.ScrubValue(10, -18, n, true, false));
        Assert.Equal(100, PwFx.ScrubValue(10, 6000, n, false, false));
    }

    [Fact]
    public void UseItTakesTheGamesNewValue()
    {
        var f = Field(new NumberSpec(0, 100, 1, 0));
        f.Text = "50";
        f.UpdateFromServer("12", DateTime.UtcNow);
        Assert.Equal("Game changed this to 12", f.GameNowText);
        f.UseGameValue();
        Assert.Equal("12", f.Text);
        Assert.False(f.IsDirty);
        Assert.Null(f.GameNowText);
    }
}

public class PlayerWorldViewTests
{
    [Theory]
    [InlineData(150)]
    [InlineData(120)]
    [InlineData(220)]
    public void TheSunNeverCoversAnHourLabel(double size)
    {
        // regression: the sun used to sit on top of the 06 label at sunrise
        var (disc, orbit, sunEdge, labels) = WorldTimeDial.Layout(size);
        Assert.True(sunEdge < disc, "the sun stays inside the sky disc");
        Assert.True(labels - 6 > disc, "labels sit outside the disc");
        Assert.True(labels + 6 <= size / 2 + 0.5, "labels fit in the control");
        Assert.True(orbit > 0);
    }

    [Fact]
    public void HeartsAndDrumsticksAreTwoPointsEach()
    {
        Assert.Equal(new double[] { 1, 1, 1, 1, 1, 1, 1, 1, 0.5, 0 }, PwIconMeter.Fills(17, 20));
        Assert.Equal(10, PwIconMeter.Fills(0, 20).Length);
        Assert.All(PwIconMeter.Fills(20, 20), f => Assert.Equal(1, f));
        Assert.Equal(5, PwIconMeter.Fills(10, 10).Length);
        Assert.Equal(10, PwIconMeter.Fills(40, 40).Length);      // never more than 10 icons
        Assert.Equal(0.5, PwIconMeter.Fills(3, 40)[0]);          // 4 points an icon above 20
    }
}

public class FriendlyErrorTests
{
    [Fact]
    public void RepliesWithACodeAreShownAsSent()
    {
        Assert.Equal("Steve is not in the game right now. Ask them to rejoin.",
            LivePageViewModel.Friendly("Steve is not in the game right now. Ask them to rejoin.", "player_offline"));
        Assert.Equal("This value is read-only.", LivePageViewModel.Friendly("", "read_only"));
    }

    [Fact]
    public void OldRepliesStillGetFriendlyText()
    {
        Assert.Equal("Steve is not online.", LivePageViewModel.Friendly("player not online: Steve"));
        Assert.Equal("This setting does not exist on the connected game.", LivePageViewModel.Friendly("no such path: x"));
    }
}

public class PlayerRound2Tests
{
    private const string Snap = """
        {"t":"compound","v":{
          "Health":{"t":"float","v":17.0},"foodLevel":{"t":"int","v":18},"XpLevel":{"t":"int","v":12},
          "playerGameType":{"t":"int","v":1},"previousPlayerGameType":{"t":"int","v":0},
          "Dimension":{"t":"string","v":"minecraft:overworld"},
          "Pos":{"t":"list","v":[{"t":"double","v":"120.5"},{"t":"double","v":"64.0"},{"t":"double","v":"-12.5"}]},
          "Rotation":{"t":"list","v":[{"t":"float","v":90.0},{"t":"float","v":12.0}]},
          "LastDeathLocation":{"t":"compound","v":{"dimension":{"t":"string","v":"minecraft:overworld"},"pos":{"t":"int_array","v":[10,60,-20]}}},
          "abilities":{"t":"compound","v":{"mayfly":{"t":"byte","v":1},"instabuild":{"t":"byte","v":1},"invulnerable":{"t":"byte","v":1},"mayBuild":{"t":"byte","v":1},"flying":{"t":"byte","v":0}}}
        }}
        """;

    static PlayerRound2Tests() =>
        PlayerWorldPrefs.DirectoryOverride = Path.Combine(Path.GetTempPath(), "livenbt-tests-" + Environment.ProcessId);

    private static (PlayerSettingsViewModel Vm, ScriptedSession S, PlayerWorldPrefs Prefs) Make(string snap = Snap, string? info = null)
    {
        var s = new ScriptedSession { InfoJson = info, RootsJson = """{"players":["Steve","Alex"],"worlds":["minecraft:overworld"]}""" };
        s.Values[("player:Steve", "")] = ScriptedSession.Node(snap);
        var prefs = new PlayerWorldPrefs();
        var vm = new PlayerSettingsViewModel(s, prefs, () => "127.0.0.1:25599") { IsConnected = true };
        vm.SetRoots(["player:Steve", "player:Alex", "world:minecraft:overworld"]);
        vm.SelectedPlayer = "Steve";
        vm.ApplySnapshot(ScriptedSession.Node(snap), DateTime.UtcNow.AddSeconds(-5));
        return (vm, s, prefs);
    }

    [Fact]
    public async Task PreviousGameModeCanBeRestoredInOneClick()
    {
        var (vm, s, _) = Make();
        Assert.Equal("Creative", vm.GameModeText);
        Assert.True(vm.HasPreviousMode);
        Assert.Equal("was Survival", vm.PreviousModeText);
        s.Values[("player:Steve", "abilities")] = ScriptedSession.Node("""
            {"t":"compound","v":{"mayfly":{"t":"byte","v":0},"instabuild":{"t":"byte","v":0},"invulnerable":{"t":"byte","v":0},"mayBuild":{"t":"byte","v":1}}}
            """);
        Assert.True(await vm.SwitchBackAsync());
        Assert.Equal(("playerGameType", "0"), s.Sets().First());
        Assert.Null(vm.GameModeNote);   // the agent applied the mode itself: no "may need to rejoin" note
    }

    [Fact]
    public void NoPreviousModeWhenTheGameHasNone()
    {
        var (vm, _, _) = Make(Snap.Replace("\"previousPlayerGameType\":{\"t\":\"int\",\"v\":0}", "\"previousPlayerGameType\":{\"t\":\"int\",\"v\":-1}"));
        Assert.False(vm.HasPreviousMode);
        Assert.Equal("", vm.PreviousModeText);
    }

    [Fact]
    public async Task LastDeathTeleportsToTheBlockCentre()
    {
        var (vm, s, _) = Make();
        Assert.True(vm.HasLastDeath);
        Assert.Equal("10, 60, -20 in Overworld", vm.LastDeathText);
        Assert.True(await vm.GoToLastDeathAsync());
        var set = s.Sent.Single(x => x.Op == "set");
        Assert.Equal("Pos", set.Path);
        Assert.Equal(["10.5", "60", "-19.5"], set.Value!.Items!.Select(i => i.Scalar));
    }

    [Fact]
    public async Task OtherDimensionsAreRefusedWithACommandToRunInstead()
    {
        var (vm, s, _) = Make(Snap.Replace("\"dimension\":{\"t\":\"string\",\"v\":\"minecraft:overworld\"}", "\"dimension\":{\"t\":\"string\",\"v\":\"minecraft:the_nether\"}"));
        Assert.False(await vm.GoToLastDeathAsync());
        Assert.Empty(s.Sets());
        Assert.True(vm.HasCrossDimensionCommand);
        Assert.Equal("/execute in minecraft:the_nether run tp Steve 10.5 60 -19.5", vm.CrossDimensionCommand);
    }

    [Fact]
    public async Task GoToAnotherPlayer()
    {
        var (vm, s, _) = Make();
        Assert.Equal(["Alex"], vm.TeleportTargets);
        Assert.Equal("Alex", vm.TeleportTarget);
        s.Values[("player:Alex", "Pos")] = ScriptedSession.Node("""{"t":"list","v":[{"t":"double","v":"1.5"},{"t":"double","v":"70.0"},{"t":"double","v":"2.5"}]}""");
        s.Values[("player:Alex", "Dimension")] = ScriptedSession.Node("""{"t":"string","v":"minecraft:overworld"}""");
        Assert.True(await vm.GoToPlayerAsync());
        Assert.Equal(["1.5", "70", "2.5"], s.Sent.Single(x => x.Op == "set").Value!.Items!.Select(i => i.Scalar));
    }

    [Fact]
    public async Task SavedSpotsLiveInTheAppSettingsPerWorldNeverInTheGame()
    {
        var (vm, s, prefs) = Make(info: """{"world":"New World","players":2}""");
        await vm.RefreshListsAsync();
        Assert.Equal("New World", vm.WorldKey);
        vm.NewSpotName = "Base";
        int requestsBefore = s.Sent.Count(x => x.Op is "set" or "add" or "delete");
        Assert.True(vm.SaveSpot());
        Assert.Equal(requestsBefore, s.Sent.Count(x => x.Op is "set" or "add" or "delete"));   // nothing written to the game
        var spot = Assert.Single(vm.Spots);
        Assert.Equal(new SavedSpot("New World", "Base", "minecraft:overworld", 120.5, 64, -12.5, 90, 12), spot);
        Assert.Contains(spot, prefs.Spots);
        Assert.Equal("/tp Steve 120.5 64 -12.5 90 12", vm.SpotCommand(spot));

        // another world does not see it
        var (other, _, _) = Make(info: """{"world":"Other"}""");
        await other.RefreshListsAsync();
        Assert.Empty(other.Spots);

        vm.DeleteSpot(spot);
        Assert.Empty(vm.Spots);
        Assert.Empty(prefs.Spots);
    }

    [Fact]
    public async Task WithoutTheInfoOpSpotsAreKeptPerConnection()
    {
        var (vm, _, _) = Make();
        await vm.RefreshListsAsync();
        Assert.Equal("127.0.0.1:25599", vm.WorldKey);
    }

    [Fact]
    public void EffectLevelIsTheVisibleLevel()
    {
        var (vm, _, _) = Make();
        vm.AddEffectText = "Speed";
        vm.AddEffectLevel = "2";
        vm.AddEffectSeconds = "30";
        Assert.Equal("Speed II", vm.AddEffectLevelHint);
        Assert.Equal("/effect give Steve minecraft:speed 30 1", vm.AddEffectCommand);
        vm.AddEffectInfinite = true;
        vm.AddEffectParticles = false;
        Assert.Equal("/effect give Steve minecraft:speed infinite 1 true", vm.AddEffectCommand);
        vm.AddEffectText = "nope";
        Assert.Null(vm.AddEffectCommand);
    }

    [Fact]
    public void EffectRowsCopyTheirOwnCommand()
    {
        var (vm, _, _) = Make(Snap.Replace("\"Health\"", """
            "active_effects":{"t":"list","v":[{"t":"compound","v":{"id":{"t":"string","v":"minecraft:speed"},"amplifier":{"t":"byte","v":1},"duration":{"t":"int","v":2400},"show_particles":{"t":"byte","v":1}}}]},"Health"
            """.Trim()));
        Assert.Equal("/effect give Steve minecraft:speed 120 1", vm.Effects.Single().Command);
        Assert.Equal("/gamemode creative Steve", vm.GameModeCommand);
        Assert.Equal("/xp set Steve 12 levels", vm.XpCommand);
    }

    [Fact]
    public void EmptyStateAndSkeleton()
    {
        var vm = new PlayerSettingsViewModel(new ScriptedSession());
        Assert.True(vm.ShowEmptyState);
        Assert.False(vm.IsLoading);
        vm.Phase = ConnectionPhase.Attaching;
        Assert.Equal("Attaching to Minecraft", vm.Notice);
        Assert.False(vm.ShowConnectActions);   // no Attach button while it is already attaching
        vm.Phase = ConnectionPhase.Connected;
        vm.IsConnected = true;
        vm.SetRoots(["player:Steve"]);
        Assert.Null(vm.Notice);
        Assert.True(vm.IsLoading);              // first read pending: skeleton, not a message
        Assert.False(vm.ShowEmptyState);
        vm.ApplySnapshot(ScriptedSession.Node(Snap), DateTime.UtcNow);
        Assert.False(vm.IsLoading);
        Assert.True(vm.ShowContent);
        vm.IsConnected = false;
        Assert.False(vm.ShowContent);
        Assert.True(vm.ShowEmptyState);
    }

    [Fact]
    public void NumberFieldsHaveUnitsAndSteps()
    {
        var (vm, _, _) = Make();
        Assert.Equal("levels", vm.XpLevelField.Unit);
        Assert.Equal("blocks", vm.PosX.Unit);
        Assert.Equal(20, vm.AirField.Number!.Step);
        Assert.True(vm.HealthField.Nudge(-1));
        Assert.Equal("16", vm.HealthField.Text);
    }
}

public class WorldRound2Tests
{
    private static WorldSettingsViewModel Make(string json, out ScriptedSession s)
    {
        s = new ScriptedSession();
        var vm = new WorldSettingsViewModel(s) { IsConnected = true };
        vm.SetRoots(["world:minecraft:overworld"]);
        vm.ApplySnapshot(ScriptedSession.Node(json), DateTime.UtcNow.AddSeconds(-5));
        return vm;
    }

    private const string World = """
        {"t":"compound","v":{
          "gamerules":{"t":"compound","v":{"keep_inventory":{"t":"byte","v":1},"advance_weather":{"t":"byte","v":1}}},
          "time":{"t":"compound","v":{"gameTime":{"t":"long","v":"100"},"clock":{"t":"string","v":"minecraft:overworld"},
             "clocks":{"t":"compound","v":{"minecraft:overworld":{"t":"compound","v":{"totalTicks":{"t":"long","v":"98000"}}}}}}},
          "weather":{"t":"compound","v":{"clearWeatherTime":{"t":"int","v":0},"raining":{"t":"byte","v":1},"rainTime":{"t":"int","v":9999},
             "thundering":{"t":"byte","v":0},"thunderTime":{"t":"int","v":9999},"state":{"t":"string","v":"rain"},"duration":{"t":"int","v":4900}}},
          "spawn":{"t":"compound","v":{"x":{"t":"int","v":0},"y":{"t":"int","v":-60},"z":{"t":"int","v":0},"yaw":{"t":"float","v":0.0},"pitch":{"t":"float","v":0.0}}},
          "worldborder":{"t":"compound","v":{"size":{"t":"double","v":"1000.0"},"centerX":{"t":"double","v":"0.5"},"centerZ":{"t":"double","v":"0.0"}}},
          "difficulty":{"t":"string","v":"peaceful"},"difficultyLocked":{"t":"byte","v":0}}}
        """;

    [Fact]
    public void MoonPhaseComesFromTheOverworldClock()
    {
        var vm = Make(World, out _);
        Assert.Equal(4, vm.DayNumber);                 // 98000 / 24000
        Assert.Equal("New moon", vm.MoonPhaseText);
        Assert.Equal(4, vm.MoonPhase);
    }

    [Fact]
    public void WeatherCountsDownFromTheAgentsDuration()
    {
        var vm = Make(World, out _);
        Assert.Equal(4900, vm.WeatherRemaining);
        Assert.Equal("4:05", vm.WeatherCountdown);
        Assert.Equal("Raining, stops in 4:05", vm.WeatherSummary);
        vm.ApplySnapshot(ScriptedSession.Node(World.Replace("\"duration\":{\"t\":\"int\",\"v\":4900}", "\"duration\":{\"t\":\"int\",\"v\":4880}")), DateTime.UtcNow);
        Assert.Equal("Raining, stops in 4:04", vm.WeatherSummary);
    }

    [Fact]
    public void FrozenWeatherSaysSo()
    {
        var vm = Make(World.Replace("\"advance_weather\":{\"t\":\"byte\",\"v\":1}", "\"advance_weather\":{\"t\":\"byte\",\"v\":0}"), out _);
        Assert.Contains("weather cycle is off", vm.WeatherSummary);
    }

    [Fact]
    public async Task PickingALengthUsesTheDurationPath()
    {
        var vm = Make(World, out var s);
        vm.SelectedDuration = WeatherCatalog.Durations.Single(d => d.Ticks == 6000);
        await Task.Yield();
        Assert.Equal([("weather.state", "rain"), ("weather.duration", "6000")], s.Sets());
        Assert.Equal("/weather rain 6000", vm.WeatherCommand);
    }

    [Fact]
    public void CommandsForEveryCard()
    {
        var vm = Make(World, out _);
        Assert.Equal("/time set 2000", vm.TimeCommand);
        Assert.Equal("/difficulty peaceful", vm.DifficultyCommand);
        Assert.Equal("/setworldspawn 0 -60 0 0 0", vm.SpawnCommand);
        Assert.Equal("/worldborder set 1000\n/worldborder center 0.5 0", vm.BorderCommand);
        Assert.Equal("/gamerule keep_inventory true", vm.RuleGroups.SelectMany(g => g.Rows).Single(r => r.Id == "keep_inventory").Command);
    }

    [Fact]
    public void PeacefulWarnsThatMonstersVanish()
    {
        var vm = Make(World, out _);
        Assert.Contains("disappears right away", vm.DifficultyNote);
        vm.ApplySnapshot(ScriptedSession.Node(World.Replace("\"v\":\"peaceful\"", "\"v\":\"hard\"")), DateTime.UtcNow);
        Assert.Null(vm.DifficultyNote);
    }

    [Fact]
    public void NumberFieldsNudgeAndShowUnits()
    {
        var vm = Make(World, out _);
        Assert.Equal("blocks", vm.SpawnX.Unit);
        Assert.Equal("blocks", vm.BorderCenterX.Unit);
        Assert.True(vm.DayTimeField.Nudge(1, shift: true));
        Assert.Equal("3000", vm.DayTimeField.Text);   // one in-game hour
    }
}
