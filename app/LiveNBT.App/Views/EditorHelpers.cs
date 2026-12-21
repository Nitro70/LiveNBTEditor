using LiveNBT.App.ViewModels;
using LiveNBT.Protocol;

namespace LiveNBT.App.Views;

/// <summary>Rules for the tree's inline value editor, kept apart from WPF so they can be tested.</summary>
public static class InlineEditPolicy
{
    /// <summary>A24: focus leaving the editor commits the text when it changed and parses (Explorer
    /// rename and VS Code behave this way); unchanged or invalid text just closes it. Esc still cancels.</summary>
    public static bool ShouldCommitOnBlur(NodeViewModel node, string text) =>
        node.IsEditing && node.CanEdit && text != node.ValueText && ValueParser.TryParse(node.Type, text, out _, out _);

    /// <summary>C6: the next (or previous) editable sibling for Tab / Shift+Tab, or null at the end.</summary>
    public static NodeViewModel? NextEditable(NodeViewModel node, bool backwards)
    {
        if (node.Parent?.Children is not { } siblings) return null;
        int i = siblings.IndexOf(node);
        for (int j = i + (backwards ? -1 : 1); j >= 0 && j < siblings.Count; j += backwards ? -1 : 1)
            if (siblings[j].CanEdit) return siblings[j];
        return null;
    }
}

/// <summary>
/// One window per key (A26: one inventory window per player). <see cref="GetOrCreate"/> returns the
/// open one when there is one, so the caller activates it instead of stacking another poller.
/// </summary>
public sealed class OneInstancePerKey<T> where T : class
{
    private readonly Dictionary<string, T> _open = new(StringComparer.Ordinal);

    public T GetOrCreate(string key, Func<T> create, out bool created)
    {
        if (_open.TryGetValue(key, out T? existing)) { created = false; return existing; }
        T made = create();
        _open[key] = made;
        created = true;
        return made;
    }

    /// <summary>Call when the instance closed, so the next request makes a new one.</summary>
    public void Forget(string key, T instance)
    {
        if (_open.TryGetValue(key, out T? cur) && ReferenceEquals(cur, instance)) _open.Remove(key);
    }

    public int Count => _open.Count;
}
