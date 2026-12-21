using System.IO;
using System.Text.Json;

namespace LiveNBT.App.Services;

/// <summary>
/// Remembers which game folder the user attached to, overall and per launcher, so the picker can
/// preselect it next time several games run. Stored in %APPDATA%\LiveNBT\attach.json (tests pass
/// their own folder). Only folders and labels are kept, never tokens.
/// </summary>
public sealed class AttachMemory
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _file;
    private State _state;

    public AttachMemory(string? directory = null)
    {
        _file = Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveNBT"), "attach.json");
        _state = Load(_file);
    }

    public sealed class State
    {
        public string? LastGameDir { get; set; }
        public string? LastPlace { get; set; }
        public Dictionary<string, string> ByLauncher { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTime> UsedAt { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public string? LastGameDir => _state.LastGameDir;
    /// <summary>"Prism: Fabulously Vanilla" of the last attach, for messages.</summary>
    public string? LastPlace => _state.LastPlace;

    /// <summary>When this folder was last chosen, or null if never.</summary>
    public DateTime? LastUsed(string gameDir) =>
        _state.UsedAt.TryGetValue(Normalize(gameDir), out DateTime at) ? at : null;

    public string? FolderFor(string launcher) => _state.ByLauncher.TryGetValue(launcher, out string? d) ? d : null;

    public void Remember(MinecraftInstance game, DateTime? now = null)
    {
        string dir = Normalize(game.Target.GameDir);
        if (dir.Length == 0) return;
        _state.LastGameDir = dir;
        _state.LastPlace = game.Place;
        _state.ByLauncher[game.Launcher] = dir;
        _state.UsedAt[dir] = now ?? DateTime.Now;
        // keep the file small: the 30 most recent folders
        if (_state.UsedAt.Count > 30)
            foreach (string old in _state.UsedAt.OrderBy(kv => kv.Value).Take(_state.UsedAt.Count - 30).Select(kv => kv.Key).ToList())
                _state.UsedAt.Remove(old);
        Save();
    }

    public static string Normalize(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        try { return Path.GetFullPath(dir).TrimEnd('\\', '/'); }
        catch { return dir.Trim().TrimEnd('\\', '/'); }
    }

    private static State Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return new State();
            var s = JsonSerializer.Deserialize<State>(File.ReadAllText(file)) ?? new State();
            s.ByLauncher = new Dictionary<string, string>(s.ByLauncher ?? [], StringComparer.OrdinalIgnoreCase);
            s.UsedAt = new Dictionary<string, DateTime>(s.UsedAt ?? [], StringComparer.OrdinalIgnoreCase);
            return s;
        }
        catch { return new State(); }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, Options));
            File.Move(tmp, _file, overwrite: true);
        }
        catch { /* remembering is a convenience; never fail an attach over it */ }
    }
}

/// <summary>What to do with the games found: attach straight away, ask, or report none.</summary>
/// <param name="Auto">The one game to attach to without asking, or null.</param>
/// <param name="Candidates">Every game, in the order the picker lists them.</param>
/// <param name="Preselect">The game the picker highlights first.</param>
public sealed record AttachDecision(MinecraftInstance? Auto, IReadOnlyList<MinecraftInstance> Candidates, MinecraftInstance? Preselect)
{
    public bool NoneFound => Candidates.Count == 0;
    public bool MustAsk => Auto is null && Candidates.Count > 1;
}

public static class AttachSelection
{
    /// <summary>
    /// One game: attach to it with no questions (the common case stays one click). Several: ask,
    /// with the folder chosen last time preselected, else the same launcher's folder, else the
    /// newest client. Clients are listed before servers, newest first.
    /// </summary>
    public static AttachDecision Decide(IReadOnlyList<MinecraftInstance> found, AttachMemory? memory)
    {
        if (found.Count == 0) return new AttachDecision(null, [], null);
        var ordered = found
            .OrderBy(g => g.Kind == MinecraftKind.Client ? 0 : 1)
            .ThenByDescending(g => g.StartTime ?? DateTime.MinValue)
            .ThenBy(g => g.Target.Pid)
            .ToList();
        if (ordered.Count == 1) return new AttachDecision(ordered[0], ordered, ordered[0]);

        MinecraftInstance? pre = null;
        if (memory is not null)
        {
            // the most recently used remembered folder among the running games
            pre = ordered
                .Select(g => (Game: g, At: memory.LastUsed(g.Target.GameDir)))
                .Where(x => x.At is not null)
                .OrderByDescending(x => x.At)
                .Select(x => x.Game)
                .FirstOrDefault();
            pre ??= ordered.FirstOrDefault(g => memory.FolderFor(g.Launcher) is { } d
                                                && string.Equals(AttachMemory.Normalize(g.Target.GameDir), d, StringComparison.OrdinalIgnoreCase));
        }
        pre ??= ordered[0];
        return new AttachDecision(null, ordered, pre);
    }

    /// <summary>
    /// Warnings worth showing next to a game in the picker: games sharing one folder share one
    /// LiveNBT port and key, so only the first one to open a world can be reached; attach disabled.
    /// </summary>
    public static IReadOnlyList<string> WarningsFor(MinecraftInstance game, IReadOnlyList<MinecraftInstance> all,
        Func<string, AgentEndpoint?>? readConfig = null)
    {
        readConfig ??= AttachService.ReadConfig;
        var warnings = new List<string>();
        if (game.AttachDisabled)
            warnings.Add("Started with -XX:+DisableAttachMechanism, so LiveNBT cannot be loaded into it at runtime. Use the installer instead.");
        string cfg = game.Target.ConfigPath;
        var sameFolder = all.Where(o => !ReferenceEquals(o, game) && o.Target.Pid != game.Target.Pid
                                        && string.Equals(AttachMemory.Normalize(o.Target.ConfigPath), AttachMemory.Normalize(cfg), StringComparison.OrdinalIgnoreCase))
                            .ToList();
        if (sameFolder.Count > 0)
            warnings.Add($"Shares its game folder with pid {string.Join(", ", sameFolder.Select(o => o.Target.Pid))}. Both use one LiveNBT port, so only the first one to open a world can be edited.");
        else if (readConfig(cfg) is { } mine)
        {
            var samePort = all.Where(o => o.Target.Pid != game.Target.Pid && readConfig(o.Target.ConfigPath) is { } theirs && theirs.Port == mine.Port).ToList();
            if (samePort.Count > 0)
                warnings.Add($"Uses LiveNBT port {mine.Port}, like pid {string.Join(", ", samePort.Select(o => o.Target.Pid))}. Only one of them can be reached; change \"port\" in one config/livenbt.json.");
        }
        return warnings;
    }
}
