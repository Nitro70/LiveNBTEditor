using System.Diagnostics;
using LiveNBT.App.Services;

namespace LiveNBT.App.ViewModels;

/// <summary>
/// Attach flow helpers used by <see cref="AttachAndConnectAsync"/>: find every running game, ask
/// which one when there are several, load the agent, wait for a world when the game is on the title
/// screen, then connect. Progress is reported one step at a time through <see cref="Attach"/>.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly AttachMemory _attachMemory = new();
    private CancellationTokenSource? _attachWait;
    private bool _waitingForWorld;
    private MinecraftInstance? _attachedGame;

    /// <summary>The attach steps (find, load, wait for a world, connect) and the current one as a line.</summary>
    public AttachProgress Attach { get; } = new();

    /// <summary>LiveNBT is loaded in a game that has no world open yet; it connects by itself when one opens.</summary>
    public bool IsWaitingForWorld
    {
        get => _waitingForWorld;
        private set { if (Set(ref _waitingForWorld, value)) RefreshPhase(); }
    }

    /// <summary>The Connection page shows the attach steps while an attach runs, and keeps a failed
    /// attach on screen (with the step that failed) until the next attach or a connection.</summary>
    public bool ShowAttachProgress => Attach.IsRunning || IsWaitingForWorld || (Attach.HasFailed && !IsConnected);

    /// <summary>Show the background wait for a world without a real game (screenshots and tests):
    /// find and load are done, the wait step is active, and the shell is in the WaitingForWorld state.</summary>
    public void PreviewWaitingForWorld(string detail = "Waiting for a world. Open one in Minecraft.")
    {
        Attach.Reset();
        Attach.Complete(AttachProgress.Find, "Minecraft (this PC)");
        Attach.Complete(AttachProgress.Load, "Loaded");
        Attach.Start(AttachProgress.Wait, detail);
        _attachWait?.Cancel();
        _attachWait = new CancellationTokenSource();
        IsWaitingForWorld = true;
    }

    /// <summary>The game the last attach went into ("Prism: Fabulously Vanilla"), or null.</summary>
    public MinecraftInstance? AttachedGame { get => _attachedGame; private set => Set(ref _attachedGame, value); }

    /// <summary>How long the attach button stays busy waiting for a world before the wait moves to the background.</summary>
    internal static TimeSpan ForegroundWorldWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Stop waiting for a world (another attach, a manual connect, or the user gave up).</summary>
    public void CancelWaitForWorld()
    {
        _attachWait?.Cancel();
        _attachWait = null;
        if (IsWaitingForWorld)
        {
            IsWaitingForWorld = false;
            Attach.Skip(AttachProgress.Wait, "Stopped waiting");
        }
    }

    private void AttachStatus(string line) => Status = line;

    public const string DetectedProfileName = "This PC (detected)";

    /// <summary>Connection page Detect: save (or update) a loopback profile from a found game config
    /// and select it. With several configs on this PC each one gets its own name.</summary>
    public Profile UseDetectedConfig(FoundGameConfig config, bool onlyOneFound)
    {
        string name = onlyOneFound ? DetectedProfileName : $"{config.Label} (detected)";
        var profile = new Profile(name, "127.0.0.1", config.Port, config.Token);
        Profile? existing = Profiles.FirstOrDefault(p => p.Name == name);
        if (existing is not null) Profiles[Profiles.IndexOf(existing)] = profile;
        else Profiles.Add(profile);
        SelectedProfile = profile;
        if (PersistProfiles) SaveProfiles();
        return profile;
    }

    /// <summary>Step 1: list every running game; with several, ask which one (the remembered folder is preselected).</summary>
    private async Task<MinecraftInstance?> FindAndPickGameAsync()
    {
        Attach.Reset();
        AttachStatus(Attach.Start(AttachProgress.Find, "Looking for Minecraft on this PC"));
        IReadOnlyList<MinecraftInstance> found = await Task.Run(AttachService.FindAllMinecraft);
        AttachDecision decision = AttachSelection.Decide(found, _attachMemory);
        if (decision.NoneFound)
        {
            AttachStatus(Attach.Fail(AttachProgress.Find,
                "No running Minecraft found. Start the game (or a server on this PC), then click Attach again."));
            return null;
        }

        MinecraftInstance? game = decision.Auto;
        if (game is null)
        {
            Attach.Start(AttachProgress.Find, $"Found {decision.Candidates.Count} running games. Pick one.");
            AttachStatus($"{decision.Candidates.Count} Minecraft games are running. Pick the one to edit.");
            game = AttachPicker.Show is { } show ? await show(decision) : decision.Preselect;
            if (game is null)
            {
                Attach.Fail(AttachProgress.Find, "Attach cancelled.");
                AttachStatus("Attach cancelled. Nothing was loaded into any game.");
                return null;
            }
        }
        _attachMemory.Remember(game);
        Attach.Complete(AttachProgress.Find, $"{game.Title} ({game.Place})");
        return game;
    }

    /// <summary>Step 2: load the agent. Returns null (with the reason in Status) when it failed.</summary>
    private async Task<AttachResult?> LoadAgentIntoAsync(MinecraftInstance game)
    {
        AttachStatus(Attach.Start(AttachProgress.Load, $"Loading LiveNBT into {game.Title} ({game.Place})"));
        AttachResult r = await AttachService.AttachAsync(game.Target);
        if (!r.Ok)
        {
            AttachStatus(Attach.Fail(AttachProgress.Load, r.Hint is null ? r.Message : $"{r.Message} {r.Hint}"));
            return null;
        }
        AttachedGame = game;
        Attach.Complete(AttachProgress.Load, "Loaded");
        return r;
    }

    /// <summary>
    /// Step 3: the game has no world open (title screen) or the server is still starting. Wait a
    /// little with the attach button busy, then keep waiting in the background and connect by itself
    /// when the agent's port opens. Returns the endpoint when it became ready in the foreground.
    /// </summary>
    private async Task<AgentEndpoint?> WaitForWorldAsync(MinecraftInstance game)
    {
        string waiting = game.Kind == MinecraftKind.DedicatedServer
            ? "LiveNBT is loaded. The server is still starting; it connects as soon as the server is ready."
            : game.InWorld == false
                ? "LiveNBT is loaded. Minecraft is on the title screen: open a world and it connects by itself."
                : AttachService.WaitingMessage;
        AttachStatus(Attach.Start(AttachProgress.Wait, game.Kind == MinecraftKind.DedicatedServer
            ? "Waiting for the server to finish starting."
            : "Waiting for a world. Open one in Minecraft."));
        Status = waiting;
        IsWaitingForWorld = true;

        _attachWait?.Cancel();
        var cts = new CancellationTokenSource();
        _attachWait = cts;
        int pid = game.Target.Pid;
        bool Alive() => !IsConnected && GameIsRunning(pid);

        Task<AgentEndpoint?> wait = AttachService.WaitForAgentAsync(game.Target.ConfigPath, Alive, TimeSpan.FromSeconds(1), cts.Token);
        Task first = await Task.WhenAny(wait, Task.Delay(ForegroundWorldWait));
        if (first == wait) return await FinishWaitAsync(wait, cts, game, waiting);

        // keep waiting without holding the attach button; connect when the world opens
        _ = ContinueWaitingAsync(wait, cts, game, waiting);
        return null;
    }

    private async Task ContinueWaitingAsync(Task<AgentEndpoint?> wait, CancellationTokenSource cts, MinecraftInstance game, string waiting)
    {
        try
        {
            AgentEndpoint? ep = await FinishWaitAsync(wait, cts, game, waiting);
            if (ep is not null) await ConnectToAttachedAsync(game, ep);
        }
        catch (Exception e) { Status = "Waiting for the world stopped: " + e.Message; }
    }

    private async Task<AgentEndpoint?> FinishWaitAsync(Task<AgentEndpoint?> wait, CancellationTokenSource cts, MinecraftInstance game, string waiting)
    {
        AgentEndpoint? ep = await wait;
        if (!ReferenceEquals(_attachWait, cts)) return null;   // superseded by a newer attach
        _attachWait = null;
        IsWaitingForWorld = false;
        if (ep is not null)
        {
            Attach.Complete(AttachProgress.Wait, "World is open");
            return ep;
        }
        if (cts.IsCancellationRequested) return null;
        if (IsConnected)
        {
            Attach.Skip(AttachProgress.Wait, "Already connected");
            return null;
        }
        AttachStatus(Attach.Fail(AttachProgress.Wait, $"{game.Title} ({game.Place}) closed before a world was opened."));
        return null;
    }

    private static bool GameIsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    /// <summary>Step 4: save a profile carrying the agent's own key, select it and connect.</summary>
    private async Task ConnectToAttachedAsync(MinecraftInstance game, AgentEndpoint ep)
    {
        var profile = new Profile(AttachedProfileName, ep.Host, ep.Port, ep.Token);
        Profile? existing = Profiles.FirstOrDefault(p => p.Name == profile.Name);
        if (existing is not null) Profiles[Profiles.IndexOf(existing)] = profile;
        else Profiles.Add(profile);
        SelectedProfile = profile;
        try { SaveProfiles(); } catch { /* the profile still works for this session */ }

        string where = $"{game.Title} ({game.Place})";
        AttachStatus(Attach.Start(AttachProgress.Connect, $"Connecting to {where} on port {ep.Port}"));
        for (int i = 0; i < 4 && !IsConnected; i++)   // the agent's WS server binds a beat after the world opens
        {
            if (i > 0) await Task.Delay(500);
            await ConnectAsync(silentRetry: i > 0);
        }
        if (!IsConnected)
        {
            string why = Status.Contains("token", StringComparison.OrdinalIgnoreCase) || Status.Contains("auth", StringComparison.OrdinalIgnoreCase)
                ? $"LiveNBT answered on port {ep.Port} but did not accept the key from {game.Target.ConfigPath}. Another game may be using that port; close it or change \"port\" in one config/livenbt.json."
                : $"Could not connect to LiveNBT in {where} on port {ep.Port}. {Status}";
            AttachStatus(Attach.Fail(AttachProgress.Connect, why));
            return;
        }
        Attach.Complete(AttachProgress.Connect, "Connected");
        // don't clobber ConnectAsync's "N players online, pick one and Load" guidance (LAN worlds)
        bool awaitingPick = TreeRoot is null && Roots.Count(r => r.StartsWith("player:")) > 1;
        if (!awaitingPick) Status = $"Connected to {where}. No launch options needed.";
        Notify.Show($"Connected to {where}", NotifyKind.Success);
    }
}
