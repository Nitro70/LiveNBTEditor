using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveNBT.Setup;

public enum FeedSource { Live, Cache, StaleCache, None }

/// <summary>The release list plus where it came from and what went wrong, in plain words.</summary>
public sealed record ReleaseFeed(IReadOnlyList<ReleaseInfo> Releases, FeedSource Source, string? Error,
                                 DateTimeOffset? FetchedAt, DateTimeOffset? RateLimitResetsAt)
{
    public ReleaseInfo? Latest => Releases.FirstOrDefault(r => r.IsLatest);
    public bool Ok => Releases.Count > 0;
}

/// <summary>
/// Lists every release of a GitHub repository through the public, unauthenticated API (60 requests
/// an hour per IP), with a short on-disk cache so repeated runs and app starts cost nothing, and a
/// stale-cache fallback when offline or rate limited. Each release's optional
/// <c>livenbt-release.json</c> asset is read for its Minecraft version.
/// </summary>
public sealed class GitHubReleases
{
    public const string DefaultOwner = "Nitro70";
    public const string DefaultRepo = "LiveNBTEditor";

    private readonly HttpClient _http;
    private readonly string _owner, _repo;
    private readonly string? _cacheFile;
    private readonly TimeSpan _ttl;

    public GitHubReleases(HttpClient? http = null, string owner = DefaultOwner, string repo = DefaultRepo,
                          string? cacheDir = null, TimeSpan? cacheTtl = null)
    {
        _http = http ?? CreateHttpClient();
        _owner = owner;
        _repo = repo;
        _ttl = cacheTtl ?? TimeSpan.FromMinutes(10);
        cacheDir ??= DefaultCacheDir();
        _cacheFile = cacheDir.Length == 0 ? null : Path.Combine(cacheDir, $"releases-{owner}-{repo}.json");
    }

    public string ReleasesPageUrl => $"https://github.com/{_owner}/{_repo}/releases";

    /// <summary>%LOCALAPPDATA%\LiveNBT\cache (Windows) or ~/.cache/LiveNBT/cache; the
    /// LIVENBT_CACHE_DIR environment variable overrides it (tests, portable use).</summary>
    public static string DefaultCacheDir()
    {
        if (Environment.GetEnvironmentVariable("LIVENBT_CACHE_DIR") is { Length: > 0 } env) return env;
        string baseDir = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        return baseDir.Length == 0 ? "" : Path.Combine(baseDir, "LiveNBT", "cache");
    }

    public static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LiveNBT-Setup", "1.0"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return http;
    }

    public async Task<ReleaseFeed> GetAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        (List<ReleaseInfo>? cached, DateTimeOffset? cachedAt) = ReadCache();
        if (!forceRefresh && cached is not null && cachedAt is { } at && DateTimeOffset.UtcNow - at < _ttl)
            return new ReleaseFeed(cached, FeedSource.Cache, null, at, null);

        string? error;
        DateTimeOffset? reset = null;
        try
        {
            var all = new List<ReleaseInfo>();
            string? url = $"https://api.github.com/repos/{_owner}/{_repo}/releases?per_page=100";
            for (int page = 0; url is not null && page < 5; page++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                {
                    reset = RateLimitReset(resp);
                    throw new RateLimitedException(reset);
                }
                if (resp.StatusCode == HttpStatusCode.NotFound) throw new HttpRequestException($"{_owner}/{_repo} not found on GitHub");
                resp.EnsureSuccessStatusCode();
                all.AddRange(Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)));
                url = NextLink(resp);
            }
            await LoadManifestsAsync(all, ct).ConfigureAwait(false);
            Finish(all);
            WriteCache(all);
            return new ReleaseFeed(all, FeedSource.Live, null, DateTimeOffset.UtcNow, null);
        }
        catch (RateLimitedException e)
        {
            error = "GitHub's rate limit for this network is used up" +
                    (e.Reset is { } r ? $"; it resets at {r.ToLocalTime():HH:mm}." : ". Try again in an hour.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error = "GitHub did not answer in time (offline or a slow network).";
        }
        catch (HttpRequestException e)
        {
            error = "Could not reach GitHub (" + e.Message + ").";
        }
        catch (JsonException)
        {
            error = "GitHub returned something that is not a release list.";
        }
        if (cached is not null) return new ReleaseFeed(cached, FeedSource.StaleCache, error, cachedAt, reset);
        return new ReleaseFeed([], FeedSource.None, error, null, reset);
    }

    private sealed class RateLimitedException(DateTimeOffset? reset) : Exception("rate limited")
    {
        public DateTimeOffset? Reset { get; } = reset;
    }

    private static DateTimeOffset? RateLimitReset(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var v) && long.TryParse(v.FirstOrDefault(), out long epoch))
            return DateTimeOffset.FromUnixTimeSeconds(epoch);
        if (resp.Headers.RetryAfter?.Delta is { } d) return DateTimeOffset.UtcNow + d;
        return null;
    }

    private static string? NextLink(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Link", out var links)) return null;
        foreach (string part in string.Join(",", links).Split(','))
            if (part.Contains("rel=\"next\"", StringComparison.Ordinal))
            {
                int a = part.IndexOf('<'), b = part.IndexOf('>');
                if (a >= 0 && b > a) return part[(a + 1)..b];
            }
        return null;
    }

    /// <summary>Parses the API's release array (drafts are skipped).</summary>
    public static List<ReleaseInfo> Parse(string json)
    {
        var list = new List<ReleaseInfo>();
        if (JsonNode.Parse(json) is not JsonArray arr) throw new JsonException("not an array");
        foreach (JsonObject r in arr.OfType<JsonObject>())
        {
            if (r["draft"]?.GetValue<bool>() == true) continue;
            var assets = new List<ReleaseAsset>();
            if (r["assets"] is JsonArray aa)
                foreach (JsonObject a in aa.OfType<JsonObject>())
                {
                    string? digest = a["digest"] is JsonValue dv && dv.TryGetValue(out string? ds) ? ds : null;
                    string? sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
                    assets.Add(new ReleaseAsset(a["name"]?.GetValue<string>() ?? "", a["size"]?.GetValue<long>() ?? 0,
                        a["browser_download_url"]?.GetValue<string>() ?? "", sha));
                }
            DateTimeOffset? published = r["published_at"] is JsonValue pv && pv.TryGetValue(out string? ps) && DateTimeOffset.TryParse(ps, out var p) ? p : null;
            list.Add(new ReleaseInfo
            {
                Tag = r["tag_name"]?.GetValue<string>() ?? "",
                Name = r["name"]?.GetValue<string>() ?? "",
                Body = r["body"]?.GetValue<string>() ?? "",
                HtmlUrl = r["html_url"]?.GetValue<string>() ?? "",
                Prerelease = r["prerelease"]?.GetValue<bool>() ?? false,
                PublishedAt = published,
                Assets = assets,
            });
        }
        return list;
    }

    /// <summary>Maps Minecraft versions, sorts newest first and marks the latest stable release.</summary>
    public static void Finish(List<ReleaseInfo> releases)
    {
        foreach (ReleaseInfo r in releases) ReleaseMapping.Apply(r);
        releases.Sort((a, b) => (b.Version ?? default).CompareTo(a.Version ?? default) is var c && c != 0
            ? c : Nullable.Compare(b.PublishedAt, a.PublishedAt));
        foreach (ReleaseInfo r in releases) r.IsLatest = false;
        if (releases.FirstOrDefault(r => !r.Prerelease) is { } latest) latest.IsLatest = true;
    }

    private async Task LoadManifestsAsync(List<ReleaseInfo> releases, CancellationToken ct)
    {
        var tasks = releases.Select(async r =>
        {
            ReleaseAsset? m = r.Assets.FirstOrDefault(a => a.Name == ReleaseManifest.AssetName);
            if (m is null || m.Size > 64 * 1024) return;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                string json = await _http.GetStringAsync(m.DownloadUrl, cts.Token).ConfigureAwait(false);
                r.Manifest = ReleaseManifest.Parse(json);
            }
            catch { /* fall back to the notes and the table */ }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    // ---- cache ----

    private (List<ReleaseInfo>?, DateTimeOffset?) ReadCache()
    {
        try
        {
            if (_cacheFile is null || !File.Exists(_cacheFile)) return (null, null);
            JsonNode? root = JsonNode.Parse(File.ReadAllText(_cacheFile));
            DateTimeOffset at = DateTimeOffset.Parse(root!["fetchedAt"]!.GetValue<string>());
            List<ReleaseInfo> list = Parse(root["releases"]!.ToJsonString());
            if (root["manifests"] is JsonObject ms)
                foreach (ReleaseInfo r in list)
                    if (ms[r.Tag] is JsonNode mn) r.Manifest = ReleaseManifest.Parse(mn.ToJsonString());
            Finish(list);
            return (list, at);
        }
        catch { return (null, null); }
    }

    private void WriteCache(List<ReleaseInfo> releases)
    {
        if (_cacheFile is null) return;
        try
        {
            var arr = new JsonArray();
            var manifests = new JsonObject();
            foreach (ReleaseInfo r in releases)
            {
                arr.Add(new JsonObject
                {
                    ["tag_name"] = r.Tag, ["name"] = r.Name, ["body"] = r.Body, ["html_url"] = r.HtmlUrl,
                    ["prerelease"] = r.Prerelease, ["draft"] = false,
                    ["published_at"] = r.PublishedAt?.ToString("o"),
                    ["assets"] = new JsonArray(r.Assets.Select(a => (JsonNode)new JsonObject
                    {
                        ["name"] = a.Name, ["size"] = a.Size, ["browser_download_url"] = a.DownloadUrl,
                        ["digest"] = a.Sha256 is null ? null : "sha256:" + a.Sha256,
                    }).ToArray()),
                });
                if (r.Manifest is { } m) manifests[r.Tag] = JsonNode.Parse(m.ToJson());
            }
            var root = new JsonObject { ["fetchedAt"] = DateTimeOffset.UtcNow.ToString("o"), ["releases"] = arr, ["manifests"] = manifests };
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            SafeFile.WriteAtomic(_cacheFile, System.Text.Encoding.UTF8.GetBytes(root.ToJsonString()));
        }
        catch { /* a cache is optional */ }
    }
}

public sealed record DownloadResult(bool Ok, string? Path, string Message, string? Sha256);

public static class ReleaseDownloader
{
    /// <summary>
    /// Downloads an asset to <paramref name="destination"/> through a temp file, then checks the size
    /// and (when the API published one) the SHA-256 digest. A mismatch deletes the download.
    /// </summary>
    public static async Task<DownloadResult> DownloadAsync(ReleaseAsset asset, string destination, HttpClient? http = null,
                                                           IProgress<double>? progress = null, CancellationToken ct = default)
    {
        http ??= GitHubReleases.CreateHttpClient();
        string tmp = destination + ".download";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
            using var req = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
            req.Headers.Accept.Clear();
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? asset.Size;
            using var sha = SHA256.Create();
            long read = 0;
            await using (Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (FileStream dst = File.Create(tmp))
            {
                byte[] buf = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    read += n;
                    if (total > 0) progress?.Report((double)read / total);
                }
                sha.TransformFinalBlock([], 0, 0);
            }
            string hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            if (asset.Size > 0 && read != asset.Size)
            {
                File.Delete(tmp);
                return new DownloadResult(false, null, $"download was {read} bytes, expected {asset.Size}", hash);
            }
            if (asset.Sha256 is { } want && !want.Equals(hash, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(tmp);
                return new DownloadResult(false, null, "SHA-256 does not match the release's published digest; the download was discarded", hash);
            }
            File.Move(tmp, destination, overwrite: true);
            return new DownloadResult(true, destination,
                asset.Sha256 is null ? $"downloaded {read} bytes (size checked; the release publishes no digest)"
                                     : $"downloaded {read} bytes, size and SHA-256 verified", hash);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* leave it */ }
            return new DownloadResult(false, null, "download failed: " + e.Message, null);
        }
    }
}
