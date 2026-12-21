using System.Windows;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Views;

/// <summary>Navigation groups in the sidebar, in display order.</summary>
public enum ShellGroup { Live, Tools, App }

/// <summary>
/// One entry in the shell's sidebar. <see cref="Create"/> is called once, lazily, the first time the
/// page is opened; the shell keeps the instance afterwards. <see cref="Glyph"/> is a Segoe Fluent
/// Icons / Segoe MDL2 Assets code point (for example "\uE77B" for a person).
/// </summary>
public sealed record ShellPageInfo(
    string Key,
    string Title,
    string Glyph,
    ShellGroup Group,
    int Order,
    string Tooltip,
    Func<MainViewModel, FrameworkElement> Create,
    string[]? Keywords = null);

/// <summary>
/// The page registry and navigation bus shared by every feature. Feature code registers its pages
/// from a <c>[ModuleInitializer]</c> in its own file, so adding a page never edits the shell.
/// </summary>
public static class ShellPages
{
    private static readonly List<ShellPageInfo> Pages = [];
    private static readonly object Gate = new();

    /// <summary>All registered pages, ordered by group then <see cref="ShellPageInfo.Order"/>.</summary>
    public static IReadOnlyList<ShellPageInfo> All
    {
        get { lock (Gate) return Pages.OrderBy(p => p.Group).ThenBy(p => p.Order).ToList(); }
    }

    /// <summary>Registers a page. A second registration with the same key replaces the first.</summary>
    public static void Register(ShellPageInfo page)
    {
        lock (Gate)
        {
            Pages.RemoveAll(p => p.Key == page.Key);
            Pages.Add(page);
        }
    }

    /// <summary>Raised when any code asks the shell to show a page by key.</summary>
    public static event Action<string>? NavigateRequested;

    /// <summary>Asks the shell to show the page with this key.</summary>
    public static void Navigate(string key) => NavigateRequested?.Invoke(key);

    /// <summary>Raised when code asks to open a root (and optionally a path in it) in the NBT tree editor.</summary>
    public static event Action<string, string?>? OpenInEditorRequested;

    /// <summary>Opens <paramref name="root"/> in the tree editor and selects <paramref name="path"/> if given.</summary>
    public static void OpenInEditor(string root, string? path = null) => OpenInEditorRequested?.Invoke(root, path);
}
