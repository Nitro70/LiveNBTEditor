namespace LiveNBT.App.Services;

/// <summary>
/// A session that keeps the shared edit history (the tree editor's Ctrl+Z). Editors that talk to
/// the game through <see cref="IServerSession"/> record their own edits here when the session
/// offers it, so one Ctrl+Z in the editor undoes the last change wherever it was made.
/// </summary>
public interface IUndoRecorder
{
    void RecordUndo(UndoEntry entry);
}
