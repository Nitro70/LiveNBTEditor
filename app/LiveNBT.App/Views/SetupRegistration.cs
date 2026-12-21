using System.Runtime.CompilerServices;
using System.Windows;
using LiveNBT.App.Services;

namespace LiveNBT.App.Views;

/// <summary>
/// Wires the setup feature into the app without editing the shell: registers the Install and
/// updates page, provides <see cref="InstallHooks.InstallAgentsPermanently"/> for the mods page,
/// and starts the quiet background update check.
/// </summary>
internal static class SetupRegistration
{
    [ModuleInitializer]
    internal static void Register()
    {
        ShellPages.Register(new ShellPageInfo(
            Key: "setup",
            Title: "Install and updates",
            Glyph: "\uE896",                     // Download
            Group: ShellGroup.App,
            Order: 10,
            Tooltip: "Update LiveNBT, see which version supports your Minecraft, install it into the game or a server",
            Create: vm => new SetupPage(vm),
            Keywords: ["update", "version", "install", "server", "installer", "download", "release", "javaagent", "mcsmanager"]));

        InstallHooks.InstallAgentsPermanently = (owner, jars) =>
        {
            if (jars.Count == 0) return false;
            var window = new InstallTargetWindow(jars) { Owner = owner };
            window.ShowDialog();
            return window.Installed;
        };

        UpdateService.StartBackgroundCheck();
    }
}
