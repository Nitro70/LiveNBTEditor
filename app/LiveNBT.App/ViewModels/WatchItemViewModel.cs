using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

public enum WatchState { Live, Paused, Gone }

/// <summary>
/// One row of the watches panel. Big containers show a compact summary ("41 entries") with the
/// full value in the tooltip, and every row says how long ago the game last changed it. A watch
/// survives reconnects: it shows Paused while disconnected and is re-subscribed afterwards; when
/// the game refuses it (path gone, too big) it stays in the list marked as such.
/// </summary>
public sealed class WatchItemViewModel(string root, string path) : ViewModelBase
{
    /// <summary>Containers with more entries than this, or SNBT longer than <see cref="CompactChars"/>, show a summary.</summary>
    public const int CompactEntries = 8;
    public const int CompactChars = 160;

    private string _valueText = "…";
    private string? _fullText;
    private WatchState _state = WatchState.Live;
    private string? _problem;
    private DateTime? _updatedAt;
    private string _agoText = "waiting for the first value";

    public string Root { get; } = root;
    public string Path { get; } = path;
    public string Display => $"{Root}  {Path}";

    public string ValueText
    {
        get => _valueText;
        private set => Set(ref _valueText, value);
    }

    /// <summary>The full SNBT (capped) when <see cref="ValueText"/> is a summary or cut short, else null.</summary>
    public string? FullText { get => _fullText; private set => Set(ref _fullText, value); }

    public WatchState State
    {
        get => _state;
        private set { if (Set(ref _state, value)) { Raise(nameof(StateText)); Raise(nameof(IsLive)); } }
    }

    public bool IsLive => _state == WatchState.Live;

    /// <summary>Why the watch is not live, in plain words.</summary>
    public string? Problem { get => _problem; private set { if (Set(ref _problem, value)) Raise(nameof(StateText)); } }

    public DateTime? UpdatedAt { get => _updatedAt; private set => Set(ref _updatedAt, value); }

    /// <summary>"updated 2 s ago" (or "waiting for the first value").</summary>
    public string AgoText { get => _agoText; private set => Set(ref _agoText, value); }

    /// <summary>The row's second line: age while live, else why it is not live.</summary>
    public string StateText => _state switch
    {
        WatchState.Paused => "paused, not connected",
        WatchState.Gone => _problem ?? "gone",
        _ => _agoText,
    };

    public void ApplyUpdate(NbtNode? value) => ApplyUpdate(value, DateTime.Now);

    public void ApplyUpdate(NbtNode? value, DateTime now)
    {
        UpdatedAt = now;
        if (value is null)
        {
            ValueText = "(gone)";
            FullText = null;
            Problem = "not in the game right now";
            State = WatchState.Gone;
            Tick(now);
            return;
        }
        if (State != WatchState.Live) { Problem = null; State = WatchState.Live; }
        string snbt = SnbtWriter.Write(value);
        int entries = value.Children?.Count ?? value.Items?.Count ?? -1;
        string capped = snbt.Length > 4000 ? snbt[..4000] + " …" : snbt;
        if (entries > CompactEntries || (entries >= 0 && snbt.Length > CompactChars))
        {
            ValueText = entries == 1 ? "1 entry" : $"{entries} entries";
            FullText = capped;
        }
        else if (snbt.Length > CompactChars * 2)
        {
            ValueText = snbt[..(CompactChars * 2)] + " …";
            FullText = capped;
        }
        else
        {
            ValueText = snbt;
            FullText = null;
        }
        Tick(now);
    }

    /// <summary>Disconnected: keep the last value, say it is not live.</summary>
    public void MarkPaused()
    {
        if (State != WatchState.Gone) State = WatchState.Paused;
    }

    /// <summary>Re-subscribed after a reconnect; the first push follows within a sample.</summary>
    public void MarkLive()
    {
        Problem = null;
        State = WatchState.Live;
    }

    /// <summary>The game refused the watch (path gone, too big): keep the row, say why.</summary>
    public void MarkGone(string reason)
    {
        Problem = reason;
        State = WatchState.Gone;
    }

    /// <summary>Refresh the "updated N s ago" text (the editor page calls this once a second).</summary>
    public void Tick(DateTime now)
    {
        AgoText = _updatedAt is { } at ? "updated " + Ago(now - at) : "waiting for the first value";
        if (_state == WatchState.Live) Raise(nameof(StateText));
    }

    internal static string Ago(TimeSpan t) =>
        t < TimeSpan.FromSeconds(2) ? "just now"
        : t < TimeSpan.FromMinutes(1) ? $"{(int)t.TotalSeconds} s ago"
        : t < TimeSpan.FromHours(1) ? $"{(int)t.TotalMinutes} min ago"
        : $"{(int)t.TotalHours} h ago";
}
