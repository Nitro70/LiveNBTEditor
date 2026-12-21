using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App;

/// <summary>The inventory editor in its own window (Ctrl+I in the tree editor, Open in window on the
/// Inventory page). One window per player: <see cref="ShowFor"/> brings an open one forward instead
/// of stacking copies that each poll the game. The title names the player.</summary>
public partial class InventoryWindow : Window
{
    private static readonly Dictionary<string, InventoryWindow> Open = new(StringComparer.Ordinal);
    private bool _warnedAboutDrafts;

    public InventoryWindow(InventoryViewModel vm)
    {
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);
        DataContext = vm;
        Title = TitleFor(vm);
        Loaded += async (_, _) => await Editor.StartAsync();
        Closed += (_, _) =>
        {
            Editor.Stop();
            if (Open.TryGetValue(vm.Root, out var w) && ReferenceEquals(w, this)) Open.Remove(vm.Root);
        };
    }

    private InventoryViewModel Vm => (InventoryViewModel)DataContext;

    /// <summary>"Inventory: Steve".</summary>
    public static string TitleFor(InventoryViewModel vm) => $"Inventory: {vm.PlayerName}";

    /// <summary>Open the inventory window for a player root ("inventory:Steve"), or bring the open one forward.</summary>
    public static InventoryWindow ShowFor(Window? owner, IServerSession session, string inventoryRoot,
        IReadOnlyList<string> itemIds, IReadOnlyList<string> enchantmentIds)
    {
        if (Open.TryGetValue(inventoryRoot, out InventoryWindow? existing) && existing.IsLoaded)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }
        var w = new InventoryWindow(new InventoryViewModel(session, inventoryRoot, itemIds, enchantmentIds)) { Owner = owner };
        Open[inventoryRoot] = w;
        w.Show();
        return w;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // unapplied slot edits are not dropped silently: the first close explains, the second one
        // closes. Never block the app itself from closing.
        bool appClosing = _ownerClosing || Dispatcher.HasShutdownStarted || Application.Current is null;
        if (Vm.HasDirty && !_warnedAboutDrafts && !appClosing)
        {
            _warnedAboutDrafts = true;
            e.Cancel = true;
            Vm.Status = $"{Vm.DirtySummary} Click Apply all or Discard, or close again to drop them.";
            return;
        }
        base.OnClosing(e);
    }

    private bool _ownerClosing;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (Owner is { } owner) owner.Closing += (_, _) => _ownerClosing = true;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        // Esc closes, unless a text box (item or enchantment search) is using it, or the selected
        // slot has edits (then the editor reverts them first)
        if (e.Key == Key.Escape && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase
            && Vm.SelectedSlot is not { IsDirty: true })
        {
            e.Handled = true;
            Close();
        }
    }
}
