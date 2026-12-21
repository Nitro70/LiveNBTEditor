using System.Diagnostics;
using System.IO;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using LiveNBT.Tests.Fakes;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>
/// Round 2 regression tests for the connection, session, undo, watch and refresh bugs (A1 to A23),
/// driving the real <see cref="MainViewModel"/> and <see cref="WsClient"/> against an in-process
/// <see cref="FakeAgent"/>.
/// </summary>
public class ConnectionRegressionTests
{
    private static MainViewModel NewVm(FakeAgent agent, string? token = null, string name = "test") =>
        new(new ProfileStore(TempDir())) { SelectedProfile = new Profile(name, "127.0.0.1", agent.Port, token ?? agent.Token), PersistProfiles = false };

    internal static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "livenbt-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(20);
        }
    }

    private static async Task DropAsync(FakeAgent agent, MainViewModel vm)
    {
        agent.KickAll();
        await Until(() => !vm.IsConnected);
    }

    // ---------- A1: undo across a world switch ----------

    [Fact]
    public async Task A1_reconnect_to_the_same_session_keeps_undo()
    {
        await using var agent = FakeAgent.Create("Steve");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        Assert.True(vm.IsConnected, vm.Status);
        Assert.True(await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "30"));

        await DropAsync(agent, vm);
        await vm.ConnectAsync(silentRetry: true);   // what the retry timer runs
        Assert.True(vm.IsConnected, vm.Status);
        Assert.True(vm.CanUndo);                     // same world: a network blip keeps history
        await vm.UndoAsync();
        Assert.Equal("12", agent.GetScalar("Steve", "XpLevel"));
    }

    [Fact]
    public async Task A1_reconnect_to_a_different_world_clears_undo_and_never_writes_the_old_world_into_it()
    {
        await using var agent = FakeAgent.Create("Steve");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        Assert.True(await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "30"));   // world A: 12 -> 30
        await vm.ToggleWatchAsync(vm.TreeRoot.FindByPath("Health")!);

        await DropAsync(agent, vm);
        agent.SwitchWorld("World B", "bbbb0002");          // same port and token, new session
        agent.SetScalar("Steve", "XpLevel", "int", 77);
        await vm.ConnectAsync(silentRetry: true);
        Assert.True(vm.IsConnected, vm.Status);
        Assert.Equal("World B", vm.WorldName);
        Assert.False(vm.CanUndo);
        Assert.Empty(vm.Watches);

        await vm.UndoAsync();
        Assert.Equal("Nothing to undo", vm.Status);
        Assert.Equal("77", agent.GetScalar("Steve", "XpLevel"));   // world B untouched
        Assert.NotNull(vm.TreeRoot);                                 // the same player reopened in the new world
        Assert.Equal("77", vm.TreeRoot!.FindByPath("XpLevel")!.ValueText);
    }

    [Fact]
    public async Task A1_old_agent_without_session_keeps_undo_unless_the_dimensions_changed()
    {
        await using var agent = FakeAgent.Create("Steve");
        agent.Legacy = true;
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        Assert.Null(vm.SessionId);
        Assert.True(await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "30"));

        await DropAsync(agent, vm);
        await vm.ConnectAsync(silentRetry: true);
        Assert.True(vm.CanUndo);             // nothing tells the worlds apart: today's behaviour

        await DropAsync(agent, vm);
        agent.Worlds.Remove("minecraft:the_end");   // a clearly different world (other dimensions)
        await vm.ConnectAsync(silentRetry: true);
        Assert.True(vm.IsConnected, vm.Status);
        Assert.False(vm.CanUndo);
    }

    [Theory]
    [InlineData(false, null, null, "a:1", "s1", SessionDecision.First)]
    [InlineData(true, "a:1", "s1", "a:1", "s1", SessionDecision.Same)]
    [InlineData(true, "a:1", "s1", "a:1", "s2", SessionDecision.Changed)]
    [InlineData(true, "a:1", null, "a:1", "s2", SessionDecision.Changed)]
    [InlineData(true, "a:1", "s1", "a:1", null, SessionDecision.Changed)]
    [InlineData(true, "a:1", null, "a:1", null, SessionDecision.LegacySame)]
    [InlineData(true, "a:1", "s1", "b:2", "s1", SessionDecision.Changed)]
    public void A1_session_decision(bool baseline, string? prevEndpoint, string? prevSession, string endpoint, string? session, SessionDecision expected)
    {
        string[] worlds = ["minecraft:overworld"];
        Assert.Equal(expected, MainViewModel.DecideSession(baseline, prevEndpoint, prevSession, worlds, endpoint, session, worlds));
    }

    // ---------- A2: watches survive a reconnect ----------

    [Fact]
    public async Task A2_watches_are_resubscribed_after_a_reconnect()
    {
        await using var agent = FakeAgent.Create("Steve");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.ToggleWatchAsync(vm.TreeRoot!.FindByPath("Health")!);
        Assert.Single(vm.Watches);
        Assert.Equal(1, agent.Count("watch"));

        await DropAsync(agent, vm);
        Assert.Equal(WatchState.Paused, vm.Watches[0].State);
        await vm.ConnectAsync(silentRetry: true);
        Assert.Single(vm.Watches);
        Assert.Equal(2, agent.Count("watch"));                 // re-sent to the new socket
        Assert.Equal(WatchState.Live, vm.Watches[0].State);
    }

    [Fact]
    public async Task A2_a_watch_the_game_refuses_after_reconnect_stays_listed_as_gone()
    {
        await using var agent = FakeAgent.Create("Steve");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.ToggleWatchAsync(vm.TreeRoot!.FindByPath("Score")!);
        await DropAsync(agent, vm);
        agent.SetScalar("Steve", "Score", "int", 1);
        var steve = agent.Players["Steve"]["v"]!.AsObject();
        steve.Remove("Score");                                 // the key vanished meanwhile
        await vm.ConnectAsync(silentRetry: true);
        Assert.Single(vm.Watches);
        Assert.Equal(WatchState.Gone, vm.Watches[0].State);
        Assert.Contains("not there", vm.Watches[0].StateText);
    }

    // ---------- A3: wrong token ----------

    [Fact]
    public async Task A3_a_wrong_token_stops_retrying_and_offers_fix_token()
    {
        await using var agent = FakeAgent.Create("Steve");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        Assert.True(vm.IsConnected);

        await DropAsync(agent, vm);
        Assert.Equal(RetryMode.Reconnecting, vm.RetryState);   // the drop started reconnecting
        agent.Token = "regenerated";                           // config deleted, new token
        await vm.ConnectAsync(silentRetry: true);
        Assert.False(vm.IsConnected);
        Assert.Equal(ConnectionPhase.AuthFailed, vm.Phase);
        Assert.Equal(RetryMode.None, vm.RetryState);           // no silent loop
        Assert.Null(vm.NextRetryAt);
        Assert.Equal(ShellPrimaryAction.FixToken, vm.PrimaryAction);
        Assert.Equal("Fix token", vm.PrimaryActionText);
        Assert.Contains("different access key", vm.Status);
        Assert.Equal(ErrorAction.FixToken, vm.LastError!.Action);
    }

    // ---------- A4: start before the game ----------

    [Fact]
    public async Task A4_startup_auto_connect_waits_for_minecraft_and_connects_when_it_is_up()
    {
        await using var agent = FakeAgent.Create("Steve");
        int port = agent.Port;
        agent.StopListening();                                  // game not started yet
        var vm = NewVm(agent);
        await vm.ConnectAsync(waitIfUnavailable: true);        // what the shell runs at startup
        Assert.False(vm.IsConnected);
        Assert.Equal(ConnectionPhase.Waiting, vm.Phase);
        Assert.Equal("Waiting for Minecraft", vm.PhaseText);
        Assert.NotNull(vm.NextRetryAt);
        Assert.Equal(ShellPrimaryAction.StopReconnecting, vm.PrimaryAction);

        await vm.RetryNowAsync();                              // still down: keeps waiting, backs off
        Assert.Equal(ConnectionPhase.Waiting, vm.Phase);
        Assert.Equal(1, vm.RetryAttempt);

        agent.Start(port);                                     // the world opened
        await vm.RetryNowAsync();
        Assert.True(vm.IsConnected, vm.Status);
        Assert.Equal(ConnectionPhase.Connected, vm.Phase);
        Assert.Equal(RetryMode.None, vm.RetryState);
    }

    [Fact]
    public void B1_phase_table()
    {
        Assert.Equal(ConnectionPhase.Connected, MainViewModel.PhaseFor(true, false, false, false, false, RetryMode.None));
        Assert.Equal(ConnectionPhase.Connecting, MainViewModel.PhaseFor(false, false, false, true, false, RetryMode.None));
        Assert.Equal(ConnectionPhase.Waiting, MainViewModel.PhaseFor(false, false, false, true, true, RetryMode.Waiting));   // a background try does not flash Connecting
        Assert.Equal(ConnectionPhase.Reconnecting, MainViewModel.PhaseFor(false, false, false, false, false, RetryMode.Reconnecting));
        Assert.Equal(ConnectionPhase.AuthFailed, MainViewModel.PhaseFor(false, false, true, false, false, RetryMode.None));
        Assert.Equal(ConnectionPhase.Disconnected, MainViewModel.PhaseFor(false, false, false, false, false, RetryMode.None));
    }

    // ---------- A22 / C3: connect timeout and cancel ----------

    [Fact]
    public async Task A22_connect_times_out_instead_of_hanging()
    {
        using var silent = new SilentListener();
        var vm = new MainViewModel(new ProfileStore(TempDir()))
        {
            SelectedProfile = new Profile("lan", "127.0.0.1", silent.Port, "t"), PersistProfiles = false,
            ConnectTimeout = TimeSpan.FromSeconds(1),
        };
        var sw = Stopwatch.StartNew();
        await vm.ConnectAsync();
        sw.Stop();
        Assert.False(vm.IsConnected);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"took {sw.Elapsed}");
        Assert.Equal(ConnectFailure.Timeout, vm.LastFailure);
        Assert.Contains("did not answer", vm.Status);
    }

    [Fact]
    public async Task A22_connect_can_be_cancelled_and_the_primary_action_is_cancel_meanwhile()
    {
        using var silent = new SilentListener();
        var vm = new MainViewModel(new ProfileStore(TempDir()))
        {
            SelectedProfile = new Profile("lan", "127.0.0.1", silent.Port, "t"), PersistProfiles = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        var sw = Stopwatch.StartNew();
        Task connecting = vm.ConnectAsync();
        await Task.Delay(200);
        Assert.Equal(ConnectionPhase.Connecting, vm.Phase);
        Assert.Equal(ShellPrimaryAction.Cancel, vm.PrimaryAction);   // C3
        vm.CancelConnect();
        await connecting;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.Equal(ConnectFailure.Cancelled, vm.LastFailure);
        Assert.Equal(ConnectionPhase.Disconnected, vm.Phase);
        Assert.Equal(RetryMode.None, vm.RetryState);
    }

    // ---------- A9: the game discards an edit ----------

    [Fact]
    public async Task A9_an_edit_the_game_discards_shows_as_reverted_not_success()
    {
        await using var agent = FakeAgent.Create("Steve");
        agent.DiscardPaths.Add("Score");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        NodeViewModel score = vm.TreeRoot!.FindByPath("Score")!;
        Assert.True(await vm.CommitEditAsync(score, "999"));
        Assert.Equal("warn", score.Flash);
        Assert.True(vm.LastEditReverted);
        Assert.Equal("240", score.ValueText);                  // shows what the game really has
        Assert.Contains("did not keep", vm.Status);
        Assert.False(vm.CanUndo);                              // nothing changed, nothing to undo

        NodeViewModel xp = vm.TreeRoot.FindByPath("XpLevel")!;
        Assert.True(await vm.CommitEditAsync(xp, "30"));
        Assert.Equal("ok", xp.Flash);
        Assert.False(vm.LastEditReverted);
    }

    [Theory]
    [InlineData(NbtType.Float, "0.1", "0.1", true)]
    [InlineData(NbtType.Float, "0.1", "0.10000000149011612", true)]
    [InlineData(NbtType.Double, "1.5", "1.50", true)]
    [InlineData(NbtType.Int, "30", "12", false)]
    [InlineData(NbtType.Byte, "1", "1", true)]
    [InlineData(NbtType.Double, "1.5", "1.25", false)]
    public void A9_readback_compares_numbers_numerically(NbtType type, string sent, string back, bool same) =>
        Assert.Equal(same, MainViewModel.SameScalar(new NbtNode(type) { Scalar = sent }, new NbtNode(type) { Scalar = back }));

    // ---------- A10: players leaving and joining ----------

    [Fact]
    public async Task A10_roots_push_marks_a_player_who_left_and_reloads_when_they_return()
    {
        await using var agent = FakeAgent.Create("Steve", "Alex");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.LoadRootByIdAsync("player:Steve");
        Assert.False(vm.IsTreeOffline);

        await agent.LeaveAsync("Steve");                       // pushes roots
        await Until(() => vm.IsTreeOffline);
        Assert.DoesNotContain("player:Steve", vm.Roots);
        Assert.Contains("Steve left the game", vm.OfflineText);
        Assert.False(await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "5"));   // edits off
        Assert.Contains("not in the game", vm.Status);

        await agent.JoinAsync("Steve");
        await Until(() => !vm.IsTreeOffline);
        Assert.Contains("player:Steve", vm.Roots);
        Assert.Equal("player:Steve", vm.SelectedRoot);   // the picker comes back to Steve, not the fallback
    }

    [Fact]
    public async Task A10_without_pushes_the_roots_poll_notices_the_leave()
    {
        await using var agent = FakeAgent.Create("Steve", "Alex");
        agent.Legacy = true;
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.LoadRootByIdAsync("player:Steve");
        await agent.LeaveAsync("Steve", push: false);
        Assert.False(vm.IsTreeOffline);
        await vm.PingAsync();                                  // the shell's 2 s roots poll
        Assert.True(vm.IsTreeOffline);
        Assert.False(vm.HasRootsPush);
    }

    [Fact]
    public async Task A10_a_failed_tree_refresh_for_an_offline_player_marks_it_offline()
    {
        await using var agent = FakeAgent.Create("Steve", "Alex");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.LoadRootByIdAsync("player:Steve");
        await agent.LeaveAsync("Steve", push: false);
        await vm.RefreshTreeAsync();
        Assert.True(vm.IsTreeOffline);
    }

    // ---------- A17: the attached profile is saved ----------

    [Fact]
    public async Task A17_the_attached_profile_is_saved_after_it_connects()
    {
        await using var agent = FakeAgent.Create("Steve");
        string dir = TempDir();
        var vm = new MainViewModel(new ProfileStore(dir));
        var attached = new Profile(MainViewModel.AttachedProfileName, "127.0.0.1", agent.Port, agent.Token);
        vm.Profiles.Add(attached);
        vm.SelectedProfile = attached;
        await vm.ConnectAsync();
        Assert.True(vm.IsConnected);
        var reloaded = new ProfileStore(dir).Load();
        Assert.Contains(reloaded, p => p.Name == MainViewModel.AttachedProfileName && p.Port == agent.Port);
    }

    // ---------- A19 / C34: watching the root or a huge subtree ----------

    [Fact]
    public async Task A19_the_root_cannot_be_watched_and_too_large_is_explained()
    {
        await using var agent = FakeAgent.Create("Steve");
        agent.WatchBudget = 2;
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        NodeViewModel root = vm.TreeRoot!;
        Assert.False(root.CanWatch);
        Assert.NotNull(root.WatchBlockedReason);
        await vm.ToggleWatchAsync(root);
        Assert.Equal(0, agent.Count("watch"));                 // never sent
        Assert.Empty(vm.Watches);

        await vm.ToggleWatchAsync(root.FindByPath("abilities")!);   // 3 nodes > budget 2: the agent says too_large
        Assert.Empty(vm.Watches);
        Assert.Contains("too big to watch", vm.Status);
    }

    // ---------- A20 / A21 / C10: undo ----------

    [Fact]
    public async Task A20_a_failed_undo_stays_undoable()
    {
        var journal = new UndoJournal();
        bool up = false;
        journal.Record(new UndoEntry("x", () => Task.FromResult(up), () => Task.FromResult(true)));
        Assert.Null(await journal.TryUndoAsync());
        Assert.True(journal.CanUndo);
        up = true;
        Assert.Equal("x", await journal.TryUndoAsync());
        Assert.False(journal.CanUndo);
        Assert.True(journal.CanRedo);
    }

    [Fact]
    public async Task A20_overlapping_undos_run_one_at_a_time()
    {
        var journal = new UndoJournal();
        int inFlight = 0, max = 0;
        var gate = new TaskCompletionSource();
        async Task<bool> Slow()
        {
            max = Math.Max(max, Interlocked.Increment(ref inFlight));
            await gate.Task;
            Interlocked.Decrement(ref inFlight);
            return true;
        }
        journal.Record(new UndoEntry("a", Slow, () => Task.FromResult(true)));
        journal.Record(new UndoEntry("b", Slow, () => Task.FromResult(true)));
        Task<string?> first = journal.TryUndoAsync();
        Task<string?> second = journal.TryUndoAsync();
        await Task.Delay(50);
        Assert.True(journal.IsBusy);
        gate.SetResult();
        Assert.Equal(new string?[] { "b", "a" }, await Task.WhenAll(first, second));
        Assert.Equal(1, max);
    }

    [Fact]
    public async Task A21_repeated_undo_failures_do_not_nest_and_C10_names_the_values()
    {
        await using var agent = FakeAgent.Create("Steve", "Alex");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.LoadRootByIdAsync("player:Steve");
        Assert.True(await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "30"));
        await agent.LeaveAsync("Steve", push: false);          // the inverse will fail
        await vm.UndoAsync();
        await vm.UndoAsync();
        Assert.StartsWith("Undo did not go through", vm.Status);
        Assert.Equal(1, CountOf(vm.Status, "did not go through"));
        Assert.True(vm.CanUndo);                               // still there for when Steve is back

        await agent.JoinAsync("Steve", push: false);
        await vm.UndoAsync();
        Assert.Equal("Undid XpLevel 30 to 12", vm.Status);
        Assert.Equal("12", agent.GetScalar("Steve", "XpLevel"));
    }

    private static int CountOf(string text, string part)
    {
        int n = 0;
        for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }

    // ---------- A23: switching root keeps undo ----------

    [Fact]
    public async Task A23_switching_the_open_root_keeps_undo()
    {
        await using var agent = FakeAgent.Create("Steve", "Alex");
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.LoadRootByIdAsync("player:Steve");
        Assert.True(await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "30"));
        await vm.LoadRootByIdAsync("player:Alex");
        Assert.True(vm.CanUndo);
        await vm.UndoAsync();
        Assert.Equal("12", agent.GetScalar("Steve", "XpLevel"));
    }

    // ---------- C4: the last root per profile ----------

    [Fact]
    public async Task C4_the_last_root_of_a_profile_is_reopened_on_connect()
    {
        await using var agent = FakeAgent.Create("Steve", "Alex");
        var vm = NewVm(agent);
        vm.RememberedRoots["test"] = "player:Alex";
        await vm.ConnectAsync();
        Assert.Equal("player:Alex", vm.TreeRoot?.Root);
    }

    // ---------- B8: session awareness ----------

    [Fact]
    public async Task B8_world_and_versions_come_from_hello_and_info_and_a_different_game_version_warns()
    {
        await using var agent = FakeAgent.Create("Steve");
        agent.Minecraft = "26.5";
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        Assert.Equal("World A", vm.WorldName);
        Assert.Equal("0.7.0", vm.AgentVersion);
        Assert.Equal("26.5", vm.MinecraftVersion);
        Assert.Equal("client", vm.GameSide);
        Assert.True(vm.VersionMismatch);
        Assert.Contains("26.5", vm.VersionWarning);
        Assert.Equal("Steve in World A", vm.SessionTitle);    // C2 title
    }

    [Fact]
    public async Task B8_an_old_agent_reports_nothing_and_nothing_warns()
    {
        await using var agent = FakeAgent.Create("Steve");
        agent.Legacy = true;
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        Assert.True(vm.IsConnected);
        Assert.Null(vm.WorldName);
        Assert.Null(vm.MinecraftVersion);
        Assert.False(vm.VersionMismatch);
    }

    // ---------- B23 / C11: diagnostics and activity ----------

    [Fact]
    public async Task B23_diagnostics_has_versions_and_errors_but_never_the_token()
    {
        await using var agent = FakeAgent.Create("Steve");
        agent.Token = "supersecret-token-123";
        var vm = NewVm(agent);
        await vm.ConnectAsync();
        await vm.CommitEditAsync(vm.TreeRoot!.FindByPath("XpLevel")!, "notanumber");
        string text = vm.BuildDiagnostics();
        Assert.Contains("Agent: 0.7.0", text);
        Assert.Contains("Minecraft: 26.4.1", text);
        Assert.Contains("World: World A", text);
        Assert.Contains("Connection: Connected", text);
        Assert.DoesNotContain("supersecret-token-123", text);
        Assert.Contains(vm.Activity, a => a.Message.Contains("whole number"));
    }

    [Fact]
    public void C11_activity_keeps_the_last_100_messages_newest_first()
    {
        var vm = new MainViewModel(new ProfileStore(TempDir()));
        for (int i = 0; i < 130; i++) vm.Status = $"message {i}";
        Assert.Equal(MainViewModel.ActivityCap, vm.Activity.Count);
        Assert.Equal("message 129", vm.Activity[0].Message);
        Assert.Matches(@"^\d\d:\d\d:\d\d$", vm.Activity[0].TimeText);
    }
}
