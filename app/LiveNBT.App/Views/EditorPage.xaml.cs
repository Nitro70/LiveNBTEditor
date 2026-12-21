using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;

namespace LiveNBT.App.Views;

/// <summary>
/// The NBT tree editor page: root picker, tree, filter, watches and every tree hotkey. The keyboard
/// handling is the pre-shell main window's, moved here unchanged; the shell forwards key presses
/// only while this page is the visible one (<see cref="HandleKey"/>).
/// </summary>
public partial class EditorPage : UserControl, IShellPage
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    /// <summary>Last selected path per root, so a reload (or reconnect) lands where you were.</summary>
    private readonly Dictionary<string, string> _lastPath = [];
    private bool _restoringSelection;

    public EditorPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        ApplyTreeFontSize();
        ApplyWatchesVisible();
        ApplyRefreshInterval();
        NodeViewModel.ChangePulseEnabled = Motion.Enabled;
        Motion.EnabledChanged += () => NodeViewModel.ChangePulseEnabled = Motion.Enabled;
        AppPreferences.Changed += name =>
        {
            if (name == nameof(AppSettings.TreeFontSize)) ApplyTreeFontSize();
            if (name == nameof(AppSettings.WatchesVisible)) ApplyWatchesVisible();
            if (name == nameof(AppSettings.RefreshSeconds)) ApplyRefreshInterval();
        };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TreeRoot))
            {
                Tree.ItemsSource = _vm.TreeRoot is null ? null : new[] { _vm.TreeRoot };
                if (_vm.TreeRoot is { } root)
                {
                    _vm.LastRefresh = DateTime.Now;
                    Motion.FadeIn(Tree, Motion.NormalMs, offsetY: 6);
                    RestoreSelection(root);
                    if (FilterBox.Text.Trim().Length > 0) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyFilter);
                }
                UpdateChrome();
            }
            if (e.PropertyName is nameof(MainViewModel.IsConnected) or nameof(MainViewModel.SelectedRoot)
                or nameof(MainViewModel.IsTreeOffline) or nameof(MainViewModel.VersionWarning)) UpdateChrome();
        };
        _vm.Watches.CollectionChanged += (_, _) => UpdateChrome();
        _vm.Roots.CollectionChanged += (_, _) => UpdateChrome();
        _pollTimer.Tick += async (_, _) => await PollAsync();
        _watchTick.Tick += (_, _) =>
        {
            DateTime now = DateTime.Now;
            foreach (var w in _vm.Watches) w.Tick(now);
        };
        _watchTick.Start();
        UpdateChrome();
    }

    private readonly DispatcherTimer _watchTick = new() { Interval = TimeSpan.FromSeconds(1) };
    /// <summary>B16: the user paused live refresh (watches still push).</summary>
    private bool _livePaused;
    /// <summary>Rows whose inline edit is being committed: Enter and focus loss must not both send it.</summary>
    private readonly HashSet<NodeViewModel> _committing = [];
    /// <summary>C9: "Don't ask again this session" in the delete confirmation.</summary>
    private static bool _skipDeleteConfirm;

    private void ApplyRefreshInterval()
    {
        int s = AppPreferences.Current.RefreshSeconds is 1 or 2 or 5 ? AppPreferences.Current.RefreshSeconds : 2;
        _pollTimer.Interval = TimeSpan.FromSeconds(s);
        Tip.SetDetail(RefreshButton, $"It also re-syncs by itself every {s} s while Live is on.");
    }

    private void OnToggleLive(object sender, RoutedEventArgs e)
    {
        _livePaused = !_livePaused;
        UpdateLivePill();
        _vm.Status = _livePaused ? "Live refresh paused. Watches keep updating." : "Live refresh on";
        if (!_livePaused) _ = PollAsync();
    }

    private void UpdateLivePill()
    {
        LiveText.Text = _livePaused ? "Paused" : "Live";
        LiveDot.Fill = (System.Windows.Media.Brush)FindResource(_livePaused ? "StatusIdleBrush" : "AccentBrush");
        Tip.SetText(LiveButton, _livePaused ? "Live refresh is paused: click to resume" : "Live refresh is on: click to pause");
    }

    // ================= shell integration =================

    public async Task OnNavigatedToAsync()
    {
        _pollTimer.Start();
        await PollAsync();   // coming back to the page: catch up immediately instead of in 2 s
    }

    public void OnNavigatedFrom() => _pollTimer.Stop();

    private async Task PollAsync()
    {
        if (!_vm.IsConnected || _vm.TreeRoot is null || _livePaused) return;
        await _vm.RefreshTreeAsync();
        if (_vm.IsConnected) _vm.LastRefresh = DateTime.Now;
        UpdateHistoryButtons();
    }

    /// <summary>Switch-to-and-select used by <see cref="ShellPages.OpenInEditor"/> and the palette.</summary>
    public async Task OpenAsync(string root, string? path)
    {
        if (!_vm.IsConnected) { Notify.Show("Connect to a game first, then open it in the editor.", NotifyKind.Warning); return; }
        if (_vm.TreeRoot?.Root != root)
            await ShellActivity.Run(() => _vm.LoadRootByIdAsync(root));
        else if (_vm.SelectedRoot != root) _vm.SelectedRoot = root;
        if (!string.IsNullOrEmpty(path)) JumpToPath(root, path);
        else Tree.Focus();
    }

    public void FocusFilter()
    {
        FilterBox.Focus();
        FilterBox.SelectAll();
    }

    public void FocusTree()
    {
        if (SelectedNode is { } node) SelectNode(node);
        else Tree.Focus();
    }

    public void OpenFind() => OpenFindWindow();

    public async Task RefreshNowAsync()
    {
        await _vm.RefreshTreeAsync();
        if (_vm.IsConnected)
        {
            _vm.Status = "Refreshed";
            _vm.LastRefresh = DateTime.Now;
        }
    }

    public void ToggleWatches() =>
        AppPreferences.Set(nameof(AppSettings.WatchesVisible), s => s.WatchesVisible = !s.WatchesVisible);

    public void OpenInventoryWindow() => OnOpenInventory(this, new RoutedEventArgs());

    /// <summary>The window's PreviewKeyDown, forwarded by the shell while this page is visible.</summary>
    public async void HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await RefreshNowAsync();
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            FocusFilter();
            return;
        }
        if (e.Key == Key.I && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            OnOpenInventory(this, new RoutedEventArgs());
            return;
        }

        // ===== ease-of-use hotkeys (NBT Studio parity). The guard below is load-bearing:
        // PreviewKeyDown fires before TextBox KeyDown, so never intercept while typing
        // (inline editor Enter/Esc, filter box, dialog boxes). =====
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;

        ModifierKeys mods = Keyboard.Modifiers;
        // page-wide: undo / redo / deep find. A held key repeats: one undo per press (C10, A20)
        if (e.Key == Key.Z && mods == ModifierKeys.Control)
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            await _vm.UndoAsync();
            UpdateHistoryButtons();
            return;
        }
        if ((e.Key == Key.Z && mods == (ModifierKeys.Control | ModifierKeys.Shift)) ||
            (e.Key == Key.Y && mods == ModifierKeys.Control))
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            await _vm.RedoAsync();
            UpdateHistoryButtons();
            return;
        }
        if (e.Key == Key.F && mods == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            OpenFindWindow();
            return;
        }

        // the rest act on the selected tree row, and only while the tree owns keyboard focus,
        // otherwise Space/Enter/Del would be stolen from buttons and combo boxes
        if (!Tree.IsKeyboardFocusWithin || SelectedNode is not { } node) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;   // Alt combos arrive as Key.System

        switch (key, mods)
        {
            case (Key.Enter, ModifierKeys.None):
            case (Key.E, ModifierKeys.Control):
                e.Handled = true;
                if (node.CanEdit) BeginEdit(node);
                break;
            case (Key.E, ModifierKeys.Control | ModifierKeys.Shift):
                e.Handled = true;
                OpenEditSnbt(node);
                break;
            case (Key.F2, ModifierKeys.None):
                e.Handled = true;
                OpenRename(node);
                break;
            case (Key.Delete, ModifierKeys.None):
                e.Handled = true;
                await DeleteWithSelectionAsync(node, confirm: true);
                break;
            case (Key.Delete, ModifierKeys.Shift):   // C9: Shift+Del skips the question (Ctrl+Z still undoes)
                e.Handled = true;
                await DeleteWithSelectionAsync(node, confirm: true, skipQuestion: true);
                break;
            case (Key.C, ModifierKeys.Control):
                e.Handled = true;
                CopyNodeSnbt(node);
                break;
            case (Key.C, ModifierKeys.Control | ModifierKeys.Shift):
                e.Handled = true;
                CopyNodePath(node);
                break;
            case (Key.X, ModifierKeys.Control):
                e.Handled = true;
                await CutNodeAsync(node);
                break;
            case (Key.V, ModifierKeys.Control):
                e.Handled = true;
                await PasteIntoAsync(node);
                break;
            case (Key.D, ModifierKeys.Control):
                e.Handled = true;
                await _vm.DuplicateAsync(node);
                break;
            case (Key.Space, ModifierKeys.None):
                e.Handled = true;
                if (node.Children is not null) node.IsExpanded = !node.IsExpanded;
                break;
            case (Key.Space, ModifierKeys.Control):
                e.Handled = true;
                ExpandAllUnder(node);
                break;
            case (Key.Up, ModifierKeys.Control):
                e.Handled = true;
                if (node.Parent is { } parent) SelectNode(parent);
                break;
            case (Key.Up, ModifierKeys.Alt):
                e.Handled = true;
                await MoveSelectedAsync(node, -1);
                break;
            case (Key.Down, ModifierKeys.Alt):
                e.Handled = true;
                await MoveSelectedAsync(node, +1);
                break;
        }
        UpdateHistoryButtons();
    }

    // ================= chrome: empty states, path bar, watches, toolbar =================

    private void UpdateChrome()
    {
        bool connected = _vm.IsConnected;
        bool loaded = _vm.TreeRoot is not null;
        EmptyDisconnected.Visibility = !connected && !loaded ? Visibility.Visible : Visibility.Collapsed;
        EmptyNoRoot.Visibility = connected && !loaded ? Visibility.Visible : Visibility.Collapsed;
        Tree.Visibility = loaded ? Visibility.Visible : Visibility.Hidden;
        RootBox.IsEnabled = connected;
        LoadButton.IsEnabled = connected && _vm.SelectedRoot is not null;
        // "Load" reads "Reload" when the picked root is the one already open
        LoadLabel.Text = loaded && _vm.TreeRoot!.Root == _vm.SelectedRoot ? "Reload" : "Load";
        // accent only when there is something new to load; a disabled accent button reads as broken
        LoadButton.Style = (Style)FindResource(LoadButton.IsEnabled && !(loaded && _vm.TreeRoot!.Root == _vm.SelectedRoot)
            ? "AccentButton" : "ToolButton");
        RootsButton.IsEnabled = connected;
        RefreshButton.IsEnabled = connected && loaded;
        FindButton.IsEnabled = loaded;
        InventoryButton.IsEnabled = connected;
        int watches = _vm.Watches.Count;
        WatchEmpty.Visibility = watches == 0 ? Visibility.Visible : Visibility.Collapsed;
        WatchCount.Text = watches == 0 ? "" : watches.ToString();
        WatchBadge.Visibility = watches > 0 && !AppPreferences.Current.WatchesVisible ? Visibility.Visible : Visibility.Collapsed;
        WatchBadgeText.Text = watches.ToString();
        if (!loaded) PathBar.Visibility = Visibility.Collapsed;
        // A10: the open player left; B8: the game version differs from the one this app is made for
        OfflineBanner.Visibility = _vm.IsTreeOffline && loaded ? Visibility.Visible : Visibility.Collapsed;
        OfflineText.Text = _vm.OfflineText ?? "";
        VersionBanner.Visibility = _vm.VersionWarning is not null ? Visibility.Visible : Visibility.Collapsed;
        VersionText.Text = _vm.VersionWarning ?? "";
        LiveButton.IsEnabled = connected && loaded;
        UpdateLivePill();
        UpdateHistoryButtons();
    }

    private void UpdateHistoryButtons()
    {
        UndoButton.IsEnabled = _vm.IsConnected && _vm.CanUndo;
        RedoButton.IsEnabled = _vm.IsConnected && _vm.CanRedo;
    }

    private void ApplyTreeFontSize()
    {
        double size = AppPreferences.Current.TreeFontSize;
        Tree.FontSize = size is >= 8 and <= 32 ? size : 12;
    }

    private void ApplyWatchesVisible()
    {
        bool show = AppPreferences.Current.WatchesVisible;
        if (show && WatchesPanel.Visibility != Visibility.Visible)
        {
            WatchesPanel.Visibility = Visibility.Visible;
            Motion.FadeIn(WatchesPanel, Motion.NormalMs, offsetX: 16);
        }
        else if (!show && WatchesPanel.Visibility == Visibility.Visible)
        {
            Motion.FadeOut(WatchesPanel, Motion.FastMs, offsetX: 16, done: () =>
            {
                if (!AppPreferences.Current.WatchesVisible) WatchesPanel.Visibility = Visibility.Collapsed;
            });
        }
        UpdateChrome();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // narrow windows: slimmer watches panel and filter, so the tree keeps most of the room
        double w = e.NewSize.Width;
        WatchesPanel.Width = w < 820 ? 220 : 270;
        FilterHost.Width = w < 760 ? 140 : w < 980 ? 180 : 240;
        RootBox.Width = w < 760 ? 170 : w < 900 ? 200 : 230;
        LoadLabel.Visibility = w < 700 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var divider in new[] { Divider1, Divider2 }) divider.Visibility = w < 700 ? Visibility.Collapsed : Visibility.Visible;
        FilterKeycap.Visibility = FilterHost.Width < 170 || FilterBox.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnTreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is NodeViewModel node)
        {
            PathBar.Visibility = Visibility.Visible;
            PathText.Text = node.Path.Length == 0 ? node.Root : $"{node.Root}  ›  {node.Path.Replace(".", "  ›  ")}";
            if (!_restoringSelection) _lastPath[node.Root] = node.Path;
        }
    }

    private void RestoreSelection(NodeViewModel root)
    {
        if (!_lastPath.TryGetValue(root.Root, out string? path) || path.Length == 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _restoringSelection = true;
            try { JumpToPath(root.Root, path, quiet: true); }
            finally { _restoringSelection = false; }
        });
    }

    private void OnCopyPathBar(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is { } node) CopyNodePath(node);
    }

    private void OnToggleWatches(object sender, RoutedEventArgs e) => ToggleWatches();

    private void OnClearFilter(object sender, RoutedEventArgs e)
    {
        FilterBox.Clear();
        FilterBox.Focus();
    }

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && FilterBox.Text.Length > 0) { FilterBox.Clear(); e.Handled = true; }
        else if (e.Key is Key.Enter or Key.Down) { FocusTree(); e.Handled = true; }
    }

    private async void OnRootBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !RootBox.IsDropDownOpen) { e.Handled = true; await LoadSelectedAsync(); }
    }

    private async void OnRootChip(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string root) await ShellActivity.Run(() => _vm.LoadRootByIdAsync(root));
    }

    private async void OnAttach(object sender, RoutedEventArgs e) => await ShellActivity.Run(_vm.ShellAttachAsync);
    private void OnOpenConnection(object sender, RoutedEventArgs e) => ShellPages.Navigate("connection");
    private async void OnUndo(object sender, RoutedEventArgs e) { await _vm.UndoAsync(); UpdateHistoryButtons(); }
    private async void OnRedo(object sender, RoutedEventArgs e) { await _vm.RedoAsync(); UpdateHistoryButtons(); }
    private async void OnRefreshTree(object sender, RoutedEventArgs e) => await RefreshNowAsync();
    private void OnFind(object sender, RoutedEventArgs e) => OpenFindWindow();

    // ================= the editor (moved from the pre-shell MainWindow) =================

    private Window? Owner => Window.GetWindow(this);

    private NodeViewModel? SelectedNode => Tree.SelectedItem as NodeViewModel;

    private async void OnLoadRoot(object sender, RoutedEventArgs e) => await LoadSelectedAsync();

    public Task LoadSelectedAsync() => ShellActivity.Run(_vm.LoadRootAsync);

    private async void OnRefreshRoots(object sender, RoutedEventArgs e)
    {
        await ShellActivity.Run(async () =>
        {
            await _vm.RefreshRootsAsync();
            await _vm.LoadRegistryAsync();
        });
    }

    // MenuItems inherit the placement target's DataContext, so one cast covers
    // both direct senders and context-menu items.
    private static NodeViewModel? NodeOf(object sender) =>
        (sender as FrameworkElement)?.DataContext as NodeViewModel;

    private void OnNodeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && NodeOf(sender) is { CanEdit: true } node)
        {
            BeginEdit(node);
            e.Handled = true;
        }
    }

    private void OnEditMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { CanEdit: true } node) BeginEdit(node);
    }

    /// <summary>Open the inline editor, unless the player it belongs to left the game (A10).</summary>
    private void BeginEdit(NodeViewModel node)
    {
        if (_vm.IsTreeOffline && _vm.TreeRoot?.Root == node.Root)
        {
            _vm.Status = _vm.OfflineText ?? "That player is not in the game right now.";
            return;
        }
        node.EditError = null;
        node.IsEditing = true;
    }

    private void OnEditorIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox box &&
            box.DataContext is NodeViewModel { IsEditing: true } node)
        {
            box.Text = node.ValueText;
            box.SelectAll();
            box.Focus();
        }
    }

    /// <summary>Commit the inline editor once (Enter, Tab, focus loss share this). Returns true when it closed.</summary>
    private async Task<bool> CommitInlineAsync(NodeViewModel node, string text)
    {
        if (!_committing.Add(node)) return false;
        try
        {
            if (text == node.ValueText) { node.IsEditing = false; return true; }   // nothing changed: just close
            bool ok = await _vm.CommitEditAsync(node, text);
            if (ok) node.IsEditing = false;
            ScheduleFlashClear(node);
            UpdateHistoryButtons();
            return ok;
        }
        finally { _committing.Remove(node); }
    }

    private async void OnEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not NodeViewModel node) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitInlineAsync(node, box.Text);
        }
        else if (e.Key == Key.Escape)
        {
            node.IsEditing = false;
            e.Handled = true;   // Esc cancels the edit only; it must not also close anything else
            FocusTree();
        }
        else if (node.EditError is not null) node.EditError = null;   // typing again clears the hint
    }

    /// <summary>C6: Tab commits and moves to the next editable sibling, Shift+Tab to the previous.
    /// PreviewKeyDown, because keyboard navigation would otherwise take Tab first.</summary>
    private async void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || sender is not TextBox box || box.DataContext is not NodeViewModel node) return;
        e.Handled = true;
        bool back = Keyboard.Modifiers == ModifierKeys.Shift;
        if (!await CommitInlineAsync(node, box.Text)) return;   // invalid text: stay so the hint can be read
        if (InlineEditPolicy.NextEditable(node, back) is { } next)
        {
            SelectNode(next);
            BeginEdit(next);
        }
        else SelectNode(node);
    }

    /// <summary>A24: leaving the editor commits a changed, valid value instead of throwing it away.</summary>
    private async void OnEditorLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: NodeViewModel node } box || !node.IsEditing || _committing.Contains(node)) return;
        if (InlineEditPolicy.ShouldCommitOnBlur(node, box.Text)) await CommitInlineAsync(node, box.Text);
        else node.IsEditing = false;
    }

    private static void ScheduleFlashClear(NodeViewModel node)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(node.Flash == "warn" ? 2600 : 900) };
        timer.Tick += (_, _) => { node.Flash = ""; timer.Stop(); };
        timer.Start();
    }

    private async void OnWatchMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await _vm.ToggleWatchAsync(node);
    }

    private async void OnDeleteMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await DeleteWithSelectionAsync(node, confirm: true);
    }

    private async void OnAddMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is not { } node) return;
        if (node.Type is not (NbtType.Compound or NbtType.List))
        {
            _vm.Status = "Add works on compounds and lists";
            return;
        }
        var dialog = new AddTagWindow { Owner = Owner };
        if (dialog.ShowDialog() == true && dialog.Result is { } result)
        {
            if (node.Type == NbtType.Compound && result.Name.Length == 0)
            {
                _vm.Status = "compound entries need a name";
                return;
            }
            if (node.Type == NbtType.List && result.Name.Length > 0)
            {
                _vm.Status = "list entries don't take a name";
                return;
            }
            if (result.Name.Length > 0 && !MainViewModel.IsPathSafeName(result.Name))
            {
                _vm.Status = "Names with path characters (. [ ]) can't be addressed. Pick another";
                return;
            }
            string path = result.Name.Length == 0
                ? node.Path
                : node.Path.Length == 0 ? result.Name : $"{node.Path}.{result.Name}";
            await _vm.AddAsync(node, path, result.Value);
            UpdateHistoryButtons();
        }
    }

    private void OnCopyPathMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) CopyNodePath(node);
    }

    private void OnCopySnbtMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) CopyNodeSnbt(node);
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        bool has = FilterBox.Text.Length > 0;
        FilterHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        FilterClear.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        FilterKeycap.Visibility = has || FilterHost.Width < 170 ? Visibility.Collapsed : Visibility.Visible;
        ApplyFilter();
    }

    /// <summary>C5: names matching the filter at any depth are revealed (their branches expand quietly,
    /// without a request per node) and highlighted; top-level branches with no match fold away.</summary>
    private void ApplyFilter()
    {
        if (_vm.TreeRoot is not { Children: { } kids } tree) return;
        string filter = FilterBox.Text.Trim();
        ClearFilterMarks(tree);
        if (filter.Length == 0)
        {
            foreach (var child in kids) child.IsExpanded = false;
            return;
        }
        var matches = new List<string>();
        CollectMatches(tree.Node, "", filter, matches, cap: 200);
        foreach (var child in kids)
            if (!matches.Any(p => p == child.Path || p.StartsWith(child.Path + ".", StringComparison.Ordinal) || p.StartsWith(child.Path + "[", StringComparison.Ordinal)))
                child.IsExpanded = false;
        foreach (string path in matches)
            if (Reveal(tree, path) is { } hit) hit.IsFilterMatch = true;
        Tip.SetText(FilterBox, matches.Count == 0 ? $"No tag names contain \"{filter}\""
            : matches.Count >= 200 ? $"200+ tags match (the first 200 are shown)"
            : matches.Count == 1 ? "1 tag matches" : $"{matches.Count} tags match");
    }

    private static void CollectMatches(NbtNode node, string path, string filter, List<string> into, int cap)
    {
        if (into.Count >= cap) return;
        if (node.Children is { } kids)
        {
            foreach (var (name, child) in kids)
            {
                string p = path.Length == 0 ? name : $"{path}.{name}";
                if (name.Contains(filter, StringComparison.OrdinalIgnoreCase)) into.Add(p);
                if (into.Count >= cap) return;
                CollectMatches(child, p, filter, into, cap);
            }
        }
        else if (node.Items is { } items && node.Type == NbtType.List)
        {
            for (int i = 0; i < items.Count && into.Count < cap; i++) CollectMatches(items[i], $"{path}[{i}]", filter, into, cap);
        }
    }

    /// <summary>Expand (silently) down to a path and return its row.</summary>
    private static NodeViewModel? Reveal(NodeViewModel tree, string path)
    {
        NodeViewModel current = tree;
        while (current.Path != path && current.Children is not null)
        {
            NodeViewModel? next = current.Children.FirstOrDefault(c =>
                path == c.Path || path.StartsWith(c.Path + ".", StringComparison.Ordinal) || path.StartsWith(c.Path + "[", StringComparison.Ordinal));
            if (next is null) return null;
            if (next.Path != path) next.ExpandSilently();
            current = next;
        }
        return current.Path == path ? current : null;
    }

    private static void ClearFilterMarks(NodeViewModel node)
    {
        node.IsFilterMatch = false;
        if (node.Children is { } kids) foreach (var c in kids) ClearFilterMarks(c);
    }

    private async void OnOpenInventory(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsConnected) { _vm.Status = "Connect first"; return; }

        var players = _vm.Roots.Where(r => r.StartsWith("player:")).ToList();
        string? playerRoot = _vm.SelectedRoot is { } sel && sel.StartsWith("player:") ? sel
            : players.Count == 1 ? players[0] : null;
        if (playerRoot is null)
        {
            _vm.Status = "Select a player in the Roots dropdown, then click Inventory";
            return;
        }

        string invRoot = "inventory:" + playerRoot["player:".Length..];
        if (_vm.ItemIds.Count == 0) await _vm.LoadRegistryAsync();
        // A26: one window per player, shared with the Inventory page's Open in window. Ctrl+I again
        // brings the open one forward instead of stacking another poller.
        InventoryWindow.ShowFor(Owner, _vm, invRoot, _vm.ItemIds, _vm.EnchantmentIds);
    }

    // ================= clipboard / structure / navigation =================

    /// <summary>Clipboard form NBT Studio round-trips: compound children as name:value, else bare.</summary>
    private static string NamedSnbt(NodeViewModel node)
    {
        string snbt = SnbtWriter.Write(node.Node);
        if (node.Parent?.Type != NbtType.Compound || node.Name.Length == 0) return snbt;
        bool plain = node.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-');
        string name = plain ? node.Name
            : "\"" + node.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        return name + ":" + snbt;
    }

    private void CopyNodeSnbt(NodeViewModel node)
    {
        try
        {
            Clipboard.SetText(NamedSnbt(node));
            string what = node.Path.Length == 0 ? node.Root : node.Path;
            _vm.Status = $"Copied {what}";
            Notify.Show($"Copied {what} as SNBT", NotifyKind.Success);
        }
        catch (Exception ex) { _vm.Status = $"copy failed: {ex.Message}"; }
    }

    private void CopyNodePath(NodeViewModel node)
    {
        try
        {
            Clipboard.SetText(node.Path);
            _vm.Status = "Copied path";
            Notify.Show("Copied path " + (node.Path.Length == 0 ? "(root)" : node.Path), NotifyKind.Success);
        }
        catch (Exception ex) { _vm.Status = $"copy failed: {ex.Message}"; }
    }

    private async Task CutNodeAsync(NodeViewModel node)
    {
        if (!node.CanDelete) { _vm.Status = "Can't cut here"; return; }
        try { Clipboard.SetText(NamedSnbt(node)); }
        catch (Exception ex) { _vm.Status = $"cut failed: {ex.Message}"; return; }
        string name = node.Name;
        // no confirm on cut (matches NBT Studio): the data is on the clipboard
        if (await DeleteWithSelectionAsync(node, confirm: false))
            _vm.Status = $"Cut {name} (on clipboard)";
    }

    private async Task PasteIntoAsync(NodeViewModel node)
    {
        string text;
        try { text = Clipboard.GetText(); }
        catch (Exception ex) { _vm.Status = $"paste failed: {ex.Message}"; return; }
        await _vm.PasteSnbtAsync(node, text);
    }

    /// <summary>Delete, then keep the selection near the hole (next sibling, clamped, parent).
    /// The confirmation follows the "Confirm before delete" setting; it is a themed dialog (C9)
    /// with "Don't ask again this session", and Shift+Del skips it.</summary>
    private async Task<bool> DeleteWithSelectionAsync(NodeViewModel node, bool confirm, bool skipQuestion = false)
    {
        if (!node.CanDelete) { _vm.Status = "Can't delete here"; return false; }
        bool ask = confirm && !skipQuestion && !_skipDeleteConfirm && AppPreferences.Current.ConfirmDelete;
        if (ask)
        {
            var dialog = new ConfirmDialog($"Delete {node.Name}?",
                $"{node.Path} is removed from the running game right away. Ctrl+Z puts it back.") { Owner = Owner };
            if (dialog.ShowDialog() != true) return false;
            if (dialog.DontAskAgain) _skipDeleteConfirm = true;
        }
        NodeViewModel? parent = node.Parent;
        int index = node.IndexInParent;
        string path = node.Path;
        if (!await _vm.DeleteAsync(node)) return false;
        if (parent?.Children is { Count: > 0 } kids) SelectNode(kids[Math.Clamp(index, 0, kids.Count - 1)]);
        else if (parent is not null) SelectNode(parent);
        if (confirm && !ask) Notify.Show($"Deleted {path}. Ctrl+Z puts it back.", NotifyKind.Info);
        UpdateHistoryButtons();
        return true;
    }

    private async Task MoveSelectedAsync(NodeViewModel node, int delta)
    {
        NodeViewModel? parent = node.Parent;
        int j = await _vm.MoveElementAsync(node, delta);
        if (j >= 0 && parent?.Children is { } kids && j < kids.Count) SelectNode(kids[j]);
    }

    /// <summary>Bulk expand, capped. Silent expansion (no per-node refresh); the poll keeps it fresh.</summary>
    private void ExpandAllUnder(NodeViewModel node)
    {
        const int cap = 400;
        int expanded = 0;
        var queue = new Queue<NodeViewModel>();
        queue.Enqueue(node);
        while (queue.Count > 0 && expanded < cap)
        {
            NodeViewModel n = queue.Dequeue();
            if (n.Children is null) continue;
            if (!n.IsExpanded) { n.ExpandSilently(); expanded++; }
            foreach (var child in n.Children) queue.Enqueue(child);
        }
        _vm.Status = queue.Count > 0
            ? $"Expanded {expanded} branches (capped: expand deeper branches manually)"
            : $"Expanded {expanded} branches";
    }

    // ----- selection / navigation plumbing -----

    private void SelectNode(NodeViewModel node)
    {
        node.IsSelected = true;
        // container generation is async; bring it into view once layout has caught up
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (ContainerFor(node) is { } item)
            {
                item.BringIntoView();
                item.Focus();
            }
        });
    }

    /// <summary>Walk the ItemContainerGenerator chain root to node to find the TreeViewItem.</summary>
    private TreeViewItem? ContainerFor(NodeViewModel node)
    {
        var chain = new List<NodeViewModel>();
        for (NodeViewModel? n = node; n is not null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        ItemsControl parent = Tree;
        foreach (var vm in chain)
        {
            parent.UpdateLayout();
            if (parent.ItemContainerGenerator.ContainerFromItem(vm) is not TreeViewItem item) return null;
            parent = item;
        }
        return parent as TreeViewItem;
    }

    /// <summary>Expand ancestors down to a data path, then select it (find results, watch jumps).</summary>
    public void JumpToPath(string root, string path) => JumpToPath(root, path, quiet: false);

    private void JumpToPath(string root, string path, bool quiet)
    {
        if (_vm.TreeRoot is not { } tree || tree.Root != root)
        {
            if (!quiet) _vm.Status = $"Load {root} first to jump to results";
            return;
        }
        NodeViewModel current = tree;
        tree.IsExpanded = true;
        while (current.Path != path && current.Children is not null)
        {
            NodeViewModel? next = current.Children.FirstOrDefault(c =>
                path == c.Path ||
                path.StartsWith(c.Path + ".", StringComparison.Ordinal) ||
                path.StartsWith(c.Path + "[", StringComparison.Ordinal));
            if (next is null) break;
            if (next.Path != path) next.IsExpanded = true;   // materializes children
            current = next;
        }
        if (current.Path == path) SelectNode(current);
        else if (!quiet) _vm.Status = $"Path not found (it may have changed): {path}";
    }

    // ----- context-menu handlers -----

    private async void OnQuickAddMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is not { } node || (sender as MenuItem)?.Tag is not string wire) return;
        NbtType type = NbtTypes.FromWire(wire);
        NbtNode value = type switch
        {
            NbtType.Compound => new NbtNode(type) { Children = [] },
            NbtType.List => new NbtNode(type) { Items = [] },
            NbtType.String => new NbtNode(type) { Scalar = "" },
            _ => new NbtNode(type) { Scalar = "0" },
        };
        await _vm.AddParsedAsync(node, "", value);
        UpdateHistoryButtons();
    }

    private void OnEditSnbtMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) OpenEditSnbt(node);
    }

    private void OnAddSnbtMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) OpenAddSnbt(node);
    }

    private async void OnPasteMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await PasteIntoAsync(node);
    }

    private async void OnDuplicateMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await _vm.DuplicateAsync(node);
    }

    private void OnRenameMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) OpenRename(node);
    }

    private async void OnMoveUpMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await MoveSelectedAsync(node, -1);
    }

    private async void OnMoveDownMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await MoveSelectedAsync(node, +1);
    }

    private async void OnCutMenu(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) await CutNodeAsync(node);
    }

    // ----- dialogs / windows -----

    private async void OpenEditSnbt(NodeViewModel node)
    {
        if (!node.CanEditSnbt) { _vm.Status = "SNBT editing isn't available here"; return; }
        var dialog = new EditSnbtWindow($"Edit {(node.Name.Length > 0 ? node.Name : node.Root)} as SNBT",
                                        SnbtWriter.WriteIndented(node.Node), node.Type, allowNamed: false)
        { Owner = Owner };
        if (dialog.ShowDialog() == true && dialog.ParsedValue is { } parsed)
            await _vm.SetSubtreeAsync(node, parsed);
        UpdateHistoryButtons();
    }

    private async void OpenAddSnbt(NodeViewModel node)
    {
        if (!node.CanAddChild) { _vm.Status = "Adding works on player compounds and lists"; return; }
        var dialog = new EditSnbtWindow($"Add SNBT into {(node.Path.Length > 0 ? node.Path : node.Root)}",
                                        "", requiredType: null, allowNamed: true)
        { Owner = Owner };
        if (dialog.ShowDialog() == true && dialog.ParsedValue is { } parsed)
            await _vm.AddParsedAsync(node, dialog.ParsedName, parsed);
        UpdateHistoryButtons();
    }

    private async void OpenRename(NodeViewModel node)
    {
        if (!node.CanRename) { _vm.Status = "Only compound keys on players can be renamed"; return; }
        var dialog = new RenameWindow(node.Name) { Owner = Owner };
        if (dialog.ShowDialog() == true)
            await _vm.RenameAsync(node, dialog.NewName);
        UpdateHistoryButtons();
    }

    private FindWindow? _findWindow;

    private void OpenFindWindow()
    {
        if (_findWindow is { IsLoaded: true })
        {
            _findWindow.Activate();
            _findWindow.FocusQuery();
            return;
        }
        _findWindow = new FindWindow(_vm, AppPreferences.Current, JumpToPath) { Owner = Owner };
        _findWindow.Show();
    }

    // ----- watches panel -----

    private async void OnRemoveWatch(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is WatchItemViewModel watch)
            await _vm.RemoveWatchAsync(watch);
    }

    private void OnWatchRowClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.DataContext is WatchItemViewModel watch)
        {
            JumpToPath(watch.Root, watch.Path);
            e.Handled = true;
        }
    }

    // ----- tree zoom (Ctrl+wheel, persisted) -----

    private void OnTreeWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        ZoomBy(e.Delta > 0 ? 1 : -1);
    }

    /// <summary>Change the tree text size by whole points (Ctrl+wheel, palette, settings page).</summary>
    public void ZoomBy(int delta)
    {
        double size = Math.Clamp(Tree.FontSize + delta, 8, 32);
        Tree.FontSize = size;
        AppPreferences.Current.TreeFontSize = size;   // saved on exit like before; the settings page listens
        AppPreferences.Raise(nameof(AppSettings.TreeFontSize));
        _vm.Status = $"Tree text {size:0} pt";
    }
}
