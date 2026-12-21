using System.IO;
using System.Reflection;
using LiveNBT.Setup;

namespace LiveNBT.App.Services;

/// <summary>
/// The app's view of LiveNBT releases: its own version, the GitHub release list (shared by the
/// Install and updates page and the startup check, so the API is asked once), and the agent jar
/// bundled into this build.
/// </summary>
public static class UpdateService
{
    private const string AgentResource = "LiveNBT.App.Resources.livenbt-agent.jar";
    private const string ManifestResource = "LiveNBT.App.Resources.livenbt-release.json";

    private static readonly object Gate = new();
    private static Task<ReleaseFeed>? _inflight;

    /// <summary>Overridable for tests and offscreen renders (a fake HTTP handler or cache dir).</summary>
    public static GitHubReleases Releases { get; set; } = new();

    public static ReleaseFeed? LastFeed { get; private set; }

    /// <summary>Raised (on a worker thread) whenever a new release list arrives.</summary>
    public static event Action<ReleaseFeed>? FeedUpdated;

    public static string CurrentVersionText
    {
        get
        {
            string? info = typeof(UpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return "v" + (info ?? "0.0.0").Split('+')[0];
        }
    }

    public static ReleaseVersion? CurrentVersion => ReleaseVersion.TryParse(CurrentVersionText);

    /// <summary>One request at a time; callers that arrive while it runs share the same result.</summary>
    public static Task<ReleaseFeed> GetFeedAsync(bool forceRefresh = false)
    {
        lock (Gate)
        {
            if (_inflight is { IsCompleted: false }) return _inflight;
            _inflight = Task.Run(async () =>
            {
                ReleaseFeed feed = await Releases.GetAsync(forceRefresh).ConfigureAwait(false);
                LastFeed = feed;
                FeedUpdated?.Invoke(feed);
                return feed;
            });
            return _inflight;
        }
    }

    /// <summary>The newest stable release if it is newer than this app, else null.</summary>
    public static ReleaseInfo? NewerRelease(ReleaseFeed feed) =>
        feed.Latest is { Version: { } v } latest && CurrentVersion is { } cur && v > cur ? latest : null;

    /// <summary>
    /// Startup check: a few seconds after launch, asks GitHub (or the 10-minute cache) and shows a
    /// toast if a newer release exists. Skipped outside the real app (tests, render harnesses) and
    /// when LIVENBT_NO_UPDATE_CHECK is set. Failures are silent: being offline is not news.
    /// </summary>
    internal static void StartBackgroundCheck()
    {
        if (Assembly.GetEntryAssembly()?.GetName().Name != "LiveNBT.App") return;
        if (Environment.GetEnvironmentVariable("LIVENBT_NO_UPDATE_CHECK") is { Length: > 0 }) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                ReleaseFeed feed = await GetFeedAsync().ConfigureAwait(false);
                if (NewerRelease(feed) is { } r)
                    Notify.Show($"LiveNBT {r.Tag} is available (you have {CurrentVersionText}). Open Install and updates to see what is new.",
                        NotifyKind.Info);
            }
            catch { /* an update check must never bother the user */ }
        });
    }

    // ---- the agent bundled with this build ----

    public static bool HasBundledAgent => typeof(UpdateService).Assembly.GetManifestResourceInfo(AgentResource) is not null;

    /// <summary>The Minecraft version the bundled agent targets: the build's release manifest, else
    /// the built-in table for this app version.</summary>
    public static string? BundledAgentMinecraft
    {
        get
        {
            using Stream? s = typeof(UpdateService).Assembly.GetManifestResourceStream(ManifestResource);
            if (s is not null)
            {
                using var r = new StreamReader(s);
                if (ReleaseManifest.Parse(r.ReadToEnd())?.Minecraft is { } mc) return mc;
            }
            return ReleaseMapping.BuiltIn.TryGetValue(CurrentVersionText, out var known) ? known.Minecraft : null;
        }
    }

    /// <summary>Writes the bundled agent to a staging folder (separate from the attach copy, which
    /// the Attach button refreshes) and returns its path, or null when this build has none.</summary>
    public static string? ExtractBundledAgent()
    {
        using Stream? s = typeof(UpdateService).Assembly.GetManifestResourceStream(AgentResource);
        if (s is null) return null;
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveNBT", "install", CurrentVersionText);
        Directory.CreateDirectory(dir);
        string dst = Path.Combine(dir, "livenbt-agent.jar");
        if (!File.Exists(dst) || new FileInfo(dst).Length != s.Length)
        {
            using FileStream fs = File.Create(dst);
            s.CopyTo(fs);
        }
        return dst;
    }

    /// <summary>Downloads a release's agent jar (size and SHA-256 checked) into the cache.</summary>
    public static async Task<DownloadResult> DownloadAgentAsync(ReleaseInfo release, IProgress<double>? progress = null)
    {
        if (release.AgentAsset is not { } asset) return new DownloadResult(false, null, "this release has no agent jar", null);
        string dst = Path.Combine(GitHubReleases.DefaultCacheDir(), "downloads", release.Tag, "livenbt-agent.jar");
        return await ReleaseDownloader.DownloadAsync(asset, dst, progress: progress).ConfigureAwait(false);
    }
}
