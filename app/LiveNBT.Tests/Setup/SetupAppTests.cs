using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.App.Views;
using Xunit;

namespace LiveNBT.Tests.Setup;

[Collection(InstallHooksCollection.Name)]
public class SetupAppTests
{
    [Fact]
    public void Setup_page_and_install_hook_are_registered_by_the_module_initializer()
    {
        ShellPageInfo page = Assert.Single(ShellPages.All, p => p.Key == "setup");
        Assert.Equal("Install and updates", page.Title);
        Assert.Equal(ShellGroup.App, page.Group);
        Assert.NotNull(InstallHooks.InstallAgentsPermanently);
    }

    [Fact]
    public void Release_notes_become_plain_text()
    {
        string md = "## LiveNBT v0.5.0: Minecraft 26.3 support\n\n- **Updated** for `26.3`.\n- See [the README](https://x/y).\n\n---\n";
        string text = SetupPageViewModel.CleanMarkdown(md);
        Assert.Equal("LiveNBT v0.5.0: Minecraft 26.3 support\n\n\u2022 Updated for 26.3.\n\u2022 See the README.", text.Replace("\r\n", "\n"));
    }

    [Fact]
    public void App_version_parses()
    {
        Assert.NotNull(UpdateService.CurrentVersion);
        Assert.StartsWith("v", UpdateService.CurrentVersionText);
    }
}
