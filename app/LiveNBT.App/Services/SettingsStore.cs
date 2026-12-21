using System.IO;
using System.Text.Json;

namespace LiveNBT.App.Services;

/// <summary>App-level preferences (not connection profiles: those live in <see cref="ProfileStore"/>).</summary>
public sealed class AppSettings
{
    public bool AutoConnect { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public string? LastProfile { get; set; }
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public bool WindowMaximized { get; set; }
    /// <summary>Tree zoom (Ctrl+wheel); 0 = never changed, keep the theme default.</summary>
    public double TreeFontSize { get; set; }
    // last deep-find query, restored when the Find window reopens
    public string FindName { get; set; } = "";
    public string FindValue { get; set; } = "";
    public bool FindRegex { get; set; }

    // ===== shell (navigation, motion, app settings page) =====
    /// <summary>Turns animations off. Null = follow Windows' "Animation effects" setting.</summary>
    public bool? ReduceMotion { get; set; }
    /// <summary>Ask before deleting a tag with Del or the context menu.</summary>
    public bool ConfirmDelete { get; set; } = true;
    /// <summary>Page key to open at start, or "last" for the page that was open on exit.</summary>
    public string StartPage { get; set; } = "last";
    public string? LastPage { get; set; }
    public bool SidebarCollapsed { get; set; }
    public bool WatchesVisible { get; set; } = true;
    /// <summary>Read by the install-and-updates feature; the shell only stores it.</summary>
    public bool CheckForUpdatesOnStart { get; set; } = true;
    /// <summary>Command palette ids, most recent first (capped).</summary>
    public List<string> RecentCommands { get; set; } = [];

    // ===== round 2: live refresh, per-profile root =====
    /// <summary>How often the open tree re-syncs from the game, in seconds (1, 2 or 5).</summary>
    public int RefreshSeconds { get; set; } = 2;
    /// <summary>Last opened root per profile name, reopened after connecting (C4).</summary>
    public Dictionary<string, string> LastRoots { get; set; } = [];
}

/// <summary>%APPDATA%\LiveNBT\settings.json, same defensive load/save pattern as ProfileStore.</summary>
public sealed class SettingsStore(string? directory = null)
{
    // WindowLeft/Top default to NaN ("never placed"): without named literals the first Save before the
    // window was ever moved threw, so settings changed on a first run were silently lost
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly string _file = Path.Combine(
        directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveNBT"),
        "settings.json");

    /// <summary>Missing or corrupt file loads as defaults: settings are never worth an error dialog.</summary>
    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_file)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file), Options) ?? new AppSettings();
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        string tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
        File.Move(tmp, _file, overwrite: true);
    }
}
