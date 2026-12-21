using Xunit;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using LiveNBT.Setup;

namespace LiveNBT.Tests.Setup;

public class ReleaseMappingTests
{
    private static List<ReleaseInfo> RealReleases()
    {
        List<ReleaseInfo> list = GitHubReleases.Parse(Fixtures.Read("github-releases.json"));
        GitHubReleases.Finish(list);
        return list;
    }

    [Fact]
    public void Real_release_history_maps_to_the_right_minecraft_versions()
    {
        var map = RealReleases().ToDictionary(r => r.Tag);
        Assert.Equal(("26.3", MinecraftSource.ReleaseNotes), (map["v0.5.0"].Minecraft, map["v0.5.0"].MinecraftSource));
        Assert.Equal(("26.2", MinecraftSource.BuiltInTable), (map["v0.4.1"].Minecraft, map["v0.4.1"].MinecraftSource));
        Assert.Equal(("26.2", MinecraftSource.BuiltInTable), (map["v0.4.0"].Minecraft, map["v0.4.0"].MinecraftSource));
        Assert.Equal("26.2", map["v0.3.0"].Minecraft);
        Assert.Equal("26.2", map["v0.2.0"].Minecraft);
        Assert.Equal("26.1.2", map["v0.1.0"].Minecraft);
        Assert.Equal(ReleaseKind.FabricMod, map["v0.1.0"].Kind);
        Assert.Equal(ReleaseKind.Agent, map["v0.3.0"].Kind);
        // text and table agree for every historical release that names its version
        foreach (ReleaseInfo r in map.Values.Where(r => r.MinecraftSource == MinecraftSource.ReleaseNotes))
            Assert.Equal(ReleaseMapping.BuiltIn[r.Tag].Minecraft, r.Minecraft);
    }

    [Fact]
    public void Newest_first_latest_marked_and_assets_with_digests()
    {
        var list = RealReleases();
        Assert.Equal("v0.5.0", list[0].Tag);
        Assert.True(list[0].IsLatest);
        Assert.Single(list, r => r.IsLatest);
        ReleaseAsset agent = list[0].AgentAsset!;
        Assert.Equal("livenbt-agent.jar", agent.Name);
        Assert.Equal(9344058, agent.Size);
        Assert.Equal("b8e4c83a68dd00e8e85c3451022d520267d43a28b4155251ba49e0ec3cac2732", agent.Sha256);
        Assert.Null(list.Single(r => r.Tag == "v0.2.0").AgentAsset);    // only inside the exes
    }

    [Fact]
    public void Support_is_exact_version_match()
    {
        var map = RealReleases().ToDictionary(r => r.Tag);
        Assert.Equal(SupportStatus.Supported, ReleaseMapping.Evaluate(map["v0.5.0"], "26.3").Status);
        Assert.Equal(SupportStatus.NotSupported, ReleaseMapping.Evaluate(map["v0.5.0"], "26.4.1").Status);
        Assert.Equal(SupportStatus.NotInstallable, ReleaseMapping.Evaluate(map["v0.1.0"], "26.1.2").Status);
        Assert.Equal(SupportStatus.NotInstallable, ReleaseMapping.Evaluate(map["v0.2.0"], "26.2").Status);
        Assert.Equal(SupportStatus.Unknown, ReleaseMapping.Evaluate(map["v0.3.0"], null).Status);
        Assert.Equal("v0.4.1", ReleaseMapping.BestFor(map.Values, "26.2")!.Tag);
        Assert.Null(ReleaseMapping.BestFor(map.Values, "26.4.1"));
    }

    [Fact]
    public void Manifest_wins_over_notes_and_table()
    {
        var r = new ReleaseInfo { Tag = "v0.5.0", Name = "Minecraft 26.3 support", Body = "",
            Assets = [new ReleaseAsset("agent-x.jar", 10, "u", null)] };
        r.Manifest = ReleaseManifest.Parse("{\"version\":\"0.5.0\",\"minecraft\":\"26.9\",\"agentAsset\":\"agent-x.jar\",\"setupAssets\":[\"LiveNBT-Setup.exe\"]}");
        ReleaseMapping.Apply(r);
        Assert.Equal(("26.9", MinecraftSource.Manifest), (r.Minecraft, r.MinecraftSource));
        Assert.Equal("agent-x.jar", r.AgentAsset!.Name);
    }

    [Theory]
    [InlineData("LiveNBT v0.9.0: Minecraft 27.1 support", "", "27.1")]
    [InlineData("v0.9.0", "Works with vanilla 26.5.2 servers.", "26.5.2")]
    [InlineData("v0.9.0", "Targets Minecraft Java Edition 26.6.", "26.6")]
    [InlineData("v0.9.0", "Bug fixes only.", null)]
    public void Text_parsing(string title, string body, string? expected) => Assert.Equal(expected, ReleaseMapping.FromText(title, body));

    [Fact]
    public void Manifest_round_trip()
    {
        var m = new ReleaseManifest("0.7.0", "26.4.1", "livenbt-agent.jar", "LiveNBT.App.exe", ["LiveNBT-Setup.exe", "LiveNBT-Setup-linux"], "agent");
        ReleaseManifest back = ReleaseManifest.Parse(m.ToJson())!;
        Assert.Equal(m.Minecraft, back.Minecraft);
        Assert.Equal(m.SetupAssets, back.SetupAssets);
    }
}

public class GitHubReleasesTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Live_then_cache_within_ttl()
    {
        using var t = new TempDir();
        var h = new FakeHandler(_ => Json(Fixtures.Read("github-releases.json")));
        var gh = new GitHubReleases(new HttpClient(h), cacheDir: t.Path);
        ReleaseFeed a = await gh.GetAsync();
        Assert.Equal(FeedSource.Live, a.Source);
        Assert.Equal(6, a.Releases.Count);
        Assert.Equal("v0.5.0", a.Latest!.Tag);
        ReleaseFeed b = await gh.GetAsync();
        Assert.Equal(FeedSource.Cache, b.Source);
        Assert.Equal(1, h.Calls);
        Assert.Equal("26.3", b.Latest!.Minecraft);
    }

    [Fact]
    public async Task Rate_limit_falls_back_to_stale_cache_with_reset_time()
    {
        using var t = new TempDir();
        await new GitHubReleases(new HttpClient(new FakeHandler(_ => Json(Fixtures.Read("github-releases.json")))), cacheDir: t.Path).GetAsync();
        var limited = new FakeHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") };
            r.Headers.Add("X-RateLimit-Remaining", "0");
            r.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString());
            return r;
        });
        ReleaseFeed f = await new GitHubReleases(new HttpClient(limited), cacheDir: t.Path, cacheTtl: TimeSpan.Zero).GetAsync();
        Assert.Equal(FeedSource.StaleCache, f.Source);
        Assert.Contains("rate limit", f.Error);
        Assert.NotNull(f.RateLimitResetsAt);
        Assert.Equal(6, f.Releases.Count);
    }

    [Fact]
    public async Task Offline_without_cache_is_an_empty_feed_with_a_message()
    {
        using var t = new TempDir();
        var offline = new FakeHandler(_ => throw new HttpRequestException("No such host is known."));
        ReleaseFeed f = await new GitHubReleases(new HttpClient(offline), cacheDir: t.Path).GetAsync();
        Assert.Equal(FeedSource.None, f.Source);
        Assert.False(f.Ok);
        Assert.Contains("Could not reach GitHub", f.Error);
    }

    [Fact]
    public async Task Release_manifest_asset_is_fetched_and_used()
    {
        using var t = new TempDir();
        const string api = """
        [{ "tag_name": "v0.7.0", "name": "LiveNBT v0.7.0", "draft": false, "prerelease": false, "published_at": "2027-01-10T00:00:00Z",
           "html_url": "https://github.com/Nitro70/LiveNBTEditor/releases/tag/v0.7.0", "body": "Usability rework.",
           "assets": [ { "name": "livenbt-release.json", "size": 120, "browser_download_url": "https://example.test/m.json" },
                       { "name": "livenbt-agent.jar", "size": 5, "browser_download_url": "https://example.test/a.jar", "digest": "sha256:00" } ] },
         { "tag_name": "v0.6.9-draft", "draft": true, "assets": [] }]
        """;
        var h = new FakeHandler(req => req.RequestUri!.Host == "example.test"
            ? Json("{\"version\":\"0.7.0\",\"minecraft\":\"26.4.1\",\"agentAsset\":\"livenbt-agent.jar\"}")
            : Json(api));
        ReleaseFeed f = await new GitHubReleases(new HttpClient(h), cacheDir: t.Path).GetAsync();
        ReleaseInfo r = Assert.Single(f.Releases);
        Assert.Equal(("26.4.1", MinecraftSource.Manifest), (r.Minecraft, r.MinecraftSource));

        // the cache keeps the manifest, so an offline restart still knows the version
        ReleaseFeed cached = await new GitHubReleases(new HttpClient(new FakeHandler(_ => throw new HttpRequestException("offline"))), cacheDir: t.Path, cacheTtl: TimeSpan.Zero).GetAsync();
        Assert.Equal("26.4.1", cached.Releases[0].Minecraft);
    }

    [Fact]
    public async Task Download_verifies_size_and_sha256()
    {
        using var t = new TempDir();
        byte[] payload = Encoding.UTF8.GetBytes("pretend this is a jar");
        string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var h = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        var http = new HttpClient(h);

        DownloadResult ok = await ReleaseDownloader.DownloadAsync(new ReleaseAsset("a.jar", payload.Length, "https://x.test/a.jar", sha), Path.Combine(t.Path, "a.jar"), http);
        Assert.True(ok.Ok, ok.Message);
        Assert.Contains("SHA-256 verified", ok.Message);

        DownloadResult bad = await ReleaseDownloader.DownloadAsync(new ReleaseAsset("b.jar", payload.Length, "https://x.test/b.jar", new string('0', 64)), Path.Combine(t.Path, "b.jar"), http);
        Assert.False(bad.Ok);
        Assert.False(File.Exists(Path.Combine(t.Path, "b.jar")));

        DownloadResult shortFile = await ReleaseDownloader.DownloadAsync(new ReleaseAsset("c.jar", payload.Length + 1, "https://x.test/c.jar", null), Path.Combine(t.Path, "c.jar"), http);
        Assert.False(shortFile.Ok);
    }
}
