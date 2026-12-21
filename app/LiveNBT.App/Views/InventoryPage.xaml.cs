using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using LiveNBT.App.Shell;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>The inventory editor as a shell page: pick an online player, edit slots, live refresh
/// while visible. The separate <see cref="InventoryWindow"/> still exists (Open in window, Ctrl+I).</summary>
public partial class InventoryPage : UserControl, IShellPage
{
    private readonly MainViewModel _vm;
    private bool _visible;
    private string? _shownRoot;

    public InventoryPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _vm.Roots.CollectionChanged += OnRootsChanged;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsConnected)) SyncPlayers();
        };
        SyncPlayers();
    }

    public async Task OnNavigatedToAsync()
    {
        _visible = true;
        SyncPlayers();
        // follow the player picked in the tree editor when there is one
        if (_vm.SelectedRoot is { } sel && sel.StartsWith("player:", StringComparison.Ordinal) && PlayerBox.Items.Contains(sel))
            PlayerBox.SelectedItem = sel;
        await ShowSelectedAsync();
    }

    public void OnNavigatedFrom()
    {
        _visible = false;
        Editor.Stop();
    }

    private void OnRootsChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncPlayers();

    private void SyncPlayers()
    {
        string? keep = PlayerBox.SelectedItem as string;
        var players = _vm.Roots.Where(r => r.StartsWith("player:", StringComparison.Ordinal)).ToList();
        if (!players.SequenceEqual(PlayerBox.Items.Cast<string>()))
        {
            PlayerBox.ItemsSource = players;
            PlayerBox.SelectedItem = players.Contains(keep ?? "") ? keep : players.FirstOrDefault();
        }
        bool hasPlayer = PlayerBox.SelectedItem is string;
        PlayerBox.IsEnabled = players.Count > 0;
        PopOutButton.IsEnabled = TreeButton.IsEnabled = hasPlayer && _vm.IsConnected;
        Empty.Visibility = hasPlayer && _vm.IsConnected ? Visibility.Collapsed : Visibility.Visible;
        Editor.Visibility = hasPlayer && _vm.IsConnected ? Visibility.Visible : Visibility.Collapsed;
        if (!_vm.IsConnected)
        {
            EmptyTitle.Text = "Not connected";
            EmptyText.Text = "Connect to a game to edit a player's inventory slot by slot.";
            EmptyAction.Content = "Go to Connection";
            EmptyAction.Visibility = Visibility.Visible;
        }
        else if (!hasPlayer)
        {
            EmptyTitle.Text = "No players online";
            EmptyText.Text = "Inventories belong to online players. Join the world, then refresh.";
            EmptyAction.Content = "Refresh players";
            EmptyAction.Visibility = Visibility.Visible;
        }
        if (!_vm.IsConnected || !hasPlayer)
        {
            Editor.Stop();
            _shownRoot = null;
        }
    }

    private async void OnPlayerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_visible) await ShowSelectedAsync();
    }

    private async Task ShowSelectedAsync()
    {
        if (!_vm.IsConnected || PlayerBox.SelectedItem is not string player) { SyncPlayers(); return; }
        string invRoot = "inventory:" + player["player:".Length..];
        if (_shownRoot != invRoot || Editor.DataContext is null)
        {
            Editor.Stop();
            if (_vm.ItemIds.Count == 0) await _vm.LoadRegistryAsync();
            // one view model per player, so unapplied slot edits survive switching players and pages
            if (!_editors.TryGetValue(invRoot, out InventoryViewModel? inv))
                _editors[invRoot] = inv = new InventoryViewModel(_vm, invRoot, _vm.ItemIds, _vm.EnchantmentIds);
            Editor.DataContext = inv;
            _shownRoot = invRoot;
            Motion.FadeIn(Editor, Motion.NormalMs, offsetY: 8);
        }
        SyncPlayers();
        await ShellActivity.Run(Editor.StartAsync);
    }

    private readonly Dictionary<string, InventoryViewModel> _editors = new(StringComparer.Ordinal);

    private void OnPopOut(object sender, RoutedEventArgs e)
    {
        if (_shownRoot is null) return;
        InventoryWindow.ShowFor(Window.GetWindow(this), _vm, _shownRoot, _vm.ItemIds, _vm.EnchantmentIds);
    }

    private void OnOpenInTree(object sender, RoutedEventArgs e)
    {
        if (_shownRoot is not null) ShellPages.OpenInEditor(_shownRoot);
    }

    private async void OnEmptyAction(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsConnected) ShellPages.Navigate("connection");
        else await ShellActivity.Run(_vm.RefreshRootsAsync);
    }
}
