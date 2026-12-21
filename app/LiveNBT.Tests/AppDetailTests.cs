using System.Net.Sockets;
using LiveNBT.App.Services;
using LiveNBT.App.ViewModels;
using LiveNBT.App.Views;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

/// <summary>Round 2 unit tests: plain errors (B2), watch rows (C33, C34), tree rows, the inline
/// editor rules (A24, C6), one window per player (A26) and single instance (C15).</summary>
public class AppDetailTests
{
    // ---------- B2: codes to plain messages with an action ----------

    [Theory]
    [InlineData("bad_token", null, ErrorAction.FixToken, "access key")]
    [InlineData("player_offline", "player not online: Steve", ErrorAction.RefreshRoots, "Steve is not in the game")]
    [InlineData("no_such_path", "no such path: Score", ErrorAction.RefreshTree, "not there any more")]
    [InlineData("too_large", "x", ErrorAction.None, "too big to watch")]
    [InlineData("internal", "boom", ErrorAction.CopyDiagnostics, "Copy the details")]
    [InlineData("unsupported", "unknown op: info", ErrorAction.None, "does not support")]
    [InlineData("bad_value", "value out of range", ErrorAction.None, "Value out of range.")]
    public void B2_codes_map_to_plain_messages(string code, string? raw, ErrorAction action, string contains)
    {
        FriendlyError fe = FriendlyErrors.FromReply(code, raw);
        Assert.Equal(action, fe.Action);
        Assert.Contains(contains, fe.Message);
        Assert.DoesNotContain("_", fe.Message.Split(' ')[0]);   // never shows a raw code first
    }

    [Theory]
    [InlineData("bad token", "bad_token")]
    [InlineData("player not online: Alex", "player_offline")]
    [InlineData("no such root: player:Bob", "no_such_root")]
    [InlineData("no such path: abilities.x", "no_such_path")]
    [InlineData("add/delete are not supported on world roots", "read_only")]
    [InlineData("unknown op: info", "unsupported")]
    [InlineData("something new", null)]
    public void B2_an_older_agent_without_codes_is_mapped_from_its_text(string text, string? code) =>
        Assert.Equal(code, FriendlyErrors.CodeFromText(text));

    [Fact]
    public void B2_connect_failures_are_explained()
    {
        Assert.Equal(ConnectFailure.Refused, FriendlyErrors.Classify(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal(ConnectFailure.NotFound, FriendlyErrors.Classify(new Exception("x", new SocketException((int)SocketError.HostNotFound))));
        FriendlyError auth = FriendlyErrors.FromException(new ConnectException(ConnectFailure.Auth, "bad token"));
        Assert.Equal(ErrorAction.FixToken, auth.Action);
        Assert.Equal("Fix token", auth.ActionText);
    }

    [Theory]
    [InlineData(NbtType.Float, "1,5", "Use a dot for decimals, for example 1.5")]
    [InlineData(NbtType.Byte, "300", "-128 to 127")]
    [InlineData(NbtType.Int, "abc", "whole number")]
    public void C7_C8_parse_hints_say_what_a_valid_value_looks_like(NbtType type, string input, string contains) =>
        Assert.Contains(contains, FriendlyErrors.ParseHint(type, input, "bad"));

    // ---------- watches (C33, C34) ----------

    [Fact]
    public void C33_watch_rows_show_age_and_compact_big_values()
    {
        var w = new WatchItemViewModel("player:Steve", "Inventory");
        Assert.Equal("waiting for the first value", w.StateText);
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        var list = new NbtNode(NbtType.List) { Items = Enumerable.Range(0, 20).Select(i => new NbtNode(NbtType.Int) { Scalar = i.ToString() }).ToList() };
        w.ApplyUpdate(list, now);
        Assert.Equal("20 entries", w.ValueText);
        Assert.NotNull(w.FullText);
        w.Tick(now.AddSeconds(12));
        Assert.Equal("updated 12 s ago", w.StateText);
        w.MarkPaused();
        Assert.Equal("paused, not connected", w.StateText);
        Assert.False(w.IsLive);
        w.ApplyUpdate(null, now);
        Assert.Equal(WatchState.Gone, w.State);
    }

    [Fact]
    public void C34_the_root_and_huge_compounds_cannot_be_watched()
    {
        var big = new NbtNode(NbtType.Compound) { Children = [] };
        for (int i = 0; i < 1200; i++) big.Children.Add(new($"k{i}", new NbtNode(NbtType.Int) { Scalar = "1" }));
        var rootNode = new NbtNode(NbtType.Compound) { Children = [new("big", big), new("Health", new NbtNode(NbtType.Float) { Scalar = "20" })] };
        var root = new NodeViewModel("player:Steve", "", rootNode, null);
        root.IsExpanded = true;
        Assert.False(root.CanWatch);
        Assert.Contains("whole root", root.WatchBlockedReason);
        NodeViewModel bigRow = root.Children!.First(c => c.Name == "big");
        Assert.False(bigRow.CanWatch);
        Assert.Contains("Too big", bigRow.WatchBlockedReason);
        Assert.True(root.Children!.First(c => c.Name == "Health").CanWatch);
        Assert.Equal(1001, NodeViewModel.CountNodes(big, 1001));   // stops counting at the cap
    }

    [Fact]
    public void Long_strings_and_newlines_render_on_one_line()
    {
        var text = new NbtNode(NbtType.String) { Scalar = "line one\nline two" + new string('x', 400) };
        var row = new NodeViewModel("player:Steve", "Note", text, null, "Note");
        Assert.DoesNotContain("\n", row.DisplayText);
        Assert.True(row.DisplayText.Length <= 210);
        Assert.EndsWith("…", row.DisplayText);
    }

    // ---------- A24 / C6: inline editor ----------

    private static (NodeViewModel Parent, NodeViewModel A, NodeViewModel List, NodeViewModel B) Rows()
    {
        var node = new NbtNode(NbtType.Compound)
        {
            Children =
            [
                new("A", new NbtNode(NbtType.Int) { Scalar = "1" }),
                new("L", new NbtNode(NbtType.List) { Items = [] }),
                new("B", new NbtNode(NbtType.Float) { Scalar = "2.0" }),
            ],
        };
        var parent = new NodeViewModel("player:Steve", "", node, null);
        parent.IsExpanded = true;
        var kids = parent.Children!;
        return (parent, kids[0], kids[1], kids[2]);
    }

    [Fact]
    public void A24_focus_loss_commits_only_changed_valid_text()
    {
        var (_, a, _, _) = Rows();
        a.IsEditing = true;
        Assert.True(InlineEditPolicy.ShouldCommitOnBlur(a, "5"));
        Assert.False(InlineEditPolicy.ShouldCommitOnBlur(a, "1"));      // unchanged: just close
        Assert.False(InlineEditPolicy.ShouldCommitOnBlur(a, "five"));   // invalid: close, no error popup
        a.IsEditing = false;
        Assert.False(InlineEditPolicy.ShouldCommitOnBlur(a, "5"));      // Esc already closed it
    }

    [Fact]
    public void C6_tab_moves_to_the_next_editable_sibling()
    {
        var (_, a, _, b) = Rows();
        Assert.Same(b, InlineEditPolicy.NextEditable(a, backwards: false));   // skips the list
        Assert.Same(a, InlineEditPolicy.NextEditable(b, backwards: true));
        Assert.Null(InlineEditPolicy.NextEditable(b, backwards: false));
    }

    // ---------- A26: one inventory window per player ----------

    [Fact]
    public void A26_a_second_open_returns_the_existing_window()
    {
        var windows = new OneInstancePerKey<object>();
        object first = windows.GetOrCreate("inventory:Steve", () => new object(), out bool created1);
        object again = windows.GetOrCreate("inventory:Steve", () => new object(), out bool created2);
        Assert.True(created1);
        Assert.False(created2);
        Assert.Same(first, again);
        windows.GetOrCreate("inventory:Alex", () => new object(), out _);
        Assert.Equal(2, windows.Count);
        windows.Forget("inventory:Steve", first);
        windows.GetOrCreate("inventory:Steve", () => new object(), out bool created3);
        Assert.True(created3);
    }

    // ---------- C15: single instance ----------

    [Fact]
    public void C15_a_second_launch_signals_the_first_and_does_not_start()
    {
        string name = "LiveNBT.Test." + Guid.NewGuid().ToString("N");
        using var signalled = new ManualResetEventSlim();
        Assert.True(SingleInstance.TryAcquire(name, signalled.Set, out SingleInstance? owner));
        try
        {
            bool second = RunOnOtherThread(() => SingleInstance.TryAcquire(name, () => { }, out _));
            Assert.False(second);
            Assert.True(signalled.Wait(TimeSpan.FromSeconds(3)), "the first instance was not asked to come forward");
        }
        finally { owner!.Dispose(); }
        Assert.True(RunOnOtherThread(() =>
        {
            bool ok = SingleInstance.TryAcquire(name, () => { }, out SingleInstance? again);
            again?.Dispose();
            return ok;
        }));
    }

    private static bool RunOnOtherThread(Func<bool> f)
    {
        bool result = false;
        var t = new Thread(() => result = f());
        t.Start();
        t.Join();
        return result;
    }
}
