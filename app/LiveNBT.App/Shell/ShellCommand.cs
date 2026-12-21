namespace LiveNBT.App.Shell;

/// <summary>
/// One entry in the command palette: a page to open or an action to run. <see cref="Keys"/> is the
/// shortcut shown as a keycap; <see cref="CanRun"/> hides commands that make no sense right now
/// (Disconnect while disconnected, Undo with nothing to undo).
/// </summary>
public sealed record ShellCommand(
    string Id,
    string Title,
    string Glyph,
    string Section,
    string? Keys,
    string? Detail,
    string[]? Keywords,
    Func<bool> CanRun,
    Action Run);

/// <summary>Most-recently-used list for palette commands (pure, unit-tested).</summary>
public static class CommandHistory
{
    public const int Cap = 6;

    /// <summary>Moves <paramref name="id"/> to the front, dropping duplicates and anything past the cap.</summary>
    public static List<string> Push(IEnumerable<string>? recent, string id, int cap = Cap)
    {
        var list = new List<string> { id };
        foreach (string r in recent ?? [])
            if (r != id && list.Count < cap) list.Add(r);
        return list;
    }

    /// <summary>The commands for an empty palette: recent first (in MRU order, still runnable), then the rest.</summary>
    public static (List<ShellCommand> Recent, List<ShellCommand> Others) Split(IReadOnlyList<ShellCommand> all, IEnumerable<string>? recent)
    {
        var byId = all.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var top = new List<ShellCommand>();
        foreach (string id in recent ?? [])
            if (byId.TryGetValue(id, out var c) && !top.Contains(c)) top.Add(c);
        var rest = all.Where(c => !top.Contains(c)).ToList();
        return (top, rest);
    }
}
