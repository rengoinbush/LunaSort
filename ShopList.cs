using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;

namespace LunaSort;

/// <summary>One line of a shopping list, with what LunaSort worked out for it.</summary>
public sealed class ShopLine
{
    public string ListName { get; init; } = "";   // as written in the list
    public string Section { get; init; } = "";
    public int Wanted { get; init; }
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public bool Marketable { get; set; }
    public int Owned { get; set; }
    public int Need => Math.Max(0, Wanted - Owned - BoughtFromNpc - BoughtOnMb);
    public int BoughtOnMb { get; set; }
    public uint StackSize { get; set; } = 1;

    /// <summary>Bag slots <paramref name="qty"/> of this item take at most.</summary>
    public int SlotsFor(int qty) => qty <= 0 ? 0 : StackSize <= 1 ? qty : (int)((qty + StackSize - 1) / StackSize);

    // Route (from Universalis listings across your region)
    public Dictionary<uint, WorldOption> Worlds { get; } = new();   // worlds that have enough, and what it costs there
    public uint PartialWorld { get; set; }                          // when no world has enough: the one with the most
    public WorldOption PartialOption { get; set; }
    public uint RouteWorld { get; set; }                            // where the route buys it (0 = nowhere known)
    public uint RouteMaxUnit { get; set; }                          // highest unit price the plan counted on
    public HashSet<uint> FailedWorlds { get; } = new();              // worlds where buying it fell short (skipped next round)
    public bool Stale { get; set; }                                  // estimate is from before a buying attempt
    public int Have => Owned + BoughtFromNpc + BoughtOnMb;

    // Sold by the housing merchant: bought there instead of on the market board.
    public string? NpcShop { get; set; }
    public uint NpcPrice { get; set; }
    public int BoughtFromNpc { get; set; }

    // From Universalis (estimates; the run uses live listings)
    public long AverageSale { get; set; }          // average sale price on this world (0 = unknown)
    public long EstimatedCost { get; set; }        // cheapest way to get Need on this world (0 = none listed)
    public int EstimatedQty { get; set; }
    public bool ListedHere { get; set; } = true;
    public long CheapestElsewhere { get; set; }    // cheapest listing in the data center
    public uint CheapestElsewhereWorld { get; set; }
}

public sealed class ShopPlan
{
    public List<ShopLine> Lines { get; } = new();
    public List<string> NotFound { get; } = new();   // names LunaSort couldn't match to an item
    public string World { get; set; } = "";
    public uint WorldId { get; set; }
    public bool PricesLoaded { get; set; }
    public string? PriceProblem { get; set; }

    public IEnumerable<ShopLine> ToBuy => Lines.Where(l => l.Marketable && l.NpcShop == null && l.Need > 0);
    public IEnumerable<ShopLine> FromNpc => Lines.Where(l => l.NpcShop != null && l.Need > 0);
    public long NpcTotal => FromNpc.Sum(l => (long)l.NpcPrice * l.Need);
    public long EstimatedTotal => ToBuy.Sum(l => l.EstimatedCost);

    public string Region { get; set; } = "";
    public string HomeDataCenter { get; set; } = "";
    public List<RouteStop> Route { get; } = new();
    public uint RouteFrom { get; set; }          // the world the route was worked out from
    public long SingleWorldTotal { get; set; }   // everything on the world you made the plan on (0 = not possible there)

    /// <summary>Items the route buys on <paramref name="worldId"/> (items with no known world go to the plan's world).</summary>
    public IEnumerable<ShopLine> ToBuyOn(uint worldId) =>
        ToBuy.Where(l => l.RouteWorld == worldId || (l.RouteWorld == 0 && worldId == WorldId));

    /// <summary>Bag slots the whole list may need (worst case: nothing stacks onto what you already carry).</summary>
    public int SlotsNeeded =>
        ToBuy.Sum(l => l.SlotsFor(Math.Max(l.Need, l.EstimatedQty))) + FromNpc.Sum(l => l.SlotsFor(l.Need));
}

/// <summary>A market board listing, either live (in game) or from Universalis.</summary>
public readonly record struct Offer(ulong ListingId, uint UnitPrice, uint Quantity, uint Tax)
{
    public long Total => (long)UnitPrice * Quantity + Tax;
}

/// <summary>
/// Reads a MakePlace-style shopping list ("Section" line, "=====" line, then "Name: count" lines),
/// matches names to items and builds a buying plan. Only the "Furniture" and "Dyes" sections are bought;
/// "Furniture (With Dye)" repeats the furniture split by colour and is ignored.
/// </summary>
public static class ShopList
{
    public const long MaxUnitPrice = 1_000_000;
    public const double MaxTimesAverage = 2.0;
    private static readonly string[] BuySections = ["Furniture", "Dyes"];
    private static readonly Regex EntryRx = new(@"^\s*(.+?)\s*:\s*(\d+)\s*$", RegexOptions.Compiled);

    private static Dictionary<string, List<Item>>? byName;

    private static Dictionary<string, List<Item>> ByName()
    {
        if (byName != null) return byName;
        var d = new Dictionary<string, List<Item>>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in Plugin.Data.GetExcelSheet<Item>())
        {
            var n = it.Name.ExtractText();
            if (n.Length == 0) continue;
            if (!d.TryGetValue(n, out var l)) d[n] = l = new List<Item>();
            l.Add(it);
        }
        return byName = d;
    }

    private static Item? Resolve(string name, bool dye)
    {
        var d = ByName();
        var tries = dye ? new[] { name + " Dye", name } : new[] { name };
        foreach (var t in tries)
            if (d.TryGetValue(t, out var l))
                return l.OrderByDescending(i => i.ItemSearchCategory.RowId != 0).First(); // prefer the marketable one
        return null;
    }

    /// <summary>Parse the pasted text into lines (only the sections that are bought).</summary>
    public static List<(string Section, string Name, int Count)> Parse(string text)
    {
        var result = new List<(string, string, int)>();
        var lines = text.Replace("\r", "").Split('\n');
        var section = "";
        var anyHeader = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (i + 1 < lines.Length && lines[i + 1].Trim().StartsWith("===") && !line.Contains(':'))
            {
                section = line;
                anyHeader = true;
                i++;
                continue;
            }
            var m = EntryRx.Match(line);
            if (!m.Success) continue;
            var buy = !anyHeader || BuySections.Any(s => s.Equals(section, StringComparison.OrdinalIgnoreCase));
            if (!buy) continue;
            if (int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
                result.Add((section, m.Groups[1].Value.Trim(), n));
        }
        return result;
    }

    /// <summary>What you already have per item: bags (live) + retainers (from the last scan or run).</summary>
    public static unsafe int Owned(CharacterConfig ch, uint itemId)
    {
        var n = 0;
        foreach (var s in Inventory.AllSlots(Inventory.PlayerBags))
        {
            var r = Inventory.Read(s);
            if (r != null && r.Value.Key.ItemId == itemId) n += r.Value.Qty;
        }
        foreach (var o in ch.Overview.Values)
            n += o.ItemCounts.GetValueOrDefault(itemId);
        return n;
    }

    /// <summary>Build the plan from the text (game thread: reads inventories and sheets).</summary>
    public static ShopPlan Build(string text, CharacterConfig ch)
    {
        var plan = new ShopPlan();
        var world = Plugin.PlayerState.CurrentWorld;
        if (world.IsValid)
        {
            plan.World = world.Value.Name.ExtractText();
            plan.WorldId = world.RowId;
        }
        foreach (var (section, name, count) in Parse(text))
        {
            var dye = section.Equals("Dyes", StringComparison.OrdinalIgnoreCase);
            var item = Resolve(name, dye);
            if (item == null) { plan.NotFound.Add($"{name}: {count}"); continue; }
            var it = item.Value;
            var existing = plan.Lines.FirstOrDefault(l => l.ItemId == it.RowId);
            if (existing != null)
            {
                // Same item twice in the list: add up.
                plan.Lines.Remove(existing);
                plan.Lines.Add(new ShopLine
                {
                    ListName = existing.ListName, Section = existing.Section, Wanted = existing.Wanted + count,
                    ItemId = it.RowId, ItemName = existing.ItemName, Marketable = existing.Marketable, Owned = existing.Owned,
                    NpcShop = existing.NpcShop, NpcPrice = existing.NpcPrice, StackSize = existing.StackSize,
                });
                continue;
            }
            plan.Lines.Add(new ShopLine
            {
                ListName = name, Section = section, Wanted = count,
                ItemId = it.RowId, ItemName = it.Name.ExtractText(),
                Marketable = it.ItemSearchCategory.RowId != 0,
                Owned = Owned(ch, it.RowId),
                StackSize = Math.Max(1u, it.StackSize),
                NpcShop = HousingMerchant.Find(it.RowId)?.ShopName,
                NpcPrice = HousingMerchant.Find(it.RowId)?.Price ?? 0,
            });
        }
        return plan;
    }

    // ---------- choosing listings ----------

    /// <summary>Listings a buy may use: not on a mannequin, under the price limits.</summary>
    public static bool Allowed(uint unitPrice, long averageSale) =>
        unitPrice <= MaxUnitPrice && (averageSale <= 0 || unitPrice <= averageSale * MaxTimesAverage);

    /// <summary>
    /// The cheapest set of listings that together give at least <paramref name="need"/> items (whole listings only).
    /// If the listings can't cover it, returns all of them (cheapest first) and the caller reports the shortfall.
    /// </summary>
    public static List<Offer> Choose(IReadOnlyList<Offer> offers, int need)
    {
        if (need <= 0 || offers.Count == 0) return new();
        var totalQty = offers.Sum(o => (long)o.Quantity);
        if (totalQty <= need) return offers.OrderBy(o => o.UnitPrice).ToList();

        // 0/1 knapsack on quantity, capped at need: best[q] = cheapest cost to own at least q.
        var best = new long[need + 1];
        var pick = new List<int>?[need + 1];
        Array.Fill(best, long.MaxValue);
        best[0] = 0;
        pick[0] = new List<int>();
        for (var i = 0; i < offers.Count; i++)
        {
            var qty = (int)Math.Min(offers[i].Quantity, need);
            for (var q = need; q >= 0; q--)
            {
                if (best[q] == long.MaxValue) continue;
                var to = Math.Min(need, q + qty);
                var cost = best[q] + offers[i].Total;
                if (cost < best[to])
                {
                    best[to] = cost;
                    pick[to] = new List<int>(pick[q]!) { i };
                }
            }
        }
        return pick[need] == null ? offers.OrderBy(o => o.UnitPrice).ToList()
            : pick[need]!.Select(i => offers[i]).OrderBy(o => o.UnitPrice).ToList();
    }

    // ---------- Universalis estimates ----------

    /// <summary>
    /// Fill averages (your world), what each item costs on every world in your region, and the route
    /// (background thread).
    /// </summary>
    public static async Task LoadPricesAsync(ShopPlan plan, CancellationToken ct, uint currentWorld = 0)
    {
        var lines = plan.ToBuy.ToList();
        if (lines.Count == 0 || plan.World.Length == 0) { plan.PricesLoaded = true; return; }
        try
        {
            var dcs = await RoutePlanner.DataCentersAsync(ct);
            var home = dcs.FirstOrDefault(d => d.Worlds.Contains(plan.WorldId));
            plan.HomeDataCenter = home?.Name ?? "";
            plan.Region = home?.Region ?? "";
            var regionWorlds = dcs.Where(d => d.Region == plan.Region).SelectMany(d => d.Worlds).ToHashSet();
            var scope = plan.Region.Length > 0 ? plan.Region : plan.World;

            foreach (var chunk in lines.Chunk(50))
            {
                var ids = string.Join(',', chunk.Select(l => l.ItemId).Distinct());
                foreach (var l in chunk)
                {
                    l.Worlds.Clear();
                    l.PartialWorld = 0;
                    l.PartialOption = default;
                    l.RouteWorld = 0;
                    l.EstimatedCost = 0;
                    l.EstimatedQty = 0;
                    l.RouteMaxUnit = 0;
                }
                // Averages on your world, and the cheapest world in your data center.
                using (var doc = await GetJson($"https://universalis.app/api/v2/aggregated/{Uri.EscapeDataString(plan.World)}/{ids}", ct))
                {
                    if (doc.RootElement.TryGetProperty("results", out var results))
                        foreach (var r in results.EnumerateArray())
                        {
                            if (!r.TryGetProperty("itemId", out var idEl) || !idEl.TryGetUInt32(out var id)) continue;
                            foreach (var l in chunk.Where(x => x.ItemId == id))
                            {
                                long avg = 0, dcMin = 0; uint dcWorld = 0;
                                foreach (var q in new[] { "nq", "hq" })
                                {
                                    if (!r.TryGetProperty(q, out var qe)) continue;
                                    var a = Price(qe, "averageSalePrice", "world", out _);
                                    if (a > 0 && (avg == 0 || a < avg)) avg = a;
                                    var m = Price(qe, "minListing", "dc", out var w);
                                    if (m > 0 && (dcMin == 0 || m < dcMin)) { dcMin = m; dcWorld = w; }
                                }
                                l.AverageSale = avg;
                                l.CheapestElsewhere = dcMin;
                                l.CheapestElsewhereWorld = dcWorld;
                            }
                        }
                }
                // Current listings on every world in your region.
                using (var doc = await GetJson($"https://universalis.app/api/v2/{Uri.EscapeDataString(scope)}/{ids}?listings=200&entries=0", ct))
                {
                    var items = doc.RootElement.TryGetProperty("items", out var it) ? it.EnumerateObject().Select(p => p.Value).ToList()
                        : new List<JsonElement> { doc.RootElement };
                    foreach (var item in items)
                    {
                        if (!item.TryGetProperty("itemID", out var idEl) || !idEl.TryGetUInt32(out var id)) continue;
                        var byWorld = new Dictionary<uint, List<Offer>>();
                        if (item.TryGetProperty("listings", out var ls))
                            foreach (var x in ls.EnumerateArray())
                            {
                                if (x.TryGetProperty("onMannequin", out var mq) && mq.ValueKind == JsonValueKind.True) continue;
                                var unit = x.TryGetProperty("pricePerUnit", out var pu) && pu.TryGetUInt32(out var u) ? u : 0u;
                                var qty = x.TryGetProperty("quantity", out var qt) && qt.TryGetUInt32(out var qv) ? qv : 0u;
                                var world = x.TryGetProperty("worldID", out var wi) && wi.TryGetUInt32(out var wv) ? wv : plan.WorldId;
                                if (unit == 0 || qty == 0) continue;
                                if (regionWorlds.Count > 0 && !regionWorlds.Contains(world)) continue;
                                var tax = x.TryGetProperty("tax", out var tx) && tx.TryGetUInt32(out var tv) ? tv : (uint)Math.Round(unit * qty * 0.05);
                                if (!byWorld.TryGetValue(world, out var list)) byWorld[world] = list = new List<Offer>();
                                list.Add(new Offer(0, unit, qty, tax));
                            }
                        foreach (var l in chunk.Where(x => x.ItemId == id))
                        {
                            l.ListedHere = byWorld.ContainsKey(plan.WorldId);
                            l.Stale = false;
                            foreach (var (world, offers) in byWorld)
                            {
                                if (l.FailedWorlds.Contains(world)) continue;
                                var ok = offers.Where(o => Allowed(o.UnitPrice, l.AverageSale)).ToList();
                                if (ok.Count == 0) continue;
                                var chosen = Choose(ok, l.Need);
                                var opt = new WorldOption(chosen.Sum(o => o.Total), (int)chosen.Sum(o => (long)o.Quantity),
                                    chosen.Count == 0 ? 0 : chosen.Max(o => o.UnitPrice));
                                if (opt.Qty >= l.Need) l.Worlds[world] = opt;
                                else if (opt.Qty > l.PartialOption.Qty || l.PartialWorld == 0)
                                {
                                    l.PartialWorld = world;
                                    l.PartialOption = opt;
                                }
                            }
                        }
                    }
                }
            }
            RoutePlanner.Build(plan, dcs, Plugin.Config.HopCostWorld, Plugin.Config.HopCostDataCenter, currentWorld);
            plan.PricesLoaded = true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            plan.PriceProblem = $"Universalis didn't answer ({e.Message}). The run still uses live prices in game, on the world you're on.";
            plan.PricesLoaded = true;
            Plugin.Log.Warning($"[LunaSort] Shop prices failed: {e.Message}");
        }
    }

    private static long Price(JsonElement quality, string name, string tier, out uint worldId)
    {
        worldId = 0;
        if (!quality.TryGetProperty(name, out var t) || !t.TryGetProperty(tier, out var e) || e.ValueKind != JsonValueKind.Object) return 0;
        if (e.TryGetProperty("worldId", out var w)) w.TryGetUInt32(out worldId);
        return e.TryGetProperty("price", out var p) && p.TryGetDouble(out var v) ? (long)Math.Round(v) : 0;
    }

    internal static async Task<JsonDocument> GetJson(string url, CancellationToken ct)
    {
        using var resp = await MarketWatch.Http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == (HttpStatusCode)429) throw new InvalidOperationException("Universalis asked to slow down");
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
    }

    public static string WorldName(uint id) =>
        id == 0 ? "" : Plugin.Data.GetExcelSheet<World>().GetRowOrDefault(id)?.Name.ExtractText() ?? $"world {id}";
}
