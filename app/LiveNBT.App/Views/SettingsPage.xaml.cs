using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>App settings in the Windows 11 Settings layout: a card per setting, About at the bottom.</summary>
public partial class SettingsPage : UserControl, IShellPage
{
    private sealed record StartOption(string Key, string Title);

    private readonly MainViewModel _vm;
    private bool _loading;

    public SettingsPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        string version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "";
        int plus = version.IndexOf('+');
        VersionText.Text = "LiveNBT " + (plus > 0 ? version[..plus] : version);
        SettingsPathText.Text = SettingsFolder;
        AppPreferences.Changed += _ => Load();
        Motion.EnabledChanged += Load;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsConnected) or nameof(MainViewModel.VersionWarning) or nameof(MainViewModel.Phase))
                UpdateGameInfo();
        };
        Load();
    }

    private static string SettingsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveNBT");

    public Task OnNavigatedToAsync() { Load(); return Task.CompletedTask; }
    public void OnNavigatedFrom() { }

    private void Load()
    {
        _loading = true;
        try
        {
            AppSettings s = AppPreferences.Current;
            ReduceMotionBox.IsChecked = AppPreferences.ReduceMotionEffective;
            MotionReset.Visibility = s.ReduceMotion is null ? Visibility.Collapsed : Visibility.Visible;
            MotionDescription.Text = s.ReduceMotion is null
                ? $"Turns off animations and transitions. Following Windows right now ({(SystemParameters.ClientAreaAnimation ? "animations on" : "animations off")})."
                : "Turns off animations and transitions. You chose this; Windows' setting is ignored.";
            double size = s.TreeFontSize is >= 8 and <= 32 ? s.TreeFontSize : 12;
            FontSizeText.Text = $"{size:0} pt";
            SidebarBox.IsChecked = s.SidebarCollapsed;
            ConfirmDeleteBox.IsChecked = s.ConfirmDelete;
            AutoConnectBox.IsChecked = s.AutoConnect;
            UpdatesBox.IsChecked = s.CheckForUpdatesOnStart;
            int refresh = s.RefreshSeconds is 1 or 2 or 5 ? s.RefreshSeconds : 2;
            RefreshBox.SelectedItem = RefreshBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == refresh.ToString());
            UpdateGameInfo();

            var options = new List<StartOption> { new("last", "Last page used") };
            options.AddRange(ShellPages.All.Select(p => new StartOption(p.Key, p.Title)));
            if (StartPageBox.ItemsSource is not List<StartOption> current || !current.SequenceEqual(options))
                StartPageBox.ItemsSource = options;
            StartPageBox.SelectedItem = ((List<StartOption>)StartPageBox.ItemsSource).FirstOrDefault(o => o.Key == s.StartPage)
                                        ?? options[0];
        }
        finally { _loading = false; }
    }

    private void OnReduceMotion(object sender, RoutedEventArgs e)
    {
        bool reduce = ReduceMotionBox.IsChecked == true;
        AppPreferences.Set(nameof(AppSettings.ReduceMotion), s => s.ReduceMotion = reduce);
        Motion.SetEnabled(!reduce);
        Notify.Show(reduce ? "Animations off" : "Animations on", NotifyKind.Info);
    }

    private void OnMotionReset(object sender, RoutedEventArgs e)
    {
        AppPreferences.Set(nameof(AppSettings.ReduceMotion), s => s.ReduceMotion = null);
        Motion.SetEnabled(!AppPreferences.ReduceMotionEffective);
    }

    private void SetFont(double size)
    {
        size = Math.Clamp(size, 8, 32);
        AppPreferences.Set(nameof(AppSettings.TreeFontSize), s => s.TreeFontSize = size);
    }

    private double CurrentFont => AppPreferences.Current.TreeFontSize is >= 8 and <= 32 ? AppPreferences.Current.TreeFontSize : 12;
    private void OnFontSmaller(object sender, RoutedEventArgs e) => SetFont(CurrentFont - 1);
    private void OnFontBigger(object sender, RoutedEventArgs e) => SetFont(CurrentFont + 1);
    private void OnFontReset(object sender, RoutedEventArgs e) => SetFont(12);

    private void OnSidebar(object sender, RoutedEventArgs e)
    {
        bool on = SidebarBox.IsChecked == true;
        AppPreferences.Set(nameof(AppSettings.SidebarCollapsed), s => s.SidebarCollapsed = on);
    }

    private void OnStartPage(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || StartPageBox.SelectedItem is not StartOption o) return;
        AppPreferences.Set(nameof(AppSettings.StartPage), s => s.StartPage = o.Key);
    }

    private void OnConfirmDelete(object sender, RoutedEventArgs e)
    {
        bool on = ConfirmDeleteBox.IsChecked == true;
        AppPreferences.Set(nameof(AppSettings.ConfirmDelete), s => s.ConfirmDelete = on);
    }

    private void OnAutoReconnect(object sender, RoutedEventArgs e) =>
        AppPreferences.Set(nameof(AppSettings.AutoReconnect), s => s.AutoReconnect = _vm.AutoReconnect);

    private void OnAutoConnect(object sender, RoutedEventArgs e)
    {
        bool on = AutoConnectBox.IsChecked == true;
        AppPreferences.Set(nameof(AppSettings.AutoConnect), s => s.AutoConnect = on);
    }

    private void OnUpdates(object sender, RoutedEventArgs e)
    {
        bool on = UpdatesBox.IsChecked == true;
        AppPreferences.Set(nameof(AppSettings.CheckForUpdatesOnStart), s => s.CheckForUpdatesOnStart = on);
    }

    private void OnRefreshInterval(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RefreshBox.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out int seconds)) return;
        AppPreferences.Set(nameof(AppSettings.RefreshSeconds), s => s.RefreshSeconds = seconds);
    }

    private async void OnDisconnectNow(object sender, RoutedEventArgs e) => await _vm.DisconnectAsync();

    /// <summary>B8: the connected game's versions next to this app's.</summary>
    private void UpdateGameInfo()
    {
        GameVersionText.Text = _vm.IsConnected && (_vm.MinecraftVersion ?? _vm.AgentVersion) is not null
            ? $"Connected game: Minecraft {_vm.MinecraftVersion ?? "unknown"}, agent {_vm.AgentVersion ?? "unknown"}"
              + (_vm.VersionMismatch ? $". This app is made for {AppInfo.BuiltForMinecraft}." : "")
            : "";
        GameVersionText.Visibility = GameVersionText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RunningDisconnect.IsEnabled = _vm.IsConnected;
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

    private void OnProjectPage(object sender, RoutedEventArgs e) => Open("https://github.com/Nitro70/LiveNBTEditor");

    private void OnSettingsFolder(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(SettingsFolder); } catch { /* opening will report it */ }
        Open(SettingsFolder);
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Notify.Show("Couldn't open it: " + ex.Message, NotifyKind.Error); }
    }
}
