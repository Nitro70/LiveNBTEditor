using System.Collections.ObjectModel;
using System.IO;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;

namespace LiveNBT.App.Mods;

/// <summary>One mod card on the Agent mods page.</summary>
public sealed class ModCardViewModel : ViewModelBase
{
    private LibraryEntry _entry;
    private ModReport _report;
    private string? _runningVersion;
    private MinecraftKind? _targetKind;
    private bool _busy, _showDetails;
    private string? _lastResult, _failureMessage, _failureHint, _failureOutput, _pendingWarning, _options;

    public ModCardViewModel(LibraryEntry entry, ModReport report)
    {
        _entry = entry;
        _report = report;
    }

    public LibraryEntry Entry { get => _entry; set { if (Set(ref _entry, value)) RaiseAll(); } }
    public ModReport Report { get => _report; set { if (Set(ref _report, value)) RaiseAll(); } }

    public string Name => Report.DisplayName;
    public string? Version => Report.DisplayVersion is { } v ? "v" + v : null;
    public string KindLabel => Report.KindLabel;
    public bool IsAgent => Report.Kind == ModKind.AgentMod;
    public bool Enabled => Entry.Enabled;
    public string Description => Report.Info?.Description ?? Report.Explanation;

    public string SideLabel => Report.Info?.Side switch
    {
        "client" => "Client only",
        "server" => "Server",
        "both" => "Client and server",
        _ => "Side not declared",
    };

    public string? Authors => Report.Info is { Authors.Count: > 0 } i ? "by " + string.Join(", ", i.Authors) : null;

    public VersionFit Fit => VersionMatch.Check(Report.DeclaredMinecraft, _runningVersion);
    public string VersionText => VersionMatch.Describe(Report.DeclaredMinecraft, _runningVersion);
    public bool VersionMatches => Fit == VersionFit.Match;
    public bool VersionMismatch => Fit == VersionFit.Mismatch;

    public string FileLine
    {
        get
        {
            string src = Entry.Source is { } s && s.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? " \u00B7 from " + (Uri.TryCreate(s, UriKind.Absolute, out Uri? u) ? u.Host : s)
                : "";
            return $"{Entry.FileName} \u00B7 {FormatSize(Report.Size)}{src}";
        }
    }

    public bool CanInject => Report.CanInject && !Busy;
    public bool CanInstall => Report.CanInstall && !Busy;
    public string InjectTooltip => Report.CanInject
        ? "Load this mod into the selected running game now. It stays loaded until the game closes."
        : "This jar has no Agent-Class, so it cannot be loaded into a running game. " + (Report.CanInstall ? "Install it permanently instead." : "");
    public string InstallTooltip => Report.CanInstall
        ? "Load this mod every time the game or server starts (-javaagent)."
        : "This jar has no Premain-Class, so it cannot be loaded at game start.";

    public IReadOnlyList<string> Warnings => Report.Warnings;
    public bool HasWarnings => Report.Warnings.Count > 0;

    public bool Busy { get => _busy; set { if (Set(ref _busy, value)) { Raise(nameof(CanInject)); Raise(nameof(CanInstall)); } } }
    public bool ShowDetails { get => _showDetails; set => Set(ref _showDetails, value); }

    /// <summary>Agent options for the next injection (the text after "=" in -javaagent:jar=options).</summary>
    public string? Options { get => _options; set => Set(ref _options, value); }

    public string? LastResult { get => _lastResult; set { if (Set(ref _lastResult, value)) Raise(nameof(HasLastResult)); } }
    public bool HasLastResult => !string.IsNullOrEmpty(LastResult);

    public string? FailureMessage { get => _failureMessage; set { if (Set(ref _failureMessage, value)) Raise(nameof(HasFailure)); } }
    public string? FailureHint { get => _failureHint; set { if (Set(ref _failureHint, value)) Raise(nameof(HasFailureHint)); } }
    public string? FailureOutput { get => _failureOutput; set { if (Set(ref _failureOutput, value)) Raise(nameof(HasFailureOutput)); } }
    public bool HasFailure => !string.IsNullOrEmpty(FailureMessage);
    public bool HasFailureHint => !string.IsNullOrEmpty(FailureHint);
    public bool HasFailureOutput => !string.IsNullOrEmpty(FailureOutput);

    /// <summary>A question shown in the card before injecting (version mismatch, already injected, ...).</summary>
    public string? PendingWarning { get => _pendingWarning; set { if (Set(ref _pendingWarning, value)) Raise(nameof(HasPendingWarning)); } }
    public bool HasPendingWarning => !string.IsNullOrEmpty(PendingWarning);

    /// <summary>Key/value rows for the Details panel.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> DetailRows
    {
        get
        {
            ModReport r = Report;
            var rows = new List<KeyValuePair<string, string>>();
            void Add(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) rows.Add(new(k, v)); }
            Add("Type", r.KindLabel);
            Add("Id", r.Info?.Id);
            Add("Minecraft", r.DeclaredMinecraft ?? "not declared");
            Add("Side", r.Info?.Side);
            Add("Premain-Class", r.PremainClass ?? "none (cannot load at game start)");
            Add("Agent-Class", r.AgentClass ?? "none (cannot be injected into a running game)");
            if (r.IsAgent)
            {
                Add("Can-Redefine-Classes", r.CanRedefine ? "true" : "false");
                Add("Can-Retransform-Classes", r.CanRetransform ? "true" : "false");
            }
            Add("Boot-Class-Path", r.BootClassPath);
            Add("Launcher-Agent-Class", r.LauncherAgentClass);
            Add("Main-Class", r.MainClass);
            Add("Compiled for", r.AgentJavaVersion is { } j ? "Java " + j : null);
            Add("Classes", r.ClassCount.ToString());
            if (r.LoaderFiles.Count > 0) Add("Loader files", string.Join(", ", r.LoaderFiles));
            if (r.MixinConfigs.Count > 0) Add("Mixin configs", string.Join(", ", r.MixinConfigs));
            Add("Authors", r.Info is { Authors.Count: > 0 } i ? string.Join(", ", i.Authors) : null);
            Add("Homepage", r.Info?.Homepage);
            Add("Size", FormatSizeExact(r.Size));
            Add("SHA-256", r.Sha256);
            Add("Added from", Entry.Source);
            Add("File", Entry.Path);
            return rows;
        }
    }

    public void SetTarget(string? runningVersion, MinecraftKind? kind)
    {
        _runningVersion = runningVersion;
        _targetKind = kind;
        Raise(nameof(Fit));
        Raise(nameof(VersionText));
        Raise(nameof(VersionMatches));
        Raise(nameof(VersionMismatch));
    }

    /// <summary>Reasons to ask before injecting into this target, or null to go straight ahead.</summary>
    public string? PreInjectWarning(MinecraftInstance target)
    {
        var reasons = new List<string>();
        if (InjectionTracker.InjectedAt(target.Target.Pid, Report.Sha256) is { } at)
            reasons.Add($"This exact jar was already injected into this game at {at:HH:mm}. Java keeps the first copy loaded, so a second injection normally does nothing (the template ignores it); some mods would run twice.");
        else if (InjectionTracker.CountFor(target.Target.Pid) > 0 && Report.Info?.Id is not null)
            reasons.Add("Other jars were already injected into this game this session. If one of them is an older build of this mod, the old code stays active until the game restarts.");
        if (VersionMatch.Check(Report.DeclaredMinecraft, target.Version) == VersionFit.Mismatch)
            reasons.Add($"The mod says it was made for Minecraft {Report.DeclaredMinecraft}, and the game is {target.Version}. Hooks may not find the methods they expect.");
        if (Report.Info?.Side == "client" && target.Kind == MinecraftKind.DedicatedServer)
            reasons.Add("The mod says it is client only, and this is a dedicated server. It will probably do nothing there.");
        return reasons.Count == 0 ? null : string.Join("\n\n", reasons);
    }

    public void ClearMessages()
    {
        FailureMessage = null;
        FailureHint = null;
        FailureOutput = null;
        PendingWarning = null;
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.0} MB",
        >= 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} bytes",
    };

    /// <summary>"9.0 MB (9,417,314 bytes)", or just "341 bytes" for small files.</summary>
    public static string FormatSizeExact(long bytes) => bytes >= 1024 ? $"{FormatSize(bytes)} ({bytes:N0} bytes)" : FormatSize(bytes);

    private void RaiseAll()
    {
        foreach (string p in new[] { nameof(Name), nameof(Version), nameof(KindLabel), nameof(IsAgent), nameof(Enabled), nameof(Description),
                     nameof(SideLabel), nameof(Authors), nameof(Fit), nameof(VersionText), nameof(VersionMatches), nameof(VersionMismatch),
                     nameof(FileLine), nameof(CanInject), nameof(CanInstall), nameof(InjectTooltip), nameof(InstallTooltip),
                     nameof(Warnings), nameof(HasWarnings), nameof(DetailRows) })
            Raise(p);
    }
}

/// <summary>State for the Agent mods page. UI-free so it can be tested and rendered offscreen.</summary>
public sealed class ModsPageViewModel : ViewModelBase
{
    private readonly MainViewModel? _main;
    private MinecraftInstance? _selectedGame;
    private string _gameStatus = "Looking for running Minecraft...";
    private bool _understandRisk;
    private string _downloadUrl = "";
    private bool _downloading;
    private ModReport? _review;
    private string? _reviewStagedPath, _reviewSource, _reviewTitle;
    private bool _showTemplateForm;
    private string _newId = "my_mod", _newName = "My Mod", _newPackage = "com.example.mymod";
    private string? _templateError;
    private string _buildLog = "";
    private bool _building;
    private string? _devProject;

    public ModsPageViewModel(MainViewModel? main, ModLibrary? library = null)
    {
        _main = main;
        Library = library ?? new ModLibrary();
    }

    public ModLibrary Library { get; }
    public ObservableCollection<ModCardViewModel> Mods { get; } = [];
    public ObservableCollection<MinecraftInstance> Games { get; } = [];

    public bool HasMods => Mods.Count > 0;
    public bool NoMods => Mods.Count == 0;
    public int EnabledCount => Mods.Count(m => m.Enabled);

    public MinecraftInstance? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!Set(ref _selectedGame, value)) return;
            foreach (ModCardViewModel m in Mods) m.SetTarget(value?.Version, value?.Kind);
            Raise(nameof(HasGame));
            Raise(nameof(GameWarning));
            Raise(nameof(HasGameWarning));
        }
    }

    public bool HasGame => SelectedGame is not null;
    public string GameStatus { get => _gameStatus; set => Set(ref _gameStatus, value); }
    public string? GameWarning => SelectedGame is { AttachDisabled: true }
        ? "This game was started with -XX:+DisableAttachMechanism, so nothing can be injected. Install mods permanently instead."
        : null;
    public bool HasGameWarning => GameWarning is not null;

    public bool UnderstandRisk { get => _understandRisk; set { if (Set(ref _understandRisk, value)) Raise(nameof(CanDownload)); } }
    public string DownloadUrl { get => _downloadUrl; set { if (Set(ref _downloadUrl, value ?? "")) Raise(nameof(CanDownload)); } }
    public bool Downloading { get => _downloading; set { if (Set(ref _downloading, value)) Raise(nameof(CanDownload)); } }
    public bool CanDownload => UnderstandRisk && !Downloading && DownloadUrl.Trim().Length > 8;

    /// <summary>The jar under review (a download waiting for confirmation, or a non-agent jar being explained).</summary>
    public ModReport? Review
    {
        get => _review;
        set
        {
            if (!Set(ref _review, value)) return;
            Raise(nameof(HasReview));
            Raise(nameof(ReviewCanAdd));
            Raise(nameof(ReviewIsDownload));
            Raise(nameof(ReviewRows));
        }
    }

    public bool HasReview => Review is not null;
    public string? ReviewStagedPath { get => _reviewStagedPath; set { if (Set(ref _reviewStagedPath, value)) Raise(nameof(ReviewIsDownload)); } }
    public string? ReviewSource { get => _reviewSource; set => Set(ref _reviewSource, value); }
    public string? ReviewTitle { get => _reviewTitle; set => Set(ref _reviewTitle, value); }
    public bool ReviewIsDownload => ReviewStagedPath is not null;
    public bool ReviewCanAdd => Review is { Kind: ModKind.AgentMod };

    public IReadOnlyList<KeyValuePair<string, string>> ReviewRows
    {
        get
        {
            if (Review is not { } r) return [];
            var rows = new List<KeyValuePair<string, string>>
            {
                new("File", r.FileName),
                new("Size", ModCardViewModel.FormatSizeExact(r.Size)),
                new("SHA-256", r.Sha256),
                new("Type", r.KindLabel),
            };
            if (r.DisplayVersion is { } v) rows.Add(new("Version", v));
            if (r.DeclaredMinecraft is { } mc) rows.Add(new("Minecraft", mc));
            if (r.AgentClass is { } a) rows.Add(new("Agent-Class", a));
            if (r.PremainClass is { } p) rows.Add(new("Premain-Class", p));
            if (ReviewSource is { } s) rows.Add(new("Source", s));
            return rows;
        }
    }

    public bool ShowTemplateForm { get => _showTemplateForm; set => Set(ref _showTemplateForm, value); }
    public string NewId
    {
        get => _newId;
        set
        {
            string old = _newId;
            if (!Set(ref _newId, value ?? "")) return;
            if (NewPackage == ModTemplate.SuggestPackage(old)) NewPackage = ModTemplate.SuggestPackage(_newId);
            TemplateError = null;
        }
    }
    public string NewName { get => _newName; set { if (Set(ref _newName, value ?? "")) TemplateError = null; } }
    public string NewPackage { get => _newPackage; set { if (Set(ref _newPackage, value ?? "")) TemplateError = null; } }
    public string? TemplateError { get => _templateError; set { if (Set(ref _templateError, value)) Raise(nameof(HasTemplateError)); } }
    public bool HasTemplateError => TemplateError is not null;

    public string BuildLog { get => _buildLog; set { if (Set(ref _buildLog, value)) Raise(nameof(HasBuildLog)); } }
    public bool HasBuildLog => BuildLog.Length > 0;
    public bool Building { get => _building; set { if (Set(ref _building, value)) Raise(nameof(CanBuild)); } }
    public bool CanBuild => !Building;
    public string? DevProject { get => _devProject; set { if (Set(ref _devProject, value)) Raise(nameof(DevProjectLabel)); } }
    public string DevProjectLabel => DevProject is null ? "No project chosen yet" : DevProject;

    public bool IsConnectedToLiveNbt => _main?.IsConnected == true;

    // ----- library -----

    public void ReloadLibrary()
    {
        IReadOnlyList<LibraryEntry> entries;
        try { entries = Library.List(); }
        catch (Exception e) { Notify.Show("Could not read the mods folder: " + e.Message, NotifyKind.Error); entries = []; }

        var existing = Mods.ToDictionary(m => m.Entry.FileName, StringComparer.OrdinalIgnoreCase);
        Mods.Clear();
        foreach (LibraryEntry e in entries)
        {
            ModCardViewModel card;
            ModReport report = ModInspector.Inspect(e.Path);
            if (existing.TryGetValue(e.FileName, out ModCardViewModel? old))
            {
                card = old;   // keep its options, last result and open details
                card.Entry = e;
                card.Report = report;
            }
            else card = new ModCardViewModel(e, report);
            card.SetTarget(SelectedGame?.Version, SelectedGame?.Kind);
            Mods.Add(card);
        }
        Raise(nameof(HasMods));
        Raise(nameof(NoMods));
        Raise(nameof(EnabledCount));
    }

    /// <summary>
    /// Adds local files: agent jars go into the library, anything else is shown in the review panel
    /// with an explanation of what it needs. Returns how many were added.
    /// </summary>
    public int AddFiles(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (string path in paths)
        {
            ModReport r = ModInspector.Inspect(path);
            if (r.Kind != ModKind.AgentMod)
            {
                ShowReview(r, null, path, r.Kind == ModKind.NotAJar ? "This is not a jar file" : $"Not an agent mod: {r.KindLabel}");
                continue;
            }
            try
            {
                Library.Add(path, path);
                added++;
            }
            catch (Exception e) { Notify.Show($"Could not add {Path.GetFileName(path)}: {e.Message}", NotifyKind.Error); }
        }
        if (added > 0)
        {
            ReloadLibrary();
            Notify.Show(added == 1 ? "Added 1 mod to the library" : $"Added {added} mods to the library", NotifyKind.Success);
        }
        return added;
    }

    public void ShowReview(ModReport report, string? stagedPath, string? source, string title)
    {
        ReviewStagedPath = stagedPath;
        ReviewSource = source;
        ReviewTitle = title;
        Review = report;
        Raise(nameof(ReviewRows));
    }

    public void DismissReview()
    {
        if (ReviewStagedPath is { } staged) Library.DiscardStaged(staged);
        ReviewStagedPath = null;
        Review = null;
    }

    public bool AcceptReview()
    {
        if (Review is not { Kind: ModKind.AgentMod } r || ReviewStagedPath is not { } staged) return false;
        try
        {
            Library.Add(staged, ReviewSource);
            Notify.Show($"Added {r.DisplayName} to the library. Nothing has run yet.", NotifyKind.Success);
        }
        catch (Exception e)
        {
            Notify.Show("Could not add the download: " + e.Message, NotifyKind.Error);
            return false;
        }
        DismissReview();
        ReloadLibrary();
        return true;
    }

    public async Task DownloadAsync(System.Net.Http.HttpClient http)
    {
        if (!CanDownload) return;
        Downloading = true;
        string url = DownloadUrl.Trim();
        try
        {
            string staged = await Library.DownloadToStagingAsync(url, http);
            ModReport r = await Task.Run(() => ModInspector.Inspect(staged));
            string title = r.Kind == ModKind.AgentMod
                ? "Downloaded. Check it before adding"
                : r.Kind == ModKind.NotAJar ? "The download is not a jar file" : $"Downloaded, but it is not an agent mod: {r.KindLabel}";
            ShowReview(r, staged, url, title);
            DownloadUrl = "";
        }
        catch (Exception e)
        {
            Notify.Show("Download failed: " + e.Message, NotifyKind.Error);
        }
        finally { Downloading = false; }
    }

    public void SetEnabled(ModCardViewModel card, bool enabled)
    {
        try
        {
            card.Entry = Library.SetEnabled(card.Entry, enabled);
        }
        catch (Exception e) { Notify.Show(e.Message, NotifyKind.Error); }
        Raise(nameof(EnabledCount));
    }

    public void Remove(ModCardViewModel card)
    {
        try
        {
            Library.Remove(card.Entry);
            Mods.Remove(card);
            Notify.Show($"Removed {card.Name} (moved to the Recycle Bin)", NotifyKind.Info);
        }
        catch (Exception e) { Notify.Show("Could not remove it: " + e.Message, NotifyKind.Error); }
        Raise(nameof(HasMods));
        Raise(nameof(NoMods));
        Raise(nameof(EnabledCount));
    }

    // ----- games -----

    public async Task RefreshGamesAsync()
    {
        IReadOnlyList<MinecraftInstance> found = await Task.Run(AttachService.FindAllMinecraft);
        ApplyGames(found);
    }

    public void ApplyGames(IReadOnlyList<MinecraftInstance> found)
    {
        int? keepPid = SelectedGame?.Target.Pid;
        bool same = found.Count == Games.Count && found.Zip(Games).All(p => p.First.Target.Pid == p.Second.Target.Pid && p.First.Label == p.Second.Label);
        if (!same)
        {
            Games.Clear();
            foreach (MinecraftInstance g in found) Games.Add(g);
            SelectedGame = Games.FirstOrDefault(g => g.Target.Pid == keepPid) ?? Games.FirstOrDefault();
        }
        GameStatus = Games.Count switch
        {
            0 when IsConnectedToLiveNbt => "LiveNBT is connected, but no Minecraft is running on this PC. Mods can only be injected into a game on this PC.",
            0 => "No running Minecraft found. Start the game (or a server) and it shows up here.",
            1 => "Found 1 running game.",
            _ => $"Found {Games.Count} running games. Pick the one to inject into.",
        };
    }

    // ----- inject / install -----

    /// <summary>Injects the card's jar into the selected game. <paramref name="confirmed"/> skips the pre-inject questions.</summary>
    public async Task InjectAsync(ModCardViewModel card, bool confirmed = false)
    {
        card.ClearMessages();
        if (SelectedGame is not { } game)
        {
            card.FailureMessage = "No running game selected. Start Minecraft or a server, then pick it in the Game list above.";
            return;
        }
        if (!card.Report.CanInject)
        {
            card.FailureMessage = "This jar cannot be injected into a running game.";
            card.FailureHint = card.Report.Explanation;
            return;
        }
        if (game.AttachDisabled)
        {
            card.FailureMessage = GameWarning;
            return;
        }
        if (!confirmed && card.PreInjectWarning(game) is { } question)
        {
            card.PendingWarning = question;
            return;
        }

        card.Busy = true;
        card.LastResult = $"Injecting into {game.Label}...";
        try
        {
            AgentAttachResult r = await AttachService.AttachAgentAsync(game.Target, card.Entry.Path, card.Options);
            if (r.Ok)
            {
                InjectionTracker.Record(game.Target.Pid, card.Report.Sha256);
                card.LastResult = $"Injected at {DateTime.Now:HH:mm} into {game.Label}. Check the game log for the mod's own messages.";
                Notify.Show($"{card.Name} injected into {game.Label}", NotifyKind.Success);
                if (r.Message.Contains("Note:", StringComparison.Ordinal))
                    card.FailureHint = r.Message[r.Message.IndexOf("Note:", StringComparison.Ordinal)..];
            }
            else
            {
                card.LastResult = null;
                card.FailureMessage = r.Message;
                card.FailureHint = r.Hint;
                card.FailureOutput = r.Output;
                Notify.Show($"Could not inject {card.Name}", NotifyKind.Error);
            }
        }
        finally { card.Busy = false; }
    }

    /// <summary>Calls the setup feature's permanent install. Returns a message to show when it is not available.</summary>
    public string? InstallPermanently(System.Windows.Window? owner, IReadOnlyList<ModCardViewModel> cards)
    {
        var jars = cards.Where(c => c.Report.CanInstall).Select(c => c.Entry.Path).ToList();
        if (jars.Count == 0) return "None of these jars has a Premain-Class, so they cannot be loaded at game start.";
        if (InstallHooks.InstallAgentsPermanently is not { } install)
            return "Permanent install is not available in this build of LiveNBT. To do it by hand, add this to the game's or server's JVM arguments: "
                   + string.Join(" ", jars.Select(j => JavaAgentArgument.For(j, out _)));
        bool? done = install(owner, jars);
        if (done == true) Notify.Show(jars.Count == 1 ? "Installed. It loads the next time the game starts." : $"Installed {jars.Count} mods. They load the next time the game starts.", NotifyKind.Success);
        return done is null ? "Permanent install is not available right now." : null;
    }

    // ----- developer tools -----

    public string? CreateFromTemplate(string parentFolder, out string? projectDir)
    {
        projectDir = null;
        if (ModTemplate.Validate(NewId, NewName, NewPackage) is { } problem) return TemplateError = problem;
        string dir = Path.Combine(parentFolder, NewId);
        try
        {
            int n = ModTemplate.Create(dir, NewId, NewName, NewPackage);
            projectDir = dir;
            DevProject = dir;
            ShowTemplateForm = false;
            Notify.Show($"Created {NewName} ({n} files) in {dir}", NotifyKind.Success);
            return null;
        }
        catch (Exception e) { return TemplateError = e.Message; }
    }

    public async Task RebuildAndInjectAsync()
    {
        if (DevProject is not { } dir) return;
        Building = true;
        BuildLog = "";
        var sb = new System.Text.StringBuilder();
        var ui = System.Threading.SynchronizationContext.Current;
        try
        {
            ModBuilder.BuildResult r = await ModBuilder.BuildAsync(dir, line =>
            {
                lock (sb) sb.AppendLine(line);
                if (ui is null) BuildLog = Tail(sb);
                else ui.Post(_ => BuildLog = Tail(sb), null);
            });
            BuildLog = Tail(sb) + "\n" + r.Message;
            if (!r.Ok || r.Jar is null)
            {
                Notify.Show(r.Message, NotifyKind.Error);
                return;
            }
            LibraryEntry entry = Library.Add(r.Jar, dir, replaceSameName: true);
            ReloadLibrary();
            ModCardViewModel? card = Mods.FirstOrDefault(m => string.Equals(m.Entry.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
            if (card is null) return;
            if (SelectedGame is null)
            {
                Notify.Show($"Built {Path.GetFileName(r.Jar)} and added it. Start the game to inject it.", NotifyKind.Info);
                return;
            }
            await InjectAsync(card);
        }
        finally { Building = false; }

        static string Tail(System.Text.StringBuilder b)
        {
            lock (b)
            {
                string s = b.ToString();
                return s.Length > 12000 ? s[^12000..] : s;
            }
        }
    }
}
