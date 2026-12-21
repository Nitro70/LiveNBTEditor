using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using LiveNBT.App.Inventory;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;

namespace LiveNBT.App.Views;

/// <summary>The 41-slot inventory editor (slot grid plus slot panel). Hosted by <see cref="InventoryWindow"/>
/// and by the Inventory page. Call <see cref="StartAsync"/> to load and begin live refresh, <see cref="Stop"/> to pause.</summary>
public partial class InventoryEditorView : UserControl
{
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _refreshBusy;
    private bool _running;

    public InventoryEditorView()
    {
        InitializeComponent();
        _poll.Tick += async (_, _) =>
        {
            if (_refreshBusy || LiveRefreshBox.IsChecked != true || Vm is not { } vm) return;   // never pile up slow refreshes
            _refreshBusy = true;
            try { await vm.RefreshAsync(); }
            finally { _refreshBusy = false; }
        };
    }

    private InventoryViewModel? Vm => DataContext as InventoryViewModel;

    // a slimmer slot panel on narrow windows keeps the 9-wide grid on screen
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        SlotEditor.Width = e.NewSize.Width < 840 ? 250 : 300;

    /// <summary>Load the inventory, then poll every 2 s while running.</summary>
    public async Task StartAsync()
    {
        _running = true;
        if (Vm is { } vm) await vm.LoadAsync();
        // don't start the poll if we were stopped while the initial load was still in flight
        if (_running) _poll.Start();
    }

    public void Stop()
    {
        _running = false;
        _poll.Stop();
    }

    private void Select(SlotItem? slot)
    {
        if (slot is null || Vm is not { } vm) return;
        vm.SelectedSlot = slot;
        // keep keyboard shortcuts working after a click: focus the editor, not a text box
        if (Keyboard.FocusedElement is not TextBoxBase) Focus();
    }

    private void OnSlotClick(object sender, RoutedEventArgs e) => Select((sender as FrameworkElement)?.Tag as SlotItem);

    /// <summary>Right-click opens the menu for that slot, and selects it so the actions are visible.</summary>
    private void OnSlotMenuOpening(object sender, ContextMenuEventArgs e) => Select((sender as FrameworkElement)?.Tag as SlotItem);

    private static SlotItem? MenuSlot(object sender) =>
        ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget is FrameworkElement { Tag: SlotItem s } ? s : null;

    // ===== keyboard =====

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        bool inText = Keyboard.FocusedElement is TextBoxBase;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        SlotItem? slot = vm.SelectedSlot;

        if (ctrl && e.Key == Key.Enter && slot is not null)
        {
            e.Handled = true;
            await ApplySelectedAsync(vm, slot, overwrite: false);
            return;
        }
        if (inText) return;   // typing in the item, count or enchantment boxes

        if (!ctrl && e.Key is >= Key.D1 and <= Key.D9 || !ctrl && e.Key is >= Key.NumPad1 and <= Key.NumPad9)
        {
            int n = e.Key >= Key.NumPad1 ? e.Key - Key.NumPad1 : e.Key - Key.D1;
            Select(vm.Hotbar[n]);
            e.Handled = true;
            return;
        }
        if (slot is null) return;
        switch (e.Key)
        {
            case Key.Left: Select(vm.Neighbour(slot, -1, 0)); e.Handled = true; break;
            case Key.Right: Select(vm.Neighbour(slot, 1, 0)); e.Handled = true; break;
            case Key.Up: Select(vm.Neighbour(slot, 0, -1)); e.Handled = true; break;
            case Key.Down: Select(vm.Neighbour(slot, 0, 1)); e.Handled = true; break;
            case Key.Delete:
                slot.SetDraft(null);
                vm.Status = $"{slot.SlotTitle} emptied in the draft. Apply to empty it in the game, Esc to undo.";
                e.Handled = true;
                break;
            case Key.Escape when slot.IsDirty:
                slot.Revert();
                vm.Status = $"Reverted {slot.SlotTitle}";
                e.Handled = true;   // the window must not close while there was something to revert
                break;
            case Key.C when ctrl: CopySlot(vm, slot); e.Handled = true; break;
            case Key.V when ctrl: PasteSlot(vm, slot); e.Handled = true; break;
            case Key.Add or Key.OemPlus: slot.ChangeCount(1); e.Handled = true; break;
            case Key.Subtract or Key.OemMinus: slot.ChangeCount(-1); e.Handled = true; break;
        }
    }

    private static void CopySlot(InventoryViewModel vm, SlotItem slot)
    {
        NbtNode? node = slot.BuildItemNode();
        if (node is null) { vm.Status = "Nothing to copy: the slot is empty"; return; }
        try
        {
            Clipboard.SetText(SnbtWriter.Write(node));
            vm.Status = $"Copied {slot.DisplayName} as SNBT";
        }
        catch (Exception ex) { vm.Status = "Could not copy: " + ex.Message; }
    }

    private static void PasteSlot(InventoryViewModel vm, SlotItem slot)
    {
        string text;
        try { text = Clipboard.GetText(); }
        catch (Exception ex) { vm.Status = "Could not read the clipboard: " + ex.Message; return; }
        if (!SnbtParser.TryParse(text.Trim(), out NbtNode? node, out string? error))
        {
            vm.Status = "The clipboard has no item SNBT: " + error;
            return;
        }
        if (node.Type != NbtType.Compound || node.Child("id") is null)
        {
            vm.Status = "The clipboard has SNBT, but not an item (it needs an id, like {id:\"minecraft:stone\",count:1}).";
            return;
        }
        slot.SetDraft(node);
        vm.Status = $"Pasted into {slot.SlotTitle}. Apply to put it in the game.";
    }

    // ===== slot panel =====

    private void OnAddEnchant(object sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedSlot is { } slot) AddEnchantFromBox(slot);
    }

    /// <summary>Add whatever is in the enchant box (or update the level of an existing entry) and
    /// clear it. Shared by the Add button and Apply, so a typed-but-not-"Added" enchant still applies.</summary>
    private void AddEnchantFromBox(SlotItem slot)
    {
        string id = EnchBox.Text.Trim();
        if (id.Length == 0) return;
        int level = int.TryParse(EnchLevelBox.Text, out int l) ? l : 1;
        Enchantment? existing = slot.Enchantments.FirstOrDefault(
            en => string.Equals(en.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            slot.Enchantments.Add(new Enchantment(id, level));
        else if (existing.Level != level)
            slot.Enchantments[slot.Enchantments.IndexOf(existing)] = existing with { Level = level };
        EnchBox.Text = "";
    }

    private void OnRemoveEnchant(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is Enchantment ench && Vm?.SelectedSlot is { } slot)
            slot.Enchantments.Remove(ench);
    }

    private void OnCountDown(object sender, RoutedEventArgs e) => Vm?.SelectedSlot?.ChangeCount(-1);
    private void OnCountUp(object sender, RoutedEventArgs e) => Vm?.SelectedSlot?.ChangeCount(1);
    private void OnCountMax(object sender, RoutedEventArgs e) => Vm?.SelectedSlot?.FillToMax();

    private async Task ApplySelectedAsync(InventoryViewModel vm, SlotItem slot, bool overwrite)
    {
        AddEnchantFromBox(slot);   // also apply an enchant the user typed but didn't click "Add" for
        await vm.ApplyAsync(slot, overwrite);
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedSlot: { } slot } vm) await ApplySelectedAsync(vm, slot, overwrite: false);
    }

    private async void OnApplyMine(object sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedSlot: { } slot } vm) await ApplySelectedAsync(vm, slot, overwrite: true);
    }

    private void OnUseGameValue(object sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedSlot: { } slot } vm)
        {
            slot.Revert();
            vm.Status = $"{slot.SlotTitle} now shows what the game has";
        }
    }

    private void OnRevert(object sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedSlot: { } slot } vm)
        {
            slot.Revert();
            vm.Status = $"Reverted {slot.SlotTitle}";
        }
    }

    private async void OnClear(object sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedSlot: { } slot } vm) await vm.ClearAsync(slot);
    }

    private async void OnApplyAll(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.ApplyAllAsync();
    }

    private void OnDiscardAll(object sender, RoutedEventArgs e) => Vm?.DiscardAll();

    // ===== slot context menu =====

    private async void OnMenuApply(object sender, RoutedEventArgs e)
    {
        if (MenuSlot(sender) is { } s && Vm is { } vm) await vm.ApplyAsync(s);
    }

    private void OnMenuRevert(object sender, RoutedEventArgs e) => MenuSlot(sender)?.Revert();
    private void OnMenuMax(object sender, RoutedEventArgs e) => MenuSlot(sender)?.FillToMax();

    private void OnMenuDuplicate(object sender, RoutedEventArgs e)
    {
        if (MenuSlot(sender) is { } s && Vm is { } vm && vm.DuplicateToEmpty(s) is { } copy) vm.SelectedSlot = copy;
    }

    private void OnMenuCopy(object sender, RoutedEventArgs e)
    {
        if (MenuSlot(sender) is { } s && Vm is { } vm) CopySlot(vm, s);
    }

    private void OnMenuPaste(object sender, RoutedEventArgs e)
    {
        if (MenuSlot(sender) is { } s && Vm is { } vm) PasteSlot(vm, s);
    }

    private void OnMenuEmpty(object sender, RoutedEventArgs e) => MenuSlot(sender)?.SetDraft(null);
}
