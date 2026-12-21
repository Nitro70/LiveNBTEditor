using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LiveNBT.App.Mods;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>Agent mods: inspect, keep and inject Java agent mods with no mod loader.</summary>
public partial class ModsPage : UserControl, IShellPage
{
    public const string GuideUrl = "https://github.com/Nitro70/LiveNBTEditor/blob/main/docs/agent-mods.md";

    private static readonly Lazy<HttpClient> Http = new(() =>
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LiveNBT-Editor");
        return c;
    });

    private readonly DispatcherTimer _gameTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _refreshing;

    public ModsPageViewModel Vm { get; }

    [ModuleInitializer]
    internal static void Register() =>
        ShellPages.Register(new ShellPageInfo(
            "mods", "Agent mods", "\uEA86", ShellGroup.Tools, 50,
            "Inject Java agent mods into Minecraft without a mod loader",
            vm => new ModsPage(vm),
            ["inject", "mod", "mods", "agent", "javaagent", "attach", "bytebuddy", "developer", "template", "jar", "plugin"]));

    public ModsPage(MainViewModel main) : this(new ModsPageViewModel(main)) { }

    public ModsPage(ModsPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        DataContext = Vm;
        _gameTimer.Tick += async (_, _) => await RefreshGamesAsync();
        Vm.ReloadLibrary();
    }

    public async Task OnNavigatedToAsync()
    {
        Vm.ReloadLibrary();
        await RefreshGamesAsync();
        _gameTimer.Start();
    }

    public void OnNavigatedFrom() => _gameTimer.Stop();

    private async Task RefreshGamesAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try { await Vm.RefreshGamesAsync(); }
        catch { /* WMI hiccup: keep the last list */ }
        finally { _refreshing = false; }
    }

    private static ModCardViewModel? CardOf(object sender) => (sender as FrameworkElement)?.DataContext as ModCardViewModel;

    // ----- header / library -----

    private void OnAddJar(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add agent mod jars",
            Filter = "Java archives (*.jar)|*.jar|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) Vm.AddFiles(dlg.FileNames);
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Vm.Library.Root);
        OpenShell(Vm.Library.Root);
    }

    private async void OnRefreshGames(object sender, RoutedEventArgs e)
    {
        await RefreshGamesAsync();
        Vm.ReloadLibrary();
    }

    private void OnInstallEnabled(object sender, RoutedEventArgs e)
    {
        var enabled = Vm.Mods.Where(m => m.Enabled && m.Report.CanInstall).ToList();
        if (enabled.Count == 0)
        {
            Notify.Show("No enabled mod can be installed permanently (they need a Premain-Class).", NotifyKind.Warning);
            return;
        }
        if (Vm.InstallPermanently(Window.GetWindow(this), enabled) is { } msg) Notify.Show(msg, NotifyKind.Warning);
    }

    // ----- cards -----

    private async void OnInject(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) await Vm.InjectAsync(card);
    }

    private async void OnInjectConfirmed(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) await Vm.InjectAsync(card, confirmed: true);
    }

    private void OnInjectCancel(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) card.PendingWarning = null;
    }

    private void OnInstall(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is not { } card) return;
        card.ClearMessages();
        if (Vm.InstallPermanently(Window.GetWindow(this), [card]) is { } msg)
        {
            card.FailureMessage = "Install permanently is not available here";
            card.FailureHint = msg;
        }
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) Vm.Remove(card);
    }

    private void OnToggleEnabled(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) Vm.SetEnabled(card, !card.Enabled);
    }

    private void OnShowInFolder(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card && File.Exists(card.Entry.Path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{card.Entry.Path}\"") { UseShellExecute = false });
    }

    private void OnCopyArgument(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is not { } card) return;
        string arg = JavaAgentArgument.For(card.Entry.Path, out string? note);
        try
        {
            Clipboard.SetText(arg);
            Notify.Show("Copied " + arg + (note is null ? "" : ". " + note), note is null ? NotifyKind.Success : NotifyKind.Info);
        }
        catch { Notify.Show("Could not reach the clipboard. The argument is: " + arg, NotifyKind.Warning); }
    }

    // ----- review / download -----

    private async void OnDownload(object sender, RoutedEventArgs e) => await Vm.DownloadAsync(Http.Value);

    private void OnAcceptReview(object sender, RoutedEventArgs e) => Vm.AcceptReview();

    private void OnDismissReview(object sender, RoutedEventArgs e) => Vm.DismissReview();

    // ----- drag and drop -----

    private static string[] DroppedFiles(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files ? files : [];

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        bool any = DroppedFiles(e).Length > 0;
        e.Effects = any ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedFiles(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        string[] files = DroppedFiles(e);
        var jars = files.Where(File.Exists).ToList();
        if (jars.Count == 0)
        {
            Notify.Show("Drop .jar files (folders are not added).", NotifyKind.Warning);
            return;
        }
        Vm.AddFiles(jars);
        e.Handled = true;
    }

    // ----- developer tools -----

    private void OnOpenGuide(object sender, RoutedEventArgs e) => OpenShell(GuideUrl);

    private void OnShowTemplate(object sender, RoutedEventArgs e) => Vm.ShowTemplateForm = true;

    private void OnHideTemplate(object sender, RoutedEventArgs e) => Vm.ShowTemplateForm = false;

    private void OnCreateFromTemplate(object sender, RoutedEventArgs e)
    {
        if (ModTemplate.Validate(Vm.NewId, Vm.NewName, Vm.NewPackage) is { } problem)
        {
            Vm.TemplateError = problem;
            return;
        }
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"Choose where to create the {Vm.NewId} folder",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (Vm.CreateFromTemplate(dlg.FolderName, out string? dir) is null && dir is not null) OpenShell(dir);
    }

    private void OnChooseProject(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose your agent mod project folder (the one with gradlew.bat)" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!ModBuilder.LooksLikeGradleProject(dlg.FolderName))
        {
            Notify.Show("That folder has no gradlew.bat and build.gradle.", NotifyKind.Warning);
            return;
        }
        Vm.DevProject = dlg.FolderName;
    }

    private async void OnRebuild(object sender, RoutedEventArgs e)
    {
        if (Vm.DevProject is null) OnChooseProject(sender, e);
        if (Vm.DevProject is null) return;
        await Vm.RebuildAndInjectAsync();
    }

    private void OnBuildLogChanged(object sender, TextChangedEventArgs e) => BuildLogBox.ScrollToEnd();

    private static void OpenShell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Notify.Show("Could not open " + target + ": " + ex.Message, NotifyKind.Error); }
    }
}
