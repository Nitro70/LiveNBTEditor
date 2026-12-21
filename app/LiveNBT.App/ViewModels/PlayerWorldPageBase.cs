using System.Reflection;
using LiveNBT.App.Services;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>Shared plumbing of the Player and World pages: requests with friendly errors, status, polling guard.</summary>
public abstract class LivePageViewModel : ViewModelBase
{
    protected readonly IServerSession Session;
    private bool _isConnected, _hasData, _polling;
    private string? _statusText;
    private int _pollCount;
    private ConnectionPhase _phase;

    protected LivePageViewModel(IServerSession session) => Session = session;

    /// <summary>Raised for confirmations and errors the shell can show as a toast.</summary>
    public event Action<string, NotifyKind>? Message;

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (!Set(ref _isConnected, value)) return;
            if (!value) OnConnectionLost();
            OnStateChanged();
        }
    }

    /// <summary>The shell's connection phase, so the empty state can say "Connecting" instead of "Not connected".</summary>
    public ConnectionPhase Phase
    {
        get => _phase;
        set { if (Set(ref _phase, value)) OnStateChanged(); }
    }

    /// <summary>True while attaching, connecting or reconnecting: the empty state hides its buttons.</summary>
    public bool IsConnecting => !IsConnected && Phase is ConnectionPhase.Attaching or ConnectionPhase.Connecting or ConnectionPhase.Reconnecting
        or ConnectionPhase.WaitingForWorld;

    /// <summary>The empty state offers Attach and Connection options (not connected, nothing in progress).</summary>
    public bool ShowConnectActions => !IsConnected && !IsConnecting;

    /// <summary>Called when the connection drops, so per-connection caches can be refetched later.</summary>
    protected virtual void OnConnectionLost() { }

    /// <summary>True once the current root has been read at least once.</summary>
    public bool HasData
    {
        get => _hasData;
        protected set { if (Set(ref _hasData, value)) OnStateChanged(); }
    }

    public bool CanEdit => IsConnected && HasData;

    /// <summary>Connected and waiting for the first read: the page shows a skeleton instead of a message.</summary>
    public bool IsLoading => IsConnected && !HasData && HasTarget;

    /// <summary>Something to load (a player or dimension is picked).</summary>
    protected abstract bool HasTarget { get; }

    /// <summary>Big centered message when the page cannot edit anything (null when it can, or while loading).</summary>
    public abstract string? Notice { get; }
    public abstract string? NoticeDetail { get; }
    public bool HasNotice => Notice is not null;

    /// <summary>The big centred empty state: nothing loaded yet, or the connection is gone.</summary>
    public bool ShowEmptyState => HasNotice && (!HasData || !IsConnected);

    /// <summary>A slim banner above greyed-out values (the player left, but the last values are still worth reading).</summary>
    public bool ShowBanner => HasNotice && HasData && IsConnected;

    /// <summary>The cards: shown once read, hidden again when the connection goes.</summary>
    public bool ShowContent => HasData && IsConnected;

    /// <summary>Title of the not-connected state, the same wording on every page.</summary>
    protected string DisconnectedNotice => Phase switch
    {
        ConnectionPhase.Attaching => "Attaching to Minecraft",
        ConnectionPhase.Connecting => "Connecting",
        ConnectionPhase.Reconnecting => "Connection lost, reconnecting",
        ConnectionPhase.WaitingForWorld => "Waiting for a world",
        _ => "Not connected to a game",
    };

    protected string DisconnectedDetail(string what) => IsConnecting
        ? $"The {what} show up here as soon as the game answers."
        : $"Open a world in Minecraft, then attach. The {what} show up here. For a server, connect with a profile.";

    public string? StatusText { get => _statusText; protected set => Set(ref _statusText, value); }

    protected virtual void OnStateChanged()
    {
        Raise(nameof(CanEdit));
        Raise(nameof(Notice));
        Raise(nameof(NoticeDetail));
        Raise(nameof(HasNotice));
        Raise(nameof(ShowEmptyState));
        Raise(nameof(ShowBanner));
        Raise(nameof(ShowContent));
        Raise(nameof(IsLoading));
        Raise(nameof(IsConnecting));
        Raise(nameof(ShowConnectActions));
    }

    protected void Say(string text, NotifyKind kind = NotifyKind.Info)
    {
        StatusText = text;
        Message?.Invoke(text, kind);
    }

    /// <summary>One poll: refreshes the root, and every few polls the list of players/dimensions too.
    /// Overlapping calls are dropped, so a slow server never piles up requests.</summary>
    public async Task PollAsync()
    {
        if (_polling || !IsConnected) return;
        _polling = true;
        try
        {
            if (_pollCount++ % 5 == 0) await RefreshListsAsync();
            await RefreshAsync();
        }
        finally { _polling = false; }
    }

    public abstract Task RefreshAsync();
    public abstract Task RefreshListsAsync();

    protected async Task<string?> SetAsync(string root, string path, NbtNode value)
    {
        try
        {
            ServerMessage r = await Session.RequestAsync("set", root, path, value);
            return r.Ok ? null : Friendly(r.Error, ErrorCode(r));
        }
        catch (Exception e) { return Friendly(e.Message); }
    }

    /// <summary>Sends several writes in order and stops at the first failure.</summary>
    protected async Task<string?> SetManyAsync(string root, IEnumerable<(string Path, NbtNode Value)> writes)
    {
        foreach (var (path, value) in writes)
            if (await SetAsync(root, path, value) is { } err) return err;
        return null;
    }

    protected async Task<(NbtNode? Value, string? Error)> GetAsync(string root, string path)
    {
        var (value, error, _) = await GetWithCodeAsync(root, path);
        return (value, error);
    }

    /// <summary>A read that also returns the error's machine code (null from older agents), for
    /// callers that treat one kind of failure as a normal answer (a missing key, say).</summary>
    protected async Task<(NbtNode? Value, string? Error, string? Code)> GetWithCodeAsync(string root, string path)
    {
        try
        {
            ServerMessage r = await Session.RequestAsync("get", root, path);
            return r.Ok ? (r.Value, null, null) : (null, Friendly(r.Error, ErrorCode(r)), ErrorCode(r) ?? FriendlyErrors.CodeFromText(r.Error ?? ""));
        }
        catch (Exception e) { return (null, Friendly(e.Message), null); }
    }

    private static readonly PropertyInfo? CodeProperty = typeof(ServerMessage).GetProperty("Code");

    /// <summary>
    /// The machine <c>code</c> of an error reply (newer agents), or null. Read by name so the pages work
    /// both before and after the protocol library grows a <c>Code</c> property.
    /// </summary>
    public static string? ErrorCode(ServerMessage r) => CodeProperty?.GetValue(r) as string;

    /// <summary>
    /// Turns protocol errors into something a player understands. Replies that carry a <c>code</c> come
    /// from agents that already word their errors plainly (with the fix), so those are shown as sent.
    /// </summary>
    public static string Friendly(string? error, string? code = null)
    {
        string e = (error ?? "").Trim();
        if (!string.IsNullOrEmpty(code))
            return e.Length > 0 ? char.ToUpperInvariant(e[0]) + e[1..] : CodeText(code);
        if (e.Length == 0) return "The game did not accept that.";
        if (e.StartsWith("player not online:", StringComparison.OrdinalIgnoreCase))
            return $"{e[18..].Trim()} is not online.";
        if (e.StartsWith("no such path", StringComparison.OrdinalIgnoreCase))
            return "This setting does not exist on the connected game.";
        if (e.StartsWith("path is not editable", StringComparison.OrdinalIgnoreCase))
            return "The connected agent cannot change this yet.";
        if (e.Contains("not authenticated", StringComparison.OrdinalIgnoreCase))
            return "Not signed in to the game. Reconnect.";
        if (e.Contains("timed out", StringComparison.OrdinalIgnoreCase) || e.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "The game did not answer in time.";
        if (e.Contains("not connected", StringComparison.OrdinalIgnoreCase))
            return "Not connected to a game.";
        return char.ToUpperInvariant(e[0]) + e[1..];
    }

    /// <summary>A sentence for an error code that arrived without any text.</summary>
    public static string CodeText(string code) => code switch
    {
        "not_authenticated" or "bad_token" => "The game did not accept the access key. Reconnect.",
        "no_such_root" or "player_offline" => "That player or world is not in the game right now.",
        "no_such_path" => "This setting does not exist on the connected game.",
        "bad_value" => "The game did not accept that value.",
        "read_only" => "This value is read-only.",
        "unsupported" => "The connected agent cannot do this. Update the agent.",
        "too_large" => "That is too big to send in one go.",
        "busy" => "The game is busy. Try again in a moment.",
        _ => "The game reported an error.",
    };

    /// <summary>"minecraft:the_nether" becomes "The Nether".</summary>
    public static string DimensionName(string? id) => id switch
    {
        null or "" => "Unknown",
        "minecraft:overworld" => "Overworld",
        "minecraft:the_nether" => "The Nether",
        "minecraft:the_end" => "The End",
        _ => GameData.GameRuleCatalog.Humanize(id[(id.IndexOf(':') + 1)..]),
    };
}
