using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveNBT.App.Services;
using LiveNBT.App.Views;

namespace LiveNBT.App.Shell;

public sealed record ScreenshotOptions(
    string Directory,
    string? Host,
    int Port,
    string? Token,
    int Width,
    int Height,
    bool PlaceholderPages,
    string[]? Pages,
    bool Extras,
    bool States = false);

/// <summary>
/// <c>LiveNBT.App.exe --screenshot &lt;dir&gt; [--connect host:port:token] [--size 1330x760]
/// [--placeholder-pages] [--pages editor,settings] [--no-extras]</c>
///
/// Builds the real main window fully transparent, off every screen, out of the taskbar and never
/// activated, optionally connects, renders every registered page to <c>&lt;dir&gt;/&lt;key&gt;.png</c>
/// (plus <c>_palette</c>, <c>_palette-query</c>, <c>_toasts</c>, <c>_collapsed</c>, <c>_disconnected</c>)
/// with RenderTargetBitmap, writes binding errors to <c>binding-errors.txt</c>, then exits. Settings
/// are in-memory only: the user's settings and profiles are never written.
/// </summary>
public static class ScreenshotMode
{
    public static bool TryParse(string[] args, out ScreenshotOptions? options, out string? error)
    {
        options = null;
        error = null;
        int at = Array.IndexOf(args, "--screenshot");
        if (at < 0) return false;
        if (at + 1 >= args.Length) { error = "--screenshot needs a directory"; return true; }
        string dir = args[at + 1];
        string? host = null, token = null;
        int port = 0, width = 1330, height = 760;
        bool placeholders = false, extras = true, states = false;
        string[]? pages = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--connect" when i + 1 < args.Length:
                    string spec = args[++i];
                    int t = spec.LastIndexOf(':');
                    int p = t > 0 ? spec.LastIndexOf(':', t - 1) : -1;
                    if (p <= 0 || !int.TryParse(spec[(p + 1)..t], out port)) { error = "--connect expects host:port:token"; return true; }
                    host = spec[..p].Trim('[', ']');
                    token = spec[(t + 1)..];
                    break;
                case "--size" when i + 1 < args.Length:
                    string[] wh = args[++i].Split('x', 'X');
                    if (wh.Length != 2 || !int.TryParse(wh[0], out width) || !int.TryParse(wh[1], out height))
                    { error = "--size expects WIDTHxHEIGHT"; return true; }
                    break;
                case "--placeholder-pages": placeholders = true; break;
                case "--no-extras": extras = false; break;
                case "--states": states = true; break;
                case "--pages" when i + 1 < args.Length:
                    pages = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
            }
        }
        options = new ScreenshotOptions(dir, host, port, token, width, height, placeholders, pages, extras, states);
        return true;
    }

    public static async Task RunAsync(Application app, ScreenshotOptions o)
    {
        int code = 0;
        var bindingErrors = new BindingErrorCollector();
        var log = new StringBuilder();
        try
        {
            Directory.CreateDirectory(o.Directory);
            AppPreferences.UseInMemory(new AppSettings { StartPage = "editor", ReduceMotion = true, CheckForUpdatesOnStart = true });
            Motion.SetEnabled(false);   // capture end states, not frames mid-animation
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            if (o.PlaceholderPages) RegisterPlaceholders();

            var w = new MainWindow
            {
                ScreenshotMode = true,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Opacity = 0,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
                Width = o.Width,
                Height = o.Height,
                WindowState = WindowState.Normal,
            };
            app.MainWindow = w;
            w.Show();
            await Settle(500);

            // never show the user's real profiles (names, tokens) in a screenshot: an in-memory demo list
            // replaces them; nothing in this mode calls SaveProfiles, so the file on disk is untouched
            w.Vm.PersistProfiles = false;
            w.Vm.Profiles.Clear();
            w.Vm.Profiles.Add(new Profile("Survival server", "203.0.113.7", 25599, "example"));
            if (o.Host is not null && o.Token is not null)
            {
                var profile = new Profile("Mock server", o.Host, o.Port, o.Token);
                w.Vm.Profiles.Insert(0, profile);
                w.Vm.SelectedProfile = profile;
                await w.Vm.ConnectAsync();
                for (int i = 0; i < 30 && w.Vm.TreeRoot is null && w.Vm.IsConnected; i++) await Task.Delay(100);
                await w.Vm.PingAsync();
                log.AppendLine($"connected={w.Vm.IsConnected} status={w.Vm.Status} roots={string.Join(",", w.Vm.Roots)}");
                await Settle(400);
            }

            var keys = ShellPages.All.Select(p => p.Key).Where(k => o.Pages is null || o.Pages.Contains(k)).ToList();
            foreach (string key in keys)
            {
                await w.NavigateAsync(key, animate: false);
                await Settle(key is "editor" or "inventory" ? 1100 : 700);
                w.DismissToasts();
                await Settle(100);
                Render(w, Path.Combine(o.Directory, key + ".png"));
                log.AppendLine("rendered " + key);
            }

            if (o.Extras)
            {
                await w.NavigateAsync("editor", animate: false);
                if (w.Vm.TreeRoot is { Children: { Count: > 0 } kids })
                {
                    // a realistic editor shot: a couple of branches open, a row selected, one watch
                    foreach (var k in kids.Where(c => c.Children is not null).Take(2)) k.IsExpanded = true;
                    kids[0].IsSelected = true;
                    await Settle(800);
                    Render(w, Path.Combine(o.Directory, "_editor-expanded.png"));
                }
                w.OpenPalette();
                await Settle(400);
                Render(w, Path.Combine(o.Directory, "_palette.png"));
                w.OpenPalette("ws");
                await Settle(300);
                Render(w, Path.Combine(o.Directory, "_palette-query.png"));
                w.OpenPalette("undo");
                await Settle(300);
                Render(w, Path.Combine(o.Directory, "_palette-undo.png"));
                w.OpenPalette("zzqx");
                await Settle(300);
                Render(w, Path.Combine(o.Directory, "_palette-empty.png"));
                w.ClosePalette();

                // the OpenInEditor contract other pages use: switch page, load the root, select the path
                if (w.Vm.Roots.Contains("world:minecraft:overworld"))
                {
                    await w.NavigateAsync("settings", animate: false);
                    ShellPages.OpenInEditor("world:minecraft:overworld", "weather.raining");
                    await Settle(1200);
                    Render(w, Path.Combine(o.Directory, "_open-in-editor.png"));
                    log.AppendLine($"open-in-editor: root={w.Vm.TreeRoot?.Root} selected={w.Vm.TreeRoot?.FindByPath("weather.raining")?.IsSelected}");
                    await w.OpenInEditorAsync("player:Steve", "abilities.mayfly");
                    await Settle(800);
                    log.AppendLine($"open-in-editor 2: root={w.Vm.TreeRoot?.Root} selected={w.Vm.TreeRoot?.FindByPath("abilities.mayfly")?.IsSelected}");
                }

                Notify.Show("Copied Inventory[0] as SNBT", NotifyKind.Success);
                Notify.Show("Deleted abilities.mayfly. Ctrl+Z puts it back.", NotifyKind.Info);
                Notify.Show("Connection lost. Reconnecting…", NotifyKind.Warning);
                Notify.Show("Connect failed: The remote party closed the WebSocket connection without completing the close handshake.", NotifyKind.Error);
                Notify.Show("Copied Inventory[0] as SNBT", NotifyKind.Success);
                await Settle(500);
                Render(w, Path.Combine(o.Directory, "_toasts.png"));
                w.DismissToasts();

                w.ToggleSidebar();
                await Settle(500);
                Render(w, Path.Combine(o.Directory, "_collapsed.png"));
                w.ToggleSidebar();
                await Settle(300);

                // the dialog windows, same offscreen treatment
                var dialogs = new List<(string Name, Window Win)>
                {
                    ("add-tag", new AddTagWindow()),
                    ("rename", new RenameWindow("foodLevel")),
                    ("edit-snbt", new EditSnbtWindow("Edit abilities as SNBT", "{\n    flying: 0b,\n    mayfly: 1b\n}", LiveNBT.Protocol.NbtType.Compound, allowNamed: false)),
                    ("find", new FindWindow(w.Vm, AppPreferences.Current, (_, _) => { })),
                    ("profiles", new ProfilesWindow(w.Vm, AppPreferences.Current)),
                    ("help-window", new HelpWindow()),
                };
                if (w.Vm.IsConnected && w.Vm.Roots.FirstOrDefault(r => r.StartsWith("player:")) is { } player)
                    dialogs.Add(("inventory-window", new InventoryWindow(new ViewModels.InventoryViewModel(
                        w.Vm, "inventory:" + player["player:".Length..], w.Vm.ItemIds, w.Vm.EnchantmentIds))));
                foreach (var (name, win) in dialogs)
                {
                    double width = win.Width, height = win.Height;
                    win.WindowStyle = WindowStyle.None;
                    win.AllowsTransparency = true;
                    win.Opacity = 0;
                    win.ShowInTaskbar = false;
                    win.ShowActivated = false;
                    win.WindowStartupLocation = WindowStartupLocation.Manual;
                    win.Left = -32000;
                    win.Top = -32000;
                    win.Width = width;
                    win.Height = Math.Min(height, 720);
                    win.Show();
                    await Settle(name == "inventory-window" ? 900 : 300);
                    Render(win, Path.Combine(o.Directory, $"_dialog-{name}.png"));
                    win.Close();
                }

                if (w.Vm.IsConnected)
                {
                    await w.Vm.DisconnectAsync();
                    await Settle(500);
                    w.DismissToasts();
                    await Settle(200);
                    Render(w, Path.Combine(o.Directory, "_disconnected.png"));
                    await w.NavigateAsync("inventory", animate: false);
                    await Settle(400);
                    Render(w, Path.Combine(o.Directory, "_inventory-disconnected.png"));
                }
            }
            if (o.States && o.Host is not null && o.Token is not null) await RenderStatesAsync(w, o, log);
        }
        catch (Exception ex)
        {
            code = 1;
            log.AppendLine("ERROR " + ex);
        }
        finally
        {
            try
            {
                File.WriteAllText(Path.Combine(o.Directory, "binding-errors.txt"), bindingErrors.Text);
                File.WriteAllText(Path.Combine(o.Directory, "screenshot-log.txt"), log.ToString());
            }
            catch { /* the exit code still reports failure */ }
            app.Shutdown(code);
        }
    }

    private static async Task Settle(int ms)
    {
        await Task.Delay(ms);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// <c>--states</c>: the connection states and editor details that need a scripted game:
    /// Waiting for Minecraft, Wrong access key, Reconnecting, a player who left, an edit the game
    /// put back, the activity flyout, the delete confirmation. The hooks that kick clients, make a
    /// player leave or drop a key are a test mock's <c>_mock</c> op; against a mock without it those
    /// shots are skipped (the log says so).
    /// </summary>
    private static async Task RenderStatesAsync(MainWindow w, ScreenshotOptions o, StringBuilder log)
    {
        var vm = w.Vm;
        string Shot(string name) => Path.Combine(o.Directory, name + ".png");

        // 1. waiting for Minecraft: a profile on a port nothing listens on
        await vm.DisconnectAsync();
        var waiting = new Profile("Singleplayer", "127.0.0.1", FreePort(), "example");
        vm.Profiles.Insert(0, waiting);
        vm.SelectedProfile = waiting;
        await vm.ConnectAsync(waitIfUnavailable: true);
        await w.NavigateAsync("connection", animate: false);
        await Settle(600);
        w.DismissToasts();
        Render(w, Shot("_state-waiting"));
        log.AppendLine($"state waiting: phase={vm.Phase} detail={vm.PhaseDetail}");

        // 1b. LiveNBT attached to a game on its title screen: the background wait for a world, with Cancel
        await vm.DisconnectAsync();
        vm.PreviewWaitingForWorld();
        await Settle(600);
        w.DismissToasts();
        Render(w, Shot("_state-waiting-for-world"));
        log.AppendLine($"state waiting for world: phase={vm.Phase} action={vm.PrimaryActionText} detail={vm.PhaseDetail} steps={vm.ShowAttachProgress}");
        await vm.RunPrimaryActionAsync();   // the Cancel button
        log.AppendLine($"after cancel: phase={vm.Phase} waiting={vm.IsWaitingForWorld} steps={vm.ShowAttachProgress}");

        // 2. wrong access key
        await vm.DisconnectAsync();
        var wrong = new Profile("Mock server", o.Host!, o.Port, "not-the-token");
        vm.Profiles.Insert(0, wrong);
        vm.SelectedProfile = wrong;
        await vm.ConnectAsync();
        await Settle(600);
        w.DismissToasts();
        Render(w, Shot("_state-authfailed"));
        await w.NavigateAsync("editor", animate: false);
        await Settle(400);
        Notify.Show(vm.Status, NotifyKind.Error, "Fix token", () => { });
        await Settle(500);
        Render(w, Shot("_state-authfailed-toast"));
        w.DismissToasts();
        log.AppendLine($"state auth: phase={vm.Phase} status={vm.Status}");

        // 3. connected, then a dropped connection
        await vm.DisconnectAsync();
        var good = new Profile("Mock server", o.Host!, o.Port, o.Token!);
        vm.Profiles.Insert(0, good);
        vm.SelectedProfile = good;
        await vm.ConnectAsync();
        for (int i = 0; i < 30 && vm.TreeRoot is null && vm.IsConnected; i++) await Task.Delay(100);
        await w.NavigateAsync("editor", animate: false);
        await Settle(800);
        w.DismissToasts();
        Render(w, Shot("_state-connected"));
        log.AppendLine($"state connected: world={vm.WorldName} mc={vm.MinecraftVersion} agent={vm.AgentVersion} title={w.Title}");

        if (await RawHook(vm, "kick"))
        {
            for (int i = 0; i < 40 && vm.IsConnected; i++) await Task.Delay(50);
            await Settle(150);
            w.DismissToasts();
            Render(w, Shot("_state-reconnecting"));
            log.AppendLine($"state reconnecting: phase={vm.Phase} detail={vm.RetryDetail}");
            for (int i = 0; i < 80 && !vm.IsConnected; i++) await Task.Delay(100);   // the retry timer brings it back
            await Settle(500);
            log.AppendLine($"after kick: connected={vm.IsConnected} undo kept={vm.CanUndo}");
        }
        else log.AppendLine("state reconnecting: skipped (mock has no _mock op)");

        // 4. an edit the game puts back (A9) and a pulse of live changes
        if (vm.TreeRoot is { } tree && await RawHook(vm, "discard", path: "Score") && tree.FindByPath("Score") is { } score)
        {
            await vm.CommitEditAsync(score, "999");
            await Settle(250);
            score.IsSelected = true;
            await Settle(150);
            Render(w, Shot("_state-reverted"));
            log.AppendLine($"state reverted: flash={score.Flash} status={vm.Status}");
        }

        // 5. a player who left (A10)
        if (vm.TreeRoot is { Root: var root } && root.StartsWith("player:", StringComparison.Ordinal) &&
            await RawHook(vm, "leave", name: root["player:".Length..]))
        {
            for (int i = 0; i < 30 && !vm.IsTreeOffline; i++) await Task.Delay(100);
            await Settle(300);
            w.DismissToasts();
            Render(w, Shot("_state-offline"));
            log.AppendLine($"state offline: offline={vm.IsTreeOffline} text={vm.OfflineText}");
            await RawHook(vm, "join", name: root["player:".Length..]);
            await Settle(500);
        }

        // 6. watches with age lines, then the activity flyout
        if (vm.TreeRoot is { } t2)
        {
            foreach (string p in new[] { "Health", "Pos", "abilities" })
                if (t2.FindByPath(p) is { } n) await vm.ToggleWatchAsync(n);
            if (t2.FindByPath("Inventory") is { } inv) await vm.ToggleWatchAsync(inv);
            await Settle(1500);
            foreach (var wi in vm.Watches) wi.Tick(DateTime.Now);
            Render(w, Shot("_state-watches"));
        }
        w.ToggleActivity(true);
        await Settle(400);
        Render(w, Shot("_state-activity"));
        w.ToggleActivity(false);

        // 7. the themed delete confirmation
        var confirm = new ConfirmDialog("Delete Tags?", "Tags is removed from the running game right away. Ctrl+Z puts it back.")
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Opacity = 0, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
        };
        confirm.Show();
        await Settle(300);
        Render(confirm, Shot("_dialog-confirm-delete"));
        confirm.Close();
        log.AppendLine("diagnostics:\n" + vm.BuildDiagnostics());
    }

    /// <summary>Send the test mock's <c>_mock</c> hook (scratch mocks only); false when unsupported.</summary>
    private static async Task<bool> RawHook(ViewModels.MainViewModel vm, string action, string? name = null, string? path = null)
    {
        try
        {
            var reply = await vm.RawRequestAsync(new System.Text.Json.Nodes.JsonObject
            {
                ["op"] = "_mock", ["action"] = action, ["name"] = name, ["path"] = path,
            });
            return reply.Ok;
        }
        catch { return false; }
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Render the window's content (background first) to a PNG at 96 dpi.</summary>
    public static void Render(Window w, string path)
    {
        w.UpdateLayout();
        // the window template's root covers the whole client area at (0,0); the Content may carry a margin
        var root = VisualTreeHelper.GetChildrenCount(w) > 0 && VisualTreeHelper.GetChild(w, 0) is FrameworkElement chrome
            ? chrome : (FrameworkElement)w.Content;
        int pw = (int)Math.Ceiling(root.ActualWidth), ph = (int)Math.Ceiling(root.ActualHeight);
        if (pw <= 0 || ph <= 0) { pw = (int)w.Width; ph = (int)w.Height; }
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (DrawingContext dc = bg.RenderOpen())
            dc.DrawRectangle((Brush)Application.Current.FindResource("Bg0Brush"), null, new Rect(0, 0, pw, ph));
        rtb.Render(bg);
        rtb.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        png.Save(fs);
    }

    /// <summary>Stand-ins for pages other features register, so the full sidebar can be checked in isolation.</summary>
    private static void RegisterPlaceholders()
    {
        void Add(string key, string title, string glyph, ShellGroup group, int order)
        {
            if (ShellPages.All.Any(p => p.Key == key)) return;
            ShellPages.Register(new ShellPageInfo(key, title, glyph, group, order, title + " (placeholder)", _ =>
            {
                var panel = new StackPanel();
                panel.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("PageTitle") });
                panel.Children.Add(new TextBlock
                {
                    Text = "Placeholder page for the screenshot run.", Style = (Style)Application.Current.FindResource("PageSubtitle"),
                });
                return panel;
            }));
        }
        Add("player", "Player settings", "\uE77B", ShellGroup.Live, 20);
        Add("world", "World settings", "\uE909", ShellGroup.Live, 30);
        Add("mods", "Agent mods", "\uE74C", ShellGroup.Tools, 10);
        Add("setup", "Install and updates", "\uE896", ShellGroup.App, 20);
    }

    private sealed class BindingErrorCollector : TraceListener
    {
        private readonly StringBuilder _sb = new();
        public string Text { get { lock (_sb) return _sb.ToString(); } }
        public override void Write(string? message) { lock (_sb) _sb.Append(message); }
        public override void WriteLine(string? message) { lock (_sb) _sb.AppendLine(message); }
    }
}
