using System.IO;
using LiveNBT.App.Services;
using LiveNBT.App.Shell;
using Xunit;

namespace LiveNBT.Tests;

public class FuzzyMatcherTests
{
    [Fact]
    public void EmptyQueryMatchesWithZeroScore()
    {
        FuzzyResult? r = FuzzyMatcher.Match("   ", "Anything");
        Assert.NotNull(r);
        Assert.Equal(0, r!.Score);
        Assert.Empty(r.Indices);
    }

    [Theory]
    [InlineData("xyz", "World settings")]
    [InlineData("sw", "World")]          // order matters: s then w
    [InlineData("toolongquery", "short")]
    public void NonSubsequencesDoNotMatch(string query, string text) =>
        Assert.Null(FuzzyMatcher.Match(query, text));

    [Fact]
    public void IsCaseInsensitiveAndReportsMatchedPositions()
    {
        FuzzyResult? r = FuzzyMatcher.Match("WS", "World settings");
        Assert.NotNull(r);
        Assert.Equal([0, 6], r!.Indices);   // the W of World and the s of settings
    }

    [Fact]
    public void PrefersWordStartsOverMidWordLetters()
    {
        // "ws" hits the word starts of "World settings" but only scattered letters of "Show watches"
        int world = FuzzyMatcher.Match("ws", "World settings")!.Score;
        int watches = FuzzyMatcher.Match("ws", "Hide the watches panel")!.Score;
        Assert.True(world > watches, $"{world} should beat {watches}");
    }

    [Fact]
    public void PrefersConsecutiveRuns()
    {
        int run = FuzzyMatcher.Match("set", "Settings")!.Score;
        int scattered = FuzzyMatcher.Match("set", "Show the editor tree")!.Score;
        Assert.True(run > scattered);
    }

    [Fact]
    public void ShorterTextWinsATie()
    {
        int shortText = FuzzyMatcher.Match("help", "Help")!.Score;
        int longText = FuzzyMatcher.Match("help", "Help in a separate window")!.Score;
        Assert.True(shortText > longText);
    }

    [Fact]
    public void ConsecutiveMatchPicksTheContiguousRunNotTheFirstLetters()
    {
        // greedy left-to-right would take "u" of "Undo" then "n" ... the best alignment is the word "undo"
        FuzzyResult? r = FuzzyMatcher.Match("undo", "Turn undo off");
        Assert.NotNull(r);
        Assert.Equal([5, 6, 7, 8], r!.Indices);
    }

    [Fact]
    public void MultipleTermsMustAllMatch()
    {
        Assert.NotNull(FuzzyMatcher.Match("open steve", "Open Steve in the editor"));
        Assert.Null(FuzzyMatcher.Match("open alex", "Open Steve in the editor"));
    }

    [Fact]
    public void CamelCaseHumpsCountAsWordStarts()
    {
        int camel = FuzzyMatcher.Match("fl", "foodLevel")!.Score;
        int plain = FuzzyMatcher.Match("fl", "fooolevel")!.Score;
        Assert.True(camel > plain);
    }

    private sealed record Item(string Title, string[] Keywords);

    [Fact]
    public void RankOrdersByScoreAndUsesKeywords()
    {
        var items = new[]
        {
            new Item("Help", ["shortcuts", "keys"]),
            new Item("World settings", ["time", "weather", "difficulty"]),
            new Item("Settings", ["preferences"]),
        };
        var ranked = FuzzyMatcher.Rank("set", items, i => i.Title, i => i.Keywords);
        Assert.Equal("Settings", ranked[0].Item.Title);          // contiguous at the start beats a later word
        Assert.Contains(ranked, r => r.Item.Title == "World settings");
        Assert.DoesNotContain(ranked, r => r.Item.Title == "Help");

        var byKeyword = FuzzyMatcher.Rank("weather", items, i => i.Title, i => i.Keywords);
        Assert.Single(byKeyword);
        Assert.Equal("World settings", byKeyword[0].Item.Title);
        Assert.Empty(byKeyword[0].Highlight);                    // keyword hits are not highlighted in the title
    }

    [Fact]
    public void RankWithEmptyQueryKeepsInputOrder()
    {
        var items = new[] { new Item("b", []), new Item("a", []), new Item("c", []) };
        var ranked = FuzzyMatcher.Rank("", items, i => i.Title, i => i.Keywords);
        Assert.Equal(["b", "a", "c"], ranked.Select(r => r.Item.Title));
    }
}

public class CommandHistoryTests
{
    [Fact]
    public void PushMovesToFrontDedupesAndCaps()
    {
        var list = CommandHistory.Push(["a", "b", "c"], "b", cap: 3);
        Assert.Equal(["b", "a", "c"], list);
        list = CommandHistory.Push(list, "d", cap: 3);
        Assert.Equal(["d", "b", "a"], list);
        Assert.Equal(["x"], CommandHistory.Push(null, "x"));
    }

    [Fact]
    public void SplitPutsRecentFirstAndSkipsUnknownIds()
    {
        static ShellCommand C(string id) => new(id, id, "", "Actions", null, null, null, () => true, () => { });
        var all = new[] { C("one"), C("two"), C("three") };
        var (recent, others) = CommandHistory.Split(all, ["three", "gone", "one"]);
        Assert.Equal(["three", "one"], recent.Select(c => c.Id));
        Assert.Equal(["two"], others.Select(c => c.Id));
    }
}

public class ShellTextTests
{
    [Theory]
    [InlineData("player:Steve", "Steve", "Player")]
    [InlineData("world:minecraft:overworld", "Overworld", "World")]
    [InlineData("world:minecraft:the_nether", "The Nether", "World")]
    [InlineData("world:mymod:deep_dark_lab", "Deep Dark Lab (mymod)", "World")]
    [InlineData("inventory:Alex", "Alex's inventory", "Inventory")]
    [InlineData("other", "other", "")]
    public void RootLabels(string root, string label, string kind)
    {
        Assert.Equal(label, RootNames.Label(root));
        Assert.Equal(kind, RootNames.Kind(root));
    }

    [Fact]
    public void RootGlyphsFollowKind()
    {
        Assert.Equal(RootNames.PersonGlyph, RootNames.Glyph("player:Steve"));
        Assert.Equal(RootNames.WorldGlyph, RootNames.Glyph("world:minecraft:the_end"));
        Assert.Equal(RootNames.OtherGlyph, RootNames.Glyph(null));
    }

    [Theory]
    [InlineData(0.5, "just now")]
    [InlineData(5, "5 s ago")]
    [InlineData(200, "3 min ago")]
    [InlineData(7300, "2 h ago")]
    public void AgoIsShort(double seconds, string expected) =>
        Assert.Equal(expected, Humanize.Ago(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void PlayersPluralises()
    {
        Assert.Equal("no players online", Humanize.Players(0));
        Assert.Equal("1 player online", Humanize.Players(1));
        Assert.Equal("3 players online", Humanize.Players(3));
    }
}

public class LocalGameConfigTests
{
    private static string TempFile(string? content)
    {
        string dir = Path.Combine(Path.GetTempPath(), "livenbt-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "livenbt.json");
        if (content is not null) File.WriteAllText(file, content);
        return file;
    }

    [Fact]
    public void ReadsPortAndToken()
    {
        string file = TempFile("{\"port\": 25601, \"token\": \"abc123\"}");
        Assert.True(LocalGameConfig.TryRead(file, out int port, out string token, out _));
        Assert.Equal(25601, port);
        Assert.Equal("abc123", token);
    }

    [Fact]
    public void DefaultsThePortWhenMissing()
    {
        string file = TempFile("{\"token\": \"t\"}");
        Assert.True(LocalGameConfig.TryRead(file, out int port, out _, out _));
        Assert.Equal(25599, port);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"port\": 1}")]
    [InlineData("{not json")]
    [InlineData("{\"token\": 5}")]
    public void ReportsInsteadOfThrowing(string? content)
    {
        string file = TempFile(content);
        Assert.False(LocalGameConfig.TryRead(file, out _, out _, out string message));
        Assert.False(string.IsNullOrWhiteSpace(message));
    }
}

public class ShellSettingsTests
{
    [Fact]
    public void ShellSettingsRoundTripAndOldFilesGetDefaults()
    {
        string dir = Path.Combine(Path.GetTempPath(), "livenbt-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            // a pre-shell settings file: the new keys must come back as their defaults
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"AutoConnect\": true, \"TreeFontSize\": 14}");
            AppSettings old = new SettingsStore(dir).Load();
            Assert.True(old.AutoConnect);
            Assert.Null(old.ReduceMotion);
            Assert.True(old.ConfirmDelete);
            Assert.Equal("last", old.StartPage);
            Assert.True(old.CheckForUpdatesOnStart);
            Assert.True(old.WatchesVisible);
            Assert.Empty(old.RecentCommands);

            old.ReduceMotion = true;
            old.ConfirmDelete = false;
            old.StartPage = "settings";
            old.LastPage = "inventory";
            old.SidebarCollapsed = true;
            old.CheckForUpdatesOnStart = false;
            old.RecentCommands = ["undo", "page:help"];
            Assert.True(double.IsNaN(old.WindowLeft));                // never placed: must still save and load
            new SettingsStore(dir).Save(old);
            AppSettings loaded = new SettingsStore(dir).Load();
            Assert.True(double.IsNaN(loaded.WindowLeft));
            Assert.True(loaded.ReduceMotion);
            Assert.False(loaded.ConfirmDelete);
            Assert.Equal("settings", loaded.StartPage);
            Assert.Equal("inventory", loaded.LastPage);
            Assert.True(loaded.SidebarCollapsed);
            Assert.False(loaded.CheckForUpdatesOnStart);
            Assert.Equal(["undo", "page:help"], loaded.RecentCommands);
            Assert.Equal(14, loaded.TreeFontSize);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
