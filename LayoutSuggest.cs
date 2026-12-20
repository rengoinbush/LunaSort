using System;
using System.Collections.Generic;
using System.Linq;

namespace LunaSort;

/// <summary>
/// Suggests retainer lists per category from the overview data (slots per category per retainer, from the
/// last run). Goal chosen by Rengo: cleanest grouping. Categories are packed in menu order, so a group
/// stays together on as few neighbouring retainers as possible; a category is only split when it is bigger
/// than a whole retainer. Each retainer keeps some free slots. With 4 or more retainers the last one gets no
/// categories and stays the overflow / catch-all retainer. Read-only until the user presses Apply.
/// </summary>
public static class LayoutSuggest
{
    public const int FreeSlotsPerRetainer = 10;
    public const int OverflowFromRetainerCount = 4;

    public sealed class Result
    {
        /// <summary>Ordered retainer list per category (only categories that have items).</summary>
        public Dictionary<string, List<ulong>> CategoryLists { get; } = new();
        /// <summary>Retainers used by each group, in order (empty categories fall back to this).</summary>
        public Dictionary<string, List<ulong>> GroupLists { get; } = new();
        public Dictionary<string, int> SlotsPerCategory { get; } = new();
        /// <summary>Planned slots per retainer (sorted categories only) and its room for them.</summary>
        public Dictionary<ulong, int> Planned { get; } = new();
        public Dictionary<ulong, int> Room { get; } = new();
        /// <summary>Categories that fit nowhere; they keep using the overflow.</summary>
        public List<string> DoesNotFit { get; } = new();
        public ulong? OverflowRetainer { get; set; }
        public int EstimatedMoves { get; set; }
        public string? Problem { get; set; }
    }

    private static bool IsSorted(Categories.Category c) =>
        (!c.IsGear || Plugin.Config.SortGear) && (!c.SinglesOnly || Plugin.Config.SortSingles);

    public static Result Build(CharacterConfig ch, List<(ulong Id, string Name)> retainers)
    {
        var r = new Result();
        var missing = retainers.Where(x => !ch.Overview.ContainsKey(x.Id)).Select(x => x.Name).ToList();
        if (missing.Count > 0)
        {
            r.Problem = $"No contents known yet for {string.Join(", ", missing)}. Press Scan retainers above (or type /lsort scan) with the retainer list open at a summoning bell.";
            return r;
        }

        var sortedCats = Categories.All.Where(IsSorted).ToList();
        var sortedNames = sortedCats.Select(c => c.Name).ToHashSet();

        // Slots each category needs over all retainers, and slots that never move (per retainer).
        // Prefer the fully-stacked need from the last scan or run; else count today's stacks.
        if (ch.CategoryNeed.Count > 0)
        {
            foreach (var (cat, n) in ch.CategoryNeed)
                if (sortedNames.Contains(cat) && n > 0) r.SlotsPerCategory[cat] = n;
        }
        else
        {
            foreach (var (id, _) in retainers)
            foreach (var (cat, n) in ch.Overview[id].SlotsByCategory)
                if (sortedNames.Contains(cat))
                    r.SlotsPerCategory[cat] = r.SlotsPerCategory.GetValueOrDefault(cat) + n;
        }

        var usable = retainers.Count >= OverflowFromRetainerCount ? retainers.Take(retainers.Count - 1).ToList() : retainers;
        if (retainers.Count >= OverflowFromRetainerCount) r.OverflowRetainer = retainers[^1].Id;

        foreach (var (id, _) in retainers)
        {
            var o = ch.Overview[id];
            var total = o.TotalSlots > 0 ? o.TotalSlots : 175;
            var fixedSlots = o.SlotsByCategory.Where(kv => !sortedNames.Contains(kv.Key)).Sum(kv => kv.Value);
            r.Room[id] = Math.Max(0, total - fixedSlots - FreeSlotsPerRetainer);
            r.Planned[id] = 0;
        }

        // Pack categories in menu order onto the usable retainers, like books on a shelf.
        var idx = 0;
        foreach (var cat in sortedCats)
        {
            var need = r.SlotsPerCategory.GetValueOrDefault(cat.Name);
            if (need == 0) continue;
            var list = new List<ulong>();
            // Whole category on the current retainer, or on the next one where it fits whole.
            var whole = -1;
            for (var i = idx; i < usable.Count; i++)
                if (r.Room[usable[i].Id] - r.Planned[usable[i].Id] >= need) { whole = i; break; }
            var biggerThanAnyRetainer = usable.All(u => r.Room[u.Id] < need);
            if (whole >= 0 && !biggerThanAnyRetainer)
            {
                // Don't skip far ahead and leave big holes: only when it is the current or the next retainer.
                if (whole <= idx + 1)
                {
                    idx = whole;
                    r.Planned[usable[idx].Id] += need;
                    list.Add(usable[idx].Id);
                    r.CategoryLists[cat.Name] = list;
                    continue;
                }
            }
            // Split over neighbouring retainers from the current one.
            var left = need;
            for (var i = idx; i < usable.Count && left > 0; i++)
            {
                var free = r.Room[usable[i].Id] - r.Planned[usable[i].Id];
                if (free <= 0) continue;
                var take = Math.Min(free, left);
                r.Planned[usable[i].Id] += take;
                list.Add(usable[i].Id);
                left -= take;
                idx = i;
            }
            if (left > 0)
            {
                r.DoesNotFit.Add(cat.Name);
                // What did fit stays planned; the rest goes to the overflow (or the last retainer).
            }
            if (list.Count > 0) r.CategoryLists[cat.Name] = list;
        }

        // Group lists: the retainers its categories use, in order.
        foreach (var group in Categories.Groups)
        {
            var ids = sortedCats.Where(c => c.Group == group && r.CategoryLists.ContainsKey(c.Name))
                .SelectMany(c => r.CategoryLists[c.Name]).Distinct()
                .OrderBy(id => retainers.FindIndex(x => x.Id == id)).ToList();
            if (ids.Count > 0) r.GroupLists[group] = ids;
        }

        // Estimate: stacks now sitting on a retainer outside their category's new list.
        foreach (var (id, _) in retainers)
        foreach (var (cat, n) in ch.Overview[id].SlotsByCategory)
        {
            if (!sortedNames.Contains(cat)) continue;
            var target = r.CategoryLists.TryGetValue(cat, out var l) ? l : (r.OverflowRetainer is { } ov ? [ov] : [retainers[^1].Id]);
            if (!target.Contains(id)) r.EstimatedMoves += n;
        }
        return r;
    }

    /// <summary>Replace the character's lists with the suggestion.</summary>
    public static void Apply(CharacterConfig ch, Result r)
    {
        // Only lists of categories that are being sorted are replaced (e.g. gear lists stay while gear sorting is off).
        var sorted = Categories.All.Where(IsSorted).ToList();
        foreach (var c in sorted) ch.CategoryRetainers.Remove(c.Name);
        foreach (var g in sorted.Select(c => c.Group).Distinct()) ch.GroupRetainers.Remove(g);
        foreach (var (g, l) in r.GroupLists) ch.GroupRetainers[g] = new List<ulong>(l);
        foreach (var (c, l) in r.CategoryLists) ch.CategoryRetainers[c] = new List<ulong>(l);
    }
}
