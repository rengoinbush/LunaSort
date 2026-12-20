using System.Collections.Generic;
using System.Linq;

namespace LunaSort;

/// <summary>
/// Sorter categories, built on the game's own ItemUICategory (decision: option A).
/// Any UI category not listed here falls into "Other".
/// </summary>
public static class Categories
{
    public const string Other = "Other";

    /// <summary>Crystal (59) is never sorted.</summary>
    public const uint CrystalUiCategory = 59;

    public const string GearGroup = "Gear";

    public const string HousingGroup = "Housing";

    /// <param name="SinglesOnly">Only non-stacking items use this category (shown when that setting is on).</param>
    public sealed record Category(string Group, string Name, uint[] UiCategories, bool SinglesOnly = false)
    {
        public bool IsGear => Group == GearGroup;
    }

    public static readonly Category[] All =
    [
        new("Crafting materials", "Ore & stone", [48]),
        new("Crafting materials", "Metal", [49]),
        new("Crafting materials", "Lumber", [50]),
        new("Crafting materials", "Cloth", [51]),
        new("Crafting materials", "Leather", [52]),
        new("Crafting materials", "Bone", [53]),
        new("Crafting materials", "Reagents", [54]),
        new("Crafting materials", "Parts", [56]),
        new("Crafting materials", "Dyes", [55]),
        new("Food & fishing", "Cooking ingredients", [45]),
        new("Food & fishing", "Fish & seafood", [47]),
        new("Food & fishing", "Fishing tackle", [33]),
        new("Consumables", "Meals", [46]),
        new("Consumables", "Medicine", [44]),
        new("Materia & catalysts", "Materia", [58, 83]),
        new("Materia & catalysts", "Catalysts", [60]),
        new("Housing & hobbies", "Gardening", [82]),
        new("Housing & hobbies", "Collectibles", [86, 94, 95]),
        new("Housing & hobbies", "Minions", [81], SinglesOnly: true),
        new("Housing & hobbies", "Outfits", [112], SinglesOnly: true),
        new("Miscellaneous", "Seasonal", [85]),
        new("Miscellaneous", "Miscellany", [61]),
        new("Miscellaneous", "Airship & sub parts", [90, 91, 92, 93, 101, 102, 103, 104], SinglesOnly: true),
        new("Miscellaneous", Other, [63, 100]),
        // Housing items never stack; only sorted when "Sort non-stacking items" is on.
        new(HousingGroup, "Indoor furnishings", [57, 75, 77, 78, 79, 80], SinglesOnly: true),
        new(HousingGroup, "Outdoor furnishings", [76], SinglesOnly: true),
        new(HousingGroup, "House parts", [64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74], SinglesOnly: true),
        // Gear (only sorted when "Sort gear" is on). Chosen by the item's equip slot, not its UI category.
        new(GearGroup, "Weapons & tools", []),
        new(GearGroup, "Head", []),
        new(GearGroup, "Body", []),
        new(GearGroup, "Hands", []),
        new(GearGroup, "Legs", []),
        new(GearGroup, "Feet", []),
        new(GearGroup, "Accessories", []),
    ];

    public static readonly string[] Groups = All.Select(c => c.Group).Distinct().ToArray();

    private static readonly Dictionary<uint, Category> ByUi =
        All.SelectMany(c => c.UiCategories.Select(u => (u, c))).ToDictionary(x => x.u, x => x.c);

    private static readonly Category OtherCategory = All.First(c => c.Name == Other);

    public static Category Gear(string name) => All.First(c => c.IsGear && c.Name == name);

    public static Category ForUiCategory(uint uiCategory) =>
        ByUi.TryGetValue(uiCategory, out var c) ? c : OtherCategory;
}
