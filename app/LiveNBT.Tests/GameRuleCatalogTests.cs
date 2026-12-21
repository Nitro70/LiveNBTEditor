using System.IO;
using System.Text.Json;
using LiveNBT.App.GameData;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

public class GameRuleCatalogTests
{
    /// <summary>The real rule ids of a fresh 26.4.1 server, from the mock agent's snapshot.</summary>
    internal static List<(string Id, NbtType Type)> SnapshotRules()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tools", "mock-server", "world_snapshot.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tools", "mock-server", "world_snapshot.json")));
        var rules = NbtNodeJson.Parse(doc.RootElement.GetProperty("minecraft:overworld")).Child("gamerules")!;
        return rules.Children!.Select(kv => (kv.Key, kv.Value.Type)).ToList();
    }

    [Fact]
    public void BuiltInCoversEveryRuleOfTheRealServer()
    {
        var live = SnapshotRules();
        Assert.Equal(58, live.Count);
        var missing = live.Where(l => GameRuleCatalog.Find(l.Id) is null).Select(l => l.Id).ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void BuiltInTypesAndDefaultsMatchAFreshWorld()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "tools", "mock-server", "world_snapshot.json"))) dir = dir.Parent;
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tools", "mock-server", "world_snapshot.json")));
        var rules = NbtNodeJson.Parse(doc.RootElement.GetProperty("minecraft:overworld")).Child("gamerules")!;
        foreach (var (id, node) in rules.Children!)
        {
            var info = GameRuleCatalog.Find(id)!;
            Assert.Equal(node.Type == NbtType.Byte ? GameRuleKind.Bool : GameRuleKind.Int, info.Kind);
            string expected = node.Type == NbtType.Byte ? (node.Scalar == "1" ? "true" : "false") : node.Scalar!;
            Assert.True(expected == info.Default, $"{id}: snapshot {expected}, catalog {info.Default}");
        }
    }

    [Fact]
    public void EveryBuiltInRuleHasAFriendlyNameCategoryAndDescription()
    {
        Assert.All(GameRuleCatalog.BuiltIn, r =>
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Name));
            Assert.False(string.IsNullOrWhiteSpace(r.Description));
            Assert.Contains(r.Category, GameRuleCatalog.Categories);
            Assert.DoesNotContain('_', r.Name);
        });
        Assert.Equal(GameRuleCatalog.BuiltIn.Count, GameRuleCatalog.BuiltIn.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void MergeWithoutRegistryUsesBuiltInNames()
    {
        var merged = GameRuleCatalog.Merge(null, SnapshotRules());
        Assert.Equal(58, merged.Count);
        var keep = merged.Single(r => r.Id == "keep_inventory");
        Assert.Equal("Keep inventory on death", keep.Name);
        Assert.Equal(GameRuleCatalog.Player, keep.Category);
        Assert.Equal("false", keep.Default);
        // grouped in display order
        var cats = merged.Select(r => GameRuleCatalog.Categories.ToList().IndexOf(r.Category)).ToList();
        Assert.Equal(cats.OrderBy(c => c), cats);
    }

    [Fact]
    public void MergeLetsTheRegistryOverrideAndFallsBackPerField()
    {
        var registry = GameRuleCatalog.ParseRegistry("""
            {"items": [], "gamerules": [
              {"id": "minecraft:keep_inventory", "type": "bool", "category": "PLAYER", "name": "Keep stuff", "description": "", "default": false},
              {"id": "minecraft:random_tick_speed", "type": "int", "category": "", "name": "", "description": "Ticks!", "default": 3, "min": 0, "max": 4096},
              {"id": "minecraft:new_rule", "type": "int", "category": "minecraft:mobs", "name": "", "default": "7"}
            ]}
            """);
        Assert.Equal(3, registry.Count);
        var live = new List<(string, NbtType)> { ("keep_inventory", NbtType.Byte), ("random_tick_speed", NbtType.Int), ("new_rule", NbtType.Int), ("other_new", NbtType.Byte) };
        var merged = GameRuleCatalog.Merge(registry, live).ToDictionary(r => r.Id);

        Assert.Equal("Keep stuff", merged["keep_inventory"].Name);                          // registry name wins
        Assert.Equal("Players keep their items and experience when they die.", merged["keep_inventory"].Description); // empty falls back
        Assert.Equal(GameRuleCatalog.Updates, merged["random_tick_speed"].Category);         // empty category falls back
        Assert.Equal("Ticks!", merged["random_tick_speed"].Description);
        Assert.Equal(4096, merged["random_tick_speed"].Max);
        Assert.Equal(GameRuleCatalog.Mobs, merged["new_rule"].Category);
        Assert.Equal("New rule", merged["new_rule"].Name);
        Assert.Equal("7", merged["new_rule"].Default);
        Assert.Equal("Other new", merged["other_new"].Name);                                 // unknown to both: from the id
        Assert.Equal(GameRuleCatalog.Misc, merged["other_new"].Category);
        Assert.Equal("", merged["other_new"].Default);
    }

    [Fact]
    public void LiveTypeWinsOverCatalogType()
    {
        var merged = GameRuleCatalog.Merge(null, [("keep_inventory", NbtType.Int)]);
        Assert.Equal(GameRuleKind.Int, merged[0].Kind);
        Assert.Equal("", merged[0].Default);   // a bool default makes no sense for an int rule
    }

    [Fact]
    public void ParseRegistryToleratesOldAgentsAndJunk()
    {
        Assert.Empty(GameRuleCatalog.ParseRegistry("""{"items": ["minecraft:stone"], "enchantments": []}"""));
        Assert.Empty(GameRuleCatalog.ParseRegistry("not json"));
        Assert.Empty(GameRuleCatalog.ParseRegistry(null));
        Assert.Empty(GameRuleCatalog.ParseRegistry("""{"gamerules": "nope"}"""));
        var one = GameRuleCatalog.ParseRegistry("""{"gamerules": [{"id": "pvp", "type": "bool", "default": "1"}, {"name": "no id"}]}""");
        Assert.Single(one);
        Assert.Equal("true", one[0].Default);
    }

    [Fact]
    public void WithoutLiveRulesTheRegistryOrBuiltInListIsShown()
    {
        Assert.Equal(GameRuleCatalog.BuiltIn.Count, GameRuleCatalog.Merge(null, null).Count);
        var reg = GameRuleCatalog.ParseRegistry("""{"gamerules": [{"id": "pvp", "type": "bool"}]}""");
        Assert.Single(GameRuleCatalog.Merge(reg, []));
    }

    [Theory]
    [InlineData("PLAYER", GameRuleCatalog.Player)]
    [InlineData("minecraft:updates", GameRuleCatalog.Updates)]
    [InlineData("World Updates", GameRuleCatalog.Updates)]
    [InlineData("gamerule.category.spawning", GameRuleCatalog.Spawning)]
    [InlineData("weird", GameRuleCatalog.Misc)]
    [InlineData(null, GameRuleCatalog.Misc)]
    public void CategoryNames(string? raw, string expected) => Assert.Equal(expected, GameRuleCatalog.CategoryName(raw));

    [Fact]
    public void ChangedAndSearch()
    {
        var keep = GameRuleCatalog.Find("minecraft:keep_inventory")!;
        Assert.True(GameRuleCatalog.IsChanged(keep, "true"));
        Assert.False(GameRuleCatalog.IsChanged(keep, "false"));
        Assert.False(GameRuleCatalog.IsChanged(keep with { Default = "" }, "true"));   // unknown default is never "changed"
        Assert.True(GameRuleCatalog.Matches(keep, "keep inv"));
        Assert.True(GameRuleCatalog.Matches(keep, "keep_inventory"));
        Assert.True(GameRuleCatalog.Matches(keep, "DEATH"));
        Assert.False(GameRuleCatalog.Matches(keep, "keep weather"));
        Assert.True(GameRuleCatalog.Matches(keep, "  "));
    }
}
