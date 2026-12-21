namespace LiveNBT.App.GameData;

public sealed record BorderPreset(string Name, double Size, string Description)
{
    public override string ToString() => Name;
}

/// <summary>World border sizes people actually use, and the vanilla limits.</summary>
public static class WorldBorderCatalog
{
    /// <summary>Vanilla default and maximum diameter (WorldBorder.MAX_SIZE).</summary>
    public const double DefaultSize = 59_999_968;
    public const double MaxCenter = 29_999_984;

    public static IReadOnlyList<BorderPreset> Presets { get; } =
    [
        new("100", 100, "A tiny arena, 100 blocks across."),
        new("500", 500, "A small build area."),
        new("1,000", 1000, "A compact survival world."),
        new("5,000", 5000, "A medium survival world."),
        new("10,000", 10000, "A big server world."),
        new("No border", DefaultSize, "The vanilla default: practically no border (60 million blocks)."),
    ];

    public static string Describe(double size) =>
        size >= DefaultSize - 1 ? "No border (vanilla default)"
        : $"{NumberInput.Grouped(size)} blocks across, {NumberInput.Grouped(size / 2)} from the centre to each edge";
}
