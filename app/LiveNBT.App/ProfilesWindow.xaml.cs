using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App;

/// <summary>Mutable editing copy of a <see cref="Profile"/> (records don't two-way bind).</summary>
public sealed class ProfileEdit : ViewModelBase
{
    private string _name = "New profile";
    private string _host = "127.0.0.1";
    private string _port = "25599";
    private string _token = "";

    public string Name { get => _name; set => Set(ref _name, value); }
    public string Host { get => _host; set => Set(ref _host, value); }
    public string Port { get => _port; set => Set(ref _port, value); }
    public string Token { get => _token; set => Set(ref _token, value); }

    public Profile ToProfile() =>
        new(Name.Trim().Length == 0 ? "Unnamed" : Name.Trim(), Host.Trim(), int.TryParse(Port, out int p) ? p : 25599, Token.Trim());
}

/// <summary>Profile CRUD + app-behavior options. Replaces the old edit-JSON-in-notepad flow.</summary>
public partial class ProfilesWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppSettings _settings;
    private readonly ObservableCollection<ProfileEdit> _profiles;

    public ProfilesWindow(MainViewModel vm, AppSettings settings)
    {
        InitializeComponent();
        WindowTheming.UseDarkTitleBar(this);
        _vm = vm;
        _settings = settings;
        _profiles = new ObservableCollection<ProfileEdit>(vm.Profiles.Select(p => new ProfileEdit
        {
            Name = p.Name, Host = p.Host, Port = p.Port.ToString(), Token = p.Token,
        }));
        ProfileList.ItemsSource = _profiles;
        ProfileList.SelectedItem = _profiles.FirstOrDefault();
        AutoConnectBox.IsChecked = settings.AutoConnect;
        AutoReconnectBox.IsChecked = settings.AutoReconnect;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        => Form.DataContext = ProfileList.SelectedItem;

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var p = new ProfileEdit();
        _profiles.Add(p);
        ProfileList.SelectedItem = p;
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is ProfileEdit p)
        {
            int i = _profiles.IndexOf(p);
            _profiles.Remove(p);
            ProfileList.SelectedItem = _profiles.Count > 0 ? _profiles[Math.Min(i, _profiles.Count - 1)] : null;
        }
    }

    private string _lastConfigFile = Shell.LocalGameConfig.DefaultPath;

    /// <summary>
    /// Fill the selected profile from a game's own config: no copy-pasting tokens. Looks in every
    /// game folder on this PC (running games first); with several, a menu asks which one.
    /// </summary>
    private async void OnDetect(object sender, RoutedEventArgs e)
    {
        DetectButton.IsEnabled = false;
        DetectStatus.Text = "Looking for LiveNBT in the games on this PC...";
        IReadOnlyList<FoundGameConfig> found;
        try
        {
            found = await Task.Run(() => GameConfigLocator.FindAll(AttachService.FindAllMinecraft()));
        }
        finally { DetectButton.IsEnabled = true; }

        if (found.Count == 0)
        {
            DetectStatus.Text = $"No LiveNBT config found. Looked in {GameConfigLocator.WhereWeLooked}. " +
                                "Start the game with LiveNBT once (or attach to it), or use Browse to pick a livenbt.json.";
            return;
        }
        if (found.Count == 1) { Fill(found[0]); return; }

        var menu = new ContextMenu { PlacementTarget = DetectButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (FoundGameConfig c in found)
        {
            var item = new MenuItem { Header = c.Summary, ToolTip = c.ConfigFile, Tag = c };
            item.Click += (_, _) => Fill(c);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var browse = new MenuItem { Header = "Browse for livenbt.json..." };
        browse.Click += OnBrowse;
        menu.Items.Add(browse);
        DetectStatus.Text = $"Found {found.Count} games with LiveNBT. Pick one from the list.";
        menu.IsOpen = true;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Pick the game's config\\livenbt.json",
            Filter = "LiveNBT config (livenbt.json)|livenbt.json|JSON files (*.json)|*.json",
            InitialDirectory = Directory.Exists(Path.GetDirectoryName(_lastConfigFile)) ? Path.GetDirectoryName(_lastConfigFile) : null,
        };
        if (dlg.ShowDialog(this) != true) return;
        if (AttachService.ReadConfig(dlg.FileName) is not { } ep)
        {
            DetectStatus.Text = "That file has no LiveNBT token. Start the game or server with LiveNBT once so it writes one.";
            return;
        }
        string label = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(dlg.FileName)) ?? "") is { Length: > 0 } folder ? folder : "Game";
        Fill(new FoundGameConfig(label, dlg.FileName, ep.Port, ep.Token, false));
    }

    private void Fill(FoundGameConfig c)
    {
        if (ProfileList.SelectedItem is not ProfileEdit p) { OnAdd(this, new RoutedEventArgs()); p = (ProfileEdit)ProfileList.SelectedItem!; }
        p.Host = "127.0.0.1";
        p.Port = c.Port.ToString();
        p.Token = c.Token;
        if (p.Name is "New profile" or "Unnamed" || p.Name.Trim().Length == 0) p.Name = c.Label;
        _lastConfigFile = c.ConfigFile;
        DetectStatus.Text = $"Filled in from {c.Label}: port {c.Port} and its token ({c.ConfigFile}). Save to keep it.";
    }

    private void OnOpenConfigFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.GetDirectoryName(_lastConfigFile)!;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start("explorer.exe", dir);
        }
        catch (Exception ex) { DetectStatus.Text = "Couldn't open the folder: " + ex.Message; }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // a typo'd port used to silently save as 25599; surface it instead
        foreach (var p in _profiles)
        {
            if (!int.TryParse(p.Port, out int port) || port is < 1 or > 65535)
            {
                ProfileList.SelectedItem = p;
                DetectStatus.Text = $"Profile \"{p.Name}\": the port must be a number from 1 to 65535.";
                return;
            }
        }
        _vm.Profiles.Clear();
        foreach (var p in _profiles) _vm.Profiles.Add(p.ToProfile());
        _vm.SaveProfiles();
        _settings.AutoConnect = AutoConnectBox.IsChecked == true;
        _settings.AutoReconnect = AutoReconnectBox.IsChecked == true;
        _vm.AutoReconnect = _settings.AutoReconnect;
        DialogResult = true;
    }
}
