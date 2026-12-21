using System.Runtime.CompilerServices;

namespace LiveNBT.App.Views;

/// <summary>Registers the Player and World pages with the shell when the app assembly loads.</summary>
internal static class PlayerWorldPages
{
    [ModuleInitializer]
    internal static void Register()
    {
        ShellPages.Register(new ShellPageInfo(
            "player", "Player", "\uE77B", ShellGroup.Live, 10,
            "Game mode, health, hunger, abilities, position and effects of an online player",
            vm => new PlayerPage(vm),
            ["player", "gamemode", "game mode", "survival", "creative", "adventure", "spectator", "health", "heal", "hearts",
             "hunger", "food", "feed", "saturation", "xp", "experience", "level", "fly", "flying", "invulnerable", "god mode",
             "speed", "walk speed", "position", "teleport", "tp", "coordinates", "effects", "potion", "night vision", "air",
             "fire", "extinguish", "abilities"]));

        ShellPages.Register(new ShellPageInfo(
            "world", "World", "\uE774", ShellGroup.Live, 20,
            "Time of day, weather, difficulty, game rules, world border and spawn",
            vm => new WorldPage(vm),
            ["world", "time", "day", "night", "noon", "midnight", "sunrise", "sunset", "clock", "daylight cycle", "weather",
             "rain", "thunder", "storm", "clear", "difficulty", "peaceful", "easy", "normal", "hard", "lock difficulty",
             "gamerule", "game rule", "keep inventory", "mob griefing", "random tick speed", "pvp", "border", "world border",
             "spawn", "spawn point", "respawn", "dimension", "nether", "end"]));
    }
}
