using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>Why the app is retrying: the game is not up yet, or a live connection dropped.</summary>
public enum RetryMode { None, Waiting, Reconnecting }

/// <summary>What a successful connect means for the state kept from the previous connection.</summary>
public enum SessionDecision
{
    /// <summary>Nothing to compare with (first connect of this run, or after a manual disconnect).</summary>
    First,
    /// <summary>Same game session (a network blip or the agent restarted its socket): keep undo, tree, watches.</summary>
    Same,
    /// <summary>A different world, game or server: undo, watches and the open tree belong to the old one.</summary>
    Changed,
    /// <summary>Older agent without a session id and nothing clearly changed: keep today's behaviour.</summary>
    LegacySame,
}

/// <summary>One line of the Activity flyout.</summary>
public sealed record ActivityEntry(DateTime Time, string Message, bool IsError)
{
    public string TimeText => Time.ToString("HH:mm:ss");
}

/// <summary>
/// The connection state machine and session awareness: classified connect failures (a wrong token
/// stops retrying and says so, a game that is not up yet is waited for with backoff), the agent's
/// hello and info (world name, versions, session id), what to keep or clear when reconnecting, the
/// roots push plus a polling fallback, offline players, the activity log and the diagnostics text.
/// Everything is feature-detected, so an older agent still works as before.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Backoff for a dropped connection (seconds); the last value repeats.</summary>
    public static readonly int[] ReconnectDelays = [3, 5, 10, 20, 30];
    /// <summary>Backoff while waiting for the game to open a world: local connects are cheap, so poll briskly.</summary>
    public static readonly int[] WaitingDelays = [3, 3, 5, 5, 10];

    private RetryMode _retryMode;
    private bool _authFailed;
    private int _retryAttempt;
    private DateTime? _nextRetryAt;
    private bool _silentAttempt;
    private CancellationTokenSource? _connectCts;
    private DispatcherTimer? _retryTimer;
    private FriendlyError? _lastError;
    private ConnectFailure? _lastFailure;
    private HelloInfo? _hello;
    private GameInfo? _info;
    private string? _lastSession;
    private bool _haveSessionBaseline;
    private HashSet<string>? _lastWorlds;
    private bool _treeOffline;
    private bool _rootsPushSeen;
    private string? _lastConnectError;
    private readonly List<string> _recentErrors = [];
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public ObservableCollection<ActivityEntry> Activity { get; } = [];
    public const int ActivityCap = 100;

    /// <summary>False in screenshot and test runs: the attached profile is not written to disk.</summary>
    public bool PersistProfiles { get; set; } = true;

    /// <summary>Last opened root per profile name (C4); the shell loads and saves it with the settings.</summary>
    public Dictionary<string, string> RememberedRoots { get; set; } = [];

    /// <summary>The shell opens the profiles dialog when Fix token cannot repair the key by itself.</summary>
    public event Action? FixTokenRequested;

    /// <summary>Raised when a reconnect lands in a different world (undo and watches were cleared).</summary>
    public event Action<string?>? SessionChanged;

    public TimeSpan ConnectTimeout { get => _client.ConnectTimeout; set => _client.ConnectTimeout = value; }

    public RetryMode RetryState => _retryMode;
    public bool AuthFailed => _authFailed;
    public int RetryAttempt => _retryAttempt;
    public DateTime? NextRetryAt => _nextRetryAt;
    public FriendlyError? LastError { get => _lastError; private set => Set(ref _lastError, value); }
    public ConnectFailure? LastFailure => _lastFailure;

    public HelloInfo? Hello => _hello;
    public GameInfo? Info => _info;
    public string? SessionId => _info?.Session ?? _hello?.Session;
    public string? WorldName => _info?.World;
    public string? AgentVersion => _info?.Agent ?? _hello?.Agent;
    public string? MinecraftVersion => _info?.Minecraft ?? _hello?.Minecraft;
    public string? GameSide => _info?.Side ?? _hello?.Side;

    /// <summary>The game reports a Minecraft version other than the one this app was built for.</summary>
    public bool VersionMismatch => IsConnected && AppInfo.IsDifferentMinecraft(MinecraftVersion);

    public string? VersionWarning => VersionMismatch
        ? $"This game runs Minecraft {MinecraftVersion}, but this LiveNBT is made for {AppInfo.BuiltForMinecraft}. Some values may not work; check Install and updates for a matching version."
        : null;

    /// <summary>Newer agents push roots when players join or leave; then polling can be slow.</summary>
    public bool HasRootsPush => _rootsPushSeen || SessionId is not null;

    /// <summary>The open tree is a player who left the game: it shows the last known data, edits are off.</summary>
    public bool IsTreeOffline { get => _treeOffline; private set { if (Set(ref _treeOffline, value)) Raise(nameof(OfflineText)); } }

    public string? OfflineText => _treeOffline && TreeRoot is { } t
        ? $"{PlayerOf(t.Root)} left the game. Showing the last known data; edits come back when they rejoin."
        : null;

    /// <summary>"Next try in 5 s" while retrying, else null.</summary>
    public string? RetryDetail
    {
        get
        {
            if (_retryMode == RetryMode.None || _nextRetryAt is not { } at) return null;
            int s = (int)Math.Ceiling(Math.Max(0, (at - DateTime.Now).TotalSeconds));
            string next = _connectBusy ? "trying now" : s <= 0 ? "trying now" : $"next try in {s} s";
            return _retryAttempt > 0 ? $"Attempt {_retryAttempt + 1}, {next}" : char.ToUpperInvariant(next[0]) + next[1..];
        }
    }

    /// <summary>"Steve in New World", "New World", "Survival server" for the window title (C2).</summary>
    public string? SessionTitle
    {
        get
        {
            if (!IsConnected) return null;
            string where = WorldName ?? ServerTitle;
            string? who = TreeRoot?.Root is { } r && (r.StartsWith("player:", StringComparison.Ordinal) || r.StartsWith("inventory:", StringComparison.Ordinal))
                ? PlayerOf(r)
                : Roots.Where(x => x.StartsWith("player:", StringComparison.Ordinal)).ToList() is { Count: 1 } one ? one[0]["player:".Length..] : null;
            return who is null ? where : $"{who} in {where}";
        }
    }

    internal static string PlayerOf(string root) => root[(root.IndexOf(':') + 1)..];

    // ================= session decision =================

    /// <summary>Pure rule for what a successful connect keeps (A1). With session ids on both sides
    /// the answer is exact; with an older agent (no session) only a changed set of dimensions counts
    /// as a different world, everything else keeps today's behaviour.</summary>
    public static SessionDecision DecideSession(bool haveBaseline, string? previousEndpoint, string? previousSession,
        IReadOnlyCollection<string>? previousWorlds, string endpoint, string? session, IReadOnlyCollection<string> worlds)
    {
        if (!haveBaseline || previousEndpoint is null) return SessionDecision.First;
        if (previousEndpoint != endpoint) return SessionDecision.Changed;
        if (session is not null || previousSession is not null)
            return session == previousSession ? SessionDecision.Same : SessionDecision.Changed;
        if (previousWorlds is not null && !previousWorlds.ToHashSet().SetEquals(worlds)) return SessionDecision.Changed;
        return SessionDecision.LegacySame;
    }

    // ================= connect lifecycle =================

    /// <summary>After socket and auth succeeded: hello and info, the keep-or-clear decision, roots,
    /// registry, watches and the tree.</summary>
    private async Task OnConnectedAsync(Profile p)
    {
        string endpoint = $"{p.Host}:{p.Port}";
        _hello = _client.Hello;
        _info = await TryLoadInfoAsync();
        string? session = SessionId;
        (List<string> players, List<string> worlds)? roots = await FetchRootsAsync();
        List<string> worldList = roots?.worlds ?? [];

        SessionDecision decision = DecideSession(_haveSessionBaseline, _connectedEndpoint, _lastSession, _lastWorlds,
                                                 endpoint, session, worldList);
        string? reopen = TreeRoot?.Root;
        if (decision == SessionDecision.Changed)
        {
            bool hadHistory = _journal.CanUndo || _journal.CanRedo || Watches.Count > 0;
            _journal.Clear();          // undo entries point into the previous world (A1)
            Watches.Clear();
            TreeRoot = null;
            Roots.Clear();
            IsTreeOffline = false;
            SessionChanged?.Invoke(WorldName);
            if (hadHistory)
                Notify.Show(WorldName is { } w
                    ? $"Connected to a different world ({w}). Undo history and watches from the previous world were cleared."
                    : "Connected to a different world. Undo history and watches from the previous world were cleared.", NotifyKind.Info);
        }
        _connectedEndpoint = endpoint;
        _lastSession = session;
        _lastWorlds = worldList.ToHashSet();
        _haveSessionBaseline = true;
        _authFailed = false;
        StopRetry();
        _retryAttempt = 0;
        LastError = null;

        IsConnected = true;
        Status = WorldName is { } world ? $"Connected to {world}" : $"Connected to {p.Host}:{p.Port}";
        if (roots is { } r) ApplyRoots(r.players, r.worlds);
        else await RefreshRootsAsync();
        await LoadRegistryAsync();
        if (decision != SessionDecision.Changed) await ResubscribeWatchesAsync();
        if (p.Name == AttachedProfileName) TrySaveProfiles();   // A17: the attached profile survives a restart

        if (TreeRoot is not null)
        {
            await RefreshTreeAsync();   // same session: catch up right away, keep expansion and undo
            return;
        }
        // reopen what was open (a world switch keeps the same player), else what this profile used last (C4)
        string? want = reopen is not null && Roots.Contains(reopen) ? reopen
            : RememberedRoots.TryGetValue(p.Name, out string? remembered) && Roots.Contains(remembered) ? remembered
            : null;
        if (want is not null)
        {
            SelectedRoot = want;
            await LoadRootAsync();
            return;
        }
        // one less click in singleplayer: auto-open the lone player right away. On a
        // multi-player (dedicated) server, don't load someone arbitrary: let the user pick.
        int playerCount = Roots.Count(x => x.StartsWith("player:", StringComparison.Ordinal));
        if (SelectedRoot is not null && playerCount <= 1) await LoadRootAsync();
        else if (playerCount > 1) Status = $"Connected. {playerCount} players online, pick one and Load";
    }

    private async Task<GameInfo?> TryLoadInfoAsync()
    {
        try
        {
            ServerMessage reply = await _client.RequestAsync("info");
            return reply.Ok ? GameInfo.Parse(reply.RawValue, reply.Raw) : null;   // older agent: unknown op
        }
        catch { return null; }
    }

    /// <summary>A failed connect: classify it, then stop (wrong token, cancelled), wait or reconnect.</summary>
    private void OnConnectFailed(Exception e, bool silentRetry, bool waitIfUnavailable)
    {
        IsConnected = _client.IsConnected;
        FriendlyError fe = FriendlyErrors.FromException(e);
        ConnectFailure kind = e is ConnectException ce ? ce.Kind : ConnectFailure.Other;
        _lastFailure = kind;
        _lastConnectError = e.Message;
        RecordError(e.Message);
        LastError = fe;
        switch (kind)
        {
            case ConnectFailure.Auth:
                // A3: retrying with the same key can never work; say so plainly and offer the fix
                StopRetry();
                _authFailed = true;
                Status = fe.Message;
                return;
            case ConnectFailure.Cancelled:
                StopRetry();
                _userDisconnected = true;
                Status = "Connecting was cancelled";
                return;
        }
        bool mayRetry = !_userDisconnected && SelectedProfile is not null
                        && (waitIfUnavailable || _retryMode != RetryMode.None || (silentRetry && AutoReconnect));
        if (mayRetry)
        {
            RetryMode mode = kind == ConnectFailure.Refused || _retryMode == RetryMode.Waiting && kind != ConnectFailure.Closed
                ? RetryMode.Waiting
                : RetryMode.Reconnecting;
            if (_retryMode != RetryMode.None) _retryAttempt++;
            Status = mode == RetryMode.Waiting ? "Waiting for Minecraft to open a world" : $"Reconnecting. {fe.Message}";
            ScheduleRetry(mode);
        }
        else
        {
            Status = fe.Message;
        }
    }

    /// <summary>Start (or keep) retrying in the given mode with the backoff for the current attempt.</summary>
    private void ScheduleRetry(RetryMode mode)
    {
        if (_userDisconnected || SelectedProfile is null) return;
        _retryMode = mode;
        int[] delays = mode == RetryMode.Waiting ? WaitingDelays : ReconnectDelays;
        TimeSpan delay = TimeSpan.FromSeconds(delays[Math.Min(_retryAttempt, delays.Length - 1)]);
        _nextRetryAt = DateTime.Now + delay;
        _retryTimer ??= CreateRetryTimer();
        _retryTimer.Stop();
        _retryTimer.Interval = delay;
        _retryTimer.Start();
        RefreshPhase();
    }

    private DispatcherTimer CreateRetryTimer()
    {
        // bound to the thread that built the view model (the UI thread in the app); a test thread's
        // dispatcher is never pumped, so tests drive retries explicitly with RetryNowAsync
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher);
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            await RetryNowAsync();
        };
        return timer;
    }

    /// <summary>Run the next retry attempt now (the timer's tick, and the "Try now" action).</summary>
    public async Task RetryNowAsync()
    {
        if (IsConnected || _userDisconnected || _retryMode == RetryMode.None) return;
        if (_connectBusy) return;   // a slow attempt is still in flight
        _retryTimer?.Stop();
        await ConnectAsync(silentRetry: true);
    }

    private void StopRetry()
    {
        _retryTimer?.Stop();
        _retryMode = RetryMode.None;
        _nextRetryAt = null;
    }

    /// <summary>The connection dropped (world closed, game quit, network): keep the tree and watches
    /// on screen, mark watches paused, and reconnect when allowed.</summary>
    private void OnClosed(string? reason)
    {
        bool wasConnected = IsConnected;
        IsConnected = false;
        foreach (var w in Watches) w.MarkPaused();
        if (reason is not null) RecordError("connection closed: " + reason);
        Status = "Connection lost. The game closed the connection or the world was closed.";
        if (wasConnected && AutoReconnect && !_userDisconnected && SelectedProfile is not null)
        {
            _retryAttempt = 0;
            Status = "Connection lost. Reconnecting…";
            ScheduleRetry(RetryMode.Reconnecting);
        }
        RefreshPhase();
    }

    /// <summary>Begin waiting for the game with the selected profile (startup auto-connect, attach before a world is open).</summary>
    public void WaitForGame()
    {
        if (IsConnected || SelectedProfile is null) return;
        _userDisconnected = false;
        _authFailed = false;
        _retryAttempt = 0;
        Status = "Waiting for Minecraft to open a world";
        ScheduleRetry(RetryMode.Waiting);
    }

    /// <summary>Cancel a connect in flight (A22) and stop any retrying.</summary>
    public void CancelConnect()
    {
        _userDisconnected = true;
        StopRetry();
        _connectCts?.Cancel();
        RefreshPhase();
    }

    /// <summary>The Fix token action (A3): re-attach for the attached profile, re-read the local game
    /// config for a profile on this PC, otherwise ask the shell to open the profiles dialog.</summary>
    public async Task FixTokenAsync()
    {
        Profile? p = SelectedProfile;
        if (p is null) { FixTokenRequested?.Invoke(); return; }
        if (p.Name == AttachedProfileName)
        {
            _authFailed = false;
            await ShellAttachAsync();
            return;
        }
        bool local = p.Host is "127.0.0.1" or "localhost" or "::1";
        if (local && LocalGameConfig.TryRead(LocalGameConfig.DefaultPath, out int port, out string token, out _) && token != p.Token)
        {
            var updated = p with { Token = token, Port = port };
            int i = Profiles.IndexOf(p);
            if (i >= 0) Profiles[i] = updated; else Profiles.Add(updated);
            SelectedProfile = updated;
            TrySaveProfiles();
            _authFailed = false;
            await ConnectAsync();
            if (IsConnected) Notify.Show($"Updated the access key of \"{p.Name}\" from this PC's game config.", NotifyKind.Success);
            return;
        }
        FixTokenRequested?.Invoke();
    }

    private void TrySaveProfiles()
    {
        if (!PersistProfiles) return;
        try { SaveProfiles(); }
        catch (Exception e) { RecordError("saving profiles: " + e.Message); }
    }

    // ================= roots: reply, push and polling fallback =================

    private async Task<(List<string> players, List<string> worlds)?> FetchRootsAsync()
    {
        try
        {
            ServerMessage reply = await _client.RequestAsync("roots");
            if (!reply.Ok || reply.RawValue is null) return null;
            return ParseRoots(reply.RawValue);
        }
        catch { return null; }
    }

    internal static (List<string> players, List<string> worlds) ParseRoots(string raw)
    {
        var players = new List<string>();
        var worlds = new List<string>();
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("players", out var pl) && pl.ValueKind == JsonValueKind.Array)
            foreach (var x in pl.EnumerateArray()) if (x.GetString() is { } s) players.Add(s);
        if (doc.RootElement.TryGetProperty("worlds", out var wl) && wl.ValueKind == JsonValueKind.Array)
            foreach (var x in wl.EnumerateArray()) if (x.GetString() is { } s) worlds.Add(s);
        return (players, worlds);
    }

    /// <summary>Bring <see cref="Roots"/> up to date without churn (an unchanged list is left alone, so the
    /// picker's selection never flickers), then update the offline state of the open tree (A10).</summary>
    internal void ApplyRoots(IReadOnlyList<string> players, IReadOnlyList<string> worlds)
    {
        var desired = players.Select(p => $"player:{p}").Concat(worlds.Select(w => $"world:{w}")).ToList();
        OnlinePlayers = players.Count;
        if (!desired.SequenceEqual(Roots))
        {
            string? previous = SelectedRoot;   // Roots.Clear() nulls the ComboBox selection
            Roots.Clear();
            foreach (string r in desired) Roots.Add(r);
            // a root that dropped out (the player left) is remembered and picked again when it is back
            if (previous is not null && !Roots.Contains(previous)) _wantedRoot = previous;
            string? pick = _wantedRoot is { } want && Roots.Contains(want) ? want
                : Roots.FirstOrDefault(r => r == previous) ?? Roots.FirstOrDefault();
            if (pick == _wantedRoot) _wantedRoot = null;
            SelectedRoot = pick;
        }
        UpdateTreeOffline();
    }

    /// <summary>The picker's choice while its root is missing from the list (a player who left).</summary>
    private string? _wantedRoot;

    private void UpdateTreeOffline()
    {
        if (TreeRoot is not { } tree || !(tree.Root.StartsWith("player:", StringComparison.Ordinal) || tree.Root.StartsWith("inventory:", StringComparison.Ordinal)))
        {
            IsTreeOffline = false;
            return;
        }
        string name = PlayerOf(tree.Root);
        bool present = Roots.Contains("player:" + name);
        if (!present && !IsTreeOffline && IsConnected)
        {
            IsTreeOffline = true;
            Status = $"{name} left the game. Showing the last known data.";
        }
        else if (present && IsTreeOffline)
        {
            IsTreeOffline = false;
            Status = $"{name} is back in the game";
            _ = RefreshTreeAsync();
        }
    }

    private void OnPush(ServerMessage msg)
    {
        if (msg.Op == "roots" && msg.RawValue is { } raw)
        {
            _rootsPushSeen = true;
            try
            {
                var (players, worlds) = ParseRoots(raw);
                ApplyRoots(players, worlds);
            }
            catch (JsonException) { /* a malformed push is not worth an error; the poll reconciles */ }
        }
    }

    // ================= watches across reconnects (A2) =================

    private async Task ResubscribeWatchesAsync()
    {
        foreach (var w in Watches.ToList())
        {
            try
            {
                ServerMessage reply = await _client.RequestAsync("watch", w.Root, w.Path);
                if (reply.Ok) w.MarkLive();
                else w.MarkGone(FriendlyErrors.FromReply(reply.Code, reply.Error).Message);
            }
            catch { w.MarkPaused(); }
        }
    }

    // ================= activity log and diagnostics (C11, B23) =================

    private void LogActivity(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        bool error = LastError is { } le && le.Message == message
                     || message.Contains("failed", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("did not go through", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("refused", StringComparison.OrdinalIgnoreCase);
        Activity.Insert(0, new ActivityEntry(DateTime.Now, Scrub(message), error));
        while (Activity.Count > ActivityCap) Activity.RemoveAt(Activity.Count - 1);
    }

    private void RecordError(string raw)
    {
        _recentErrors.Insert(0, $"{DateTime.Now:HH:mm:ss}  {Scrub(raw)}");
        if (_recentErrors.Count > 20) _recentErrors.RemoveAt(_recentErrors.Count - 1);
    }

    /// <summary>Never let an access key reach the clipboard or the activity log.</summary>
    private string Scrub(string text)
    {
        foreach (Profile p in Profiles)
            if (p.Token.Length >= 4) text = text.Replace(p.Token, "<token>", StringComparison.Ordinal);
        if (SelectedProfile is { Token.Length: >= 4 } sp) text = text.Replace(sp.Token, "<token>", StringComparison.Ordinal);
        return text;
    }

    /// <summary>A text block for bug reports (B23): versions, connection, session, last errors and
    /// activity. Tokens are removed.</summary>
    public string BuildDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine("LiveNBT diagnostics");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"App: {AppInfo.Version} (built for Minecraft {AppInfo.BuiltForMinecraft})");
        sb.AppendLine($"Windows: {Environment.OSVersion.VersionString}, .NET {Environment.Version}");
        sb.AppendLine();
        sb.AppendLine($"Connection: {PhaseText}{(RetryDetail is { } rd ? $" ({rd})" : "")}");
        sb.AppendLine($"Profile: {(SelectedProfile is { } p ? $"{p.Name} at {p.Host}:{p.Port}" : "none")}");
        sb.AppendLine($"Agent: {AgentVersion ?? "unknown (older agent or not connected)"}");
        sb.AppendLine($"Minecraft: {MinecraftVersion ?? "unknown"}{(GameSide is { } side ? $" ({side})" : "")}");
        sb.AppendLine($"Protocol: {_hello?.Protocol?.ToString() ?? "unknown"}");
        sb.AppendLine($"World: {WorldName ?? "unknown"}");
        sb.AppendLine($"Session: {SessionId ?? "none reported"}");
        if (_info is { Players: { } n }) sb.AppendLine($"Players: {n}{(_info.MaxPlayers is { } max ? $" of {max}" : "")}");
        sb.AppendLine($"Roots: {(Roots.Count == 0 ? "none" : string.Join(", ", Roots))}");
        sb.AppendLine($"Open: {TreeRoot?.Root ?? "nothing"}{(IsTreeOffline ? " (player offline)" : "")}");
        sb.AppendLine($"Undo steps: {_journal.UndoCount}, watches: {Watches.Count}");
        if (LastError is { } le) sb.AppendLine($"Last error: {le.Message}{(le.Raw is { Length: > 0 } raw ? $" [{Scrub(raw)}]" : "")}");
        sb.AppendLine();
        sb.AppendLine("Recent errors:");
        if (_recentErrors.Count == 0) sb.AppendLine("  none");
        foreach (string e in _recentErrors) sb.AppendLine("  " + e);
        sb.AppendLine();
        sb.AppendLine("Activity (newest first):");
        foreach (ActivityEntry a in Activity.Take(50)) sb.AppendLine($"  {a.TimeText}  {a.Message}");
        return Scrub(sb.ToString());
    }
}
