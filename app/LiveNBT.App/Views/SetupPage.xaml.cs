using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;
using LiveNBT.Setup;

namespace LiveNBT.App.Views;

/// <summary>Install and updates: this app against the newest release, every release with its
/// supported status for the detected game, and buttons that install LiveNBT permanently.</summary>
public partial class SetupPage : UserControl, IShellPage
{
    /// <summary>Where to look for Minecraft; tests and offscreen renders point it at fake folders.</summary>
    public static ClientLocations? ClientLocationsOverride { get; set; }

    public SetupPageViewModel ViewModel { get; } = new();
    private DateTime _loadedAt = DateTime.MinValue;
    private readonly MainViewModel? _main;

    public SetupPage() : this(null) { }

    public SetupPage(MainViewModel? main)
    {
        InitializeComponent();
        DataContext = ViewModel;
        _main = main;
        ViewModel.DetectGame(ClientLocationsOverride);
        ViewModel.DetectStale(ClientLocationsOverride);
        if (UpdateService.LastFeed is { } feed) { ViewModel.Apply(feed); _loadedAt = DateTime.Now; }
        if (_main is not null)
            _main.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsConnected)) await RefreshAgentInfoAsync();
            };
    }

    public async Task OnNavigatedToAsync()
    {
        _ = RefreshAgentInfoAsync();
        ViewModel.DetectStale(ClientLocationsOverride);
        if (DateTime.Now - _loadedAt < TimeSpan.FromMinutes(10)) return;
        _loadedAt = DateTime.Now;
        ViewModel.DetectGame(ClientLocationsOverride);
        await ViewModel.LoadAsync(force: false);
    }

    /// <summary>
    /// Asks the connected agent which version it is and which Minecraft it runs (the "info" op of
    /// protocol 0.7). Feature detection: an older agent answers with an error, and the page says it
    /// is connected but too old to report a version.
    /// </summary>
    private async Task RefreshAgentInfoAsync()
    {
        if (_main is not { IsConnected: true }) { ViewModel.ClearAgentInfo(); return; }
        try
        {
            ServerMessage reply = await _main.RequestAsync("info").WaitAsync(TimeSpan.FromSeconds(4));
            if (!reply.Ok) { ViewModel.ApplyAgentInfo(null, null, null); return; }
            (string? agent, string? mc, string? side) = ParseInfo(reply.RawValue);
            ViewModel.ApplyAgentInfo(agent, mc, side);
        }
        catch { ViewModel.ClearAgentInfo(); }
    }

    /// <summary>Reads agent, minecraft and side from an info reply value (missing fields are null).</summary>
    public static (string? Agent, string? Minecraft, string? Side) ParseInfo(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return (null, null, null);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawValue);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);
            string? S(string k) => doc.RootElement.TryGetProperty(k, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            return (S("agent"), S("minecraft"), S("side"));
        }
        catch (JsonException) { return (null, null, null); }
    }

    public void OnNavigatedFrom() { }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        ViewModel.Status = "Asking GitHub...";
        ViewModel.DetectGame(ClientLocationsOverride);
        await ViewModel.LoadAsync(force: true);
        _loadedAt = DateTime.Now;
        ViewModel.Status = "";
    }

    private static void OpenInBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Notify.Show("Could not open the browser: " + ex.Message, NotifyKind.Error); }
    }

    private void OnDownload(object sender, RoutedEventArgs e) => OpenInBrowser(ViewModel.Newer?.HtmlUrl ?? UpdateService.Releases.ReleasesPageUrl);

    private void OnOpenLatest(object sender, RoutedEventArgs e) => OpenInBrowser(ViewModel.Latest?.HtmlUrl ?? UpdateService.Releases.ReleasesPageUrl);

    private void OnOpenRelease(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ReleaseRow row) OpenInBrowser(row.Release.HtmlUrl);
    }

    private void OnToggleNotes(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ReleaseRow row) row.ShowNotes = !row.ShowNotes;
    }

    private void OnInstallClient(object sender, RoutedEventArgs e) => OpenBundled(server: false);

    private void OnInstallServer(object sender, RoutedEventArgs e) => OpenBundled(server: true);

    private void OpenBundled(bool server)
    {
        string? jar = UpdateService.ExtractBundledAgent();
        if (jar is null)
        {
            Notify.Show("This build has no bundled agent. Use Install on a version in the list.", NotifyKind.Warning);
            return;
        }
        Open(jar, UpdateService.BundledAgentMinecraft, server);
    }

    private async void OnInstallRelease(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReleaseRow row) return;
        if (row.Status == SupportStatus.NotSupported &&
            MessageBox.Show(Window.GetWindow(this)!,
                $"{row.Tag} is for Minecraft {row.Minecraft}, not {ViewModel.SelectedCompare}. The agent will not load in other versions.\n\nInstall it anyway?",
                "Different Minecraft version", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        ViewModel.Status = $"Downloading {row.Tag}...";
        var progress = new Progress<double>(p => ViewModel.Status = $"Downloading {row.Tag}... {p:P0}");
        DownloadResult d = await UpdateService.DownloadAgentAsync(row.Release, progress);
        ViewModel.Status = d.Ok ? $"{row.Tag}: {d.Message}" : $"{row.Tag}: {d.Message}";
        if (!d.Ok) { Notify.Show($"Download failed: {d.Message}", NotifyKind.Error); return; }
        Open(d.Path!, row.Release.Minecraft, server: false);
    }

    private void Open(string jar, string? minecraft, bool server)
    {
        var w = new InstallTargetWindow([jar], minecraft, ClientLocationsOverride) { Owner = Window.GetWindow(this) };
        if (server) w.ServerTile.IsChecked = true;
        w.ShowDialog();
        ViewModel.DetectGame(ClientLocationsOverride);
    }
}
