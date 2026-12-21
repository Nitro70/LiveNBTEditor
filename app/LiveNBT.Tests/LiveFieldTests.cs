using LiveNBT.App.ViewModels;
using Xunit;

namespace LiveNBT.Tests;

public class LiveFieldTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Recorder
    {
        public readonly List<string> Sent = [];
        public string? FailWith;
        public Task<string?> Commit(string v) { Sent.Add(v); return Task.FromResult(FailWith); }
    }

    private static (LiveField F, Recorder R, List<string> Events) Make(long min = 0, long max = 100)
    {
        var r = new Recorder();
        var f = new LiveField("Food", FieldParse.Whole(min, max), r.Commit);
        var events = new List<string>();
        f.GameChanged += () => events.Add("game");
        f.Applied += () => events.Add("applied");
        f.Failed += () => events.Add("failed");
        return (f, r, events);
    }

    [Fact]
    public void FirstValueFillsTheBoxQuietly()
    {
        var (f, _, ev) = Make();
        f.UpdateFromServer("18", T0);
        Assert.Equal("18", f.Text);
        Assert.False(f.IsDirty);
        Assert.Empty(ev);
    }

    [Fact]
    public void GameChangesFlowInAndFlash()
    {
        var (f, _, ev) = Make();
        f.UpdateFromServer("18", T0);
        f.UpdateFromServer("17", T0);
        Assert.Equal("17", f.Text);
        Assert.Equal(["game"], ev);
    }

    [Fact]
    public void QuietFieldsFollowWithoutFlashing()
    {
        var (f, _, ev) = Make();
        f.QuietUpdates = true;
        f.UpdateFromServer("18", T0);
        f.UpdateFromServer("17", T0);
        Assert.Equal("17", f.Text);
        Assert.Empty(ev);
    }

    [Fact]
    public void NeverOverwritesAnUnsavedEdit()
    {
        var (f, _, _) = Make();
        f.UpdateFromServer("18", T0);
        f.Text = "5";
        Assert.True(f.IsDirty);
        f.UpdateFromServer("17", T0);
        Assert.Equal("5", f.Text);
        Assert.Equal("17", f.ServerText);
        Assert.Equal("Game changed this to 17", f.GameNowText);
    }

    [Fact]
    public void NeverOverwritesWhileFocusedButCatchesUpOnBlur()
    {
        var (f, _, _) = Make();
        f.UpdateFromServer("18", T0);
        f.IsFocused = true;
        f.UpdateFromServer("17", T0);
        Assert.Equal("18", f.Text);       // user clicked in, did not type: still left alone
        f.IsFocused = false;
        Assert.Equal("17", f.Text);       // leaving the box shows the game's value
        Assert.False(f.IsDirty);
    }

    [Fact]
    public void SameNumberInADifferentSpellingIsNotDirty()
    {
        var r = new Recorder();
        var f = new LiveField("Health", FieldParse.Decimal(0, 20), r.Commit);
        f.UpdateFromServer("17", T0);
        f.Text = "17.0";
        Assert.False(f.IsDirty);
    }

    [Fact]
    public async Task ApplySendsTheNormalizedValue()
    {
        var (f, r, ev) = Make();
        f.UpdateFromServer("18", T0);
        f.Text = " 1,0 ";
        Assert.True(await f.ApplyAsync());
        Assert.Equal(["10"], r.Sent);
        Assert.Equal("10", f.Text);
        Assert.Equal("10", f.ServerText);
        Assert.False(f.IsDirty);
        Assert.Equal(["applied"], ev);
    }

    [Fact]
    public async Task StalePollsDoNotUndoAWrite()
    {
        var (f, _, _) = Make();
        f.UpdateFromServer("18", T0);
        DateTime pollStartedBeforeWrite = DateTime.UtcNow.AddSeconds(-1);
        f.Text = "10";
        await f.ApplyAsync();
        f.UpdateFromServer("18", pollStartedBeforeWrite);   // reply of a poll that began before the edit
        Assert.Equal("10", f.Text);
        f.UpdateFromServer("12", DateTime.UtcNow.AddSeconds(1));
        Assert.Equal("12", f.Text);
    }

    [Fact]
    public async Task InvalidInputNeverReachesTheGame()
    {
        var (f, r, ev) = Make(0, 20);
        f.UpdateFromServer("18", T0);
        f.Text = "25";
        Assert.Equal("Must be at most 20", f.Error);   // shown while typing
        Assert.False(await f.ApplyAsync());
        Assert.Empty(r.Sent);
        Assert.Equal(["failed"], ev);
        Assert.Equal("25", f.Text);
    }

    [Fact]
    public async Task ServerErrorsShowInlineAndKeepTheEdit()
    {
        var (f, r, ev) = Make();
        f.UpdateFromServer("18", T0);
        r.FailWith = "Steve is not online.";
        f.Text = "3";
        Assert.False(await f.ApplyAsync());
        Assert.Equal("Steve is not online.", f.Error);
        Assert.Equal("3", f.Text);
        Assert.True(f.IsDirty);
        Assert.Equal(["failed"], ev);
    }

    [Fact]
    public async Task ApplyingAnUntouchedBoxSendsNothing()
    {
        var (f, r, _) = Make();
        f.UpdateFromServer("18", T0);
        Assert.True(await f.ApplyAsync());
        Assert.Empty(r.Sent);
    }

    [Fact]
    public void RevertBringsBackTheGameValue()
    {
        var (f, _, _) = Make(0, 20);
        f.UpdateFromServer("18", T0);
        f.Text = "99";
        f.Revert();
        Assert.Equal("18", f.Text);
        Assert.Null(f.Error);
        Assert.False(f.IsDirty);
    }

    [Fact]
    public void SliderWritesCountAsEdits()
    {
        var (f, _, _) = Make();
        f.UpdateFromServer("18", T0);
        f.SliderDecimals = 0;
        f.NumberValue = 12.4;
        Assert.Equal("12", f.Text);
        Assert.True(f.IsDirty);
        Assert.Equal(12, f.NumberValue);
    }

    [Fact]
    public void MissingValueClearsAnUntouchedBox()
    {
        var (f, _, _) = Make();
        f.UpdateFromServer("18", T0);
        f.UpdateFromServer(null, T0);
        Assert.False(f.HasValue);
        Assert.Equal("", f.Text);
    }

    [Fact]
    public async Task ToggleRevertsWhenTheGameRefuses()
    {
        string? fail = "nope";
        var t = new LiveToggle("Fly", "", _ => Task.FromResult<string?>(fail));
        int failed = 0, game = 0;
        t.Failed += () => failed++;
        t.GameChanged += () => game++;
        t.UpdateFromServer(false, T0);
        await t.SetAsync(true);
        Assert.False(t.Value);
        Assert.Equal("nope", t.Error);
        Assert.Equal(1, failed);

        fail = null;
        await t.SetAsync(true);
        Assert.True(t.Value);
        Assert.Null(t.Error);
        t.UpdateFromServer(false, DateTime.UtcNow.AddSeconds(-5));   // stale
        Assert.True(t.Value);
        t.UpdateFromServer(false, DateTime.UtcNow.AddSeconds(5));
        Assert.False(t.Value);
        Assert.Equal(1, game);
    }

    [Fact]
    public async Task ChoiceAppliesAndReverts()
    {
        string? fail = null;
        var c = new LiveChoice<string>(["a", "b"], _ => Task.FromResult(fail));
        c.UpdateFromServer("a", T0);
        await c.SelectAsync("b");
        Assert.Equal("b", c.Selected);
        fail = "no";
        await c.SelectAsync("a");
        Assert.Equal("b", c.Selected);
        Assert.Equal("no", c.Error);
    }
}
