using System.Windows;
using System.Windows.Controls;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>Everything about getting connected: attach, profiles, detect, auto connect/reconnect,
/// and what server you are on (players and worlds you can open).</summary>
public partial class ConnectionPage : UserControl, IShellPage
{
    private readonly MainViewModel _vm;
    private readonly StatusDot _dot;

    public ConnectionPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _dot = new StatusDot(HeroDot, HeroRing);
        RootChips.ItemsSource = vm.Roots;
        AutoConnectBox.IsChecked = AppPreferences.Current.AutoConnect;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.Phase) or nameof(MainViewModel.LatencyMs) or nameof(MainViewModel.OnlinePlayers)
                or nameof(MainViewModel.EndpointText) or nameof(MainViewModel.ServerTitle) or nameof(MainViewModel.PrimaryAction)
                or nameof(MainViewModel.PhaseDetail) or nameof(MainViewModel.VersionWarning) or nameof(MainViewModel.RetryDetail)
                or nameof(MainViewModel.SelectedProfile) or nameof(MainViewModel.IsConnected)
                or nameof(MainViewModel.IsWaitingForWorld) or nameof(MainViewModel.ShowAttachProgress))
                Update();
        };
        vm.Attach.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AttachProgress.IsRunning) or nameof(AttachProgress.HasFailed)) Update();
        };
        vm.Roots.CollectionChanged += (_, _) => Update();
        AppPreferences.Changed += name =>
        {
            if (name == nameof(AppSettings.AutoConnect)) AutoConnectBox.IsChecked = AppPreferences.Current.AutoConnect;
        };
        Update();
    }

    public Task OnNavigatedToAsync()
    {
        Update();
        return _vm.IsConnected ? _vm.PingAsync() : Task.CompletedTask;
    }

    public void OnNavigatedFrom() { }

    private void Update()
    {
        _dot.Show(_vm.Phase);
        HeroTitle.Text = _vm.Phase switch
        {
            ConnectionPhase.Connected => $"Connected to {_vm.WorldName ?? _vm.ServerTitle}",
            ConnectionPhase.Disconnected => "Not connected",
            ConnectionPhase.AuthFailed => "This game uses a different access key",
            ConnectionPhase.Waiting => "Waiting for Minecraft",
            ConnectionPhase.WaitingForWorld => "LiveNBT is loaded, waiting for a world",
            _ => _vm.PhaseText + "…",
        };
        var parts = new List<string>();
        if (_vm.EndpointText.Length > 0 && _vm.Phase is not (ConnectionPhase.Disconnected or ConnectionPhase.WaitingForWorld)) parts.Add(_vm.EndpointText);
        if (_vm.Phase == ConnectionPhase.WaitingForWorld && _vm.AttachedGame is { } game) parts.Add($"{game.Title} ({game.Place})");
        if (_vm.IsConnected)
        {
            parts.Add(Humanize.Players(_vm.Roots.Count(r => r.StartsWith("player:", StringComparison.Ordinal))));
            int worlds = _vm.Roots.Count(r => r.StartsWith("world:", StringComparison.Ordinal));
            if (worlds > 0) parts.Add(worlds == 1 ? "1 dimension" : $"{worlds} dimensions");
            if (_vm.LatencyMs is { } ms) parts.Add($"{ms} ms round trip");
        }
        else if (_vm.PhaseDetail is { } detail) parts.Add(detail);
        HeroDetail.Text = parts.Count > 0 ? string.Join("  ·  ", parts)
            : _vm.LastError is { } err && _vm.Phase == ConnectionPhase.Disconnected ? err.Message
            : "Open a world in Minecraft and attach, or connect to a server with a profile.";
        HeroAction.Content = _vm.PrimaryActionText;
        HeroAction.IsEnabled = _vm.PrimaryAction != ShellPrimaryAction.Busy;
        HeroAction.Style = (Style)FindResource(_vm.PrimaryAction is ShellPrimaryAction.Disconnect or ShellPrimaryAction.StopReconnecting or ShellPrimaryAction.Cancel
            or ShellPrimaryAction.StopWaitingForWorld
            ? (object)typeof(Button) : "AccentButton");
        HeroRetry.Visibility = _vm.Phase is ConnectionPhase.Waiting or ConnectionPhase.Reconnecting ? Visibility.Visible : Visibility.Collapsed;
        AttachStepsHost.Visibility = _vm.ShowAttachProgress ? Visibility.Visible : Visibility.Collapsed;
        OnlineSection.Visibility = _vm.IsConnected && _vm.Roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // B8: world, versions, and a warning when the game is not the version this app is made for
        bool known = _vm.IsConnected && (_vm.WorldName is not null || _vm.MinecraftVersion is not null);
        GameCard.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
        if (known)
        {
            string side = _vm.GameSide switch { "client" => "singleplayer or LAN", "server" => "dedicated server", _ => "" };
            GameLine.Text = (_vm.WorldName ?? "World") + (side.Length > 0 ? $"  ·  {side}" : "")
                            + (_vm.Info is { MaxPlayers: { } max } ? $"  ·  {_vm.OnlinePlayers} of {max} players" : "");
            GameVersions.Text = $"Minecraft {_vm.MinecraftVersion ?? "unknown"}, LiveNBT agent {_vm.AgentVersion ?? "unknown"}, this app {AppInfo.Version} (made for {AppInfo.BuiltForMinecraft})";
            GameWarning.Text = _vm.VersionWarning ?? "";
            GameWarning.Visibility = _vm.VersionWarning is null ? Visibility.Collapsed : Visibility.Visible;
        }

        // C3: Connect only when there is nothing going on; while connecting it is the Cancel button
        bool busy = _vm.PrimaryAction == ShellPrimaryAction.Busy;
        bool connecting = _vm.Phase == ConnectionPhase.Connecting;
        AttachButton.IsEnabled = !busy && !connecting && !_vm.IsConnected;
        ConnectButton.Content = connecting ? "Cancel" : "Connect";
        ConnectButton.IsEnabled = connecting || (!busy && !_vm.IsConnected && _vm.SelectedProfile is not null);
        DisconnectButton.IsEnabled = _vm.Phase is ConnectionPhase.Connected or ConnectionPhase.Reconnecting or ConnectionPhase.Waiting
            or ConnectionPhase.WaitingForWorld;
        DisconnectButton.Content = _vm.Phase switch
        {
            ConnectionPhase.Waiting or ConnectionPhase.WaitingForWorld => "Stop waiting",
            ConnectionPhase.Reconnecting => "Stop reconnecting",
            _ => "Disconnect",
        };
    }

    private async void OnHeroAction(object sender, RoutedEventArgs e) => await ShellActivity.Run(_vm.RunPrimaryActionAsync);

    private async void OnRetryNow(object sender, RoutedEventArgs e) => await ShellActivity.Run(_vm.RetryNowAsync);

    private async void OnAttach(object sender, RoutedEventArgs e) => await ShellActivity.Run(_vm.ShellAttachAsync);

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_vm.Phase == ConnectionPhase.Connecting) { _vm.CancelConnect(); return; }
        await ShellActivity.Run(() => _vm.ConnectAsync());   // the shell toasts the outcome
    }

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_vm.BuildDiagnostics());
            Notify.Show("Diagnostics copied. Paste them into a bug report; the access key is not included.", NotifyKind.Success);
        }
        catch (Exception ex) { Notify.Show("Couldn't copy: " + ex.Message, NotifyKind.Error); }
    }

    private async void OnDisconnect(object sender, RoutedEventArgs e) => await _vm.DisconnectAsync();

    private void OnEditProfiles(object sender, RoutedEventArgs e) => ProfilesDialog.Edit(_vm, Window.GetWindow(this));

    private async void OnRootChip(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string root) return;
        ShellPages.OpenInEditor(root);
        await Task.CompletedTask;
    }

    private async void OnDetect(object sender, RoutedEventArgs e)
    {
        DetectStatus.Visibility = Visibility.Visible;
        DetectStatus.Text = "Looking for LiveNBT in the games on this PC...";
        DetectButton.IsEnabled = false;
        IReadOnlyList<FoundGameConfig> found;
        try { found = await Task.Run(() => GameConfigLocator.FindAll(AttachService.FindAllMinecraft())); }
        catch (Exception ex)
        {
            DetectStatus.Text = "Couldn't look for games: " + ex.Message;
            return;
        }
        finally { DetectButton.IsEnabled = true; }

        if (found.Count == 0)
        {
            string message = $"No LiveNBT config found. Looked in {GameConfigLocator.WhereWeLooked}. " +
                             "Start the game with LiveNBT once (or attach to it), then click Detect again.";
            DetectStatus.Text = message;
            Notify.Show("No LiveNBT config found on this PC", NotifyKind.Warning);
            return;
        }
        if (found.Count == 1) { UseDetected(found[0], onlyOne: true); return; }

        // several games have LiveNBT: the same pick list as the Profiles window (running games first)
        var menu = new ContextMenu { PlacementTarget = DetectButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (FoundGameConfig c in found)
        {
            var item = new MenuItem { Header = c.Summary, ToolTip = c.ConfigFile };
            item.Click += (_, _) => UseDetected(c, onlyOne: false);
            menu.Items.Add(item);
        }
        DetectStatus.Text = $"Found {found.Count} games with LiveNBT. Pick one from the list.";
        menu.IsOpen = true;
    }

    private void UseDetected(FoundGameConfig config, bool onlyOne)
    {
        Profile profile;
        try { profile = _vm.UseDetectedConfig(config, onlyOne); }
        catch (Exception ex) { DetectStatus.Text = "Couldn't save the profile: " + ex.Message; return; }
        DetectStatus.Text = $"Saved profile \"{profile.Name}\" ({config.Label}, 127.0.0.1:{config.Port}). Click Connect to use it.";
        Notify.Show($"Found {config.Label} and saved a profile", NotifyKind.Success);
    }

    private void OnAutoReconnectClick(object sender, RoutedEventArgs e)
    {
        AppPreferences.Set(nameof(AppSettings.AutoReconnect), s => s.AutoReconnect = _vm.AutoReconnect);
    }

    private void OnAutoConnectClick(object sender, RoutedEventArgs e)
    {
        bool on = AutoConnectBox.IsChecked == true;
        AppPreferences.Set(nameof(AppSettings.AutoConnect), s => s.AutoConnect = on);
    }
}

/// <summary>Opens the profiles dialog and restores a sensible selection afterwards (shared by the shell and pages).</summary>
public static class ProfilesDialog
{
    public static void Edit(MainViewModel vm, Window? owner)
    {
        string? selectedName = vm.SelectedProfile?.Name;
        var dialog = new ProfilesWindow(vm, AppPreferences.Current) { Owner = owner };
        if (dialog.ShowDialog() != true) return;
        AppPreferences.Save();
        AppPreferences.Raise(nameof(AppSettings.AutoConnect));
        // the dialog rebuilt the Profiles collection: restore a sensible selection
        vm.SelectedProfile = vm.Profiles.FirstOrDefault(p => p.Name == selectedName) ?? vm.Profiles.FirstOrDefault();
    }
}
