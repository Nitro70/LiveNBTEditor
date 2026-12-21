using System.IO;
using System.Text.Json;

namespace LiveNBT.App.ViewModels;

/// <summary>
/// What the Player and World pages remember between runs (last player and dimension). Its own small
/// file next to the app settings, so the pages never touch the shell's settings.json.
/// </summary>
public sealed class PlayerWorldPrefs
{
    public string? LastPlayer { get; set; }
    public string? LastDimension { get; set; }
    public string? LastWeatherDuration { get; set; }

    /// <summary>Teleport spots the user saved, per world. Kept only in this app file, never in the game's files.</summary>
    public List<SavedSpot> Spots { get; set; } = [];

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Folder override for tests; null means %APPDATA%\LiveNBT.</summary>
    public static string? DirectoryOverride { get; set; }

    private static string FilePath => Path.Combine(
        DirectoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveNBT"),
        "player-world-pages.json");

    private static PlayerWorldPrefs? _cached;

    public static PlayerWorldPrefs Current => _cached ??= Load();

    public static PlayerWorldPrefs Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<PlayerWorldPrefs>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    /// <summary>Best effort: a preference is never worth an error message. Never written in screenshot runs.</summary>
    public void Save()
    {
        if (!LiveNBT.App.Shell.AppPreferences.PersistEnabled) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Drops the cached copy (tests switch folders).</summary>
    public static void ResetCache() => _cached = null;
}

/// <summary>A named place to teleport to. <see cref="World"/> is the world it belongs to (the session's world name).</summary>
public sealed record SavedSpot(string World, string Name, string Dimension, double X, double Y, double Z, double Yaw = 0, double Pitch = 0);
