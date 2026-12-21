using System.Windows.Controls;

namespace LiveNBT.App.Views;

/// <summary>Help text and the full shortcut reference, shared by the Help page and HelpWindow.</summary>
public partial class HelpContent : UserControl
{
    public sealed record HotkeyRow(string Keys, string What);

    /// <summary>Shell-wide shortcuts (also used to keep the help and the palette in step).</summary>
    public static readonly HotkeyRow[] Global =
    [
        new("Ctrl+K / Ctrl+Shift+P", "Command palette: search every page and action"),
        new("Ctrl+1 … Ctrl+9", "Go to the page at that position in the sidebar"),
        new("Ctrl+B", "Collapse or expand the sidebar"),
        new("Ctrl+,", "Settings"),
        new("F1", "Help (this page)"),
        new("Esc", "Close the palette or an open dialog"),
    ];

    public static readonly HotkeyRow[] Editor =
    [
        new("Enter / Ctrl+E", "Edit the selected value inline"),
        new("Ctrl+Shift+E", "Edit the selected tag as SNBT text (whole subtree, multiline)"),
        new("F2", "Rename a compound key"),
        new("Del", "Delete. The selection moves to the next sibling for rapid deleting"),
        new("Ctrl+C", "Copy the tag as SNBT (compound keys copy as name:value)"),
        new("Ctrl+Shift+C", "Copy the tag's path"),
        new("Ctrl+X", "Cut (copy, then delete without asking: it's on the clipboard)"),
        new("Ctrl+V", "Paste SNBT into the selected container (multi-line pastes many tags)"),
        new("Ctrl+D", "Duplicate, auto-named (Health becomes Health1)"),
        new("Ctrl+Z", "Undo your last edit"),
        new("Ctrl+Shift+Z / Ctrl+Y", "Redo"),
        new("Alt+Up / Alt+Down", "Move a list element up or down"),
        new("Space", "Expand or collapse the selected branch"),
        new("Ctrl+Space", "Expand everything under the selection (capped)"),
        new("Ctrl+Up", "Jump to the parent tag"),
        new("Ctrl+F", "Filter top-level tags by name"),
        new("Ctrl+Shift+F", "Deep find across all names and values (regex supported)"),
        new("F5", "Refresh the tree from the game"),
        new("Ctrl+I", "Open the inventory editor window"),
        new("Ctrl+mouse wheel", "Zoom the tree text"),
    ];

    public HelpContent()
    {
        InitializeComponent();
        GlobalKeys.ItemsSource = Global;
        EditorKeys.ItemsSource = Editor;
    }
}
