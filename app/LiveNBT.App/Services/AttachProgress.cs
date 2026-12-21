using System.Collections.ObjectModel;
using System.IO;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Services;

public enum AttachStepState { Pending, Active, Done, Failed, Skipped }

/// <summary>One line of the attach progress list: "Load LiveNBT into the game", with its state.</summary>
public sealed class AttachStep(string title) : ViewModelBase
{
    private AttachStepState _state;
    private string _detail = "";

    public string Title { get; } = title;
    public AttachStepState State { get => _state; set { if (Set(ref _state, value)) Raise(nameof(IsActive)); } }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public bool IsActive => State == AttachStepState.Active;
}

/// <summary>The four attach steps with a one-line summary ("Step 2 of 4: Loading LiveNBT into ...").</summary>
public sealed class AttachProgress : ViewModelBase
{
    public const int Find = 0, Load = 1, Wait = 2, Connect = 3;
    private string _line = "";

    public AttachProgress()
    {
        Steps.Add(new AttachStep("Find Minecraft"));
        Steps.Add(new AttachStep("Load LiveNBT into the game"));
        Steps.Add(new AttachStep("Wait for a world"));
        Steps.Add(new AttachStep("Connect"));
        foreach (AttachStep s in Steps)
            s.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(AttachStep.State)) return;
                Raise(nameof(IsRunning));
                Raise(nameof(HasFailed));
            };
    }

    public ObservableCollection<AttachStep> Steps { get; } = [];

    /// <summary>A step is in progress.</summary>
    public bool IsRunning => Steps.Any(s => s.State == AttachStepState.Active);

    /// <summary>The last attach stopped at a failed step (cleared by the next <see cref="Reset"/>).</summary>
    public bool HasFailed => Steps.Any(s => s.State == AttachStepState.Failed);

    /// <summary>The current step as one line, for the status bar and cards.</summary>
    public string Line { get => _line; private set => Set(ref _line, value); }

    public void Reset()
    {
        foreach (AttachStep s in Steps) { s.State = AttachStepState.Pending; s.Detail = ""; }
        Line = "";
    }

    /// <summary>Mark <paramref name="index"/> active (earlier pending steps count as done) and return the summary line.</summary>
    public string Start(int index, string detail)
    {
        for (int i = 0; i < index; i++)
            if (Steps[i].State is AttachStepState.Pending or AttachStepState.Active) Steps[i].State = AttachStepState.Done;
        Steps[index].State = AttachStepState.Active;
        Steps[index].Detail = detail;
        Line = $"Step {index + 1} of {Steps.Count}: {detail}";
        return Line;
    }

    public void Complete(int index, string? detail = null)
    {
        Steps[index].State = AttachStepState.Done;
        if (detail is not null) Steps[index].Detail = detail;
    }

    public void Skip(int index, string detail)
    {
        Steps[index].State = AttachStepState.Skipped;
        Steps[index].Detail = detail;
    }

    public string Fail(int index, string detail)
    {
        Steps[index].State = AttachStepState.Failed;
        Steps[index].Detail = detail;
        Line = detail;
        return Line;
    }

    public int ActiveIndex => Steps.IndexOf(Steps.FirstOrDefault(s => s.State == AttachStepState.Active)!);
}

/// <summary>
/// The UI that asks which game to attach to when several run. The picker window assigns
/// <see cref="Show"/> at start-up; with no UI (tests, screenshot mode) it stays null and the
/// preselected game is used.
/// </summary>
public static class AttachPicker
{
    public static Func<AttachDecision, Task<MinecraftInstance?>>? Show { get; set; }
}

/// <summary>One row of the attach picker: everything shown for a running game, computed once.</summary>
public sealed class AttachPickerItem
{
    public AttachPickerItem(MinecraftInstance game, IReadOnlyList<MinecraftInstance> all, AttachMemory? memory,
        DateTime? now = null, Func<string, AgentEndpoint?>? readConfig = null)
    {
        Game = game;
        DateTime at = now ?? DateTime.Now;
        Title = game.Title;
        KindLabel = game.Kind == MinecraftKind.Client ? "Client" : "Server";
        Place = game.Place;
        Folder = game.Target.GameDir;
        IsServer = game.Kind == MinecraftKind.DedicatedServer;
        IsRemembered = memory?.LastUsed(game.Target.GameDir) is not null
                       && string.Equals(AttachMemory.Normalize(memory.LastGameDir), AttachMemory.Normalize(game.Target.GameDir), StringComparison.OrdinalIgnoreCase);

        var facts = new List<string>();
        if (game.InWorld == true) facts.Add("In a world" + WorldKind(game.WindowTitle));
        else if (game.InWorld == false) facts.Add("On the title screen");
        if (game.StartTime is { } started) facts.Add("started " + Ago(at - started));
        if ((readConfig ?? AttachService.ReadConfig)(game.Target.ConfigPath) is { } ep) facts.Add("LiveNBT port " + ep.Port);
        facts.Add("pid " + game.Target.Pid);
        Facts = string.Join("  ·  ", facts);
        Warnings = AttachSelection.WarningsFor(game, all, readConfig);
        WarningText = string.Join(" ", Warnings);
    }

    public MinecraftInstance Game { get; }
    public string Title { get; }
    public string KindLabel { get; }
    public string Place { get; }
    public string Folder { get; }
    public string Facts { get; }
    public bool IsServer { get; }
    public bool IsRemembered { get; }
    public IReadOnlyList<string> Warnings { get; }
    public string WarningText { get; }
    public bool HasWarnings => Warnings.Count > 0;

    private static string WorldKind(string? title)
    {
        if (title is null) return "";
        int dash = title.IndexOf(" - ", StringComparison.Ordinal);
        string kind = dash < 0 ? "" : title[(dash + 3)..].Trim();
        return kind.Length == 0 ? "" : $" ({kind})";
    }

    public static string Ago(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t < TimeSpan.FromMinutes(1)) return "just now";
        if (t < TimeSpan.FromHours(1)) return $"{(int)t.TotalMinutes} min ago";
        if (t < TimeSpan.FromDays(1)) return $"{(int)t.TotalHours} h {t.Minutes} min ago";
        return $"{(int)t.TotalDays} d ago";
    }

    /// <summary>Folder shown in the picker: the full path, shortened in the middle when long.</summary>
    public static string ShortFolder(string path, int max = 70)
    {
        if (path.Length <= max) return path;
        string root = Path.GetPathRoot(path) ?? "";
        string tail = path[^(max - root.Length - 4)..];
        int sep = tail.IndexOfAny(['\\', '/']);
        if (sep > 0) tail = tail[sep..];
        return root + "..." + tail;
    }
}
