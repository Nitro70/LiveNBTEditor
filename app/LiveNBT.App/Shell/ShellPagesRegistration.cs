using System.Runtime.CompilerServices;
using LiveNBT.App.Views;

namespace LiveNBT.App.Shell;

/// <summary>Registers the shell's own pages. Other features register theirs the same way from their own files.</summary>
internal static class ShellPagesRegistration
{
#pragma warning disable CA2255 // module initializers are the page-registration contract (see ShellPages)
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        ShellPages.Register(new ShellPageInfo("editor", "NBT editor", "\uE943", ShellGroup.Live, 10,
            "Browse and edit any player's or world's NBT as a live tree",
            vm => new EditorPage(vm),
            ["tree", "nbt", "tags", "snbt", "edit", "player", "world", "watch", "find", "filter", "data"]));

        ShellPages.Register(new ShellPageInfo("inventory", "Inventory", RootNames.InventoryGlyph, ShellGroup.Live, 40,
            "Edit a player's inventory slot by slot: items, counts and enchantments",
            vm => new InventoryPage(vm),
            ["items", "slots", "enchantments", "hotbar", "armor", "offhand", "give"]));

        ShellPages.Register(new ShellPageInfo("connection", "Connection", "\uE703", ShellGroup.App, 10,
            "Attach, profiles, connect and disconnect, and what server you are on",
            vm => new ConnectionPage(vm),
            ["attach", "connect", "disconnect", "profile", "server", "detect", "token", "port", "host", "reconnect"]));

        ShellPages.Register(new ShellPageInfo("settings", "Settings", "\uE713", ShellGroup.App, 80,
            "App settings: motion, text size, start page, confirmations, updates, about",
            vm => new SettingsPage(vm),
            ["preferences", "options", "reduce motion", "animations", "font", "zoom", "about", "version", "updates"]));

        ShellPages.Register(new ShellPageInfo("help", "Help", "\uE897", ShellGroup.App, 90,
            "How LiveNBT works and every keyboard shortcut",
            _ => new HelpPage(),
            ["shortcuts", "keys", "hotkeys", "keyboard", "guide", "how", "docs"]));
    }
}
