using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace LunaSort;

/// <summary>An item identity for stacking: same item id and same quality.</summary>
public readonly record struct ItemKey(uint ItemId, bool Hq);

public readonly record struct SlotRef(InventoryType Container, ushort Slot);

public sealed record StackInfo(SlotRef Where, ItemKey Key, int Quantity);

/// <summary>Stackable = stack size above 1; Gear = equippable; Single = any other non-stacking item.</summary>
public enum ItemKind { None, Stackable, Gear, Single }

public sealed record ItemMeta(uint ItemId, string Name, int StackSize, Categories.Category Category, ItemKind Kind)
{
    /// <summary>Unique items: you can carry only one at a time.</summary>
    public bool IsUnique { get; init; }

    /// <summary>Whether LunaSort handles this kind of item with the current settings.</summary>
    public bool Sortable => Kind == ItemKind.Stackable
                            || (Kind == ItemKind.Gear && Plugin.Config.SortGear)
                            || (Kind == ItemKind.Single && Plugin.Config.SortSingles);
}

public static unsafe class Inventory
{
    public static readonly InventoryType[] RetainerPages =
    [
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    public static readonly InventoryType[] PlayerBags =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
    ];

    private static readonly Dictionary<uint, ItemMeta> MetaCache = new();

    public static ItemMeta Meta(uint itemId)
    {
        if (MetaCache.TryGetValue(itemId, out var m)) return m;
        var row = Plugin.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        if (row == null)
        {
            m = new ItemMeta(itemId, $"Item {itemId}", 1, Categories.ForUiCategory(0), ItemKind.None);
        }
        else
        {
            var r = row.Value;
            var ui = r.ItemUICategory.RowId;
            var stack = (int)r.StackSize;
            var gear = GearCategory(r);
            if (stack > 1)
                m = new ItemMeta(itemId, r.Name.ExtractText(), stack, Categories.ForUiCategory(ui),
                    ui != Categories.CrystalUiCategory ? ItemKind.Stackable : ItemKind.None);
            else if (gear != null)
                m = new ItemMeta(itemId, r.Name.ExtractText(), stack, gear, ItemKind.Gear);
            else if (r.EquipSlotCategory.RowId == 0 && ui != 0)
                m = new ItemMeta(itemId, r.Name.ExtractText(), stack, Categories.ForUiCategory(ui), ItemKind.Single);
            else // soul crystals and other equippables without a gear category
                m = new ItemMeta(itemId, r.Name.ExtractText(), stack, Categories.ForUiCategory(ui), ItemKind.None);
        }
        if (row != null) m = m with { IsUnique = row.Value.IsUnique };
        MetaCache[itemId] = m;
        return m;
    }

    /// <summary>Gear category from the item's equip slot; null for non-gear and soul crystals.</summary>
    private static Categories.Category? GearCategory(Item r)
    {
        if (r.EquipSlotCategory.RowId == 0) return null;
        var e = r.EquipSlotCategory.ValueNullable;
        if (e == null) return null;
        var c = e.Value;
        if (c.SoulCrystal > 0) return null;
        if (c.MainHand > 0 || c.OffHand > 0) return Categories.Gear("Weapons & tools");
        if (c.Body > 0) return Categories.Gear("Body");
        if (c.Head > 0) return Categories.Gear("Head");
        if (c.Gloves > 0) return Categories.Gear("Hands");
        if (c.Legs > 0) return Categories.Gear("Legs");
        if (c.Feet > 0) return Categories.Gear("Feet");
        if (c.Ears > 0 || c.Neck > 0 || c.Wrists > 0 || c.FingerL > 0 || c.FingerR > 0 || c.Waist > 0)
            return Categories.Gear("Accessories");
        return null;
    }

    public static InventoryItem* Slot(SlotRef s)
    {
        var c = InventoryManager.Instance()->GetInventoryContainer(s.Container);
        if (c == null || !c->IsLoaded || s.Slot >= c->Size) return null;
        return c->GetInventorySlot(s.Slot);
    }

    /// <summary>The key and quantity in a slot, or null when empty.</summary>
    public static (ItemKey Key, int Qty)? Read(SlotRef s)
    {
        var i = Slot(s);
        if (i == null || i->ItemId == 0 || i->Quantity <= 0) return null;
        var hq = (i->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
        return (new ItemKey(i->ItemId, hq), i->Quantity);
    }

    /// <summary>The current character's exclude list, set at the start of each run.</summary>
    public static HashSet<uint> Excluded { get; set; } = new();

    /// <summary>Whether an item in a slot is of a kind the sorter handles, before any lists are applied.</summary>
    private static bool IsSortableKind(InventoryItem* i) =>
        i != null && i->ItemId != 0
        && (i->Flags & InventoryItem.ItemFlags.Collectable) == 0
        && Meta(i->ItemId).Sortable;

    /// <summary>Why a sortable-kind item is left alone, or null when it may be moved.</summary>
    public static string? LeftAloneReason(InventoryItem* i)
    {
        if (Meta(i->ItemId).Kind == ItemKind.Gear)
        {
            if (i->GetMateriaCount() > 0) return "gear with materia";
            if (i->GlamourId != 0) return "gear with a glamour";
        }
        return LeftAloneReason(i->ItemId);
    }

    /// <summary>Why an item id is left alone (lists only), or null.</summary>
    public static string? LeftAloneReason(uint itemId)
    {
        if (Excluded.Contains(itemId)) return "on your exclude list";
        if (AutoRetainerIpc.IsItemProtected(itemId)) return "protected in AutoRetainer";
        return null;
    }

    /// <summary>Whether an item in a slot may be touched by the sorter at all.</summary>
    public static bool IsSortable(SlotRef s)
    {
        var i = Slot(s);
        return IsSortableKind(i) && LeftAloneReason(i) == null;
    }

    public static bool ContainersLoaded(InventoryType[] types)
    {
        foreach (var t in types)
        {
            var c = InventoryManager.Instance()->GetInventoryContainer(t);
            if (c == null || !c->IsLoaded) return false;
        }
        return true;
    }

    public static List<SlotRef> AllSlots(InventoryType[] types)
    {
        var list = new List<SlotRef>();
        foreach (var t in types)
        {
            var c = InventoryManager.Instance()->GetInventoryContainer(t);
            if (c == null || !c->IsLoaded) continue;
            for (ushort i = 0; i < c->Size; i++) list.Add(new SlotRef(t, i));
        }
        return list;
    }

    public static int TotalSlots(InventoryType[] types)
    {
        var n = 0;
        foreach (var t in types)
        {
            var c = InventoryManager.Instance()->GetInventoryContainer(t);
            if (c != null && c->IsLoaded) n += c->Size;
        }
        return n;
    }

    public static int FreeSlots(InventoryType[] types)
    {
        var n = 0;
        foreach (var s in AllSlots(types)) if (Read(s) == null) n++;
        return n;
    }

    public static bool Contains(InventoryType[] types, uint itemId)
    {
        foreach (var s in AllSlots(types))
            if (Read(s) is { } r && r.Key.ItemId == itemId) return true;
        return false;
    }

    public static SlotRef? FirstEmpty(InventoryType[] types)
    {
        foreach (var s in AllSlots(types)) if (Read(s) == null) return s;
        return null;
    }

    /// <summary>Items the sorter would handle but leaves alone because of a list, with the reason.</summary>
    public static List<(StackInfo Stack, string Reason)> LeftAloneStacks(InventoryType[] types)
    {
        var list = new List<(StackInfo, string)>();
        foreach (var s in AllSlots(types))
        {
            var i = Slot(s);
            if (!IsSortableKind(i)) continue;
            var reason = LeftAloneReason(i);
            var r = Read(s);
            if (reason != null && r != null) list.Add((new StackInfo(s, r.Value.Key, r.Value.Qty), reason));
        }
        return list;
    }

    /// <summary>Sortable stacks in the given containers.</summary>
    public static List<StackInfo> SortableStacks(InventoryType[] types)
    {
        var list = new List<StackInfo>();
        foreach (var s in AllSlots(types))
        {
            var r = Read(s);
            if (r != null && IsSortable(s)) list.Add(new StackInfo(s, r.Value.Key, r.Value.Qty));
        }
        return list;
    }

    /// <summary>
    /// The only call LunaSort uses to change an inventory. LunaSort only ever targets an empty slot
    /// or a stack of the same item that has room for the whole source stack. There is no discard,
    /// sell or hand-in call anywhere in this plugin.
    /// </summary>
    public static void Move(SlotRef from, SlotRef to) =>
        InventoryManager.Instance()->MoveItemSlot(from.Container, from.Slot, to.Container, to.Slot, true);
}
