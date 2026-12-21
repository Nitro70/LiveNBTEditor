namespace LiveNBT.App.Services;

public enum NotifyKind { Info, Success, Warning, Error }

/// <summary>
/// App-wide toast notifications. Any code can call <see cref="Show"/>; the shell subscribes to
/// <see cref="Raised"/> and renders the toast. With no subscriber the call does nothing.
/// </summary>
public static class Notify
{
    public static event Action<string, NotifyKind>? Raised;

    /// <summary>A toast with one action button (Fix token, Copy details, Undo). Hosts that do not
    /// render actions still get the plain message through <see cref="Raised"/>.</summary>
    public static event Action<string, NotifyKind, string, Action>? RaisedWithAction;

    public static void Show(string message, NotifyKind kind = NotifyKind.Info) => Raised?.Invoke(message, kind);

    public static void Show(string message, NotifyKind kind, string actionText, Action action)
    {
        if (RaisedWithAction is { } rich) rich(message, kind, actionText, action);
        else Raised?.Invoke(message, kind);
    }
}
