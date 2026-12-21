using System.Globalization;
using LiveNBT.App.Inventory;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>Regression tests for the inventory draft model (audit A5, B10, C29 to C32).</summary>
public class InventoryDraftTests
{
    /// <summary>A fake game: slot contents can change between reads, like eating or breaking a tool.</summary>
    private sealed class FakeGame : IServerSession
    {
        public readonly Dictionary<int, (string Id, int Count)?> Slots = new() { [0] = ("minecraft:stone", 1), [1] = ("minecraft:cooked_beef", 32) };
        public readonly List<(string Op, string? Path, NbtNode? Value)> Writes = [];
        public Func<Task>? BeforeGetReply;

        public async Task<ServerMessage> RequestAsync(string op, string? root = null, string? path = null, NbtNode? value = null)
        {
            if (op == "get")
            {
                var snapshot = Snapshot();
                if (BeforeGetReply is { } hook) await hook();
                return new ServerMessage { Ok = true, Value = snapshot };
            }
            Writes.Add((op, path, value));
            int n = int.Parse(path!["slot.".Length..], CultureInfo.InvariantCulture);
            Slots[n] = op == "delete" ? null : (value!.Child("id")!.Scalar!, int.Parse(value.Child("count")!.Scalar!, CultureInfo.InvariantCulture));
            return new ServerMessage { Ok = true };
        }

        private NbtNode Snapshot()
        {
            var children = new List<KeyValuePair<string, NbtNode>>();
            foreach (int n in InventoryRegions.SlotOrder)
            {
                NbtNode item = Slots.TryGetValue(n, out var s) && s is { } v
                    ? Item(v.Id, v.Count)
                    : new NbtNode(NbtType.Compound) { Children = [] };
                children.Add(new(n.ToString(CultureInfo.InvariantCulture), item));
            }
            return new NbtNode(NbtType.Compound) { Children = children };
        }
    }

    private static NbtNode Int(int i) => new(NbtType.Int) { Scalar = i.ToString(CultureInfo.InvariantCulture) };
    private static NbtNode Str(string s) => new(NbtType.String) { Scalar = s };
    private static NbtNode Item(string id, int count) => new(NbtType.Compound) { Children = [new("id", Str(id)), new("count", Int(count))] };

    private static async Task<(FakeGame Game, InventoryViewModel Vm)> Loaded()
    {
        var game = new FakeGame();
        var vm = new InventoryViewModel(game, "inventory:Steve", ["minecraft:stone", "minecraft:diamond"], ["minecraft:sharpness"]);
        await vm.LoadAsync();
        return (game, vm);
    }

    [Fact]
    public async Task Unapplied_edit_survives_selecting_another_slot_and_a_refresh()
    {
        // the audit's proof: this used to revert slot 0 to stone within 2 s, silently
        var (_, vm) = await Loaded();
        SlotItem slot0 = vm.Slot(0);
        vm.SelectedSlot = slot0;
        slot0.ItemId = "minecraft:diamond";
        slot0.Count = 64;
        vm.SelectedSlot = vm.Slot(1);
        await vm.RefreshAsync();

        Assert.Equal("minecraft:diamond", slot0.ItemId);
        Assert.Equal(64, slot0.Count);
        Assert.True(slot0.IsDirty);
        Assert.False(slot0.ChangedInGame);
        Assert.Equal(1, vm.DirtyCount);
    }

    [Fact]
    public async Task Selected_slot_without_edits_follows_the_game()
    {
        // eating food while the slot is selected: the editor used to keep the old count and write it back
        var (game, vm) = await Loaded();
        vm.SelectedSlot = vm.Slot(1);
        game.Slots[1] = ("minecraft:cooked_beef", 31);
        await vm.RefreshAsync();
        Assert.Equal(31, vm.Slot(1).Count);
        Assert.False(vm.Slot(1).IsDirty);
    }

    [Fact]
    public async Task Game_change_during_an_edit_is_flagged_and_not_overwritten()
    {
        var (game, vm) = await Loaded();
        SlotItem beef = vm.Slot(1);
        vm.SelectedSlot = beef;
        beef.Count = 64;                       // user edit
        game.Slots[1] = ("minecraft:cooked_beef", 12);   // the player eats meanwhile
        await vm.RefreshAsync();

        Assert.True(beef.ChangedInGame);
        Assert.Equal(64, beef.Count);          // the edit is kept
        Assert.Equal("Now 12 Cooked Beef", beef.GameValueText);

        bool applied = await vm.ApplyAsync(beef);
        Assert.False(applied);                 // plain Apply refuses to overwrite silently
        Assert.Empty(game.Writes);
        Assert.Contains("changed in the game", vm.Status);

        Assert.True(await vm.ApplyAsync(beef, overwriteGameChange: true));   // "Apply mine"
        Assert.Equal(64, game.Slots[1]!.Value.Count);
        Assert.False(beef.IsDirty);
        Assert.False(beef.ChangedInGame);
    }

    [Fact]
    public async Task Use_game_value_drops_the_edit_and_shows_the_game()
    {
        var (game, vm) = await Loaded();
        SlotItem beef = vm.Slot(1);
        beef.Count = 64;
        game.Slots[1] = null;                  // all eaten
        await vm.RefreshAsync();
        Assert.True(beef.ChangedInGame);
        Assert.Equal("Now empty", beef.GameValueText);
        beef.Revert();
        Assert.True(beef.IsEmpty);
        Assert.False(beef.IsDirty);
        Assert.False(beef.ChangedInGame);
    }

    [Fact]
    public async Task Editing_back_to_the_original_value_is_not_dirty()
    {
        var (_, vm) = await Loaded();
        SlotItem s = vm.Slot(1);
        s.Count = 40;
        Assert.True(s.IsDirty);
        s.Count = 32;
        Assert.False(s.IsDirty);
        Assert.Equal(0, vm.DirtyCount);
    }

    [Fact]
    public async Task Applied_slot_is_not_reverted_by_a_read_that_was_in_flight()
    {
        var (game, vm) = await Loaded();
        SlotItem s = vm.Slot(0);
        s.ItemId = "minecraft:diamond";
        // a refresh reads the old value, and the Apply finishes before that reply is handled
        game.BeforeGetReply = async () =>
        {
            game.BeforeGetReply = null;
            await vm.ApplyAsync(s);
        };
        await vm.RefreshAsync();
        Assert.Equal("minecraft:diamond", s.ItemId);
        Assert.False(s.IsDirty);
        await vm.RefreshAsync();                  // the next read has the applied value
        Assert.Equal("minecraft:diamond", s.ItemId);
    }

    [Fact]
    public async Task Apply_all_sends_every_draft_and_skips_conflicts()
    {
        var (game, vm) = await Loaded();
        vm.Slot(0).Count = 5;
        vm.Slot(9).ItemId = "minecraft:diamond";
        vm.Slot(1).Count = 2;
        game.Slots[1] = ("minecraft:cooked_beef", 30);
        await vm.RefreshAsync();
        await vm.ApplyAllAsync();
        Assert.Equal(2, game.Writes.Count);
        Assert.Contains("Applied 2 slots", vm.Status);
        Assert.Contains("1 changed in game", vm.Status);
        Assert.Equal(1, vm.DirtyCount);           // the conflicted slot is still waiting for a choice
    }

    [Fact]
    public async Task Discard_all_reverts_every_draft()
    {
        var (_, vm) = await Loaded();
        vm.Slot(0).Count = 5;
        vm.Slot(1).ItemId = "";
        vm.DiscardAll();
        Assert.Equal(0, vm.DirtyCount);
        Assert.Equal(1, vm.Slot(0).Count);
        Assert.Equal("minecraft:cooked_beef", vm.Slot(1).ItemId);
    }

    [Fact]
    public async Task Duplicate_goes_to_the_first_empty_main_slot_as_a_draft()
    {
        var (game, vm) = await Loaded();
        SlotItem copy = vm.DuplicateToEmpty(vm.Slot(1))!;
        Assert.Equal(9, copy.SlotNumber);
        Assert.Equal("minecraft:cooked_beef", copy.ItemId);
        Assert.True(copy.IsDirty);
        Assert.Empty(game.Writes);
    }

    [Fact]
    public async Task Emptying_a_draft_then_applying_sends_delete()
    {
        var (game, vm) = await Loaded();
        SlotItem s = vm.Slot(0);
        s.SetDraft(null);
        Assert.True(s.IsDirty);
        await vm.ApplyAsync(s);
        Assert.Equal("delete", game.Writes.Single().Op);
    }

    [Fact]
    public async Task Count_buttons_and_max_stack()
    {
        var (_, vm) = await Loaded();
        SlotItem beef = vm.Slot(1);
        beef.ChangeCount(1);
        Assert.Equal(33, beef.Count);
        beef.FillToMax();
        Assert.Equal(64, beef.Count);
        beef.ChangeCount(-100);
        Assert.Equal(1, beef.Count);
        beef.ItemId = "minecraft:diamond_sword";
        Assert.Equal(1, beef.MaxStack);
        beef.Count = 5;
        Assert.True(beef.OverStack);
    }

    [Theory]
    [InlineData("minecraft:diamond_sword", 1)]
    [InlineData("minecraft:netherite_chestplate", 1)]
    [InlineData("minecraft:ender_pearl", 16)]
    [InlineData("minecraft:oak_sign", 16)]
    [InlineData("minecraft:white_banner", 16)]
    [InlineData("minecraft:bucket", 16)]
    [InlineData("minecraft:water_bucket", 1)]
    [InlineData("minecraft:cooked_beef", 64)]
    [InlineData("torch", 64)]
    [InlineData("minecraft:music_disc_cat", 1)]
    public void Max_stack_sizes(string id, int max) => Assert.Equal(max, ItemStacks.MaxStack(id));

    [Fact]
    public void Max_stack_component_wins()
    {
        var s = new SlotItem(0);
        s.LoadFrom(new NbtNode(NbtType.Compound)
        {
            Children = [new("id", Str("minecraft:diamond_sword")), new("count", Int(1)),
                new("components", new NbtNode(NbtType.Compound) { Children = [new(SlotItem.MaxStackComponent, Int(16))] })],
        });
        Assert.Equal(16, s.MaxStack);
    }

    [Fact]
    public void Tile_tooltip_has_name_id_count_of_max_and_enchantments()
    {
        var s = new SlotItem(0);
        s.LoadFrom(new NbtNode(NbtType.Compound)
        {
            Children = [new("id", Str("minecraft:diamond_sword")), new("count", Int(1)),
                new("components", new NbtNode(NbtType.Compound)
                {
                    Children = [new(SlotItem.EnchComponent, new NbtNode(NbtType.Compound) { Children = [new("minecraft:sharpness", Int(5))] })],
                })],
        });
        string tip = s.Tooltip;
        Assert.Contains("Diamond Sword", tip);
        Assert.Contains("minecraft:diamond_sword", tip);
        Assert.Contains("Count 1 of 1", tip);
        Assert.Contains("Sharpness V", tip);
        Assert.Contains("Hotbar 1 (slot 0)", tip);
        s.Count = 3;
        Assert.Contains("Unapplied changes", s.Tooltip);
    }

    [Theory]
    [InlineData(39, "Head")]
    [InlineData(38, "Chest")]
    [InlineData(37, "Legs")]
    [InlineData(36, "Feet")]
    [InlineData(40, "Offhand")]
    [InlineData(12, null)]
    public void Armor_and_offhand_slots_have_labels(int slot, string? label)
    {
        Assert.Equal(label, new SlotItem(slot).SlotLabel);
        if (label is not null) Assert.Contains("Head", new SlotItem(39).Tooltip);
    }

    [Fact]
    public void Window_title_names_the_player()
    {
        var vm = new InventoryViewModel(new FakeGame(), "inventory:Alex", [], []);
        Assert.Equal("Alex", vm.PlayerName);
        Assert.Equal("Inventory: Alex", LiveNBT.App.InventoryWindow.TitleFor(vm));
    }

    [Fact]
    public async Task Arrow_navigation_and_selection_outline()
    {
        var (_, vm) = await Loaded();
        Assert.Equal(1, vm.Neighbour(vm.Slot(0), 1, 0)!.SlotNumber);
        Assert.Equal(27, vm.Neighbour(vm.Slot(0), 0, -1)!.SlotNumber);   // up from hotbar 1 is the bottom main row
        Assert.Equal(8, vm.Neighbour(vm.Slot(8), 1, 0)!.SlotNumber);     // clamps at the edge
        vm.SelectedSlot = vm.Slot(3);
        Assert.True(vm.Slot(3).IsSelected);
        vm.SelectedSlot = vm.Slot(4);
        Assert.False(vm.Slot(3).IsSelected);
        Assert.True(vm.Slot(4).IsSelected);
    }
}
