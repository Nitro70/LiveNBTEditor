namespace LiveNBT.App.Inventory;

/// <summary>
/// Vanilla max stack sizes by item id (1, 16 or 64), for the Max button, the count hint and tile
/// tooltips. An item's own <c>minecraft:max_stack_size</c> component wins over this table.
/// </summary>
public static class ItemStacks
{
    private static readonly string[] UnstackableSuffixes =
    [
        "_sword", "_pickaxe", "_axe", "_shovel", "_hoe", "_spear",
        "_helmet", "_chestplate", "_leggings", "_boots", "_horse_armor", "_shulker_box", "_bed",
        "_boat", "_chest_boat", "_raft", "_chest_raft", "_minecart", "music_disc_", "_bundle", "_harness",
        "_stew", "_soup", "_pattern",
    ];

    private static readonly HashSet<string> Unstackable = new(StringComparer.Ordinal)
    {
        "bow", "crossbow", "trident", "shield", "elytra", "totem_of_undying", "fishing_rod", "flint_and_steel",
        "shears", "carrot_on_a_stick", "warped_fungus_on_a_stick", "spyglass", "brush", "mace", "bundle",
        "potion", "splash_potion", "lingering_potion", "enchanted_book", "writable_book", "written_book",
        "knowledge_book", "debug_stick", "water_bucket", "lava_bucket", "milk_bucket", "powder_snow_bucket",
        "axolotl_bucket", "cod_bucket", "salmon_bucket", "pufferfish_bucket", "tropical_fish_bucket", "tadpole_bucket",
        "saddle", "minecart", "cake", "turtle_helmet", "wolf_armor", "goat_horn", "shulker_box",
        "suspicious_stew", "mushroom_stew", "rabbit_stew", "beetroot_soup", "command_block_minecart", "tnt_minecart",
        "chest_minecart", "furnace_minecart", "hopper_minecart",
    };

    private static readonly HashSet<string> SixteenStack = new(StringComparer.Ordinal)
    {
        "ender_pearl", "snowball", "egg", "blue_egg", "brown_egg", "bucket", "honey_bottle", "armor_stand",
    };

    /// <summary>1, 16 or 64 for a vanilla id like "minecraft:diamond_sword"; 64 when unknown.</summary>
    public static int MaxStack(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return 64;
        string id = itemId.Trim();
        int colon = id.IndexOf(':');
        if (colon >= 0) id = id[(colon + 1)..];
        id = id.ToLowerInvariant();
        if (Unstackable.Contains(id)) return 1;
        if (SixteenStack.Contains(id)) return 16;
        if (id.EndsWith("_sign", StringComparison.Ordinal) || id.EndsWith("_banner", StringComparison.Ordinal)) return 16;
        foreach (string s in UnstackableSuffixes)
            if (s.StartsWith('_') ? id.EndsWith(s, StringComparison.Ordinal) : id.StartsWith(s, StringComparison.Ordinal)) return 1;
        return 64;
    }

    /// <summary>"Sharpness V": enchantment name with a roman level (plain numbers above X).</summary>
    public static string EnchantLabel(string id, int level) => $"{InventoryNaming.Prettify(id)} {Roman(level)}";

    public static string Roman(int n) => n switch
    {
        1 => "I", 2 => "II", 3 => "III", 4 => "IV", 5 => "V", 6 => "VI", 7 => "VII", 8 => "VIII", 9 => "IX", 10 => "X",
        _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
