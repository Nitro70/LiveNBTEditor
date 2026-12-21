using System.Windows;
using LiveNBT.App.Services;

namespace LiveNBT.App.Shell;

/// <summary>
/// The app-wide <see cref="AppSettings"/> instance, shared by the shell and any page that needs a
/// preference (for example the setup feature reads <see cref="AppSettings.CheckForUpdatesOnStart"/>).
/// Change a value, then call <see cref="Changed"/> through <see cref="Set"/> so open pages update.
/// In screenshot mode <see cref="PersistEnabled"/> is false and nothing is written to disk.
/// </summary>
public static class AppPreferences
{
    private static SettingsStore? _store;

    public static AppSettings Current { get; private set; } = new();

    /// <summary>False in screenshot/test runs: <see cref="Save"/> then never touches the user's file.</summary>
    public static bool PersistEnabled { get; private set; } = true;

    /// <summary>Raised on the UI thread with the name of the changed setting.</summary>
    public static event Action<string>? Changed;

    public static void Load(SettingsStore store)
    {
        _store = store;
        Current = store.Load();
        PersistEnabled = true;
    }

    /// <summary>Use in-memory settings that are never saved (screenshot mode).</summary>
    public static void UseInMemory(AppSettings settings)
    {
        _store = null;
        Current = settings;
        PersistEnabled = false;
    }

    /// <summary>Apply a change, save, and tell listeners. <paramref name="name"/> is the property name.</summary>
    public static void Set(string name, Action<AppSettings> change)
    {
        change(Current);
        Save();
        Changed?.Invoke(name);
    }

    /// <summary>Tell listeners a value changed without writing the file now (it is saved on exit).</summary>
    public static void Raise(string name) => Changed?.Invoke(name);

    public static void Save()
    {
        if (!PersistEnabled || _store is null) return;
        try { _store.Save(Current); }
        catch { /* settings are never worth an error dialog; saved again on exit */ }
    }

    /// <summary>Effective reduce-motion value: the user's choice, or Windows' "Animation effects" when unset.</summary>
    public static bool ReduceMotionEffective =>
        Current.ReduceMotion ?? !SystemParameters.ClientAreaAnimation;
}
