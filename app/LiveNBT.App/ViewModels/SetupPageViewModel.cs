using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using LiveNBT.App.Services;
using LiveNBT.Setup;

namespace LiveNBT.App.ViewModels;

/// <summary>State for the Install and updates page: this app's version against the newest release,
/// the detected game, and every release with its supported status.</summary>
public sealed class SetupPageViewModel : ViewModelBase
{
    private ReleaseFeed? _feed;
    private string _latestTag = "...";
    private string _latestDetail = "";
    private string _updateStatus = "Checking GitHub...";
    private string _updateGlyph = "\uE895";
    private Brush _updateChipBrush = Brush("Bg3Brush");
    private bool _hasNewer, _hasLatest, _isLoading, _hasNotes;
    private string _downloadText = "", _notesTitle = "", _notesText = "";
    private string _feedMessage = "";
    private string _feedSourceText = "";
    private string _gameTitle = "Minecraft not found", _gameSource = "";
    private string? _selectedCompare;
    private string _status = "";

    public ObservableCollection<ReleaseRow> Rows { get; } = [];
    public ObservableCollection<string> CompareVersions { get; } = [];

    public string InstalledVersion => UpdateService.CurrentVersionText;
    public string LatestTag { get => _latestTag; private set => Set(ref _latestTag, value); }
    public string LatestDetail { get => _latestDetail; private set => Set(ref _latestDetail, value); }
    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }
    public string UpdateGlyph { get => _updateGlyph; private set => Set(ref _updateGlyph, value); }
    public Brush UpdateChipBrush { get => _updateChipBrush; private set => Set(ref _updateChipBrush, value); }
    public bool HasNewer { get => _hasNewer; private set => Set(ref _hasNewer, value); }
    public bool HasLatest { get => _hasLatest; private set => Set(ref _hasLatest, value); }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }
    public string DownloadText { get => _downloadText; private set => Set(ref _downloadText, value); }
    public bool HasNotes { get => _hasNotes; private set => Set(ref _hasNotes, value); }
    public string NotesTitle { get => _notesTitle; private set => Set(ref _notesTitle, value); }
    public string NotesText { get => _notesText; private set => Set(ref _notesText, value); }
    public string FeedMessage { get => _feedMessage; private set { Set(ref _feedMessage, value); Raise(nameof(HasFeedMessage)); } }
    public bool HasFeedMessage => FeedMessage.Length > 0;
    public string FeedSourceText { get => _feedSourceText; private set => Set(ref _feedSourceText, value); }
    public string GameTitle { get => _gameTitle; private set => Set(ref _gameTitle, value); }
    public string GameSource { get => _gameSource; private set => Set(ref _gameSource, value); }
    public string Status { get => _status; set => Set(ref _status, value); }

    public string BundledText => UpdateService.HasBundledAgent
        ? $"Uses the agent bundled with this app ({InstalledVersion}" + (UpdateService.BundledAgentMinecraft is { } mc ? $", Minecraft {mc})." : ").") +
          " To install another version, use Install on a row below."
        : "This build has no bundled agent. Use Install on a version below to download one.";

    /// <summary>The Minecraft version the list is judged against.</summary>
    public string? SelectedCompare
    {
        get => _selectedCompare;
        set { if (Set(ref _selectedCompare, value)) { Raise(nameof(StatusHeader)); RebuildRows(); } }
    }

    public string StatusHeader => SelectedCompare is { } v ? $"For Minecraft {v}" : "Status";

    public ReleaseInfo? Latest => _feed?.Latest;
    public ReleaseInfo? Newer => _feed is null ? null : UpdateService.NewerRelease(_feed);

    /// <summary>Finds the game on this PC: the version of the most recently played launcher profile.</summary>
    public void DetectGame(ClientLocations? loc = null)
    {
        OfficialLauncherInfo launcher = ClientDetector.DetectOfficial(loc);
        var versions = launcher.Profiles.Select(p => p.GameVersion).OfType<string>()
            .Where(v => v.StartsWith("26.", StringComparison.Ordinal) && MinecraftVersionComparer.IsRelease(v))
            .Concat(launcher.LatestRelease is { } lr ? [lr] : [])
            .Concat(UpdateService.BundledAgentMinecraft is { } b ? [b] : [])
            .Distinct().OrderByDescending(v => v, MinecraftVersionComparer.Instance).ToList();
        CompareVersions.Clear();
        foreach (string v in versions) CompareVersions.Add(v);

        LauncherProfile? recent = launcher.MostRecentProfile;
        if (recent?.GameVersion is { } game)
        {
            GameTitle = $"Minecraft {game}";
            GameSource = $"Detected from the launcher profile \"{recent.DisplayName}\"" +
                         (recent.LastUsed is { } u ? $", last played {u.ToLocalTime():d MMM yyyy}" : "") + ".";
            if (!CompareVersions.Contains(game)) CompareVersions.Insert(0, game);
            SelectedCompare = game;
        }
        else if (launcher.LatestRelease is { } latest)
        {
            GameTitle = $"Minecraft {latest}";
            GameSource = "The newest version installed in the launcher.";
            SelectedCompare = latest;
        }
        else
        {
            GameTitle = "Minecraft not found on this PC";
            GameSource = "Pick a version on the right to see which LiveNBT release supports it.";
            SelectedCompare = CompareVersions.FirstOrDefault();
        }
    }

    public async Task LoadAsync(bool force)
    {
        IsLoading = Rows.Count == 0;
        try { Apply(await UpdateService.GetFeedAsync(force)); }
        finally { IsLoading = false; }
    }

    public void Apply(ReleaseFeed feed)
    {
        _feed = feed;
        ReleaseInfo? latest = feed.Latest;
        HasLatest = latest is not null;
        LatestTag = latest?.Tag ?? "unknown";
        LatestDetail = latest is null ? "" : $"{latest.PublishedAt?.ToLocalTime():d MMM yyyy}" + (latest.Minecraft is { } mc ? $", Minecraft {mc}" : "");
        ReleaseInfo? newer = UpdateService.NewerRelease(feed);
        HasNewer = newer is not null;
        DownloadText = newer is null ? "" : $"Get {newer.Tag}";
        ReleaseVersion? cur = UpdateService.CurrentVersion;
        if (latest is null)
        {
            (UpdateStatus, UpdateGlyph, UpdateChipBrush) = ("Could not check", "\uE7BA", Brush("Bg3Brush"));
        }
        else if (newer is not null)
        {
            (UpdateStatus, UpdateGlyph, UpdateChipBrush) = ($"Update available: {newer.Tag}", "\uE896", Brush("AccentBrush"));
        }
        else if (cur is { } c && latest.Version is { } lv && c > lv)
        {
            (UpdateStatus, UpdateGlyph, UpdateChipBrush) = ("Newer than the latest release", "\uE73E", Brush("AccentSoftBrush"));
        }
        else
        {
            (UpdateStatus, UpdateGlyph, UpdateChipBrush) = ("Up to date", "\uE73E", Brush("AccentSoftBrush"));
        }
        ReleaseInfo? notesFor = newer ?? latest;
        HasNotes = notesFor is not null && notesFor.Body.Trim().Length > 0;
        NotesTitle = notesFor is null ? "" : $"What is new in {notesFor.Tag}";
        NotesText = notesFor is null ? "" : CleanMarkdown(notesFor.Body);

        FeedMessage = feed.Error is { } e
            ? e + (feed.Source == FeedSource.StaleCache ? $" Showing the list saved at {feed.FetchedAt?.ToLocalTime():t}." : "")
            : "";
        FeedSourceText = feed.Source switch
        {
            FeedSource.Live => $"from GitHub, {DateTime.Now:t}",
            FeedSource.Cache => $"from GitHub, {feed.FetchedAt?.ToLocalTime():t}",
            FeedSource.StaleCache => $"saved list from {feed.FetchedAt?.ToLocalTime():g}",
            _ => "",
        };
        RebuildRows();
    }

    private string _supportSummary = "";

    /// <summary>One sentence answering "which version do I need?" for the selected Minecraft.</summary>
    public string SupportSummary { get => _supportSummary; private set { Set(ref _supportSummary, value); Raise(nameof(HasSupportSummary)); } }
    public bool HasSupportSummary => SupportSummary.Length > 0;

    private void RebuildRows()
    {
        Rows.Clear();
        RefreshConnectedHint();
        if (_feed is null) { SupportSummary = ""; return; }
        foreach (ReleaseInfo r in _feed.Releases) Rows.Add(new ReleaseRow(r, SelectedCompare));
        string? game = SelectedCompare;
        if (game is null || _feed.Releases.Count == 0) { SupportSummary = ""; return; }
        bool bundled = UpdateService.HasBundledAgent && MinecraftVersionComparer.Same(UpdateService.BundledAgentMinecraft, game);
        SupportSummary = ReleaseMapping.BestFor(_feed.Releases, game) is { } best
            ? $"For Minecraft {game}, use {best.Tag}" + (bundled ? " or the agent bundled with this app." : ".")
            : bundled
                ? $"No release on GitHub supports Minecraft {game} yet. The agent bundled with this app does: use Install LiveNBT permanently above."
                : $"No LiveNBT release supports Minecraft {game} yet.";
    }

    /// <summary>Release notes as plain text: headings, bold markers and code ticks removed, list
    /// markers turned into bullets, links reduced to their text.</summary>
    public static string CleanMarkdown(string md)
    {
        var sb = new StringBuilder();
        foreach (string raw in md.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.Trim() is "---" or "***") { sb.AppendLine(); continue; }
            line = Regex.Replace(line, @"^\s{0,3}#{1,6}\s*", "");
            line = Regex.Replace(line, @"^(\s*)[-*+]\s+", "$1\u2022 ");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1");
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            sb.AppendLine(line);
        }
        string text = Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n").Trim();
        // release notes may carry long dashes from older releases; show them as plain punctuation
        return text.Replace('\u2014', ',').Replace('\u2013', '-');
    }

    internal static Brush Brush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    // ---- the connected game (hello/info "agent" and "minecraft", when the agent reports them)

    private string _connectedText = "", _connectedHint = "", _staleText = "";
    private (string? Agent, string? Minecraft, string? Side)? _agentInfo;

    public string ConnectedText { get => _connectedText; private set { Set(ref _connectedText, value); Raise(nameof(HasConnected)); } }
    public bool HasConnected => ConnectedText.Length > 0;
    public string ConnectedHint { get => _connectedHint; private set { Set(ref _connectedHint, value); Raise(nameof(HasConnectedHint)); } }
    public bool HasConnectedHint => ConnectedHint.Length > 0;

    /// <summary>A27: launcher profiles that load the agent but now run another Minecraft.</summary>
    public string StaleText { get => _staleText; private set { Set(ref _staleText, value); Raise(nameof(HasStale)); } }
    public bool HasStale => StaleText.Length > 0;

    public void DetectStale(ClientLocations? loc = null)
    {
        try { StaleText = string.Join("\n", ClientInstaller.StaleProfiles(loc ?? ClientLocations.Default)); }
        catch { StaleText = ""; }
    }

    /// <summary>What the running agent says about itself. Null agent means it is connected but
    /// too old to report a version (feature detection: older agents have no "info" op).</summary>
    public void ApplyAgentInfo(string? agent, string? minecraft, string? side)
    {
        _agentInfo = (agent, minecraft, side);
        string where = side == "server" ? "The server" : "The game";
        ConnectedText = agent is null
            ? "Connected. The game's LiveNBT agent is older than v0.7.0, so it does not say which version it is."
            : $"Connected now: {where.ToLowerInvariant()} runs " + (minecraft is { } mc ? $"Minecraft {mc}" : "Minecraft") +
              $" with LiveNBT agent {Tag(agent)}.";
        RefreshConnectedHint();
    }

    public void ClearAgentInfo()
    {
        _agentInfo = null;
        ConnectedText = "";
        ConnectedHint = "";
    }

    private static string Tag(string v) => "v" + v.TrimStart('v', 'V');

    private void RefreshConnectedHint()
    {
        if (_agentInfo is not { } info) { ConnectedHint = ""; return; }
        if (info.Agent is null)
        {
            ConnectedHint = "Install the newest agent below to get version checks here.";
            return;
        }
        ReleaseVersion? running = ReleaseVersion.TryParse(Tag(info.Agent));
        ReleaseInfo? latest = _feed?.Latest;
        ReleaseInfo? own = running is not { } rv0 ? null : _feed?.Releases.FirstOrDefault(r => r.Version is { } v && v.CompareTo(rv0) == 0);
        string? builtFor = own?.Minecraft ?? (ReleaseMapping.BuiltIn.TryGetValue(Tag(info.Agent), out var known) ? known.Minecraft : null);
        if (info.Minecraft is { } mc && builtFor is { } bf && !MinecraftVersionComparer.Same(mc, bf))
            ConnectedHint = $"This agent is built for Minecraft {bf}, but the game runs {mc}, so some edits may not work. " +
                            $"Install the LiveNBT version for {mc} from the list below.";
        else if (latest?.Version is { } lv && running is { } rv && lv > rv)
            ConnectedHint = $"A newer agent is out: {latest.Tag} (the game has {Tag(info.Agent)}). Install it below; it loads the next time the game starts.";
        else if (latest is not null && running is not null)
            ConnectedHint = "The agent is up to date.";
        else
            ConnectedHint = "";
    }
}

/// <summary>One release in the list.</summary>
public sealed class ReleaseRow : ViewModelBase
{
    private bool _showNotes;

    public ReleaseRow(ReleaseInfo r, string? game)
    {
        Release = r;
        (SupportStatus status, string text) = ReleaseMapping.Evaluate(r, game);
        Status = status;
        StatusText = text;
        Notes = SetupPageViewModel.CleanMarkdown(r.Body);
    }

    public ReleaseInfo Release { get; }
    public SupportStatus Status { get; }
    public string Tag => Release.Tag;
    public string Date => Release.PublishedAt?.ToLocalTime().ToString("d MMM yyyy") ?? "";
    public string Minecraft => Release.Minecraft ?? "unknown";
    public bool IsLatest => Release.IsLatest;
    public bool IsCurrent => UpdateService.CurrentVersion is { } c && Release.Version is { } v && c.CompareTo(v) == 0;
    public string StatusText { get; }
    public string Notes { get; }
    public bool CanInstall => Status is SupportStatus.Supported or SupportStatus.NotSupported or SupportStatus.Unknown && Release.AgentAsset is not null;
    public string InstallTip => CanInstall ? $"Download the {Tag} agent and install it" : "This release has no agent jar to install";

    public string StatusGlyph => Status switch
    {
        SupportStatus.Supported => "\uE73E",
        SupportStatus.NotSupported => "\uE711",
        SupportStatus.NotInstallable => "\uE946",
        _ => "\uE9CE",
    };

    public Brush StatusBrush => Status switch
    {
        SupportStatus.Supported => SetupPageViewModel.Brush("AccentSoftBrush"),
        SupportStatus.NotInstallable => Brushes.Transparent,
        _ => SetupPageViewModel.Brush("Bg3Brush"),
    };

    public Thickness StatusBorder => Status == SupportStatus.NotInstallable ? new Thickness(1) : new Thickness(0);

    public Brush StatusForeground => Status == SupportStatus.NotInstallable
        ? SetupPageViewModel.Brush("TextSecondaryBrush")
        : SetupPageViewModel.Brush("TextPrimaryBrush");

    public bool ShowNotes
    {
        get => _showNotes;
        set { if (Set(ref _showNotes, value)) Raise(nameof(NotesButtonText)); }
    }

    public string NotesButtonText => ShowNotes ? "Hide notes" : "Notes";
}
