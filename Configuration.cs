using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace LunaSort;

/// <summary>What a retainer held the last time LunaSort had it open (for the overview tab).</summary>
[Serializable]
public class RetainerOverview
{
    /// <summary>Quantity per item id (NQ + HQ) on this retainer, from the last scan or run (used by the Buy tab).</summary>
    public Dictionary<uint, int> ItemCounts { get; set; } = new();

    public string Name { get; set; } = "";
    public int TotalSlots { get; set; }
    public int UsedSlots { get; set; }
    /// <summary>Slots used per sorter category; items LunaSort doesn't sort are under "(not sorted)".</summary>
    public Dictionary<string, int> SlotsByCategory { get; set; } = new();
    public DateTime Updated { get; set; }
}

[Serializable]
public class CharacterConfig
{
    /// <summary>Last-seen contents per retainer id, written during runs.</summary>
    public Dictionary<ulong, RetainerOverview> Overview { get; set; } = new();

    /// <summary>Retainer names seen for this character, by retainer id (for the settings window).</summary>
    public Dictionary<ulong, string> KnownRetainers { get; set; } = new();

    /// <summary>Ordered retainer ids per menu group. Used when a category has no list of its own.</summary>
    public Dictionary<string, List<ulong>> GroupRetainers { get; set; } = new();

    /// <summary>Ordered retainer ids per category. Wins over the group list.</summary>
    public Dictionary<string, List<ulong>> CategoryRetainers { get; set; } = new();

    /// <summary>Gil, listings and expiry per retainer id, as last seen at the summoning bell.</summary>
    public Dictionary<ulong, RetainerMarketInfo> Market { get; set; } = new();

    /// <summary>Sales spotted between bell visits, newest first.</summary>
    public List<RetainerSale> Sales { get; set; } = new();

    /// <summary>Slots each category needs once fully stacked, over all retainers (from the last scan or run).</summary>
    public Dictionary<string, int> CategoryNeed { get; set; } = new();
    public DateTime? CategoryNeedUpdated { get; set; }

    /// <summary>Items LunaSort never moves, for this character (item ids; NQ and HQ alike).</summary>
    public HashSet<uint> ExcludedItems { get; set; } = new();

    /// <summary>The configured list for a category, or an empty list (= goes to the last retainer).</summary>
    public List<ulong> EffectiveList(Categories.Category category)
    {
        if (CategoryRetainers.TryGetValue(category.Name, out var c) && c.Count > 0) return c;
        if (GroupRetainers.TryGetValue(category.Group, out var g) && g.Count > 0) return g;
        return [];
    }
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Settings migrations already applied (2 = route hop amounts lowered to 10,000).</summary>
    public int SettingsRevision { get; set; } = 0;

    /// <summary>Settings per character, keyed by content id.</summary>
    public Dictionary<ulong, CharacterConfig> Characters { get; set; } = new();

    /// <summary>Bag slots that always stay free. A run refuses to start with fewer free.</summary>
    public int KeepFreeBagSlots { get; set; } = 5;

    /// <summary>Tries per item move before it is skipped.</summary>
    public int MoveRetries { get; set; } = 3;

    /// <summary>How long to wait for the game to show a move, per try.</summary>
    public int MoveTimeoutMs { get; set; } = 5000;

    /// <summary>Skipped items in one run before the whole run stops.</summary>
    public int MaxSkipsPerRun { get; set; } = 5;

    /// <summary>Base delay between actions; a random ±25% is added.</summary>
    public int BaseDelayMs { get; set; } = 400;

    /// <summary>Combine partial stacks past the stack limit (600 + 600 -> 999 + 201). Every such move is checked.</summary>
    public bool CombineStacksFully { get; set; } = true;

    /// <summary>Also sort gear (weapons and tools, armour, accessories). Gear with materia or a glamour is never moved.</summary>
    public bool SortGear { get; set; } = false;

    /// <summary>Also sort non-stacking items that aren't gear (furniture, minions, outfits, airship parts...).</summary>
    public bool SortSingles { get; set; } = false;

    /// <summary>Market price watches, shared by all characters on this PC.</summary>
    public List<PriceWatch> Watches { get; set; } = new();

    /// <summary>Minutes between market checks (minimum 2).</summary>
    public int MarketIntervalMinutes { get; set; } = 5;

    /// <summary>After an alert: minutes before the same watch may alert again (only if the price changed).</summary>
    public int MarketCooldownMinutes { get; set; } = 5;

    /// <summary>Chat sound effect 1-16 for market alerts; 0 = no sound.</summary>
    public int MarketSound { get; set; } = 6;

    /// <summary>The shopping list last pasted in the Buy tab.</summary>
    public string LastShopList { get; set; } = "";

    /// <summary>Shopping route: a world is only added when it saves at least this much gil.</summary>
    public long HopCostWorld { get; set; } = 10_000;
    /// <summary>Same, for a world in the other data center(s) of your region.</summary>
    public long HopCostDataCenter { get; set; } = 10_000;
    /// <summary>Skip an item when the live price is this many percent over what the plan counted on.</summary>
    public int PriceDriftPercent { get; set; } = 20;
    /// <summary>Bag slots to leave free while buying.</summary>
    public int BuyKeepFreeSlots { get; set; } = 0;

    /// <summary>Timeout for a window step (opening a retainer, menus).</summary>
    public int WindowTimeoutMs { get; set; } = 10000;

    public CharacterConfig For(ulong contentId)
    {
        if (!Characters.TryGetValue(contentId, out var c))
        {
            c = new CharacterConfig();
            Characters[contentId] = c;
        }
        return c;
    }
}
