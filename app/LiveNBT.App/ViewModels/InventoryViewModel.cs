using System.Collections.ObjectModel;
using System.ComponentModel;
using LiveNBT.App.Inventory;
using LiveNBT.App.Services;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>
/// The 41-slot inventory editor. Every slot is a draft (see <see cref="SlotItem"/>): edits stay until
/// applied or reverted, even when another slot is selected, and live refresh never overwrites them.
/// </summary>
public sealed class InventoryViewModel : ViewModelBase
{
    private readonly IServerSession _session;
    private readonly string _root;
    private SlotItem? _selectedSlot;
    private string _status = "";
    private int _applyGeneration;

    public InventoryViewModel(IServerSession session, string root,
        IReadOnlyList<string> itemIds, IReadOnlyList<string> enchantmentIds)
    {
        _session = session;
        _root = root;
        ItemIds = itemIds;
        EnchantmentIds = enchantmentIds;

        foreach (int n in InventoryRegions.SlotOrder)
        {
            var slot = new SlotItem(n);
            slot.PropertyChanged += OnSlotChanged;
            Slots.Add(slot);
        }
        Hotbar = Group(InventoryRegions.Hotbar);
        Main = Group(InventoryRegions.Main);
        Armor = Group(InventoryRegions.Armor);
        Offhand = Group(InventoryRegions.Offhand);
    }

    public ObservableCollection<SlotItem> Slots { get; } = [];
    public IReadOnlyList<SlotItem> Hotbar { get; }
    public IReadOnlyList<SlotItem> Main { get; }
    public IReadOnlyList<SlotItem> Armor { get; }
    public IReadOnlyList<SlotItem> Offhand { get; }

    /// <summary>Full registry lists; the SearchBox controls filter these themselves.</summary>
    public IReadOnlyList<string> ItemIds { get; }
    public IReadOnlyList<string> EnchantmentIds { get; }

    public string Root => _root;

    /// <summary>"Steve" for the root "inventory:Steve".</summary>
    public string PlayerName => _root.StartsWith("inventory:", StringComparison.Ordinal) ? _root["inventory:".Length..] : _root;

    public SlotItem? SelectedSlot
    {
        get => _selectedSlot;
        set
        {
            SlotItem? old = _selectedSlot;
            if (!Set(ref _selectedSlot, value)) return;
            if (old is not null) old.IsSelected = false;
            if (value is not null) value.IsSelected = true;
        }
    }
    public string Status { get => _status; set => Set(ref _status, value); }

    /// <summary>How many slots hold edits that were not applied yet.</summary>
    public int DirtyCount => Slots.Count(s => s.IsDirty);
    public bool HasDirty => DirtyCount > 0;
    public string DirtySummary => DirtyCount switch
    {
        0 => "",
        1 => "1 slot has changes that are not in the game yet.",
        int n => $"{n} slots have changes that are not in the game yet.",
    };

    private List<SlotItem> Group(int[] numbers) => numbers.Select(n => Slots.First(s => s.SlotNumber == n)).ToList();

    public SlotItem Slot(int number) => Slots.First(s => s.SlotNumber == number);

    private void OnSlotChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SlotItem.IsDirty))
        {
            Raise(nameof(DirtyCount));
            Raise(nameof(HasDirty));
            Raise(nameof(DirtySummary));
        }
    }

    public async Task LoadAsync() => await Reload(initial: true, successStatus: "Loaded inventory");

    /// <summary>Background refresh. Slots without edits follow the game (the selected one too);
    /// slots with edits keep them and show "Changed in game" if the game moved. Silent on success
    /// so the 2 s poll does not overwrite the last Apply message.</summary>
    public async Task RefreshAsync() => await Reload(initial: false, successStatus: null);

    private async Task Reload(bool initial, string? successStatus)
    {
        int generation = _applyGeneration;
        try
        {
            ServerMessage reply = await _session.RequestAsync("get", _root, "");
            if (!reply.Ok || reply.Value is null) { Status = $"load failed: {reply.Error}"; return; }
            int conflicts = 0;
            foreach (SlotItem slot in Slots)
            {
                NbtNode? value = reply.Value.Child(slot.SlotNumber.ToString());
                if (initial && !slot.IsDirty) { slot.LoadFrom(value); continue; }
                // an Apply finished while this read was in flight: its slot would flicker back to the old value
                if (slot.LastApplyGeneration > generation) continue;
                if (slot.Refresh(value) == SlotRefresh.Conflict) conflicts++;
            }
            if (successStatus is not null) Status = successStatus;
            else if (conflicts > 0 && SelectedSlot is { ChangedInGame: true } sel)
                Status = $"{sel.SlotTitle} changed in the game while you were editing it.";
        }
        catch (Exception e) { Status = $"load failed: {e.Message}"; }
    }

    /// <summary>
    /// Send one slot's draft to the game. A slot the game changed while it was edited is not
    /// overwritten unless <paramref name="overwriteGameChange"/> says so (the "Apply mine" button).
    /// </summary>
    public async Task<bool> ApplyAsync(SlotItem slot, bool overwriteGameChange = false)
    {
        if (slot.ChangedInGame && !overwriteGameChange)
        {
            Status = $"{slot.SlotTitle} changed in the game while you were editing it. Choose Use game value or Apply mine.";
            return false;
        }
        try
        {
            NbtNode? before = slot.GameValue;
            NbtNode? node = slot.BuildItemNode();
            ServerMessage reply = await SendSlotAsync(slot.SlotNumber, node);
            if (reply.Ok)
            {
                slot.LastApplyGeneration = ++_applyGeneration;
                slot.MarkApplied();
                Status = $"Applied {slot.SlotTitle}";
                RecordUndo(slot, before, node, "edit");
                return true;
            }
            Status = reply.Error ?? "edit rejected";
            return false;
        }
        catch (Exception e) { Status = $"apply failed: {e.Message}"; return false; }
    }

    /// <summary>Set a slot to an item, or empty it for null.</summary>
    private Task<ServerMessage> SendSlotAsync(int slotNumber, NbtNode? item) => item is null
        ? _session.RequestAsync("delete", _root, $"slot.{slotNumber}")
        : _session.RequestAsync("set", _root, $"slot.{slotNumber}", item);

    /// <summary>Put an Apply or Clear in the shared edit history (Ctrl+Z in the tree editor, or Undo
    /// in the command palette), when the session keeps one. Undo puts the slot's previous item back.</summary>
    private void RecordUndo(SlotItem slot, NbtNode? before, NbtNode? after, string verb)
    {
        if (_session is not IUndoRecorder history) return;
        int number = slot.SlotNumber;
        string where = $"{slot.SlotTitle} in {PlayerName}'s inventory";
        async Task<bool> Put(NbtNode? item)
        {
            ServerMessage reply = await SendSlotAsync(number, item);
            if (reply.Ok) _ = RefreshAsync();   // an open inventory editor shows the restored slot right away
            return reply.Ok;
        }
        history.RecordUndo(new UndoEntry($"{verb} {where}", () => Put(before), () => Put(after)));
    }

    /// <summary>Apply every slot with edits. Slots changed in game are skipped and reported.</summary>
    public async Task ApplyAllAsync()
    {
        var dirty = Slots.Where(s => s.IsDirty).ToList();
        int ok = 0, skipped = 0, failed = 0;
        string? lastError = null;
        foreach (SlotItem s in dirty)
        {
            if (s.ChangedInGame) { skipped++; continue; }
            if (await ApplyAsync(s)) ok++;
            else { failed++; lastError = Status; }
        }
        var parts = new List<string> { $"Applied {ok} slot{(ok == 1 ? "" : "s")}" };
        if (skipped > 0) parts.Add($"{skipped} changed in game, open {(skipped == 1 ? "it" : "them")} to choose");
        if (failed > 0) parts.Add($"{failed} failed: {lastError}");
        Status = string.Join(". ", parts) + ".";
    }

    /// <summary>Throw away every unapplied edit.</summary>
    public void DiscardAll()
    {
        int n = 0;
        foreach (SlotItem s in Slots.Where(s => s.IsDirty).ToList()) { s.Revert(); n++; }
        Status = n == 0 ? "Nothing to discard" : $"Discarded changes in {n} slot{(n == 1 ? "" : "s")}";
    }

    /// <summary>Empty the slot in the game right away.</summary>
    public async Task ClearAsync(SlotItem slot)
    {
        try
        {
            NbtNode? before = slot.GameValue;
            ServerMessage reply = await _session.RequestAsync("delete", _root, $"slot.{slot.SlotNumber}");
            if (reply.Ok)
            {
                slot.LastApplyGeneration = ++_applyGeneration;
                slot.LoadFrom(null);
                if (before is not null) RecordUndo(slot, before, null, "clear");
            }
            Status = reply.Ok ? $"Cleared {slot.SlotTitle}" : (reply.Error ?? "clear rejected");
        }
        catch (Exception e) { Status = $"clear failed: {e.Message}"; }
    }

    /// <summary>Copy a slot's draft into the first empty slot (main grid first, then hotbar) as an unapplied edit.</summary>
    public SlotItem? DuplicateToEmpty(SlotItem source)
    {
        if (source.BuildItemNode() is not { } node) return null;
        SlotItem? target = Main.Concat(Hotbar).FirstOrDefault(s => s.IsEmpty && !s.IsDirty && !ReferenceEquals(s, source));
        if (target is null) { Status = "No empty slot to copy into"; return null; }
        target.SetDraft(node);
        Status = $"Copied to {target.SlotTitle}. Apply to put it in the game.";
        return target;
    }

    /// <summary>The slot next to <paramref name="from"/> as the grid is drawn (arrow keys).</summary>
    public SlotItem? Neighbour(SlotItem from, int dx, int dy)
    {
        // rows top to bottom as drawn: armor + offhand, main x3, hotbar
        var rows = new List<List<SlotItem>> { Armor.Concat(Offhand).ToList() };
        for (int r = 0; r < 3; r++) rows.Add(Main.Skip(r * 9).Take(9).ToList());
        rows.Add(Hotbar.ToList());
        int row = rows.FindIndex(r => r.Contains(from));
        if (row < 0) return null;
        int col = rows[row].IndexOf(from);
        int newRow = Math.Clamp(row + dy, 0, rows.Count - 1);
        int newCol = Math.Clamp(col + dx, 0, rows[newRow].Count - 1);
        return rows[newRow][newCol];
    }
}
