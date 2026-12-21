using System.ComponentModel;
using System.Globalization;
using LiveNBT.App.Inventory;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>Round 3 integration follow-ups: the wait for a world in the shell's state machine, the
/// attach steps on the Connection page, Detect over every game folder, and inventory undo.</summary>
public class IntegrationFollowupTests
{
    private static MainViewModel NewVm() =>
        new(new ProfileStore(ConnectionRegressionTests.TempDir())) { PersistProfiles = false };

    // ---------- the attach's background wait for a world ----------

    [Fact]
    public void PhaseFor_waiting_for_world_sits_between_connecting_and_the_retry_states()
    {
        Assert.Equal(ConnectionPhase.WaitingForWorld,
            MainViewModel.PhaseFor(false, false, false, false, false, RetryMode.None, waitingForWorld: true));
        Assert.Equal(ConnectionPhase.WaitingForWorld,
            MainViewModel.PhaseFor(false, false, false, false, false, RetryMode.Waiting, waitingForWorld: true));
        Assert.Equal(ConnectionPhase.Connected,
            MainViewModel.PhaseFor(true, false, false, false, false, RetryMode.None, waitingForWorld: true));
        Assert.Equal(ConnectionPhase.Attaching,
            MainViewModel.PhaseFor(false, true, false, false, false, RetryMode.None, waitingForWorld: true));
        Assert.Equal(ConnectionPhase.Connecting,
            MainViewModel.PhaseFor(false, false, false, true, false, RetryMode.None, waitingForWorld: true));
        // the old overload never reports it
        Assert.Equal(ConnectionPhase.Disconnected, MainViewModel.PhaseFor(false, false, false, false, false, RetryMode.None));
    }

    [Fact]
    public async Task Waiting_for_a_world_is_a_shell_state_with_cancel()
    {
        var vm = NewVm();
        Assert.False(vm.ShowAttachProgress);
        vm.PreviewWaitingForWorld();

        Assert.True(vm.IsWaitingForWorld);
        Assert.Equal(ConnectionPhase.WaitingForWorld, vm.Phase);
        Assert.Equal("Waiting for a world", vm.PhaseText);
        Assert.Contains("connects by itself", vm.PhaseDetail);
        Assert.Equal(ShellPrimaryAction.StopWaitingForWorld, vm.PrimaryAction);
        Assert.Equal("Cancel", vm.PrimaryActionText);
        Assert.True(vm.ShowAttachProgress);

        await vm.RunPrimaryActionAsync();

        Assert.False(vm.IsWaitingForWorld);
        Assert.Equal(ConnectionPhase.Disconnected, vm.Phase);
        Assert.Equal(AttachStepState.Skipped, vm.Attach.Steps[AttachProgress.Wait].State);
        Assert.False(vm.ShowAttachProgress);
    }

    [Fact]
    public async Task Disconnect_also_stops_waiting_for_a_world()
    {
        var vm = NewVm();
        vm.PreviewWaitingForWorld();
        await vm.DisconnectAsync();
        Assert.False(vm.IsWaitingForWorld);
        Assert.Equal(ConnectionPhase.Disconnected, vm.Phase);
    }

    // ---------- attach steps on the Connection page ----------

    [Fact]
    public void Attach_progress_reports_running_and_failed_with_change_notifications()
    {
        var p = new AttachProgress();
        var raised = new List<string?>();
        p.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.False(p.IsRunning);
        Assert.False(p.HasFailed);

        p.Start(AttachProgress.Find, "Looking");
        Assert.True(p.IsRunning);
        Assert.Contains(nameof(AttachProgress.IsRunning), raised);

        p.Fail(AttachProgress.Find, "No running Minecraft found.");
        Assert.False(p.IsRunning);
        Assert.True(p.HasFailed);
        Assert.Contains(nameof(AttachProgress.HasFailed), raised);

        p.Reset();
        Assert.False(p.HasFailed);
    }

    [Fact]
    public void A_failed_attach_stays_visible_until_the_next_one()
    {
        var vm = NewVm();
        vm.Attach.Start(AttachProgress.Find, "Looking for Minecraft on this PC");
        Assert.True(vm.ShowAttachProgress);
        vm.Attach.Fail(AttachProgress.Find, "No running Minecraft found.");
        Assert.True(vm.ShowAttachProgress);   // the failed step and its reason stay on screen
        vm.Attach.Reset();
        Assert.False(vm.ShowAttachProgress);
    }

    // ---------- Detect on the Connection page ----------

    [Fact]
    public void Detect_saves_one_profile_per_found_game()
    {
        var vm = NewVm();
        var one = new FoundGameConfig("Minecraft Launcher: .minecraft", @"C:\x\config\livenbt.json", 25570, "aaa", false);
        Profile p = vm.UseDetectedConfig(one, onlyOneFound: true);
        Assert.Equal(MainViewModel.DetectedProfileName, p.Name);
        Assert.Equal(("127.0.0.1", 25570, "aaa"), (p.Host, p.Port, p.Token));
        Assert.Same(p, vm.SelectedProfile);

        // detecting again updates the same profile instead of adding a copy
        vm.UseDetectedConfig(one with { Token = "bbb" }, onlyOneFound: true);
        Assert.Single(vm.Profiles, x => x.Name == MainViewModel.DetectedProfileName);
        Assert.Equal("bbb", vm.SelectedProfile!.Token);

        // with several games each gets its own name
        var prism = new FoundGameConfig("Prism: Fabulously Vanilla", @"C:\p\config\livenbt.json", 25571, "ccc", true);
        Profile q = vm.UseDetectedConfig(prism, onlyOneFound: false);
        Assert.Equal("Prism: Fabulously Vanilla (detected)", q.Name);
        Assert.Equal(2, vm.Profiles.Count(x => x.Name.EndsWith("(detected)", StringComparison.Ordinal)));
    }

    // ---------- inventory Apply and Clear in the shared undo history ----------

    /// <summary>A game with a slot table and the shared history, like MainViewModel.</summary>
    private sealed class GameWithHistory : IServerSession, IUndoRecorder
    {
        public readonly Dictionary<int, (string Id, int Count)?> Slots = new() { [0] = ("minecraft:stone", 3) };
        public readonly UndoJournal Journal = new();

        public void RecordUndo(UndoEntry entry) => Journal.Record(entry);

        public Task<ServerMessage> RequestAsync(string op, string? root = null, string? path = null, NbtNode? value = null)
        {
            if (op == "get")
            {
                var children = new List<KeyValuePair<string, NbtNode>>();
                foreach (int n in InventoryRegions.SlotOrder)
                    children.Add(new(n.ToString(CultureInfo.InvariantCulture),
                        Slots.TryGetValue(n, out var s) && s is { } v ? Item(v.Id, v.Count) : new NbtNode(NbtType.Compound) { Children = [] }));
                return Task.FromResult(new ServerMessage { Ok = true, Value = new NbtNode(NbtType.Compound) { Children = children } });
            }
            Assert.StartsWith("slot.", path);   // the agent's inventory path form
            int slot = int.Parse(path!["slot.".Length..], CultureInfo.InvariantCulture);
            Slots[slot] = op == "delete" ? null : (value!.Child("id")!.Scalar!, int.Parse(value.Child("count")!.Scalar!, CultureInfo.InvariantCulture));
            return Task.FromResult(new ServerMessage { Ok = true });
        }
    }

    private static NbtNode Item(string id, int count) => new(NbtType.Compound)
    {
        Children = [new("id", new NbtNode(NbtType.String) { Scalar = id }), new("count", new NbtNode(NbtType.Int) { Scalar = count.ToString(CultureInfo.InvariantCulture) })],
    };

    [Fact]
    public async Task Inventory_apply_is_undoable_and_redoable_through_the_shared_history()
    {
        var game = new GameWithHistory();
        var vm = new InventoryViewModel(game, "inventory:Steve", ["minecraft:stone", "minecraft:diamond"], []);
        await vm.LoadAsync();
        SlotItem slot = vm.Slot(0);
        slot.ItemId = "minecraft:diamond";
        slot.Count = 64;
        Assert.True(await vm.ApplyAsync(slot));
        Assert.Equal(("minecraft:diamond", 64), game.Slots[0]);
        Assert.True(game.Journal.CanUndo);

        string? undid = await game.Journal.TryUndoAsync();
        Assert.Contains("Steve's inventory", undid);
        Assert.Equal(("minecraft:stone", 3), game.Slots[0]);
        await vm.RefreshAsync();
        Assert.Equal("minecraft:stone", slot.ItemId);

        await game.Journal.TryRedoAsync();
        Assert.Equal(("minecraft:diamond", 64), game.Slots[0]);
    }

    [Fact]
    public async Task Inventory_clear_is_undoable_and_an_empty_slot_records_nothing()
    {
        var game = new GameWithHistory();
        var vm = new InventoryViewModel(game, "inventory:Steve", [], []);
        await vm.LoadAsync();

        await vm.ClearAsync(vm.Slot(5));   // already empty: nothing to put back
        Assert.False(game.Journal.CanUndo);

        await vm.ClearAsync(vm.Slot(0));
        Assert.Null(game.Slots[0]);
        Assert.Equal(1, game.Journal.UndoCount);
        await game.Journal.TryUndoAsync();
        Assert.Equal(("minecraft:stone", 3), game.Slots[0]);
    }

    [Fact]
    public async Task Inventory_without_a_history_still_applies()
    {
        // sessions without IUndoRecorder (older call sites, tests) are unaffected
        var session = new NoHistory();
        var vm = new InventoryViewModel(session, "inventory:Steve", [], []);
        await vm.LoadAsync();
        vm.Slot(0).ItemId = "minecraft:dirt";
        Assert.True(await vm.ApplyAsync(vm.Slot(0)));
    }

    private sealed class NoHistory : IServerSession
    {
        public Task<ServerMessage> RequestAsync(string op, string? root = null, string? path = null, NbtNode? value = null) =>
            Task.FromResult(op == "get"
                ? new ServerMessage { Ok = true, Value = new NbtNode(NbtType.Compound) { Children = [] } }
                : new ServerMessage { Ok = true });
    }
}
