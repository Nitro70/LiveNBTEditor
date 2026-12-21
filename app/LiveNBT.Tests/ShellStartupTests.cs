using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using Xunit;

namespace LiveNBT.Tests;

public class ScreenshotArgsTests
{
    [Fact]
    public void NoFlagMeansNormalStartup() =>
        Assert.False(ScreenshotMode.TryParse(["--whatever"], out _, out _));

    [Fact]
    public void ParsesEverything()
    {
        Assert.True(ScreenshotMode.TryParse(
            ["--screenshot", "C:/shots", "--connect", "127.0.0.1:25614:tok", "--size", "900x440", "--placeholder-pages",
             "--pages", "editor, settings", "--no-extras"], out var o, out string? error));
        Assert.Null(error);
        Assert.Equal("C:/shots", o!.Directory);
        Assert.Equal("127.0.0.1", o.Host);
        Assert.Equal(25614, o.Port);
        Assert.Equal("tok", o.Token);
        Assert.Equal((900, 440), (o.Width, o.Height));
        Assert.True(o.PlaceholderPages);
        Assert.False(o.Extras);
        Assert.Equal(new[] { "editor", "settings" }, o.Pages);
    }

    [Fact]
    public void Ipv6HostKeepsItsColons()
    {
        Assert.True(ScreenshotMode.TryParse(["--screenshot", "d", "--connect", "[::1]:25599:t"], out var o, out _));
        Assert.Equal("::1", o!.Host);
        Assert.Equal(25599, o.Port);
    }

    [Theory]
    [InlineData("--connect", "nohostport")]
    [InlineData("--size", "big")]
    public void BadValuesReportAnError(string flag, string value)
    {
        Assert.True(ScreenshotMode.TryParse(["--screenshot", "d", flag, value], out _, out string? error));
        Assert.NotNull(error);
    }

    [Fact]
    public void MissingDirectoryIsAnError()
    {
        Assert.True(ScreenshotMode.TryParse(["--screenshot"], out _, out string? error));
        Assert.NotNull(error);
    }
}

public class ToastTimingTests
{
    [Fact]
    public void ErrorsStayLongerAndLongTextGetsMoreTime()
    {
        Assert.True(ToastHost.LifetimeFor("x", NotifyKind.Error) > ToastHost.LifetimeFor("x", NotifyKind.Warning));
        Assert.True(ToastHost.LifetimeFor("x", NotifyKind.Warning) > ToastHost.LifetimeFor("x", NotifyKind.Success));
        Assert.True(ToastHost.LifetimeFor(new string('a', 80), NotifyKind.Info) > ToastHost.LifetimeFor("a", NotifyKind.Info));
        // capped: a novel does not pin a toast for a minute
        Assert.True(ToastHost.LifetimeFor(new string('a', 10000), NotifyKind.Info) <= TimeSpan.FromSeconds(8));
    }
}
