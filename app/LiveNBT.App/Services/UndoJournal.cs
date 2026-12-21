namespace LiveNBT.App.Services;

/// <summary>
/// One undoable client-initiated mutation. Undo/Redo run the inverse/forward ops through the
/// normal request pipeline and return whether the server accepted them. <see cref="Description"/>
/// names the edit ("XpLevel 12 to 30"); <see cref="UndoDescription"/> names what undo does
/// ("XpLevel 30 to 12") and defaults to the description.
/// </summary>
public sealed record UndoEntry(string Description, Func<Task<bool>> Undo, Func<Task<bool>> Redo, string? UndoDescription = null)
{
    public string UndoText => UndoDescription ?? Description;
}

/// <summary>
/// Edit history for the live session. Snapshot-based: entries capture the pre-edit subtree from
/// the in-memory tree (fresh to within the 2 s poll) and restore it with a plain set/delete.
/// This is *edit* undo, not time travel: if the game changed a value in between, undo restores
/// the pre-edit snapshot over it. Entries carry their own root and path, so switching the open
/// root keeps them; the view model clears the journal when the game session (the open world)
/// changes, because then the paths point into a different world.
/// Undo and redo are serialized: a second call waits for the first, so a held Ctrl+Z can never
/// run two inverses at once. A failed step goes back on its stack, so one transient failure
/// (timeout, reconnect) does not make the edit un-undoable.
/// </summary>
public sealed class UndoJournal
{
    private const int Cap = 200;   // plenty for a session; bounds captured-subtree memory
    private readonly List<UndoEntry> _undo = [];
    private readonly List<UndoEntry> _redo = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>True while an undo or redo step is running.</summary>
    public bool IsBusy => _gate.CurrentCount == 0;

    public void Record(UndoEntry entry)
    {
        _undo.Add(entry);
        if (_undo.Count > Cap) _undo.RemoveAt(0);
        _redo.Clear();   // a new edit forks history; the redo branch is gone
    }

    /// <summary>Undo the newest entry. Returns what it did, or null when there was nothing to undo
    /// or the inverse failed (the entry then stays on the undo stack for another try).</summary>
    public Task<string?> TryUndoAsync() => StepAsync(_undo, _redo, e => e.Undo(), e => e.UndoText);

    public Task<string?> TryRedoAsync() => StepAsync(_redo, _undo, e => e.Redo(), e => e.Description);

    private async Task<string?> StepAsync(List<UndoEntry> from, List<UndoEntry> to,
        Func<UndoEntry, Task<bool>> run, Func<UndoEntry, string> text)
    {
        await _gate.WaitAsync();
        try
        {
            if (from.Count == 0) return null;
            UndoEntry entry = from[^1];
            from.RemoveAt(from.Count - 1);
            bool ok;
            try { ok = await run(entry); }
            catch { ok = false; }
            if (!ok)
            {
                from.Add(entry);   // keep it: the next try may well work (the game was busy, a reconnect)
                return null;
            }
            to.Add(entry);
            return text(entry);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}
