using System.Diagnostics;
using System.Text.Json;
using LiveNBT.App.Services;
using LiveNBT.Protocol;

namespace LiveNBT.App.ViewModels;

/// <summary>
/// Where the connection is, as the shell shows it (status dot, card, status bar, primary action).
/// One state for the whole UI (B1): Disconnected, Waiting for Minecraft (the game or world is not
/// up yet, retrying with backoff), Attaching, Connecting, Connected, Reconnecting (a live
/// connection dropped), Auth failed (wrong access key: retrying stops until it is fixed), Waiting
/// for a world (LiveNBT was attached to a game on its title screen or a server still starting, and
/// connects by itself when the world is up).
/// </summary>
public enum ConnectionPhase { Disconnected, Attaching, Connecting, Reconnecting, Connected, Waiting, AuthFailed, WaitingForWorld }

/// <summary>
/// Shell-facing state on top of the core view model: a single connection phase for the status dot
/// and card, round-trip latency, who is online, and the last tree refresh time.
/// </summary>
public sealed partial class MainViewModel
{
    public const string AttachedProfileName = "Attached (this PC)";

    private ConnectionPhase _phase;
    private bool _attaching;
    private int? _latencyMs;
    private int _onlinePlayers;
    private DateTime? _lastRefresh;
    private bool _pinging;

    public ConnectionPhase Phase { get => _phase; private set => Set(ref _phase, value); }

    /// <summary>Round trip of the last ping (a <c>roots</c> request), or null before the first one.</summary>
    public int? LatencyMs { get => _latencyMs; private set => Set(ref _latencyMs, value); }

    public int OnlinePlayers { get => _onlinePlayers; private set => Set(ref _onlinePlayers, value); }

    /// <summary>When the loaded tree was last re-synced from the game.</summary>
    public DateTime? LastRefresh { get => _lastRefresh; set => Set(ref _lastRefresh, value); }

    /// <summary>host:port the shell should show: the live endpoint, else the selected profile's.</summary>
    public string EndpointText =>
        IsConnected && _connectedEndpoint is { } ep ? ep
        : SelectedProfile is { } p ? $"{p.Host}:{p.Port}" : "";

    /// <summary>"This PC" for an attached or loopback connection, else the profile name.</summary>
    public string ServerTitle => SelectedProfile switch
    {
        null => "No server",
        { Name: AttachedProfileName } => "Minecraft on this PC",
        { Host: "127.0.0.1" or "localhost" or "::1" } p => $"{p.Name} (this PC)",
        { } p => p.Name,
    };

    public bool CanUndo => _journal.CanUndo;
    public bool CanRedo => _journal.CanRedo;

    /// <summary>Pure phase rule, so it can be tested without timers.</summary>
    public static ConnectionPhase PhaseFor(bool connected, bool attaching, bool authFailed, bool connectBusy, bool silentAttempt, RetryMode retry) =>
        PhaseFor(connected, attaching, authFailed, connectBusy, silentAttempt, retry, waitingForWorld: false);

    /// <summary>Pure phase rule with the attach's background wait for a world.</summary>
    public static ConnectionPhase PhaseFor(bool connected, bool attaching, bool authFailed, bool connectBusy, bool silentAttempt,
        RetryMode retry, bool waitingForWorld) =>
        connected ? ConnectionPhase.Connected
        : attaching ? ConnectionPhase.Attaching
        : authFailed ? ConnectionPhase.AuthFailed
        : connectBusy && !silentAttempt ? ConnectionPhase.Connecting
        : waitingForWorld ? ConnectionPhase.WaitingForWorld
        : retry == RetryMode.Reconnecting ? ConnectionPhase.Reconnecting
        : retry == RetryMode.Waiting ? ConnectionPhase.Waiting
        : ConnectionPhase.Disconnected;

    /// <summary>Re-derive <see cref="Phase"/> from the core's connect/attach/retry state.</summary>
    public void RefreshPhase()
    {
        ConnectionPhase next = PhaseFor(IsConnected, _attaching, _authFailed, _connectBusy, _silentAttempt, _retryMode, IsWaitingForWorld);
        Phase = next;
        // raise derived properties only when something moved: this runs on a 250 ms timer
        var signature = (next, EndpointText, ServerTitle, _journal.CanUndo, _journal.CanRedo, SelectedProfile,
                         RetryDetail, WorldName, MinecraftVersion, IsTreeOffline, LastError, ShowAttachProgress);
        if (!signature.Equals(_lastSignature))
        {
            _lastSignature = signature;
            Raise(nameof(EndpointText));
            Raise(nameof(ServerTitle));
            Raise(nameof(PrimaryAction));
            Raise(nameof(PrimaryActionText));
            Raise(nameof(PhaseText));
            Raise(nameof(PhaseDetail));
            Raise(nameof(RetryDetail));
            Raise(nameof(CanUndo));
            Raise(nameof(CanRedo));
            Raise(nameof(SessionTitle));
            Raise(nameof(VersionMismatch));
            Raise(nameof(VersionWarning));
            Raise(nameof(ShowAttachProgress));
        }
        if (!IsConnected) LatencyMs = null;
    }

    private object? _lastSignature;

    /// <summary>Attach with the Attaching phase visible for the whole (slow) attach step.</summary>
    public async Task ShellAttachAsync()
    {
        if (_attaching) return;
        _attaching = true;
        _authFailed = false;
        RefreshPhase();
        try { await AttachAndConnectAsync(); }
        finally
        {
            _attaching = false;
            // A17: the attach step upserts this profile; keep it so the next start (and AutoConnect) finds it
            if (SelectedProfile is { Name: AttachedProfileName }) TrySaveProfiles();
            RefreshPhase();
        }
    }

    /// <summary>Time a cheap request, count who is online, and apply the roots: this is also the
    /// polling fallback for joins and leaves when the agent does not push them (A10). Silent on failure.</summary>
    public async Task PingAsync()
    {
        if (!IsConnected || _pinging) return;
        _pinging = true;
        try
        {
            var sw = Stopwatch.StartNew();
            ServerMessage reply = await _client.RequestAsync("roots");
            sw.Stop();
            LatencyMs = (int)Math.Max(1, Math.Round(sw.Elapsed.TotalMilliseconds));
            if (reply.Ok && reply.RawValue is not null && IsConnected)
            {
                var (players, worlds) = ParseRoots(reply.RawValue);
                ApplyRoots(players, worlds);
            }
        }
        catch { /* the status dot and reconnect logic report real drops */ }
        finally { _pinging = false; }
    }

    /// <summary>Open a root in the tree (adding it to the picker if the server list does not have it).</summary>
    public async Task LoadRootByIdAsync(string root)
    {
        if (!Roots.Contains(root)) Roots.Add(root);
        SelectedRoot = root;
        await LoadRootAsync();
    }

    /// <summary>The one button the sidebar card and Connection page show for the current state.</summary>
    public ShellPrimaryAction PrimaryAction => Phase switch
    {
        ConnectionPhase.Connected => ShellPrimaryAction.Disconnect,
        ConnectionPhase.Reconnecting or ConnectionPhase.Waiting => ShellPrimaryAction.StopReconnecting,
        ConnectionPhase.Connecting => ShellPrimaryAction.Cancel,
        ConnectionPhase.WaitingForWorld => ShellPrimaryAction.StopWaitingForWorld,
        ConnectionPhase.Attaching => ShellPrimaryAction.Busy,
        ConnectionPhase.AuthFailed => ShellPrimaryAction.FixToken,
        _ => SelectedProfile is { Name: not AttachedProfileName } ? ShellPrimaryAction.Connect : ShellPrimaryAction.Attach,
    };

    public string PrimaryActionText => PrimaryAction switch
    {
        ShellPrimaryAction.Disconnect => "Disconnect",
        ShellPrimaryAction.StopReconnecting => Phase == ConnectionPhase.Waiting ? "Stop waiting" : "Stop reconnecting",
        ShellPrimaryAction.Busy => "Attaching…",
        ShellPrimaryAction.Cancel => "Cancel",
        ShellPrimaryAction.StopWaitingForWorld => "Cancel",
        ShellPrimaryAction.FixToken => "Fix token",
        ShellPrimaryAction.Connect => "Connect",
        _ => "Attach to Minecraft",
    };

    /// <summary>Human status line for cards: "Connected", "Waiting for Minecraft", "Wrong access key".</summary>
    public string PhaseText => Phase switch
    {
        ConnectionPhase.Connected => "Connected",
        ConnectionPhase.Attaching => "Attaching to Minecraft",
        ConnectionPhase.Connecting => "Connecting",
        ConnectionPhase.Reconnecting => "Connection lost, reconnecting",
        ConnectionPhase.Waiting => "Waiting for Minecraft",
        ConnectionPhase.AuthFailed => "Wrong access key",
        ConnectionPhase.WaitingForWorld => "Waiting for a world",
        _ => "Not connected",
    };

    /// <summary>The second line for the current phase: retry countdown, the fix for a wrong key,
    /// or the world and game version when connected.</summary>
    public string? PhaseDetail => Phase switch
    {
        ConnectionPhase.Waiting => RetryDetail is { } r ? $"Open a world and LiveNBT connects by itself. {r}." : "Open a world and LiveNBT connects by itself.",
        ConnectionPhase.Reconnecting => RetryDetail is { } r ? r + "." : null,
        ConnectionPhase.AuthFailed => "This game uses a different access key. Fix token updates it.",
        ConnectionPhase.WaitingForWorld => AttachedGame?.Kind == MinecraftKind.DedicatedServer
            ? "LiveNBT is loaded. It connects as soon as the server finishes starting."
            : "LiveNBT is loaded. Open a world in Minecraft and it connects by itself.",
        ConnectionPhase.Connected => ConnectedDetail(),
        _ => null,
    };

    private string? ConnectedDetail()
    {
        var parts = new List<string>();
        if (WorldName is { } w) parts.Add(w);
        if (MinecraftVersion is { } mc) parts.Add($"Minecraft {mc}");
        if (AgentVersion is { } a) parts.Add($"agent {a}");
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    public async Task RunPrimaryActionAsync()
    {
        switch (PrimaryAction)
        {
            case ShellPrimaryAction.Disconnect:
            case ShellPrimaryAction.StopReconnecting:
                await DisconnectAsync();
                break;
            case ShellPrimaryAction.Cancel:
                CancelConnect();
                break;
            case ShellPrimaryAction.StopWaitingForWorld:
                CancelWaitForWorld();
                Status = "Stopped waiting for a world. LiveNBT stays loaded in the game: attach again when a world is open.";
                break;
            case ShellPrimaryAction.FixToken:
                await FixTokenAsync();
                break;
            case ShellPrimaryAction.Connect:
                await ConnectAsync();
                break;
            case ShellPrimaryAction.Attach:
                await ShellAttachAsync();
                break;
        }
        RefreshPhase();
    }
}

public enum ShellPrimaryAction { Attach, Connect, Busy, StopReconnecting, Disconnect, Cancel, FixToken, StopWaitingForWorld }
