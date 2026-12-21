using LiveNBT.App.GameData;
using LiveNBT.Protocol;
using Xunit;

namespace LiveNBT.Tests;

public class PlayerWorldCatalogTests
{
    [Theory]
    [InlineData(0, "Survival")]
    [InlineData(1, "Creative")]
    [InlineData(2, "Adventure")]
    [InlineData(3, "Spectator")]
    public void GameModeById(int id, string name) => Assert.Equal(name, GameModeCatalog.ById(id)!.Name);

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(null)]
    public void UnknownGameModeIsNull(int? id) => Assert.Null(GameModeCatalog.ById(id));

    [Theory]
    [InlineData("creative", 1)]
    [InlineData("Creative Mode", 1)]
    [InlineData(" SURVIVAL ", 0)]
    [InlineData("2", 2)]
    [InlineData("a", 2)]
    [InlineData("sp", 3)]
    [InlineData("spectator", 3)]
    public void GameModeFind(string text, int id) => Assert.Equal(id, GameModeCatalog.Find(text)!.Id);

    [Fact]
    public void GameModeFindRejectsNonsense()
    {
        Assert.Null(GameModeCatalog.Find("hardcore"));
        Assert.Null(GameModeCatalog.Find(""));
        Assert.Null(GameModeCatalog.Find(null));
    }

    [Fact]
    public void GameModeAbilitiesMirrorVanilla()
    {
        // GameType.updatePlayerAbilities: creative flies/builds instantly/invulnerable, spectator flies and cannot build
        Assert.True(GameModeCatalog.AbilitiesMatch(GameModeCatalog.Creative, true, true, true, true));
        Assert.True(GameModeCatalog.AbilitiesMatch(GameModeCatalog.Spectator, true, false, true, false));
        Assert.True(GameModeCatalog.AbilitiesMatch(GameModeCatalog.Adventure, false, false, false, false));
        Assert.True(GameModeCatalog.AbilitiesMatch(GameModeCatalog.Survival, false, false, false, true));
        Assert.False(GameModeCatalog.AbilitiesMatch(GameModeCatalog.Creative, false, false, false, true));
    }

    [Fact]
    public void GameModeIdsAreTheWireNumbers() =>
        Assert.Equal([0, 1, 2, 3], GameModeCatalog.All.Select(m => m.Id));

    [Fact]
    public void DifficultyKeysMatchTheAgent()
    {
        Assert.Equal(["peaceful", "easy", "normal", "hard"], DifficultyCatalog.All.Select(d => d.Key));
        Assert.Equal("Hard", DifficultyCatalog.Find("HARD")!.Name);
        Assert.Null(DifficultyCatalog.Find("hardcore"));
    }

    [Theory]
    [InlineData("minecraft:speed", "Speed")]
    [InlineData("night_vision", "Night Vision")]
    [InlineData("minecraft:unluck", "Bad Luck")]
    [InlineData("mymod:super_jump", "Super jump")]
    public void EffectNames(string id, string name) => Assert.Equal(name, EffectCatalog.Get(id).Name);

    [Fact]
    public void EffectFindByNameOrId()
    {
        Assert.Equal("minecraft:night_vision", EffectCatalog.Find("night vision")!.Id);
        Assert.Equal("minecraft:night_vision", EffectCatalog.Find("Night Vision")!.Id);
        Assert.Equal("minecraft:jump_boost", EffectCatalog.Find("minecraft:jump_boost")!.Id);
        Assert.Null(EffectCatalog.Find("flying"));
    }

    [Fact]
    public void EffectIdsAreUnique() =>
        Assert.Equal(EffectCatalog.All.Count, EffectCatalog.All.Select(e => e.Id).Distinct().Count());

    [Theory]
    [InlineData(0, "I")]
    [InlineData(1, "II")]
    [InlineData(4, "V")]
    [InlineData(9, "X")]
    [InlineData(10, "11")]
    public void EffectLevelsAreRoman(int amplifier, string text) => Assert.Equal(text, EffectCatalog.Level(amplifier));

    [Theory]
    [InlineData(-1, "Infinite")]
    [InlineData(2400, "2:00")]
    [InlineData(1190, "0:59")]
    [InlineData(20 * 3729, "1:02:09")]
    public void EffectDurations(int ticks, string text) => Assert.Equal(text, EffectCatalog.FormatDuration(ticks));

    [Fact]
    public void BorderDescribe()
    {
        Assert.StartsWith("No border", WorldBorderCatalog.Describe(WorldBorderCatalog.DefaultSize));
        Assert.Equal("1,000 blocks across, 500 from the centre to each edge", WorldBorderCatalog.Describe(1000));
    }

    [Theory]
    [InlineData("24,000", 24000)]
    [InlineData(" 1_000 ", 1000)]
    [InlineData("+5", 5)]
    [InlineData("-20", -20)]
    public void WholeNumbersAcceptSeparators(string text, long expected)
    {
        Assert.True(NumberInput.TryWhole(text, long.MinValue, long.MaxValue, out long v, out _));
        Assert.Equal(expected, v);
    }

    [Theory]
    [InlineData("", "Enter a number")]
    [InlineData("abc", "That is not a number")]
    [InlineData("1.5", "Use a whole number")]
    [InlineData("21", "Must be at most 20")]
    [InlineData("-1", "Must be at least 0")]
    public void WholeNumberErrorsAreFriendly(string text, string error)
    {
        Assert.False(NumberInput.TryWhole(text, 0, 20, out _, out string e));
        Assert.Equal(error, e);
    }

    [Fact]
    public void DecimalsUseADotAndFormatWithoutNoise()
    {
        Assert.True(NumberInput.TryDecimal("0.05", 0, 1, out double v, out _));
        Assert.Equal(0.05, v);
        Assert.False(NumberInput.TryDecimal("NaN", 0, 1, out _, out _));
        Assert.Equal("17", NumberInput.Format(17.0));
        Assert.Equal("120.538", NumberInput.Format(120.53771));
        Assert.Equal("59999968", NumberInput.Format(59999968));
        Assert.Equal("0.05", NbtValues.FormatFloat(0.05000000074505806));
    }

    [Fact]
    public void NbtValuesWalkPaths()
    {
        var root = NbtValues.Compound(
            ("abilities", NbtValues.Compound(("mayfly", NbtValues.Byte(true)))),
            ("Pos", NbtValues.List([NbtValues.Double(1.5), NbtValues.Double(64), NbtValues.Double(-3)])),
            ("Dimension", NbtValues.String("minecraft:overworld")));
        Assert.True(NbtValues.Bool(root, "abilities.mayfly"));
        Assert.Equal(64, NbtValues.Num(root, "Pos[1]"));
        Assert.Null(NbtValues.Num(root, "Pos[3]"));
        Assert.Null(NbtValues.At(root, "abilities.nope"));
        Assert.Equal("minecraft:overworld", NbtValues.Str(root, "Dimension"));
    }

    [Fact]
    public void NumberLikeKeepsTheGamesType()
    {
        Assert.Equal(NbtType.Short, NbtValues.NumberLike(NbtValues.Short(300), 250, NbtType.Int).Type);
        Assert.Equal("250", NbtValues.NumberLike(NbtValues.Short(300), 250, NbtType.Int).Scalar);
        Assert.Equal(NbtType.Float, NbtValues.NumberLike(null, 0.1, NbtType.Float).Type);
    }
}
