using LiveNBT.App.ViewModels;
using LiveNBT.App.Views;
using LiveNBT.Setup;
using Xunit;

namespace LiveNBT.Tests.Setup;

/// <summary>The Install and updates page reads the connected agent's version and game version
/// (protocol 0.7 "info"), with feature detection for older agents.</summary>
public class SetupPageAgentInfoTests
{
    private static ReleaseFeed Feed()
    {
        List<ReleaseInfo> list = GitHubReleases.Parse(Fixtures.Read("github-releases.json"));
        GitHubReleases.Finish(list);
        return new ReleaseFeed(list, FeedSource.Live, null, DateTimeOffset.Now, null);
    }

    [Fact]
    public void Info_reply_fields_are_read_and_missing_ones_are_null()
    {
        Assert.Equal(("0.7.0", "26.4.1", "client"), SetupPage.ParseInfo("""{"world":"New World","agent":"0.7.0","minecraft":"26.4.1","side":"client","players":1}"""));
        Assert.Equal((null, null, null), SetupPage.ParseInfo(null));
        Assert.Equal((null, null, null), SetupPage.ParseInfo("[1,2]"));
        Assert.Equal(("0.7.0", null, null), SetupPage.ParseInfo("""{"agent":"0.7.0","minecraft":26}"""));
    }

    [Fact]
    public void An_agent_without_info_is_shown_as_connected_but_too_old()
    {
        var vm = new SetupPageViewModel();
        vm.ApplyAgentInfo(null, null, null);
        Assert.True(vm.HasConnected);
        Assert.Contains("older than v0.7.0", vm.ConnectedText);
        vm.ClearAgentInfo();
        Assert.False(vm.HasConnected);
        Assert.False(vm.HasConnectedHint);
    }

    [Fact]
    public void An_older_agent_points_at_the_newer_release()
    {
        var vm = new SetupPageViewModel();
        vm.Apply(Feed());                                   // latest in the fixture: v0.5.0 for 26.3
        vm.ApplyAgentInfo("0.4.1", "26.2", "client");
        Assert.Contains("Minecraft 26.2", vm.ConnectedText);
        Assert.Contains("v0.4.1", vm.ConnectedText);
        Assert.Contains("newer agent", vm.ConnectedHint);
        Assert.Contains("v0.5.0", vm.ConnectedHint);
    }

    [Fact]
    public void An_agent_on_the_wrong_minecraft_says_so()
    {
        var vm = new SetupPageViewModel();
        vm.Apply(Feed());
        vm.ApplyAgentInfo("v0.5.0", "26.4.1", "server");
        Assert.Contains("server runs", vm.ConnectedText);
        Assert.Contains("built for Minecraft 26.3", vm.ConnectedHint);
    }

    [Fact]
    public void The_latest_agent_on_its_own_minecraft_is_up_to_date()
    {
        var vm = new SetupPageViewModel();
        vm.Apply(Feed());
        vm.ApplyAgentInfo("0.5.0", "26.3", "client");
        Assert.Equal("The agent is up to date.", vm.ConnectedHint);
    }
}
