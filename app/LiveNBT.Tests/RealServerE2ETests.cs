using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using LiveNBT.App.GameData;
using LiveNBT.App.Inventory;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace LiveNBT.Tests;

/// <summary>Runs only when LIVENBT_E2E is set (host:port:token of a real server with the agent).</summary>
public sealed class RealServerFactAttribute : FactAttribute
{
    public RealServerFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LIVENBT_E2E")))
            Skip = "Needs a real 26.4.1 server with the agent: run tools/e2e/ctl.py, then set LIVENBT_E2E=127.0.0.1:25811:e2e-token and LIVENBT_E2E_CTL=http://127.0.0.1:25899";
    }
}

/// <summary>
/// End to end against a real dedicated server with a real player ("Botty", a bot client) through the
/// app's own view models: MainViewModel for the connection, PlayerSettingsViewModel and
/// WorldSettingsViewModel for the edits, InventoryViewModel for a slot. Each change is checked with the
/// server's own console commands (and, where it can tell, what the player's client was sent). The
/// controller (LIVENBT_E2E_CTL) runs console commands and makes the bot leave, join, or the server restart.
/// Everything runs on one WPF dispatcher thread, like the app.
/// </summary>
public class RealServerE2ETests(ITestOutputHelper output)
{
    private readonly List<(string Name, bool Ok, string Detail)> _checks = [];
    private readonly StringBuilder _log = new();
    private HttpClient _ctl = null!;

    private void Check(string name, bool ok, string detail = "")
    {
        _checks.Add((name, ok, detail));
        string line = (ok ? "PASS " : "FAIL ") + name + (detail.Length > 0 ? $"  [{detail}]" : "");
        _log.AppendLine(line);
    }

    private async Task<(string? Match, string[] Groups)> Console(string cmd, string pattern, int timeout = 10)
    {
        var r = await _ctl.PostAsync("/cmd", new StringContent(JsonSerializer.Serialize(new { cmd, pattern, timeout }), Encoding.UTF8, "application/json"));
        JsonObject o = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        string? match = o["match"]?.GetValue<string>();
        string[] groups = o["groups"]!.AsArray().Select(g => g?.GetValue<string>() ?? "").ToArray();
        return (match, groups);
    }

    private async Task<string> Data(string path)
    {
        var (m, g) = await Console($"data get entity Botty {path}",
            @"Botty has the following entity data: ([^\r\n]*)|(Found no elements matching [^\r\n]*)");
        return m is null ? "(no reply)" : g[0].Length > 0 ? g[0] : g[1];
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static IEnumerable<NodeViewModel> Descendants(NodeViewModel? node)
    {
        if (node is null) yield break;
        yield return node;
        foreach (NodeViewModel c in node.Children ?? [])
            foreach (NodeViewModel d in Descendants(c)) yield return d;
    }

    /// <summary>The tree builds children when a node is opened; open a whole branch.</summary>
    private static void ExpandAll(NodeViewModel? node)
    {
        if (node?.Children is null) return;
        node.IsExpanded = true;
        foreach (NodeViewModel c in node.Children.ToList()) ExpandAll(c);
    }

    /// <summary>The day keeps moving between the write and the console query (20 ticks a second).</summary>
    private static bool NearTicks(string? console, int expected) =>
        int.TryParse(console, out int v) && v >= expected && v - expected <= 60;

    private async Task<JsonObject> BotSince(double since) =>
        (await _ctl.GetFromJsonAsync<JsonObject>($"/bot/summary?since={since.ToString(CultureInfo.InvariantCulture)}"))!;

    private static async Task<bool> Until(Func<bool> cond, int ms = 8000)
    {
        for (int i = 0; i < ms / 100; i++) { if (cond()) return true; await Task.Delay(100); }
        return cond();
    }

    [RealServerFact]
    public void Real_server_end_to_end_through_the_app_view_models()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await RunAsync(); }
                catch (Exception e) { failure = e; }
                finally { dispatcher.InvokeShutdown(); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        string report = _log.ToString();
        output.WriteLine(report);
        if (Environment.GetEnvironmentVariable("LIVENBT_E2E_REPORT") is { Length: > 0 } file) File.WriteAllText(file, report + (failure?.ToString() ?? ""));
        if (failure is not null) throw new Exception("harness crashed:\n" + report, failure);
        Assert.True(_checks.All(c => c.Ok), "failed checks:\n" + string.Join("\n", _checks.Where(c => !c.Ok).Select(c => $"{c.Name} [{c.Detail}]")));
    }

    private async Task RunAsync()
    {
        string[] e2e = Environment.GetEnvironmentVariable("LIVENBT_E2E")!.Split(':');
        string host = e2e[0], token = e2e[2];
        int port = int.Parse(e2e[1], CultureInfo.InvariantCulture);
        _ctl = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("LIVENBT_E2E_CTL") ?? "http://127.0.0.1:25899"), Timeout = TimeSpan.FromMinutes(5) };

        // a known start: Botty in survival with nothing in his inventory and no effects
        await Console("clear Botty", @"Removed \d+ item|No items were found", 5);
        await Console("effect clear Botty", @"Removed every effect|Unable to remove|had no effects|effect", 5);
        await Console("gamemode survival Botty", @"game mode|gamemode|Set ", 5);

        // ---------- connect, hello/info/session ----------
        var main = new MainViewModel(new ProfileStore(ConnectionRegressionTests.TempDir()))
        {
            PersistProfiles = false, AutoReconnect = true,
            SelectedProfile = new Profile("Real server", host, port, token),
        };
        await main.ConnectAsync();
        await Until(() => main.Roots.Contains("player:Botty"));
        Check("connects to the real agent", main.IsConnected && main.Phase == ConnectionPhase.Connected, $"status={main.Status}");
        Check("info: world, versions, side", main.WorldName == "world" && main.MinecraftVersion == "26.4.1" && main.AgentVersion is not null && main.GameSide == "server",
            $"world={main.WorldName} mc={main.MinecraftVersion} agent={main.AgentVersion} side={main.GameSide}");
        string? session1 = main.SessionId;
        Check("session id shown", session1 is { Length: > 0 }, $"session={session1} title={main.SessionTitle}");
        Check("roots list Botty and 3 dimensions", main.Roots.Contains("player:Botty") && main.Roots.Count(r => r.StartsWith("world:")) == 3,
            string.Join(",", main.Roots));
        Check("agent pushes roots", main.HasRootsPush);

        // ---------- wrong token ----------
        var wrong = new MainViewModel(new ProfileStore(ConnectionRegressionTests.TempDir()))
        {
            PersistProfiles = false, SelectedProfile = new Profile("Wrong key", host, port, "not-the-token"),
        };
        await wrong.ConnectAsync();
        Check("wrong token: auth failed state", !wrong.IsConnected && wrong.Phase == ConnectionPhase.AuthFailed && wrong.PrimaryAction == ShellPrimaryAction.FixToken,
            $"phase={wrong.Phase} status={wrong.Status} error={wrong.LastError?.Message}");

        // ---------- player page ----------
        var player = new PlayerSettingsViewModel(main);
        var messages = new List<string>();
        player.Message += (m, k) => messages.Add($"{k}: {m}");
        player.SetRoots(main.Roots);
        player.IsConnected = true;
        player.Phase = main.Phase;
        player.SelectedPlayer = "Botty";
        await player.RefreshListsAsync();
        await player.RefreshAsync();
        Check("player page reads Botty", player.HasData && player.GameMode.Selected == GameModeCatalog.Survival && player.Health > 0,
            $"mode={player.GameModeText} health={player.Health} food={player.Food} notice={player.Notice}");

        double t0 = Now();
        await player.GameMode.SelectAsync(GameModeCatalog.Creative);
        string gm = await Data("playerGameType");
        await Task.Delay(500);
        var seen = await BotSince(t0);
        Check("gamemode creative: console agrees", gm == "1" && player.GameMode.Error is null, $"console={gm} error={player.GameMode.Error}");
        Check("gamemode creative: the player's client was told", seen["gamemodes"]!.AsArray().Any(v => v!.GetValue<double>() == 1.0), seen["gamemodes"]!.ToJsonString());
        t0 = Now();
        await player.GameMode.SelectAsync(GameModeCatalog.Survival);
        gm = await Data("playerGameType");
        await Task.Delay(500);
        seen = await BotSince(t0);
        Check("gamemode back to survival: console and client", gm == "0" && seen["gamemodes"]!.AsArray().Any(v => v!.GetValue<double>() == 0.0),
            $"console={gm} client={seen["gamemodes"]!.ToJsonString()}");

        // health: damage through the console, heal through the app
        await Console("damage Botty 7", @"Applied 7(\.0)? damage to Botty|damage", 5);
        await Task.Delay(300);
        await player.RefreshAsync();
        double hurt = player.Health;
        t0 = Now();
        await player.HealAsync();
        string health = await Data("Health");
        await Task.Delay(400);
        seen = await BotSince(t0);
        Check("heal: console reads full health", health is "20.0f" && hurt < 20, $"before={hurt} console={health}");
        Check("heal: the client got a health update", seen["health"]!.AsArray().Any(h => h![0]!.GetValue<double>() == 20.0), seen["health"]!.ToJsonString());

        // hunger: set 5 through the field, then Feed
        bool foodSet = await player.FoodField.SetAndApplyAsync("5");
        string food = await Data("foodLevel");
        Check("food field set to 5: console agrees", foodSet && food == "5", $"ok={foodSet} console={food} error={player.FoodField.Error}");
        t0 = Now();
        await player.FeedAsync();
        food = await Data("foodLevel");
        string sat = await Data("foodSaturationLevel");
        await Task.Delay(400);
        seen = await BotSince(t0);
        Check("feed: console reads 20 food, 20 saturation", food == "20" && sat == "20.0f", $"food={food} saturation={sat}");
        Check("feed: the client got food 20", seen["health"]!.AsArray().Any(h => h![1]!.GetValue<int>() == 20), seen["health"]!.ToJsonString());

        // effects
        player.AddEffectText = "Speed";
        player.AddEffectLevel = "2";
        player.AddEffectSeconds = "120";
        t0 = Now();
        bool added = await player.AddEffectAsync();
        string effects = await Data("active_effects");
        await Task.Delay(400);
        seen = await BotSince(t0);
        Check("add effect Speed II: console lists it", added && effects.Contains("minecraft:speed") && effects.Contains("amplifier: 1b"),
            $"ok={added} console={effects} note={player.EffectsNote} error={player.AddEffectError}");
        Check("add effect: the client got the effect", seen["effects_added"]!.AsArray().Count > 0, seen["effects_added"]!.ToJsonString());
        Check("player page shows the effect", player.Effects.Any(e => e.Id == "minecraft:speed"), string.Join(",", player.Effects.Select(e => e.Id)));
        t0 = Now();
        bool cleared = await player.ClearEffectsAsync();
        effects = await Data("active_effects");
        await Task.Delay(400);
        seen = await BotSince(t0);
        Check("clear effects: console finds none", cleared && effects.StartsWith("Found no elements", StringComparison.Ordinal), $"ok={cleared} console={effects}");
        Check("clear effects: the client was told", seen["effects_removed"]!.GetValue<int>() > 0, seen.ToJsonString());

        // ---------- world page ----------
        var world = new WorldSettingsViewModel(main);
        world.SetRoots(main.Roots);
        world.IsConnected = true;
        world.Phase = main.Phase;
        world.SelectedDimension = "minecraft:overworld";
        await world.RefreshListsAsync();
        await world.RefreshAsync();
        Check("world page reads the overworld", world.HasData, $"time={world.DayTime} weather={world.Weather.Selected?.Name} rules={world.RulesSummary} notice={world.Notice}");

        TimePreset noon = TimeOfDay.Presets.First(p => p.Key == "noon");
        bool presetOk = await world.SetPresetAsync(noon);
        var (_, tq) = await Console("time query minecraft:day", @"Timeline minecraft:day is at (\d+) tick");
        Check("time preset Noon: /time query minecraft:day is 6000 (plus the ticks since)", presetOk && NearTicks(tq.FirstOrDefault(), 6000), $"ok={presetOk} console={tq.FirstOrDefault()} error={world.DayTimeField.Error}");
        bool exactOk = await world.DayTimeField.SetAndApplyAsync("13000");
        (_, tq) = await Console("time query minecraft:day", @"Timeline minecraft:day is at (\d+) tick");
        Check("exact time 13000: /time query minecraft:day agrees", exactOk && NearTicks(tq.FirstOrDefault(), 13000), $"ok={exactOk} console={tq.FirstOrDefault()} error={world.DayTimeField.Error}");
        var (_, dq) = await Console("time query minecraft:day repetition", @"Timeline minecraft:day has passed (\d+) repetition");
        Check("setting the time keeps the day count", dq.FirstOrDefault() == "0", $"day={dq.FirstOrDefault()}");

        foreach (WeatherKind kind in new[] { WeatherKind.Rain, WeatherKind.Thunder, WeatherKind.Clear })
        {
            WeatherInfo info = WeatherCatalog.Info(kind);
            await world.Weather.SelectAsync(info);
            ServerMessage raw = await main.RequestAsync("get", "world:minecraft:overworld", "weather");
            string rawText = raw.RawValue ?? (raw.Value is { } v ? SnbtWriter.Write(v) : "");
            ServerMessage state = await main.RequestAsync("get", "world:minecraft:overworld", "weather.state");
            string? st = state.Value?.Scalar;
            await world.RefreshAsync();
            Check($"weather {info.Key}: agent reads it back", world.Weather.Error is null && st == info.Key && world.Weather.Selected?.Kind == kind,
                $"state={st} page={world.Weather.Selected?.Key} error={world.Weather.Error} weather={rawText}");
        }

        GameRuleRowViewModel? keep = world.RuleGroups.SelectMany(g => g.Rows).FirstOrDefault(r => r.Id == "keep_inventory");
        Check("game rule keep_inventory listed", keep?.Toggle is not null, world.RulesSummary);
        if (keep?.Toggle is { } toggle)
        {
            await toggle.SetAsync(true);
            var (_, gr) = await Console("gamerule keep_inventory", @"keep_inventory is currently set to:? (\w+)");
            Check("gamerule keep_inventory on: /gamerule agrees", gr.FirstOrDefault() == "true" && toggle.Error is null, $"console={gr.FirstOrDefault()} error={toggle.Error}");
            await world.RefreshAsync();
            Check("rule shows as changed", keep.IsChanged && world.ChangedCount >= 1, $"changed={world.ChangedCount}");
            await keep.ResetAsync();
            (_, gr) = await Console("gamerule keep_inventory", @"keep_inventory is currently set to:? (\w+)");
            Check("gamerule reset: /gamerule reads false", gr.FirstOrDefault() == "false", $"console={gr.FirstOrDefault()}");
        }

        // ---------- inventory ----------
        var inv = new InventoryViewModel(main, "inventory:Botty", main.ItemIds, main.EnchantmentIds);
        await inv.LoadAsync();
        SlotItem slot0 = inv.Slot(0);
        slot0.ItemId = "minecraft:diamond";
        slot0.Count = 5;
        t0 = Now();
        bool applied = await inv.ApplyAsync(slot0);
        string items = await Data("Inventory");
        await Task.Delay(400);
        seen = await BotSince(t0);
        Check("inventory slot 0 = 5 diamonds: console agrees", applied && items.Contains("Slot: 0b") && items.Contains("minecraft:diamond") && items.Contains("count: 5"),
            $"ok={applied} status={inv.Status} console={items}");
        Check("inventory edit: the client got slot updates", seen["slots"]!.GetValue<int>() > 0, seen.ToJsonString());

        SlotItem head = inv.Slot(39);
        head.ItemId = "minecraft:diamond_helmet";
        head.Count = 1;
        bool headOk = await inv.ApplyAsync(head);
        string equipment = await Data("equipment");
        await inv.RefreshAsync();
        Check("armor slot 39 (head): console shows the helmet in equipment.head", headOk && equipment.Contains("head") && equipment.Contains("minecraft:diamond_helmet"),
            $"ok={headOk} status={inv.Status} console={equipment}");
        Check("armor slot 39 reads back in the inventory editor", inv.Slot(39).ItemId == "minecraft:diamond_helmet", $"slot39={inv.Slot(39).ItemId}");
        SlotItem off = inv.Slot(40);
        off.ItemId = "minecraft:shield";
        off.Count = 1;
        bool offOk = await inv.ApplyAsync(off);
        equipment = await Data("equipment");
        Check("offhand slot 40: console shows the shield in equipment.offhand", offOk && equipment.Contains("offhand") && equipment.Contains("minecraft:shield"),
            $"ok={offOk} console={equipment}");

        // undo the slot 0 edit through the shared history (newest first: offhand, head, slot 0)
        await main.UndoAsync(); await main.UndoAsync(); await main.UndoAsync();
        items = await Data("Inventory");
        equipment = await Data("equipment");
        Check("undo x3 empties slot 0, head and offhand again", !items.Contains("minecraft:diamond\"") && !equipment.Contains("diamond_helmet") && !equipment.Contains("shield"),
            $"status={main.Status} inventory={items} equipment={equipment}");
        await main.RedoAsync();
        items = await Data("Inventory");
        Check("redo puts the 5 diamonds back", items.Contains("minecraft:diamond") && items.Contains("count: 5"), $"status={main.Status} console={items}");

        // ---------- error codes reach the app ----------
        var bad = new NbtNode(NbtType.Compound)
        {
            Children = [new("id", new NbtNode(NbtType.String) { Scalar = "minecraft:not_a_real_item" }), new("count", new NbtNode(NbtType.Int) { Scalar = "1" })],
        };
        ServerMessage refused = await main.RequestAsync("set", "inventory:Botty", "slot.0", bad);
        Check("a bad item id is refused with code bad_value and a sentence", !refused.Ok && refused.Code == "bad_value" && (refused.Error ?? "").Contains("nothing was changed"),
            $"code={refused.Code} error={refused.Error}");
        items = await Data("Inventory");
        Check("the refused item did not cost the diamonds in that slot", items.Contains("minecraft:diamond") && items.Contains("count: 5"), $"console={items}");
        ServerMessage noSlot = await main.RequestAsync("get", "player:Botty", "NoSuchKey");
        Check("a missing path has code no_such_path", !noSlot.Ok && noSlot.Code == "no_such_path", $"code={noSlot.Code} error={noSlot.Error}");

        // ---------- watch throttle ----------
        main.SelectedRoot = "world:minecraft:overworld";
        await main.LoadRootAsync();
        main.TreeRoot!.IsExpanded = true;
        NodeViewModel? timeNode = main.TreeRoot.Children?.FirstOrDefault(c => c.Name == "time");
        ExpandAll(timeNode);
        NodeViewModel? gameTime = Descendants(timeNode).FirstOrDefault(n => n.Name == "totalTicks")
                                  ?? Descendants(timeNode).FirstOrDefault(n => n.Name == "gameTime");
        _log.AppendLine("overworld time keys: " + string.Join(",", timeNode?.Children?.Select(c => c.Name) ?? []) + " watching " + gameTime?.Path);
        if (gameTime is not null)
        {
            await main.ToggleWatchAsync(gameTime);
            WatchItemViewModel w = main.Watches.Last();
            int updates = 0;
            w.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(WatchItemViewModel.UpdatedAt)) updates++; };
            await Task.Delay(3000);
            Check("watch time.gameTime: live but throttled to about 4 a second", updates is >= 6 and <= 15, $"updates in 3 s={updates} state={w.StateText}");
            await main.RemoveWatchAsync(w);
        }
        else Check("watch time.gameTime", false, "time.gameTime not in the overworld tree");

        // ---------- the player leaves and comes back ----------
        main.SelectedRoot = "player:Botty";
        await main.LoadRootAsync();
        await _ctl.PostAsync("/bot/leave", null);
        bool offline = await Until(() => main.IsTreeOffline, 10000);
        Check("Botty leaves: editor shows the offline state", offline, $"offline={main.IsTreeOffline} text={main.OfflineText}");
        Check("Botty leaves: roots push drops him", await Until(() => !main.Roots.Contains("player:Botty"), 5000), string.Join(",", main.Roots));
        await player.RefreshAsync();
        Check("Botty leaves: player page says so", player.Notice is not null, $"notice={player.Notice} detail={player.NoticeDetail}");
        await _ctl.PostAsync("/bot/join", null);
        bool back = await Until(() => main.Roots.Contains("player:Botty") && !main.IsTreeOffline, 12000);
        Check("Botty rejoins: roots and the editor recover", back, $"offline={main.IsTreeOffline} roots={string.Join(",", main.Roots)} status={main.Status}");

        // ---------- server restart: a new session clears undo ----------
        bool hadUndo = main.CanUndo;
        await _ctl.PostAsync("/server/restart", null);
        bool reconnected = await Until(() => main.IsConnected && main.SessionId is { } s && s != session1, 120000);
        Check("server restart: the app reconnects by itself", reconnected, $"phase={main.Phase} status={main.Status} retry={main.RetryDetail}");
        Check("server restart: new session id", main.SessionId != session1, $"{session1} -> {main.SessionId}");
        Check("server restart: undo history cleared", hadUndo && !main.CanUndo, $"before={hadUndo} after={main.CanUndo}");

        _log.AppendLine("player page messages: " + string.Join(" | ", messages));
        await main.DisconnectAsync();
    }
}
