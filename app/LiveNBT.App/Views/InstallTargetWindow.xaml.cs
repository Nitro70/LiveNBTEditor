using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LiveNBT.App.Services;
using LiveNBT.Setup;
using Microsoft.Win32;

namespace LiveNBT.App.Views;

/// <summary>
/// "Install permanently" for any set of Java agent jars: into this PC's launcher profiles or into a
/// server folder (start script patched, or the exact line to paste for MCSManager, Pterodactyl,
/// systemd and other panels). Preview shows every change before anything is written.
/// </summary>
public partial class InstallTargetWindow : Window
{
    private readonly IReadOnlyList<string> _jars;
    private readonly string? _agentMinecraft;
    private ClientLocations _client;
    private readonly SystemLocations _system;
    private ServerInfo? _server;
    private OfficialLauncherInfo? _launcher;

    private readonly ObservableCollection<ProfileRow> _profiles = [];
    private readonly ObservableCollection<FactRow> _facts = [];
    private readonly ObservableCollection<ResultRow> _results = [];
    private readonly ObservableCollection<ManualRow> _manual = [];
    private readonly List<BindOption> _binds = [];
    private readonly Func<bool> _isLauncherRunning;
    private readonly Func<bool> _closeLauncher;
    private bool _lastDryRun;

    /// <summary>True once an install has completed (the return value of <see cref="InstallHooks"/>).</summary>
    public bool Installed { get; private set; }

    private bool HasLiveNbt => _jars.Any(j => Path.GetFileName(j).StartsWith("livenbt-agent", StringComparison.OrdinalIgnoreCase));

    public InstallTargetWindow(IReadOnlyList<string> jarPaths, string? agentMinecraftVersion = null,
                               ClientLocations? client = null, SystemLocations? system = null,
                               Func<bool>? isLauncherRunning = null, Func<bool>? closeLauncher = null)
    {
        _jars = jarPaths;
        _agentMinecraft = agentMinecraftVersion;
        _client = client ?? ClientLocations.Default;
        _system = system ?? SystemLocations.Default;
        _isLauncherRunning = isLauncherRunning ?? ClientInstaller.OfficialLauncherRunning;
        _closeLauncher = closeLauncher ?? (() => ClientInstaller.CloseOfficialLauncher(TimeSpan.FromSeconds(15)));
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);

        JarList.ItemsSource = _jars.Select(JarRow.For).ToList();
        ProfileList.ItemsSource = _profiles;
        ServerFacts.ItemsSource = _facts;
        ResultList.ItemsSource = _results;
        ManualList.ItemsSource = _manual;
        HeaderText.Text = _jars.Count == 1 ? $"Install {Path.GetFileName(_jars[0])} permanently" : $"Install {_jars.Count} agents permanently";
        NetworkGrid.Visibility = HasLiveNbt ? Visibility.Visible : Visibility.Collapsed;

        LoadClient();
        FillBindOptions(null, null);
        PortBox.TextChanged += (_, _) => RefreshBindWarning();
        Drop += OnDropFolder;
        DragOver += OnDragOver;
    }

    // ------------------------------------------------------------------ target

    private bool IsServer => ServerTile.IsChecked == true;

    private void OnTargetChanged(object sender, RoutedEventArgs e)
    {
        if (ClientPanel is null || ServerPanel is null) return;   // fired while InitializeComponent runs
        ClientPanel.Visibility = IsServer ? Visibility.Collapsed : Visibility.Visible;
        ServerPanel.Visibility = IsServer ? Visibility.Visible : Visibility.Collapsed;
        ClearResult();
        UpdateButtons();
    }

    /// <summary>Switches to the server target and inspects the folder (also used by drag and drop).</summary>
    public void SelectServer(string dir)
    {
        ServerTile.IsChecked = true;
        ServerDirBox.Text = dir;
        InspectServer();
    }

    private void LoadClient()
    {
        _launcher = ClientDetector.DetectOfficial(_client);
        McDirText.Text = "Minecraft folder: " + _launcher.MinecraftDir + (_launcher.HasProfiles ? $"  ({_launcher.LauncherDescription})" : "");
        McDirText.ToolTip = _launcher.MinecraftDir;
        _profiles.Clear();
        bool both = _launcher.HasClassicProfiles && _launcher.HasStoreProfiles;
        foreach (LauncherProfile p in _launcher.Profiles
                     .OrderByDescending(p => ClientInstaller.IsTarget(p, _agentMinecraft))
                     .ThenByDescending(p => p.LastUsed ?? DateTimeOffset.MinValue))
        {
            bool match = ClientInstaller.IsTarget(p, _agentMinecraft);
            bool has = p.JavaArgs is { } a && _jars.Any(j => JavaCommandLine.HasAgent(a, Path.GetFileName(j)));
            string detail = (p.GameVersion is { } v ? "Minecraft " + v : p.LastVersionId ?? "") + (has ? ", already loads it" : "");
            if (p.TracksLatestSnapshot) detail = "snapshots are not supported";
            else if (p.TracksLatestRelease && match) detail += ", follows the newest release";
            string name = p.DisplayName + (both && p.Store ? "  (Store launcher)" : "");
            _profiles.Add(new ProfileRow(p.Id, name, detail)
            {
                Selected = match,
                CanSelect = !p.TracksLatestSnapshot,
                Tip = p.TracksLatestSnapshot ? "Snapshot profiles change every week, so LiveNBT is never wired into them."
                    : p.TracksLatestRelease ? "Follows Mojang's newest release: after a Minecraft update it starts without LiveNBT until you install the matching version."
                    : null,
            });
        }
        IReadOnlyList<string> stale = ClientInstaller.StaleProfiles(_client);
        ProfilesHint.Text = (!_launcher.HasProfiles
            ? "No launcher profiles here. Open the Minecraft launcher once, or pick the folder your launcher uses."
            : _agentMinecraft is { } mc
                ? $"Ticked: the profiles that run Minecraft {mc}, which these agents are built for."
                : "Ticked: the profiles that run Minecraft 26.x. Untick any you want to leave alone.")
            + (stale.Count > 0 ? "\n" + string.Join("\n", stale) : "");
    }

    private void OnChangeMcDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Pick the Minecraft folder (the one with launcher_profiles.json)" };
        if (dlg.ShowDialog(this) != true) return;
        _client = new ClientLocations { MinecraftDir = dlg.FolderName };
        LoadClient();
        ClearResult();
    }

    private void OnBrowseServer(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Pick the server folder (the one with server.jar)" };
        if (dlg.ShowDialog(this) == true) SelectServer(dlg.FolderName);
    }

    private void OnServerDirCommitted(object sender, RoutedEventArgs e) => InspectServer();

    private void OnServerDirKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        InspectServer();
        e.Handled = true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDropFolder(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        string p = paths[0];
        SelectServer(File.Exists(p) ? Path.GetDirectoryName(p)! : p);
    }

    private void InspectServer()
    {
        string dir = ServerDirBox.Text.Trim().Trim('"');
        _facts.Clear();
        _server = null;
        ClearResult();
        if (dir.Length == 0) { UpdateButtons(); return; }
        if (!Directory.Exists(dir))
        {
            _facts.Add(FactRow.Warn("That folder does not exist."));
            UpdateButtons();
            return;
        }
        ServerInfo info = ServerInspector.Inspect(dir, _system);
        _server = info;
        if (info.ServerJar is { } j)
        {
            string v = j.MinecraftVersion is { } mv ? $"Minecraft {mv}" : "version unknown";
            bool mismatch = _agentMinecraft is not null && j.MinecraftVersion is not null && !MinecraftVersionComparer.Same(_agentMinecraft, j.MinecraftVersion);
            _facts.Add(mismatch
                ? FactRow.Warn($"{Path.GetFileName(j.Path)}: {v}, but these agents are built for {_agentMinecraft}. They will not load.")
                : FactRow.Ok($"{Path.GetFileName(j.Path)}: {v}"));
        }
        else _facts.Add(FactRow.Warn("No Minecraft server jar here. Check this is the server folder."));
        foreach (string s in info.ScriptLaunches.Select(s => Path.GetFileName(s.ScriptPath)).Distinct())
            _facts.Add(FactRow.Ok($"start script {s} will get the -javaagent argument"));
        if (info.UserJvmArgsPath is not null) _facts.Add(FactRow.Info("user_jvm_args.txt found"));
        if (info.Panel.Kind != PanelKind.None)
            _facts.Add(FactRow.Info($"Run by {ServerInstaller.PanelName(info.Panel.Kind)}" +
                                    (info.Panel.InstanceName is { } n ? $" (\"{n}\")" : "") + ": you get the exact start command to paste there."));
        foreach (SystemdUnit u in info.SystemdUnits) _facts.Add(FactRow.Info($"systemd unit {Path.GetFileName(u.UnitPath)}: you get the new ExecStart line"));
        if (info.ScriptLaunches.Count == 0 && info.Panel.Kind == PanelKind.None && info.SystemdUnits.Count == 0 && info.UserJvmArgsPath is null)
            _facts.Add(FactRow.Info("No start script found: you get the exact arguments to add to your start command."));
        if (info.ExistingConfig is { } cfg) _facts.Add(FactRow.Info($"LiveNBT config found (port {cfg.Port}); its token is kept."));

        FillBindOptions(info.ExistingConfig?.Bind, UncHost(dir));
        if (info.ExistingConfig is { } c2) PortBox.Text = c2.Port.ToString();
        RefreshBindWarning();
        UpdateButtons();
    }

    private static string? UncHost(string dir) =>
        dir.StartsWith(@"\\", StringComparison.Ordinal) && dir.Length > 2 ? dir[2..].Split('\\')[0] : null;

    // ------------------------------------------------------------------ network

    private sealed record BindOption(string Label, string? Value);

    private void FillBindOptions(string? existing, string? uncHost)
    {
        _binds.Clear();
        _binds.Add(new BindOption("This machine only (127.0.0.1)", LiveNbtConfig.Loopback));
        if (uncHost is not null)
        {
            string? ip = null;
            try
            {
                Task<IPAddress[]> t = Dns.GetHostAddressesAsync(uncHost);
                if (t.Wait(1500)) ip = t.Result.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString();
            }
            catch { /* unresolvable share host */ }
            if (ip is not null) _binds.Add(new BindOption($"The server's LAN address ({uncHost}, {ip})", ip));
        }
        else
        {
            foreach (string ip in NetworkInfo.LanAddresses()) _binds.Add(new BindOption($"Local network ({ip})", ip));
        }
        _binds.Add(new BindOption("Every network (0.0.0.0)", LiveNbtConfig.AllInterfaces));
        if (existing is not null && _binds.All(b => b.Value != existing)) _binds.Add(new BindOption($"Keep {existing}", existing));
        BindCombo.ItemsSource = _binds.Select(b => b.Label).ToList();
        int idx = existing is not null ? _binds.FindIndex(b => b.Value == existing) : (_binds.Count > 2 ? 1 : 0);
        BindCombo.SelectedIndex = Math.Max(0, idx);
    }

    private string SelectedBind => BindCombo.SelectedIndex >= 0 && BindCombo.SelectedIndex < _binds.Count
        ? _binds[BindCombo.SelectedIndex].Value ?? LiveNbtConfig.Loopback : LiveNbtConfig.Loopback;

    private void OnBindChanged(object sender, SelectionChangedEventArgs e) => RefreshBindWarning();

    private void RefreshBindWarning()
    {
        if (BindWarning is null || PortBox is null) return;
        string? w = NetworkInfo.BindWarning(SelectedBind, int.TryParse(PortBox?.Text, out int p) ? p : LiveNbtConfig.DefaultPort);
        BindWarning.Text = w ?? "";
        BindWarning.Visibility = w is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ actions

    private void UpdateButtons()
    {
        bool ready = !IsServer || _server is { Exists: true };
        InstallButton.IsEnabled = PreviewButton.IsEnabled = UninstallButton.IsEnabled = ready;
        InstallButtonText.Text = IsServer ? "Install on server" : "Install";
    }

    private async void OnPreview(object sender, RoutedEventArgs e) => await PreviewAsync();

    /// <summary>Dry run: fills the result card with what would change.</summary>
    public Task PreviewAsync() => RunAsync(dryRun: true, uninstall: false);

    private async void OnInstall(object sender, RoutedEventArgs e) => await RunAsync(dryRun: false, uninstall: false);

    private async void OnUninstall(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Remove these agents from the " + (IsServer ? "server folder" : "launcher profiles") + " again?",
                "Uninstall", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunAsync(dryRun: false, uninstall: true);
    }

    private async Task RunAsync(bool dryRun, bool uninstall)
    {
        if (IsServer && _server is null) InspectServer();
        if (IsServer && _server is not { Exists: true }) return;
        int? port = int.TryParse(PortBox.Text, out int pv) && pv is > 0 and < 65536 ? pv : null;
        if (IsServer && HasLiveNbt && port is null) { StatusText.Text = "The port must be a number from 1 to 65535."; return; }

        var agents = _jars.Select(j => new AgentSpec(j)).ToList();
        string bind = SelectedBind;
        bool server = IsServer;
        string? dir = _server?.Dir;
        var keys = _profiles.Where(p => p.Selected && p.CanSelect).Select(p => p.Key).ToList();
        ClientLocations client = _client;
        Func<bool> running = _isLauncherRunning;
        _lastDryRun = dryRun;
        // A16: a fresh game config takes the token the app's Singleplayer profile already has
        string? adopt = null;
        if (!server && HasLiveNbt)
        {
            try
            {
                int cfgPort = LiveNbtConfig.TryRead(ClientDetector.DetectOfficial(client).MinecraftDir)?.Port ?? LiveNbtConfig.DefaultPort;
                adopt = ConnectionProfiles.TokenToAdopt(LoadAppProfiles(), SingleplayerName, LiveNbtConfig.Loopback, cfgPort);
            }
            catch { /* no app profiles: a new token is made */ }
        }
        SetBusy(true, dryRun ? "Checking..." : uninstall ? "Removing..." : "Installing...");
        try
        {
            InstallReport report = await Task.Run(() =>
            {
                if (server)
                    return uninstall
                        ? ServerInstaller.Uninstall(dir!, agents.Select(a => a.FileName).ToList(), dryRun, _system)
                        : ServerInstaller.Install(new ServerInstallOptions
                        {
                            ServerDir = dir!, Agents = agents, DryRun = dryRun, Bind = HasLiveNbt ? bind : null, Port = port,
                            AgentMinecraftVersion = _agentMinecraft, System = _system,
                        });
                return uninstall
                    ? ClientInstaller.Uninstall(client, agents.Select(a => a.FileName).ToList(), dryRun, isLauncherRunning: running)
                    : ClientInstaller.Install(new ClientInstallOptions
                    {
                        Agents = agents, Locations = client, DryRun = dryRun, AgentMinecraftVersion = _agentMinecraft, ProfileKeys = keys,
                        IsLauncherRunning = running, TokenForNewConfig = adopt,
                    });
            });
            ShowReport(report, dryRun, uninstall);
            if (!dryRun && !report.HasErrors)
            {
                string? profileLine = null;
                if (!uninstall)
                {
                    Installed = true;
                    profileLine = SaveConnectionProfile(server, dir, bind, client);
                }
                Notify.Show(uninstall ? "Agents removed." : report.Manual.Count == 0
                    ? "Installed. It loads the next time the game or server starts."
                    : "Installed. One step is left for you: see Add this by hand.", NotifyKind.Success);
                if (!server) LoadClient();
                else InspectServer();
                ShowReport(report, dryRun, uninstall);   // InspectServer cleared the card
                if (profileLine is not null) _results.Add(ResultRow.From(new ReportLine(ReportKind.Info, profileLine)));
            }
        }
        catch (Exception ex)
        {
            _results.Clear();
            _results.Add(ResultRow.From(new ReportLine(ReportKind.Error, ex.Message)));
            ResultCard.Visibility = Visibility.Visible;
        }
        finally { SetBusy(false, null); }
    }

    private const string SingleplayerName = "Singleplayer";

    /// <summary>Where the app keeps its connection profiles; tests and renders point it elsewhere.</summary>
    public static string? AppProfilesDirOverride { get; set; }

    private static List<ConnectionEntry> LoadAppProfiles() =>
        new ProfileStore(AppProfilesDirOverride).Load().Select(p => new ConnectionEntry(p.Name, p.Host, p.Port, p.Token)).ToList();

    /// <summary>
    /// After a LiveNBT install, save a connection profile so Connect just works. A16: an existing
    /// profile is never changed. One with this host, port and token already is left as it is; any
    /// other (a local dedicated server, one made by hand) keeps its token, and a new one is added.
    /// Returns the line for the report, or null when there was nothing to save.
    /// </summary>
    private static string? SaveConnectionProfile(bool server, string? dir, string bind, ClientLocations client)
    {
        try
        {
            string gameDir = server ? dir! : ClientDetector.DetectOfficial(client).MinecraftDir;
            if (LiveNbtConfig.TryRead(gameDir) is not { Token.Length: > 0 } cfg) return null;
            string host = bind is LiveNbtConfig.AllInterfaces ? NetworkInfo.LanAddresses().FirstOrDefault() ?? LiveNbtConfig.Loopback
                          : server ? cfg.Bind : LiveNbtConfig.Loopback;
            string name = server ? Path.GetFileName(dir!.TrimEnd('\\', '/')) : SingleplayerName;
            var store = new ProfileStore(AppProfilesDirOverride);
            List<Profile> list = store.Load();
            ConnectionPlan plan = ConnectionProfiles.Plan(list.Select(p => new ConnectionEntry(p.Name, p.Host, p.Port, p.Token)).ToList(),
                                                          name, host, cfg.Port, cfg.Token);
            if (plan.Action == ConnectionAction.Added)
            {
                list.Add(new Profile(plan.Name, host, cfg.Port, cfg.Token));
                store.Save(list);
            }
            return char.ToUpperInvariant(plan.Describe()[0]) + plan.Describe()[1..] + ".";
        }
        catch { return null; /* the profile is a convenience; the report already shows the token location */ }
    }

    private async void OnCloseLauncher(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Asking the Minecraft launcher to close...");
        bool closed = await Task.Run(_closeLauncher);
        SetBusy(false, null);
        if (!closed)
        {
            StatusText.Text = "The launcher did not close (it may be in the system tray). Close it there, then click Install again.";
            return;
        }
        await RunAsync(dryRun: _lastDryRun, uninstall: false);
    }

    private void ShowReport(InstallReport report, bool dryRun, bool uninstall)
    {
        _results.Clear();
        foreach (ReportLine l in report.Lines) _results.Add(ResultRow.From(l));
        _manual.Clear();
        foreach (ManualStep m in report.Manual) _manual.Add(new ManualRow(m.Where, m.Text, m.Note));
        ResultTitle.Text = dryRun ? "What will change (preview, nothing written yet)"
            : report.HasErrors ? "Finished with problems" : uninstall ? "Removed" : "What changed";
        ManualPanel.Visibility = _manual.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LauncherOpenBar.Visibility = report.LauncherWasOpen && !uninstall ? Visibility.Visible : Visibility.Collapsed;
        ResultCard.Visibility = Visibility.Visible;
        StatusText.Text = report.HasErrors ? "Something failed: see the red lines."
            : dryRun ? $"{report.ChangeCount} change(s) ready. Click Install to apply."
            : $"Done: {report.ChangedFiles.Count} file(s) changed" + (report.Manual.Count > 0 ? ", plus a step for you below." : ".");
        Dispatcher.BeginInvoke(() => Scroll.ScrollToEnd(), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ClearResult()
    {
        if (ResultCard is null) return;
        _results.Clear();
        _manual.Clear();
        ResultCard.Visibility = Visibility.Collapsed;
        LauncherOpenBar.Visibility = Visibility.Collapsed;
        StatusText.Text = "";
    }

    private void SetBusy(bool busy, string? text)
    {
        InstallButton.IsEnabled = PreviewButton.IsEnabled = UninstallButton.IsEnabled = !busy;
        Cursor = busy ? Cursors.Wait : null;
        if (text is not null) StatusText.Text = text;
        if (!busy) UpdateButtons();
    }

    private void OnCopyManual(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ManualRow row) return;
        try
        {
            Clipboard.SetText(row.Text);
            Notify.Show("Copied to the clipboard.", NotifyKind.Success);
        }
        catch { /* clipboard busy */ }
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && IsVisible)
        {
            try { DialogResult = Installed; } catch (InvalidOperationException) { Close(); }
        }
    }

    // ------------------------------------------------------------------ rows

    private static readonly Brush Accent = Res("AccentBrush", Brushes.SteelBlue);
    private static readonly Brush Secondary = Res("TextSecondaryBrush", Brushes.Gray);
    private static readonly Brush Primary = Res("TextPrimaryBrush", Brushes.White);
    private static readonly Brush WarnBrush = Frozen(0xE0, 0xB4, 0x6C);
    private static readonly Brush ErrorBrush = Frozen(0xE0, 0x8C, 0x8C);

    private static Brush Res(string key, Brush fallback) => Application.Current?.TryFindResource(key) as Brush ?? fallback;

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public sealed record JarRow(string Name, string Detail, string Chip, Brush ChipBrush)
    {
        public static JarRow For(string path)
        {
            AgentJarInfo info = AgentJar.Inspect(path);
            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            string where = Path.GetDirectoryName(path) ?? "";
            string detail = $"{size / 1024.0 / 1024.0:0.0} MB, {where}";
            if (!info.Readable) return new JarRow(Path.GetFileName(path), detail, "Not a jar", Res("Bg3Brush", Brushes.DimGray));
            if (!info.SupportsJavaAgentFlag)
                return new JarRow(Path.GetFileName(path), detail + ". No Premain-Class: -javaagent cannot load it.", "Attach only", Res("Bg3Brush", Brushes.DimGray));
            return new JarRow(Path.GetFileName(path), detail, "Java agent", Res("AccentSoftBrush", Brushes.SteelBlue));
        }
    }

    public sealed class ProfileRow(string key, string name, string detail)
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public string Detail { get; } = detail;
        public bool Selected { get; set; }
        public bool CanSelect { get; init; } = true;
        public string? Tip { get; init; }
    }

    public sealed record FactRow(string Glyph, string Text, Brush Brush)
    {
        public static FactRow Ok(string t) => new("\uE73E", t, Accent);
        public static FactRow Info(string t) => new("\uE946", t, Secondary);
        public static FactRow Warn(string t) => new("\uE7BA", t, WarnBrush);
    }

    public sealed record ResultRow(string Glyph, string Text, Brush Brush, Brush TextBrush)
    {
        public static ResultRow From(ReportLine l) => l.Kind switch
        {
            ReportKind.Changed => new("\uE73E", l.Text, Accent, Primary),
            ReportKind.Unchanged => new("\uE8FB", l.Text, Secondary, Secondary),
            ReportKind.Warning => new("\uE7BA", l.Text, WarnBrush, Primary),
            ReportKind.Error => new("\uE783", l.Text, ErrorBrush, ErrorBrush),
            _ => new("\uE946", l.Text, Secondary, Secondary),
        };
    }

    public sealed record ManualRow(string Where, string Text, string? Note)
    {
        public Visibility NoteVisibility => Note is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
