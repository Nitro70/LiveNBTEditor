namespace LiveNBT.Setup;

/// <summary>What one line of an install report means, so the console and the app can colour it.</summary>
public enum ReportKind
{
    /// <summary>Something was written or changed (or would be, in a dry run).</summary>
    Changed,
    /// <summary>Already in the wanted state; nothing to do.</summary>
    Unchanged,
    /// <summary>Plain information (what was found).</summary>
    Info,
    /// <summary>Worth reading: it may stop the agent from loading or expose it to the network.</summary>
    Warning,
    /// <summary>A step failed.</summary>
    Error,
    /// <summary>Found but deliberately left alone (another Minecraft version, a snapshot profile).</summary>
    Skipped,
}

public sealed record ReportLine(ReportKind Kind, string Text);

/// <summary>
/// A change the installer could not make by itself. <see cref="Where"/> says where to paste it (for
/// example "MCSManager: instance settings, Start command") and <see cref="Text"/> is the exact text.
/// </summary>
public sealed record ManualStep(string Where, string Text, string? Note = null);

/// <summary>Everything an install, repair or uninstall did, in order, plus the manual steps left over.</summary>
public sealed class InstallReport
{
    private readonly List<ReportLine> _lines = [];
    private readonly List<ManualStep> _manual = [];
    private readonly List<string> _changedFiles = [];

    public InstallReport(bool dryRun) => DryRun = dryRun;

    public bool DryRun { get; }
    public IReadOnlyList<ReportLine> Lines => _lines;
    public IReadOnlyList<ManualStep> Manual => _manual;

    /// <summary>Files that were (or in a dry run would be) created or modified.</summary>
    public IReadOnlyList<string> ChangedFiles => _changedFiles;

    public bool HasErrors => _lines.Any(l => l.Kind == ReportKind.Error);
    public int ChangeCount => _lines.Count(l => l.Kind == ReportKind.Changed);

    /// <summary>True when the launcher profiles were not edited because the Minecraft launcher was
    /// open (closing it and running again finishes the job).</summary>
    public bool LauncherWasOpen { get; set; }

    /// <summary>Raised for every line as it is added, so a console can stream progress.</summary>
    public event Action<ReportLine>? LineAdded;

    public void Changed(string text, string? file = null)
    {
        Add(ReportKind.Changed, DryRun ? "(dry run) " + text : text);
        if (file is not null && !_changedFiles.Contains(file)) _changedFiles.Add(file);
    }

    public void Unchanged(string text) => Add(ReportKind.Unchanged, text);
    public void Info(string text) => Add(ReportKind.Info, text);
    public void Skipped(string text) => Add(ReportKind.Skipped, text);
    public void Warn(string text) => Add(ReportKind.Warning, text);
    public void Error(string text) => Add(ReportKind.Error, text);

    public void AddManual(ManualStep step)
    {
        if (!_manual.Contains(step)) _manual.Add(step);
    }

    /// <summary>Appends another report's lines and manual steps (used when one action runs several steps).</summary>
    public void Merge(InstallReport other)
    {
        foreach (ReportLine l in other.Lines) Add(l.Kind, l.Text);
        foreach (ManualStep m in other.Manual) AddManual(m);
        foreach (string f in other.ChangedFiles) if (!_changedFiles.Contains(f)) _changedFiles.Add(f);
        LauncherWasOpen |= other.LauncherWasOpen;
    }

    private void Add(ReportKind kind, string text)
    {
        var line = new ReportLine(kind, text);
        _lines.Add(line);
        LineAdded?.Invoke(line);
    }

    /// <summary>Plain-text rendering: one line per entry, then the manual steps block.</summary>
    public override string ToString()
    {
        var sb = new System.Text.StringBuilder();
        foreach (ReportLine l in _lines)
            sb.Append(l.Kind switch
            {
                ReportKind.Changed => "  + ",
                ReportKind.Unchanged => "  = ",
                ReportKind.Warning => "  ! ",
                ReportKind.Error => "  x ",
                _ => "  - ",
            }).AppendLine(l.Text);
        if (_manual.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Add this by hand:");
            foreach (ManualStep m in _manual)
            {
                sb.AppendLine("  " + m.Where + ":");
                sb.AppendLine("    " + m.Text);
                if (m.Note is not null) sb.AppendLine("    (" + m.Note + ")");
            }
        }
        return sb.ToString();
    }
}
