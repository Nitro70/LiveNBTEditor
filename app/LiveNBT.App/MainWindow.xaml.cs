using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using LiveNBT.App.ViewModels;
using LiveNBT.App.Views;

namespace LiveNBT.App;

/// <summary>
/// The shell: a sidebar built from <see cref="ShellPages.All"/>, a page host with transitions,
/// the connection card, status bar, toasts and the command palette. Page content lives in the
/// pages; the tree editor and all its hotkeys are in <see cref="EditorPage"/>.
/// </summary>
public partial class MainWindow : Window
{
    private const double SidebarWide = 244;
    private const double SidebarCompact = 58;

    private readonly MainViewModel _vm = new();
    private readonly Dictionary<string, FrameworkElement> _hosts = [];
    private readonly Dictionary<string, FrameworkElement> _content = [];
    private readonly Dictionary<string, RadioButton> _navButtons = [];
    private readonly List<FrameworkElement> _groupHeaders = [];
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly StatusDot _cardDot, _compactDot, _statusDot;
    private int _tickCount;
    private int _navPageCount = -1;
    private string? _current;
    private ConnectionPhase _lastPhase;
    private bool _compact;
    /// <summary>Window narrower than 1000 px: the sidebar drops to icons on its own (NavigationView's compact mode).</summary>
    private bool _narrow;
    /// <summary>The user expanded the sidebar while the window is narrow (this session only).</summary>
    private bool _expandedWhileNarrow;
    /// <summary>Window shorter than 600 px: the connection card hides its secondary lines.</summary>
    private bool _short;

    public MainWindow()
    {
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);
        DataContext = _vm;
        ApplyWindowBounds();
        _vm.AutoReconnect = Settings.AutoReconnect;
        _vm.RememberedRoots = Settings.LastRoots ??= [];
        _vm.FixTokenRequested += () => OnUi(() =>
        {
            Notify.Show("Paste the game's current access key (token) into the profile, or use Detect on the Connection page.", NotifyKind.Info);
            ProfilesDialog.Edit(_vm, this);
            if (_vm.SelectedProfile is not null) _ = ShellActivity.Run(() => _vm.ConnectAsync());
        });

        _cardDot = new StatusDot(CardDot, CardRing);
        _compactDot = new StatusDot(CompactDot, CompactRing);
        _statusDot = new StatusDot(StatusDotShape);

        Toasts.Attach();
        Palette.SetSource(BuildCommands);
        Palette.Ran += cmd => Settings.RecentCommands = CommandHistory.Push(Settings.RecentCommands, cmd.Id);

        ShellPages.NavigateRequested += key => OnUi(() => _ = NavigateAsync(key));
        ShellPages.OpenInEditorRequested += (root, path) => OnUi(() => _ = OpenInEditorAsync(root, path));
        ShellActivity.Changed += UpdateProgress;
        AppPreferences.Changed += OnPreferenceChanged;
        Motion.EnabledChanged += UpdateProgress;

        _vm.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.IsConnected):
                case nameof(MainViewModel.SelectedProfile):
                    _vm.RefreshPhase();
                    break;
                case nameof(MainViewModel.Status):
                    _vm.RefreshPhase();
                    Motion.FadeIn(StatusText, Motion.NormalMs, offsetY: 3);
                    break;
                case nameof(MainViewModel.Phase):
                    OnPhaseChanged();
                    break;
                case nameof(MainViewModel.SessionTitle):
                case nameof(MainViewModel.TreeRoot):
                    UpdateTitle();
                    break;
            }
            UpdateCard();
        };
        _vm.Activity.CollectionChanged += (_, _) => ActivityEmpty.Visibility = _vm.Activity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _tick.Tick += (_, _) => OnTick();

        BuildNav();
        SetCompact(Settings.SidebarCollapsed, animate: false);
        SizeChanged += (_, e) => OnWindowSizeChanged(e.NewSize);
        UpdateCard();
        UpdateStatusBar();

        Loaded += async (_, _) =>
        {
            if (ShellPages.All.Count != _navPageCount) BuildNav();   // a page registered late still shows up
            _tick.Start();
            await NavigateAsync(StartPageKey(), animate: false);
            if (ScreenshotMode) return;
            Profile? last = _vm.Profiles.FirstOrDefault(p => p.Name == Settings.LastProfile)
                            ?? _vm.Profiles.FirstOrDefault();
            if (last is not null) _vm.SelectedProfile = last;
            // A4: the game usually is not up yet when the app starts; wait for it instead of failing once
            if (Settings.AutoConnect && _vm.SelectedProfile is not null)
                await ShellActivity.Run(() => _vm.ConnectAsync(waitIfUnavailable: true));
        };
    }

    /// <summary>Screenshot runs never auto-connect from user settings or save anything.</summary>
    internal bool ScreenshotMode { get; init; }

    internal MainViewModel Vm => _vm;

    private static AppSettings Settings => AppPreferences.Current;

    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    // ================= window bounds / settings =================

    /// <summary>Restore the saved size/position, but never place the window off every screen.</summary>
    private void ApplyWindowBounds()
    {
        if (Settings.WindowWidth >= 400 && Settings.WindowHeight >= 300)
        {
            Width = Settings.WindowWidth;
            Height = Settings.WindowHeight;
        }
        double vLeft = SystemParameters.VirtualScreenLeft, vTop = SystemParameters.VirtualScreenTop;
        if (!double.IsNaN(Settings.WindowLeft) && !double.IsNaN(Settings.WindowTop) &&
            Settings.WindowLeft >= vLeft - 8 && Settings.WindowTop >= vTop - 8 &&
            Settings.WindowLeft < vLeft + SystemParameters.VirtualScreenWidth - 60 &&
            Settings.WindowTop < vTop + SystemParameters.VirtualScreenHeight - 60)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Settings.WindowLeft;
            Top = Settings.WindowTop;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (Settings.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void SaveSettings()
    {
        if (!AppPreferences.PersistEnabled) return;
        Settings.WindowMaximized = WindowState == WindowState.Maximized;
        Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        Settings.WindowWidth = bounds.Width;
        Settings.WindowHeight = bounds.Height;
        Settings.WindowLeft = bounds.Left;
        Settings.WindowTop = bounds.Top;
        Settings.LastProfile = _vm.SelectedProfile?.Name;
        Settings.AutoReconnect = _vm.AutoReconnect;
        if (_current is not null) Settings.LastPage = _current;
        AppPreferences.Save();
    }

    private async void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveSettings();
        Toasts.Detach();
        await _vm.DisconnectAsync();
    }

    private void OnPreferenceChanged(string name)
    {
        if (name == nameof(AppSettings.SidebarCollapsed) && EffectiveCompact != _compact)
            SetCompact(EffectiveCompact, animate: true);
        if (name == nameof(AppSettings.AutoReconnect)) _vm.AutoReconnect = Settings.AutoReconnect;
    }

    private string StartPageKey()
    {
        string want = Settings.StartPage == "last" ? Settings.LastPage ?? "editor" : Settings.StartPage;
        return ShellPages.All.Any(p => p.Key == want) ? want : "editor";
    }

    // ================= keyboard =================

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys mods = Keyboard.Modifiers;
        bool paletteChord = (key == Key.K && mods == ModifierKeys.Control) ||
                            (key == Key.P && mods == (ModifierKeys.Control | ModifierKeys.Shift));

        // the palette owns the keyboard while it is open (its box handles arrows, Enter, Esc)
        if (Palette.IsOpen)
        {
            if (paletteChord) { e.Handled = true; Palette.Close(); }
            return;
        }
        if (paletteChord) { e.Handled = true; OpenPalette(); return; }

        if (mods == ModifierKeys.Control)
        {
            if (key == Key.B) { e.Handled = true; ToggleSidebar(); return; }
            if (key == Key.OemComma) { e.Handled = true; _ = NavigateAsync("settings"); return; }
            int index = key is >= Key.D1 and <= Key.D9 ? key - Key.D1
                      : key is >= Key.NumPad1 and <= Key.NumPad9 ? key - Key.NumPad1 : -1;
            if (index >= 0)
            {
                e.Handled = true;
                var pages = ShellPages.All;
                if (index < pages.Count) _ = NavigateAsync(pages[index].Key);
                return;
            }
        }
        if (key == Key.F1 && mods == ModifierKeys.None)
        {
            e.Handled = true;
            _ = NavigateAsync("help");
            return;
        }
        // Esc dismisses toasts, but never steals it from a text box (inline edit cancel, filter clear)
        if (key == Key.Escape && mods == ModifierKeys.None && Keyboard.FocusedElement is not TextBoxBase && ActivityPanel.IsVisible)
        {
            e.Handled = true;
            ToggleActivity(false);
            return;
        }
        if (key == Key.Escape && mods == ModifierKeys.None && Keyboard.FocusedElement is not TextBoxBase && Toasts.DismissAll())
        {
            e.Handled = true;
            return;
        }

        // every pre-shell hotkey lives on the editor page and only fires while it is visible
        if (_current == "editor" && _content.TryGetValue("editor", out var page) && page is EditorPage editor)
            editor.HandleKey(e);
    }

    // ================= navigation =================

    private void BuildNav()
    {
        NavHost.Children.Clear();
        _navButtons.Clear();
        _groupHeaders.Clear();
        var pages = ShellPages.All;
        _navPageCount = pages.Count;
        ShellGroup? group = null;
        for (int i = 0; i < pages.Count; i++)
        {
            ShellPageInfo info = pages[i];
            if (info.Group != group)
            {
                group = info.Group;
                var header = new Grid { Height = group == pages[0].Group ? 30 : 34 };
                header.Children.Add(new TextBlock
                {
                    Text = group.ToString()!.ToUpperInvariant(),
                    Style = (Style)FindResource("NavGroupHeader"),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(18, 0, 0, 5),
                });
                header.Children.Add(new Border
                {
                    Height = 1, Background = (Brush)FindResource("BorderSubtleBrush"), Margin = new Thickness(14, 0, 14, 0),
                    VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
                });
                _groupHeaders.Add(header);
                NavHost.Children.Add(header);
            }
            string keys = i < 9 ? $"Ctrl+{i + 1}" : "";
            var button = new RadioButton
            {
                Style = (Style)FindResource("NavItem"),
                DataContext = info,
                Tag = keys,
                GroupName = "ShellNav",
                ToolTip = Tip.Build(info.Title, keys.Length > 0 ? keys : null, info.Tooltip),
            };
            ToolTipService.SetInitialShowDelay(button, 500);
            ToolTipService.SetPlacement(button, PlacementMode.Right);
            string key = info.Key;
            button.Click += (_, _) => _ = NavigateAsync(key);
            _navButtons[key] = button;
            NavHost.Children.Add(button);
        }
        ApplyCompactToHeaders();
        if (_current is not null && _navButtons.TryGetValue(_current, out var current))
        {
            current.IsChecked = true;
            MovePill(current, animate: false);
        }
    }

    /// <summary>Show a page by key. Unknown keys toast instead of throwing.</summary>
    internal async Task NavigateAsync(string key, bool animate = true)
    {
        ShellPageInfo? info = ShellPages.All.FirstOrDefault(p => p.Key == key);
        if (info is null) { Notify.Show($"That page isn't available in this build ({key}).", NotifyKind.Warning); return; }
        if (Palette.IsOpen) Palette.Close(restoreFocus: false);
        if (key == _current)
        {
            if (_navButtons.TryGetValue(key, out var same)) same.IsChecked = true;
            return;
        }

        string? previous = _current;
        if (previous is not null && _content.TryGetValue(previous, out var oldPage) && oldPage is IShellPage oldShell)
        {
            try { oldShell.OnNavigatedFrom(); }
            catch (Exception ex) { Notify.Show($"{previous}: {ex.Message}", NotifyKind.Error); }
        }

        FrameworkElement host = HostFor(info);
        bool focusWasInPage = previous is not null && _hosts.TryGetValue(previous, out var oldHost) && oldHost.IsKeyboardFocusWithin;
        foreach (var (k, h) in _hosts) if (k != key) h.Visibility = Visibility.Collapsed;
        host.Visibility = Visibility.Visible;
        if (animate) Motion.FadeIn(host, Motion.NormalMs, offsetY: 10);
        else Motion.FadeIn(host, 0);

        _current = key;
        Settings.LastPage = key;
        UpdateTitle();
        if (_navButtons.TryGetValue(key, out var button))
        {
            button.IsChecked = true;
            MovePill(button, animate);
            button.BringIntoView();
        }
        if (focusWasInPage || Keyboard.FocusedElement is null)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (_content.TryGetValue(key, out var c) && c is EditorPage ep) ep.FocusTree();
                else host.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            });

        if (_content.TryGetValue(key, out var page) && page is IShellPage shellPage)
        {
            try { await shellPage.OnNavigatedToAsync(); }
            catch (Exception ex) { Notify.Show($"{info.Title}: {ex.Message}", NotifyKind.Error); }
        }
    }

    /// <summary>The page's host element, created on first visit: the page itself when it fills the
    /// viewport, otherwise the page inside a vertical scroller with standard margins.</summary>
    private FrameworkElement HostFor(ShellPageInfo info)
    {
        if (_hosts.TryGetValue(info.Key, out var existing)) return existing;
        FrameworkElement page;
        try { page = info.Create(_vm); }
        catch (Exception ex) { page = ErrorPage(info, ex); }
        _content[info.Key] = page;
        FrameworkElement host = ShellPage.GetFillsViewport(page)
            ? page
            : new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Content = new Border { Padding = new Thickness(28, 22, 28, 28), Child = page },
            };
        _hosts[info.Key] = host;
        PageHost.Children.Add(host);
        return host;
    }

    private static FrameworkElement ErrorPage(ShellPageInfo info, Exception ex)
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        panel.Children.Add(new TextBlock { Text = info.Title, Style = (Style)Application.Current.FindResource("PageTitle") });
        panel.Children.Add(new TextBlock
        {
            Text = "This page couldn't be opened: " + ex.Message, Style = (Style)Application.Current.FindResource("PageSubtitle"),
        });
        return panel;
    }

    /// <summary>Slide the accent pill to the selected item, with a short stretch on the way (NavigationView).</summary>
    private void MovePill(RadioButton target, bool animate)
    {
        void Place()
        {
            if (target.ActualHeight <= 0) return;
            double y = target.TranslatePoint(new Point(0, 0), NavHost).Y + (target.ActualHeight - NavPill.Height) / 2;
            var t = Motion.TransformOf<TranslateTransform>(NavPill);
            bool first = NavPill.Opacity < 0.5;
            NavPill.Opacity = 1;
            if (!animate || first || !Motion.Enabled) { Motion.Snap(t, TranslateTransform.YProperty, y); return; }
            Motion.To(t, TranslateTransform.YProperty, y, Motion.SlowMs);
            var s = Motion.TransformOf<ScaleTransform>(NavPill, center: true);
            Motion.To(s, ScaleTransform.ScaleYProperty, 1, Motion.SlowMs, from: 1.7);
        }
        if (target.ActualHeight > 0) Place();
        else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Place);
    }

    internal async Task OpenInEditorAsync(string root, string? path)
    {
        await NavigateAsync("editor");
        if (_content.TryGetValue("editor", out var page) && page is EditorPage editor) await editor.OpenAsync(root, path);
    }

    private EditorPage? Editor
    {
        get
        {
            if (!_content.ContainsKey("editor") && ShellPages.All.FirstOrDefault(p => p.Key == "editor") is { } info) HostFor(info);
            return _content.TryGetValue("editor", out var p) ? p as EditorPage : null;
        }
    }

    // ================= sidebar collapse =================

    private void OnToggleSidebar(object sender, RoutedEventArgs e) => ToggleSidebar();

    private bool EffectiveCompact => Settings.SidebarCollapsed || (_narrow && !_expandedWhileNarrow);

    internal void ToggleSidebar()
    {
        if (_narrow)
        {
            // narrow window: expanding is a session override, collapsing goes back to automatic
            _expandedWhileNarrow = EffectiveCompact;
            if (_expandedWhileNarrow && Settings.SidebarCollapsed)
                AppPreferences.Set(nameof(AppSettings.SidebarCollapsed), s => s.SidebarCollapsed = false);
        }
        else
        {
            bool next = !Settings.SidebarCollapsed;
            AppPreferences.Set(nameof(AppSettings.SidebarCollapsed), s => s.SidebarCollapsed = next);
        }
        SetCompact(EffectiveCompact, animate: true);
    }

    private void OnWindowSizeChanged(Size size)
    {
        bool narrow = size.Width < 1000;
        if (narrow != _narrow)
        {
            _narrow = narrow;
            _expandedWhileNarrow = false;
            if (EffectiveCompact != _compact) SetCompact(EffectiveCompact, animate: IsLoaded);
        }
        bool shortWindow = size.Height < 600;
        if (shortWindow != _short)
        {
            _short = shortWindow;
            UpdateCard();
        }
    }

    private void SetCompact(bool compact, bool animate)
    {
        _compact = compact;
        ShellNav.SetCompact(Sidebar, compact);
        Visibility full = compact ? Visibility.Collapsed : Visibility.Visible;
        Brand.Visibility = full;
        SearchLabel.Visibility = full;
        SearchKeycap.Visibility = full;
        CardFull.Visibility = full;
        CardCompact.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        ConnCard.Padding = compact ? new Thickness(2) : new Thickness(12, 10, 12, 12);
        ConnCard.Margin = compact ? new Thickness(8, 0, 8, 8) : new Thickness(10, 0, 10, 8);
        SearchButton.Margin = compact ? new Thickness(8, 2, 8, 10) : new Thickness(10, 2, 10, 10);
        SearchButton.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        Tip.SetText(CollapseButton, compact ? "Expand the sidebar" : "Collapse the sidebar");
        ApplyCompactToHeaders();
        // icons-only rail: no visible scroll bar eating its width (the wheel still scrolls)
        NavScroll.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        double width = compact ? SidebarCompact : SidebarWide;
        if (animate) Motion.To(Sidebar, WidthProperty, width, Motion.SlowMs);
        else Motion.Snap(Sidebar, WidthProperty, width);
        if (_current is not null && _navButtons.TryGetValue(_current, out var b))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => MovePill(b, animate: false));
    }

    private void ApplyCompactToHeaders()
    {
        foreach (var header in _groupHeaders.OfType<Grid>())
        {
            header.Children[0].Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
            header.Children[1].Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
            header.Height = _compact ? 14 : header == _groupHeaders.FirstOrDefault() ? 30 : 34;
        }
    }

    // ================= connection card / status bar =================

    private void OnTick()
    {
        _tickCount++;
        _vm.RefreshPhase();
        if (_tickCount % 4 == 0) UpdateStatusBar();
        // the roots poll doubles as the latency ping; it is the fallback for joins and leaves (A10),
        // so it runs every 2 s unless the agent pushes roots itself (then every 5 s)
        if (_tickCount % (_vm.HasRootsPush ? 20 : 8) == 0 && _vm.IsConnected) _ = _vm.PingAsync();
    }

    /// <summary>C2: the title (and so the taskbar) says what is open: "LiveNBT, Steve in New World".</summary>
    private void UpdateTitle()
    {
        string? page = _current is { } k && k != "editor" ? ShellPages.All.FirstOrDefault(p => p.Key == k)?.Title : null;
        string head = _vm.SessionTitle is { } s ? $"LiveNBT, {s}" : "LiveNBT";
        Title = page is null ? head : $"{head}  ·  {page}";
    }

    private void OnPhaseChanged()
    {
        ConnectionPhase phase = _vm.Phase;
        ConnectionPhase before = _lastPhase;
        _lastPhase = phase;
        _cardDot.Show(phase);
        _compactDot.Show(phase);
        _statusDot.Show(phase);
        UpdateStatusBar();
        UpdateTitle();
        if (ScreenshotMode && phase != ConnectionPhase.Connected) return;
        switch (before, phase)
        {
            case (not ConnectionPhase.Connected, ConnectionPhase.Connected):
                Notify.Show($"Connected to {_vm.WorldName ?? _vm.ServerTitle}", NotifyKind.Success);
                if (_vm.VersionWarning is { } warn) Notify.Show(warn, NotifyKind.Warning);
                _ = _vm.PingAsync();
                break;
            case (ConnectionPhase.Connected, ConnectionPhase.Reconnecting):
                Notify.Show("Connection lost. Reconnecting…", NotifyKind.Warning);
                break;
            case (ConnectionPhase.Connected or ConnectionPhase.Reconnecting, ConnectionPhase.Waiting):
                Notify.Show("The world was closed. LiveNBT connects again when it is open.", NotifyKind.Info);
                break;
            case (not ConnectionPhase.WaitingForWorld, ConnectionPhase.WaitingForWorld):
                Notify.Show(_vm.PhaseDetail ?? "LiveNBT is loaded. It connects by itself when a world is open.", NotifyKind.Info,
                    "Cancel", () => _vm.CancelWaitForWorld());
                break;
            case (_, ConnectionPhase.AuthFailed):
                Notify.Show(_vm.Status, NotifyKind.Error, "Fix token", () => _ = ShellActivity.Run(_vm.FixTokenAsync));
                break;
            case (ConnectionPhase.Connected, ConnectionPhase.Disconnected):
                // a drop goes Disconnected for a moment before the reconnect timer starts: decide after it settles
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_vm.Phase == ConnectionPhase.Reconnecting) Notify.Show("Connection lost. Reconnecting…", NotifyKind.Warning);
                    else if (_vm.Phase == ConnectionPhase.Disconnected && _vm.Status != "Disconnected")
                        Notify.Show(_vm.Status, NotifyKind.Warning);
                    else if (_vm.Phase == ConnectionPhase.Disconnected) Notify.Show("Disconnected", NotifyKind.Info);
                });
                break;
            case (ConnectionPhase.Attaching or ConnectionPhase.Connecting, ConnectionPhase.Disconnected):
                if (_vm.LastFailure == ConnectFailure.Cancelled) break;
                ShowError(_vm.LastError, _vm.Status);
                break;
        }
        UpdateStatusBar();
    }

    /// <summary>A plain error toast with the action that fixes it (B2).</summary>
    private void ShowError(FriendlyError? error, string fallback)
    {
        string message = error?.Message ?? fallback;
        switch (error?.Action)
        {
            case ErrorAction.FixToken:
                Notify.Show(message, NotifyKind.Error, "Fix token", () => _ = ShellActivity.Run(_vm.FixTokenAsync));
                break;
            case ErrorAction.Reconnect:
                Notify.Show(message, NotifyKind.Error, "Try again", () => _ = ShellActivity.Run(() => _vm.ConnectAsync()));
                break;
            case ErrorAction.OpenConnection:
                Notify.Show(message, NotifyKind.Error, "Profiles", () => ProfilesDialog.Edit(_vm, this));
                break;
            case ErrorAction.CopyDiagnostics:
                Notify.Show(message, NotifyKind.Error, "Copy details", CopyDiagnostics);
                break;
            default:
                Notify.Show(message, NotifyKind.Error);
                break;
        }
    }

    private void UpdateCard()
    {
        ConnectionPhase phase = _vm.Phase;
        CardPhase.Text = _vm.PhaseText;
        CardPhase.Foreground = (Brush)FindResource(phase switch
        {
            ConnectionPhase.Connected => "AccentTextBrush",
            ConnectionPhase.AuthFailed => "TextPrimaryBrush",
            _ => "TextSecondaryBrush",
        });
        CardLatency.Text = _vm.LatencyMs is { } ms && _vm.IsConnected ? $"{ms} ms" : "";
        bool idle = phase == ConnectionPhase.Disconnected;
        CardServer.Text = idle ? (_vm.SelectedProfile is null ? "Open a world, then attach" : _vm.ServerTitle)
            : _vm.IsConnected && _vm.WorldName is { } world ? world : _vm.ServerTitle;
        CardEndpoint.Text = _vm.IsConnected && _vm.WorldName is not null ? $"{_vm.ServerTitle}, {_vm.EndpointText}" : _vm.EndpointText;
        if (phase == ConnectionPhase.WaitingForWorld)
        {
            // the attach went into a game, not into the selected profile: name the game
            CardServer.Text = _vm.AttachedGame?.Title ?? "Minecraft on this PC";
            CardEndpoint.Text = _vm.AttachedGame?.Place ?? "";
        }
        CardEndpoint.Visibility = CardEndpoint.Text.Length > 0 && !_short ? Visibility.Visible : Visibility.Collapsed;
        string? detail = phase == ConnectionPhase.Connected
            ? (_vm.VersionMismatch ? $"Minecraft {_vm.MinecraftVersion}: this LiveNBT is made for {AppInfo.BuiltForMinecraft}" : null)
            : _vm.PhaseDetail;
        CardDetail.Text = detail ?? "";
        CardDetail.Visibility = detail is not null && !_short ? Visibility.Visible : Visibility.Collapsed;
        CardRunningChip.Visibility = _vm.IsConnected && _vm.GameSide == "client" && !_short ? Visibility.Visible : Visibility.Collapsed;
        if (_vm.IsConnected && _vm.TreeRoot is { } tree && !_short)
        {
            CardRoot.Visibility = Visibility.Visible;
            CardRootGlyph.Text = RootNames.Glyph(tree.Root);
            CardRootText.Text = _vm.IsTreeOffline ? $"{RootNames.Label(tree.Root)} left the game" : $"Editing {RootNames.Label(tree.Root)}";
            Tip.SetText(CardRoot, "Show it in the NBT editor");
        }
        else CardRoot.Visibility = Visibility.Collapsed;

        ShellPrimaryAction action = _vm.PrimaryAction;
        CardActionText.Text = _vm.PrimaryActionText;
        CardActionGlyph.Text = action switch
        {
            ShellPrimaryAction.Disconnect => "\uE711",
            ShellPrimaryAction.StopReconnecting => "\uE71A",
            ShellPrimaryAction.Connect => "\uE703",
            ShellPrimaryAction.Busy => "\uE895",
            ShellPrimaryAction.Cancel => "\uE711",
            ShellPrimaryAction.StopWaitingForWorld => "\uE711",
            ShellPrimaryAction.FixToken => "\uE8D7",
            _ => "\uE945",
        };
        CardAction.IsEnabled = action != ShellPrimaryAction.Busy;
        CardAction.Style = (Style)FindResource(action is ShellPrimaryAction.Disconnect or ShellPrimaryAction.StopReconnecting or ShellPrimaryAction.Cancel
            or ShellPrimaryAction.StopWaitingForWorld
            ? typeof(Button) : "AccentButton");
        Tip.SetText(CardAction, action switch
        {
            ShellPrimaryAction.Attach => "Load LiveNBT into the Minecraft running on this PC and connect",
            ShellPrimaryAction.Connect => $"Connect with the profile \"{_vm.SelectedProfile?.Name}\"",
            ShellPrimaryAction.Disconnect => "Close the connection (the game keeps running)",
            ShellPrimaryAction.StopReconnecting => phase == ConnectionPhase.Waiting ? "Stop waiting for the game" : "Stop retrying",
            ShellPrimaryAction.Cancel => "Stop connecting",
            ShellPrimaryAction.StopWaitingForWorld => "Stop waiting for a world. LiveNBT stays loaded in the game, so attaching later is instant.",
            ShellPrimaryAction.FixToken => "Update the access key: re-reads it from this PC's game, or opens the profile",
            _ => null,
        });
        string compactTip = phase == ConnectionPhase.Connected ? $"Connected to {_vm.WorldName ?? _vm.ServerTitle}" : _vm.PhaseText;
        Tip.SetText(CardCompact, compactTip);
        Tip.SetDetail(CardCompact, (_vm.PhaseDetail is { } d ? d + " " : "") + "Open the Connection page");
    }

    private void UpdateStatusBar()
    {
        StatusConn.Text = _vm.Phase switch
        {
            ConnectionPhase.Connected => _vm.WorldName is { } w ? $"{w}  ·  {_vm.EndpointText}" : $"{_vm.ServerTitle}  ·  {_vm.EndpointText}",
            ConnectionPhase.Disconnected => "Not connected",
            ConnectionPhase.AuthFailed => "Wrong access key",
            ConnectionPhase.Waiting or ConnectionPhase.Reconnecting when _vm.RetryDetail is { } rd => $"{_vm.PhaseText}  ·  {rd}",
            _ => _vm.PhaseText + "…",
        };
        // A3: attempt count and the last raw error live in the tooltip, not in the user's face
        var tip = new List<string> { _vm.PhaseText };
        if (_vm.EndpointText.Length > 0) tip.Add(_vm.EndpointText);
        if (_vm.WorldName is { } world) tip.Add("World: " + world);
        if (_vm.MinecraftVersion is { } mc) tip.Add($"Minecraft {mc}" + (_vm.AgentVersion is { } a ? $", agent {a}" : ""));
        if (_vm.IsConnected) tip.Add(Humanize.Players(_vm.OnlinePlayers));
        if (_vm.RetryDetail is { } r) tip.Add(r);
        if (!_vm.IsConnected && _vm.LastError is { Raw: { Length: > 0 } raw }) tip.Add("Last error: " + raw);
        StatusConnHost.ToolTip = string.Join("\n", tip);
        var parts = new List<string>();
        if (_vm.IsConnected && _vm.TreeRoot is not null && _vm.LastRefresh is { } at && _current == "editor")
            parts.Add("Synced " + Humanize.Ago(DateTime.Now - at));
        if (_vm.IsConnected && _vm.LatencyMs is { } ms) parts.Add($"{ms} ms");
        StatusRefresh.Text = string.Join("  ·  ", parts);
    }

    private async void OnCardAction(object sender, RoutedEventArgs e) => await ShellActivity.Run(_vm.RunPrimaryActionAsync);
    private void OnCardCompact(object sender, RoutedEventArgs e) => _ = NavigateAsync("connection");
    private void OnCardRoot(object sender, RoutedEventArgs e) => _ = NavigateAsync("editor");
    private void OnRunningChip(object sender, RoutedEventArgs e) => _ = NavigateAsync("settings");

    // ================= activity flyout and diagnostics (C11, B23) =================

    private void OnToggleActivity(object sender, RoutedEventArgs e) => ToggleActivity(!ActivityPanel.IsVisible);

    internal void ToggleActivity(bool show)
    {
        if (show && !ActivityPanel.IsVisible)
        {
            ActivityEmpty.Visibility = _vm.Activity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ActivityPanel.Visibility = Visibility.Visible;
            Motion.FadeIn(ActivityPanel, Motion.NormalMs, offsetY: 10);
        }
        else if (!show && ActivityPanel.IsVisible)
        {
            Motion.FadeOut(ActivityPanel, Motion.FastMs, offsetY: 10, done: () => ActivityPanel.Visibility = Visibility.Collapsed);
            if (!Motion.Enabled) ActivityPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e) => CopyDiagnostics();

    internal void CopyDiagnostics()
    {
        try
        {
            Clipboard.SetText(_vm.BuildDiagnostics());
            Notify.Show("Diagnostics copied. Paste them into a bug report; the access key is not included.", NotifyKind.Success);
        }
        catch (Exception ex) { Notify.Show("Couldn't copy: " + ex.Message, NotifyKind.Error); }
    }

    private void UpdateProgress()
    {
        bool busy = ShellActivity.IsBusy || _vm.Phase is ConnectionPhase.Attaching or ConnectionPhase.Connecting;
        if (busy && ProgressStrip.Visibility != Visibility.Visible)
        {
            ProgressStrip.Visibility = Visibility.Visible;
            Motion.FadeIn(ProgressStrip, Motion.FastMs);
            double w = Math.Max(400, ContentArea.ActualWidth);
            if (Motion.Enabled) Motion.Sweep(ProgressShift, -ProgressBar.Width, w, 1300);
            else { ProgressShift.BeginAnimation(TranslateTransform.XProperty, null); ProgressBar.Width = 180; }
        }
        else if (!busy && ProgressStrip.Visibility == Visibility.Visible)
        {
            Motion.FadeOut(ProgressStrip, Motion.NormalMs, done: () =>
            {
                if (ShellActivity.IsBusy) return;
                ProgressStrip.Visibility = Visibility.Collapsed;
                ProgressShift.BeginAnimation(TranslateTransform.XProperty, null);
                Motion.Snap(ProgressStrip, OpacityProperty, 1);
            });
            if (!Motion.Enabled) ProgressStrip.Visibility = Visibility.Collapsed;
        }
    }

    // ================= command palette =================

    private void OnOpenPalette(object sender, RoutedEventArgs e) => OpenPalette();

    internal void OpenPalette(string query = "") => Palette.Open(query);

    internal void ClosePalette() => Palette.Close(restoreFocus: false);

    internal void DismissToasts() => Toasts.DismissAll();

    private IReadOnlyList<ShellCommand> BuildCommands()
    {
        var list = new List<ShellCommand>();
        var pages = ShellPages.All;
        for (int i = 0; i < pages.Count; i++)
        {
            ShellPageInfo p = pages[i];
            string key = p.Key;
            list.Add(new ShellCommand("page:" + key, p.Title, p.Glyph, "Pages", i < 9 ? $"Ctrl+{i + 1}" : null, p.Tooltip,
                [.. p.Keywords ?? [], p.Group.ToString(), "go", "page", "open"], () => true, () => _ = NavigateAsync(key)));
        }

        bool connected = _vm.IsConnected;
        bool idle = _vm.Phase == ConnectionPhase.Disconnected;
        Action Run(Func<Task> work) => () => _ = ShellActivity.Run(work);

        list.Add(new("attach", "Attach to Minecraft", "\uE945", "Connection", null,
            "Load LiveNBT into the game running on this PC, then connect", ["inject", "agent", "connect", "local"],
            () => idle, Run(_vm.ShellAttachAsync)));
        list.Add(new("connect", _vm.SelectedProfile is { } prof ? $"Connect to {prof.Name}" : "Connect", "\uE703", "Connection", null,
            _vm.SelectedProfile is { } pr ? $"{pr.Host}:{pr.Port}" : null, ["profile", "server", "join"],
            () => idle && _vm.SelectedProfile is not null, Run(() => _vm.ConnectAsync())));
        list.Add(new("disconnect", _vm.Phase switch
            {
                ConnectionPhase.Reconnecting => "Stop reconnecting",
                ConnectionPhase.Waiting => "Stop waiting for Minecraft",
                ConnectionPhase.WaitingForWorld => "Stop waiting for a world",
                _ => "Disconnect",
            }, "\uE711", "Connection", null,
            null, ["close", "leave", "stop"], () => _vm.Phase is ConnectionPhase.Connected or ConnectionPhase.Reconnecting or ConnectionPhase.Waiting
                or ConnectionPhase.WaitingForWorld,
            () => _ = _vm.DisconnectAsync()));
        list.Add(new("retry-now", "Try connecting now", "\uE72C", "Connection", null, _vm.RetryDetail,
            ["retry", "reconnect", "again", "waiting"], () => _vm.Phase is ConnectionPhase.Reconnecting or ConnectionPhase.Waiting,
            Run(_vm.RetryNowAsync)));
        list.Add(new("cancel-connect", "Cancel connecting", "\uE711", "Connection", null, null, ["stop", "abort"],
            () => _vm.Phase == ConnectionPhase.Connecting, () => _vm.CancelConnect()));
        list.Add(new("fix-token", "Fix the access key", "\uE8D7", "Connection", null, "Re-read it from this PC's game, or edit the profile",
            ["token", "key", "auth", "password"], () => _vm.Phase == ConnectionPhase.AuthFailed || _vm.SelectedProfile is not null,
            Run(_vm.FixTokenAsync)));
        list.Add(new("diagnostics", "Copy diagnostics", "\uE8C8", "App", null, "Versions, connection and recent errors for a bug report",
            ["bug", "report", "debug", "log", "versions", "support"], () => true, CopyDiagnostics));
        list.Add(new("activity", "Show activity", "\uE81C", "App", null, "Every status message with its time",
            ["log", "history", "messages", "status"], () => true, () => ToggleActivity(true)));
        list.Add(new("profiles", "Edit connection profiles…", "\uE70F", "Connection", null, "Add, rename or remove saved servers",
            ["profile", "server", "token", "host", "port"], () => true, () => ProfilesDialog.Edit(_vm, this)));

        foreach (string root in _vm.Roots)
        {
            string r = root;
            list.Add(new("open:" + r, $"Open {RootNames.Label(r)} in the editor", RootNames.Glyph(r), "Editor", null, r,
                [r, RootNames.Kind(r), "load", "root", "edit"], () => connected, () => _ = OpenInEditorAsync(r, null)));
        }
        list.Add(new("load", "Load the selected root", "\uE8E5", "Editor", null, _vm.SelectedRoot, ["load", "open", "root"],
            () => connected && _vm.SelectedRoot is not null,
            () => { _ = NavigateAsync("editor"); if (Editor is { } ed) _ = ed.LoadSelectedAsync(); }));
        list.Add(new("refresh", "Refresh the tree from the game", "\uE895", "Editor", "F5", null, ["reload", "sync", "update"],
            () => connected && _vm.TreeRoot is not null,
            () => { _ = NavigateAsync("editor"); if (Editor is { } ed) _ = ed.RefreshNowAsync(); }));
        list.Add(new("roots", "Refresh players and worlds", "\uE72C", "Editor", null, null, ["roots", "list", "reload", "players"],
            () => connected, Run(async () => { await _vm.RefreshRootsAsync(); await _vm.LoadRegistryAsync(); })));
        list.Add(new("undo", "Undo", "\uE7A7", "Editor", "Ctrl+Z", "Undo your last edit", ["revert", "back"],
            () => connected && _vm.CanUndo, () => _ = _vm.UndoAsync()));
        list.Add(new("redo", "Redo", "\uE7A6", "Editor", "Ctrl+Shift+Z", null, ["again", "forward"],
            () => connected && _vm.CanRedo, () => _ = _vm.RedoAsync()));
        list.Add(new("find", "Find in tree…", "\uE721", "Editor", "Ctrl+Shift+F", "Search every name and value (regex optional)",
            ["search", "deep", "regex", "value", "name"], () => _vm.TreeRoot is not null,
            () => { _ = NavigateAsync("editor"); Editor?.OpenFind(); }));
        list.Add(new("filter", "Filter tags", "\uE71C", "Editor", "Ctrl+F", "Expand the top-level branches whose name matches",
            ["search", "narrow"], () => _vm.TreeRoot is not null,
            () => { _ = NavigateAsync("editor"); Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Editor?.FocusFilter()); }));
        list.Add(new("inventory-window", "Open the inventory editor window", "\uE8A7", "Editor", "Ctrl+I",
            "The selected player's inventory in a separate window", ["items", "slots"], () => connected,
            () => Editor?.OpenInventoryWindow()));
        list.Add(new("watches", Settings.WatchesVisible ? "Hide the watches panel" : "Show the watches panel", "\uE7B3", "Editor", null,
            null, ["watch", "panel", "pin"], () => true, () => { _ = NavigateAsync("editor"); Editor?.ToggleWatches(); }));
        list.Add(new("zoom-in", "Bigger tree text", "\uE8A3", "Editor", "Ctrl+Wheel", null, ["zoom", "font", "size", "larger"],
            () => true, () => Editor?.ZoomBy(+1)));
        list.Add(new("zoom-out", "Smaller tree text", "\uE71F", "Editor", "Ctrl+Wheel", null, ["zoom", "font", "size"],
            () => true, () => Editor?.ZoomBy(-1)));

        list.Add(new("help", "Open help", "\uE897", "App", "F1", "How it works and every shortcut", ["shortcuts", "keys", "docs"],
            () => true, () => _ = NavigateAsync("help")));
        list.Add(new("help-window", "Open help in a separate window", "\uE8A7", "App", null, null, ["shortcuts", "popout"],
            () => true, () => new HelpWindow { Owner = this }.Show()));
        list.Add(new("settings", "Open settings", "\uE713", "App", "Ctrl+,", null, ["preferences", "options"],
            () => true, () => _ = NavigateAsync("settings")));
        list.Add(new("sidebar", _compact ? "Expand the sidebar" : "Collapse the sidebar", "\uE700", "App", "Ctrl+B", null,
            ["toggle", "sidebar", "compact", "icons", "navigation"], () => true, ToggleSidebar));
        bool motionOn = Motion.Enabled;
        list.Add(new("motion", motionOn ? "Turn animations off" : "Turn animations on", "\uE7B5", "App", null,
            "Reduce motion (also in Settings)", ["reduce motion", "animation", "accessibility"], () => true, () =>
            {
                AppPreferences.Set(nameof(AppSettings.ReduceMotion), s => s.ReduceMotion = motionOn);
                Motion.SetEnabled(!motionOn);
                Notify.Show(motionOn ? "Animations off" : "Animations on", NotifyKind.Info);
            }));
        return list;
    }
}
