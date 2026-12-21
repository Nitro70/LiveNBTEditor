using System.Windows;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;

namespace LiveNBT.App;

/// <summary>
/// Startup: loads settings, applies Reduce motion, shows the shell. With <c>--screenshot &lt;dir&gt;</c>
/// it instead renders every page offscreen to PNGs and exits (see <see cref="ScreenshotMode"/>).
/// Only one window runs per user: launching again brings the open one forward (C15).
/// </summary>
public partial class App : Application
{
    private SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (ScreenshotMode.TryParse(e.Args, out ScreenshotOptions? shot, out string? error))
        {
            if (error is not null)
            {
                Console.Error.WriteLine(error);
                Shutdown(2);
                return;
            }
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = ScreenshotMode.RunAsync(this, shot!);
            return;
        }

        if (!SingleInstance.TryAcquire(SingleInstance.DefaultName, () => Dispatcher.BeginInvoke(BringForward), out _instance))
        {
            Shutdown(0);   // the running window comes forward instead
            return;
        }

        AppPreferences.Load(new SettingsStore());
        Motion.SetEnabled(!AppPreferences.ReduceMotionEffective);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void BringForward()
    {
        if (MainWindow is not { } w) return;
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        if (!w.IsVisible) w.Show();
        w.Activate();
        // Activate alone is refused when another app has the foreground; a Topmost flip gets past that
        w.Topmost = true;
        w.Topmost = false;
        w.Focus();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
