using System;
using System.Collections.Generic;
using System.Linq;

namespace LunaSort;

/// <summary>What one retainer looked like when it was scanned.</summary>
public sealed class RetainerSnap
{
    public required ulong Id { get; init; }
    public required string Name { get; init; }
    public required int SortedIndex { get; init; }
    public required int TotalSlots { get; init; }
    /// <summary>Slots used by items the sorter never touches (gear, collectables...).</summary>
    public required int FixedSlots { get; init; }
    public required List<StackInfo> Stacks { get; init; }
}

public sealed class Plan
{
    /// <summary>Target retainer per item.</summary>
    public Dictionary<ItemKey, ulong> Target { get; } = new();
    /// <summary>Items that fit on no retainer in their list (not even the last); they stay where they are.</summary>
    public HashSet<ItemKey> NoRoom { get; } = new();
    /// <summary>Gear and other non-stacking items whose category has no retainer list; they stay where they are.</summary>
    public HashSet<ItemKey> Unassigned { get; } = new();
    /// <summary>Unique items (one per inventory) that can't be brought together: on several retainers, or also in the bags.</summary>
    public HashSet<ItemKey> UniqueLeft { get; } = new();
    /// <summary>Stacks that have to move, per source retainer.</summary>
    public Dictionary<ulong, int> StacksToMove { get; } = new();
    public int TotalStacksToMove => StacksToMove.Values.Sum();
}

public static class Planner
{
    /// <summary>Slots an item needs once fully stacked.</summary>
    public static int SlotsNeeded(int quantity, int stackSize) =>
        stackSize <= 0 ? 1 : (quantity + stackSize - 1) / stackSize;

    /// <summary>
    /// Ordered retainer list for a category: the configured list (only retainers that still exist),
    /// then the last retainer as overflow. Empty configuration = last retainer only.
    /// Gear and other non-stacking items are different: only the configured list, no overflow;
    /// an empty list means they stay where they are.
    /// </summary>
    public static List<ulong> TargetList(CharacterConfig cfg, Categories.Category cat, IReadOnlyList<RetainerSnap> snaps, ItemKind kind)
    {
        var existing = snaps.Select(s => s.Id).ToHashSet();
        var list = cfg.EffectiveList(cat).Where(existing.Contains).Distinct().ToList();
        if (kind != ItemKind.Stackable) return list;
        var last = snaps.OrderBy(s => s.SortedIndex).Last().Id;
        if (!list.Contains(last)) list.Add(last);
        return list;
    }

    /// <param name="itemsInBags">Item ids currently in the player's bags (unique items there can't be picked up again).</param>
    public static Plan Build(IReadOnlyList<RetainerSnap> snaps, CharacterConfig cfg, IReadOnlySet<uint>? itemsInBags = null)
    {
        var plan = new Plan();
        if (snaps.Count == 0) return plan;

        // Totals per item across all retainers, and where they currently sit.
        var qty = new Dictionary<ItemKey, int>();
        var slotsOn = new Dictionary<ItemKey, Dictionary<ulong, int>>();
        foreach (var s in snaps)
        foreach (var st in s.Stacks)
        {
            qty[st.Key] = qty.GetValueOrDefault(st.Key) + st.Quantity;
            if (!slotsOn.TryGetValue(st.Key, out var d)) slotsOn[st.Key] = d = new();
            d[s.Id] = d.GetValueOrDefault(s.Id) + 1;
        }

        var catIndex = Categories.All.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
        var keys = qty.Keys
            .OrderBy(k => catIndex[Inventory.Meta(k.ItemId).Category])
            .ThenBy(k => k.ItemId).ThenBy(k => k.Hq)
            .ToList();

        // Gear in a category without a retainer list stays where it is and keeps its slots.
        var stay = keys.Where(k =>
        {
            var m = Inventory.Meta(k.ItemId);
            return TargetList(cfg, m.Category, snaps, m.Kind).Count == 0;
        }).ToHashSet();

        // A unique item (e.g. a Timeworn map) can be held once per inventory. Copies on several retainers can
        // never sit together, and one can't pass through bags that already hold one: those stay where they are.
        var uniqueLeft = keys.Where(k =>
        {
            var m = Inventory.Meta(k.ItemId);
            return m.IsUnique && !stay.Contains(k)
                   && (slotsOn[k].Count > 1 || (itemsInBags?.Contains(k.ItemId) ?? false)
                       || keys.Any(o => o != k && o.ItemId == k.ItemId)); // NQ and HQ copies count as the same item
        }).ToHashSet();
        foreach (var k in uniqueLeft) stay.Add(k);

        // Items that fit nowhere stay put and keep their current slots. Repeat until stable.
        var noRoom = new HashSet<ItemKey>();
        Dictionary<ItemKey, ulong> target = new();
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var cap = snaps.ToDictionary(s => s.Id, s => s.TotalSlots - s.FixedSlots);
            foreach (var k in noRoom.Concat(stay))
            foreach (var (rid, n) in slotsOn[k])
                cap[rid] -= n;

            target = new();
            var newNoRoom = new HashSet<ItemKey>(noRoom);
            foreach (var k in keys)
            {
                if (noRoom.Contains(k) || stay.Contains(k)) continue;
                var meta = Inventory.Meta(k.ItemId);
                var need = SlotsNeeded(qty[k], meta.StackSize);
                var chosen = TargetList(cfg, meta.Category, snaps, meta.Kind).FirstOrDefault(rid => cap[rid] >= need);
                if (chosen == 0)
                {
                    newNoRoom.Add(k);
                    continue;
                }
                cap[chosen] -= need;
                target[k] = chosen;
            }
            if (newNoRoom.SetEquals(noRoom)) break;
            noRoom = newNoRoom;
        }

        foreach (var (k, t) in target) plan.Target[k] = t;
        foreach (var k in noRoom) plan.NoRoom.Add(k);
        foreach (var k in stay.Except(uniqueLeft)) plan.Unassigned.Add(k);
        foreach (var k in uniqueLeft) plan.UniqueLeft.Add(k);

        foreach (var s in snaps)
        {
            var n = s.Stacks.Count(st => plan.Target.TryGetValue(st.Key, out var t) && t != s.Id);
            if (n > 0) plan.StacksToMove[s.Id] = n;
        }
        return plan;
    }
}
