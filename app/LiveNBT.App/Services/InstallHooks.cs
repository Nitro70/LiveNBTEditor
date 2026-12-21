using System.Windows;

namespace LiveNBT.App.Services;

/// <summary>
/// Late-bound entry points between features that are built separately. The setup feature assigns
/// these from a <c>[ModuleInitializer]</c>; callers must handle a null hook (feature not present).
/// </summary>
public static class InstallHooks
{
    /// <summary>
    /// Opens the "install permanently" flow for one or more Java agent jars: wire them into the
    /// Minecraft launcher's profiles (client) or copy them into a server folder and patch its launch
    /// command. Returns true if something was installed, false if cancelled, null if unavailable.
    /// </summary>
    public static Func<Window?, IReadOnlyList<string>, bool?>? InstallAgentsPermanently;
}
