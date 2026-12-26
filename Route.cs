using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LunaSort;

/// <summary>What buying one line on one world would cost (from Universalis listings).</summary>
public readonly record struct WorldOption(long Cost, int Qty, uint MaxUnit);

/// <summary>One world on the route.</summary>
public sealed class RouteStop
{
    public uint WorldId { get; init; }
    public string World { get; init; } = "";
    public string DataCenter { get; init; } = "";
    public bool OtherDataCenter { get; init; }
}

public sealed record DataCenter(string Name, string Region, uint[] Worlds);

/// <summary>
/// Picks which world to buy each item on. Every item starts on its cheapest world; then worlds are dropped
/// while moving their items to the other worlds on the route costs less than the hop is "worth"
/// (Configuration.HopCostWorld inside your data center, HopCostDataCenter for the other ones in your region).
/// The world you're on costs nothing to use.
/// </summary>
public static class RoutePlanner
{
    private static List<DataCenter>? dataCenters;

    /// <summary>Data centers and their worlds, from Universalis (cached for the session).</summary>
    public static async Task<List<DataCenter>> DataCentersAsync(CancellationToken ct)
    {
        if (dataCenters != null) return dataCenters;
        using var doc = await ShopList.GetJson("https://universalis.app/api/v2/data-centers", ct);
        var list = new List<DataCenter>();
        foreach (var d in doc.RootElement.EnumerateArray())
        {
            var name = d.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var region = d.TryGetProperty("region", out var r) ? r.GetString() ?? "" : "";
            var worlds = d.TryGetProperty("worlds", out var w) && w.ValueKind == JsonValueKind.Array
                ? w.EnumerateArray().Select(x => x.TryGetUInt32(out var id) ? id : 0u).Where(id => id != 0).ToArray()
                : Array.Empty<uint>();
            if (name.Length > 0 && worlds.Length > 0) list.Add(new DataCenter(name, region, worlds));
        }
        return dataCenters = list;
    }

    /// <param name="currentWorld">The world you're on (free to use); 0 = the world the plan was made on.</param>
    public static void Build(ShopPlan plan, List<DataCenter> dcs, long hopWorld, long hopDc, uint currentWorld = 0)
    {
        string DcOf(uint w) => dcs.FirstOrDefault(d => d.Worlds.Contains(w))?.Name ?? "";
        var current = currentWorld != 0 ? currentWorld : plan.WorldId;
        long Penalty(uint w) => w == current ? 0 : DcOf(w) == plan.HomeDataCenter ? hopWorld : hopDc;

        var lines = plan.ToBuy.Where(l => l.Worlds.Count > 0).ToList();
        var assign = new Dictionary<ShopLine, uint>();
        foreach (var l in lines) assign[l] = l.Worlds.MinBy(kv => kv.Value.Cost).Key;

        var used = new HashSet<uint>(assign.Values);
        if (lines.Any(l => l.Worlds.ContainsKey(current))) used.Add(current);

        while (true)
        {
            uint drop = 0;
            long bestGain = 0;
            foreach (var w in used)
            {
                if (w == current) continue;
                long extra = 0;
                var ok = true;
                foreach (var l in lines.Where(l => assign[l] == w))
                {
                    var alts = l.Worlds.Where(kv => kv.Key != w && used.Contains(kv.Key)).ToList();
                    if (alts.Count == 0) { ok = false; break; }
                    extra += alts.Min(kv => kv.Value.Cost) - l.Worlds[w].Cost;
                }
                var gain = Penalty(w) - extra;
                if (ok && gain > bestGain) { bestGain = gain; drop = w; }
            }
            if (drop == 0) break;
            used.Remove(drop);
            foreach (var l in lines.Where(l => assign[l] == drop).ToList())
                assign[l] = l.Worlds.Where(kv => used.Contains(kv.Key)).MinBy(kv => kv.Value.Cost).Key;
        }

        foreach (var l in plan.ToBuy)
        {
            if (assign.TryGetValue(l, out var w))
            {
                var o = l.Worlds[w];
                l.RouteWorld = w;
                l.EstimatedCost = o.Cost;
                l.EstimatedQty = o.Qty;
                l.RouteMaxUnit = o.MaxUnit;
            }
            else if (l.PartialWorld != 0)
            {
                // No world has enough: buy what the best world has.
                var o = l.PartialOption;
                l.RouteWorld = l.PartialWorld;
                l.EstimatedCost = o.Cost;
                l.EstimatedQty = o.Qty;
                l.RouteMaxUnit = o.MaxUnit;
                used.Add(l.PartialWorld);
            }
            else l.RouteWorld = 0;
        }

        plan.RouteFrom = current;
        plan.SingleWorldTotal = lines.All(l => l.Worlds.ContainsKey(current))
            ? lines.Sum(l => l.Worlds[current].Cost) : 0;

        plan.Route.Clear();
        foreach (var w in used.Where(w => plan.ToBuy.Any(l => l.RouteWorld == w))
                     .OrderBy(w => w == current ? 0 : DcOf(w) == plan.HomeDataCenter ? 1 : 2)
                     .ThenBy(w => ShopList.WorldName(w)))
        {
            var dc = DcOf(w);
            plan.Route.Add(new RouteStop
            {
                WorldId = w,
                World = ShopList.WorldName(w),
                DataCenter = dc,
                OtherDataCenter = dc != plan.HomeDataCenter,
            });
        }
    }
}
