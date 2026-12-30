using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LunaSort;

public sealed unsafe class ConfigWindow : Window
{
    public ConfigWindow() : base("LunaSort###LunaSortConfig")
    {
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(520, 420), MaximumSize = new Vector2(1400, 1600) };
    }

    /// <summary>Current character's retainers in game order (id, name). Live when available, else last known.</summary>
    private static List<(ulong Id, string Name)> Retainers(CharacterConfig ch)
    {
        var list = new List<(ulong, string)>();
        var count = GameUi.RetainerCount();
        for (var i = 0; i < count; i++)
        {
            var r = GameUi.RetainerBySortedIndex(i);
            if (r == null) continue;
            var name = r->NameString;
            ch.KnownRetainers[r->RetainerId] = name;
            list.Add((r->RetainerId, name));
        }
        if (list.Count == 0) list.AddRange(ch.KnownRetainers.Select(kv => (kv.Key, kv.Value)));
        return list;
    }

    public override void Draw()
    {
        var ch = Plugin.CurrentCharacter;
        if (ch == null)
        {
            ImGui.TextUnformatted("Log in to a character to set up LunaSort.");
            return;
        }

        var retainers = Retainers(ch);
        if (retainers.Count == 0)
        {
            ImGui.TextWrapped("No retainers known yet. Open the retainer list at a summoning bell once, then come back.");
            return;
        }

        var changedTabs = false;
        if (ImGui.BeginTabBar("##lunasorttabs"))
        {
            if (ImGui.BeginTabItem("Setup"))
            {
                changedTabs = DrawSetup(ch, retainers);
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Overview"))
            {
                DrawOverview(ch, retainers);
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Market", openMarketTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
            {
                openMarketTab = false;
                changedTabs |= DrawMarket();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Sales"))
            {
                changedTabs |= DrawSales(ch, retainers);
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Buy", openBuyTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
            {
                openBuyTab = false;
                changedTabs |= DrawBuy(ch);
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
        if (changedTabs) Plugin.SaveConfig();
    }

    // ---------- Sales tab ----------

    private static int salesRetainer; // 0 = all

    private static bool DrawSales(CharacterConfig ch, List<(ulong Id, string Name)> retainers)
    {
        var changed = false;
        ImGui.TextWrapped("Sales LunaSort spotted between two visits to a retainer: a listing that is gone while the retainer's gil grew " +
                          "enough to pay for it. Listings are read whenever you open a retainer (also during sorting runs). " +
                          "Items you take back, or gil you withdraw in between, can hide a sale.");
        ImGui.Spacing();

        var names = new List<string> { "All retainers" };
        names.AddRange(retainers.Select(r => r.Name));
        salesRetainer = Math.Clamp(salesRetainer, 0, names.Count - 1);
        ImGui.SetNextItemWidth(200);
        ImGui.Combo("##salesret", ref salesRetainer, names.ToArray(), names.Count);
        var filterId = salesRetainer == 0 ? 0UL : retainers[salesRetainer - 1].Id;
        var sales = ch.Sales.Where(x => filterId == 0 || x.RetainerId == filterId).ToList();

        var week = sales.Where(x => x.NoticedAt > DateTime.Now.AddDays(-7)).Sum(x => x.UnitPrice * x.Quantity);
        ImGui.SameLine();
        ImGui.TextUnformatted($"Last 7 days: {week:N0} gil   All logged: {sales.Sum(x => x.UnitPrice * x.Quantity):N0} gil (before tax)");

        if (sales.Count == 0)
        {
            ImGui.TextDisabled("No sales spotted yet. Open your retainers at the bell once to record their listings; sales show up from the next visit.");
            return false;
        }

        if (ImGui.BeginTable("##sales", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(0, Math.Min(400, ImGui.GetTextLineHeightWithSpacing() * (sales.Count + 2)))))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Spotted", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2f);
            ImGui.TableSetupColumn("Each", ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthStretch, 0.9f);
            ImGui.TableHeadersRow();
            foreach (var x in sales)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(x.NoticedAt.ToString("g"));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Sold between {x.SoldAfter:g} and {x.NoticedAt:g}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(x.RetainerName);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{x.ItemName}{(x.Hq ? " (HQ)" : "")} x{x.Quantity}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(x.UnitPrice.ToString("N0"));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted((x.UnitPrice * x.Quantity).ToString("N0"));
            }
            ImGui.EndTable();
        }

        var ctrl = ImGui.GetIO().KeyCtrl;
        if (!ctrl) ImGui.BeginDisabled();
        if (ImGui.SmallButton("Clear the sales log"))
        {
            ch.Sales.Clear();
            changed = true;
        }
        if (!ctrl) ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled("(hold Ctrl to clear)");
        return changed;
    }

    // ---------- Market tab ----------

    private bool openMarketTab;
    private string marketSearch = "";
    private string marketLastSearch = "";
    private List<(uint Id, string Name, bool CanBeHq)> marketHits = new();
    private (uint Id, string Name, bool CanBeHq)? marketPick;
    private bool newHq;
    private int newScope = (int)MarketScope.Region;
    private int newCondition = (int)WatchCondition.BelowPrice;
    private int newValue;

    private Guid? editingId;

    /// <summary>Load an existing watch into the form; saving updates it instead of adding a new one.</summary>
    private void StartEdit(PriceWatch w)
    {
        var row = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(w.ItemId);
        editingId = w.Id;
        marketPick = (w.ItemId, w.ItemName, row?.CanBeHq ?? w.Hq);
        newHq = w.Hq;
        newScope = (int)w.Scope;
        newCondition = (int)w.Condition;
        newValue = (int)Math.Min(int.MaxValue, w.Value);
        marketSearch = "";
    }

    private void CancelEdit()
    {
        editingId = null;
        marketPick = null;
        marketSearch = "";
        newValue = 0;
    }

    public void ShowMarket()
    {
        IsOpen = true;
        openMarketTab = true;
    }

    public void ShowBuy()
    {
        IsOpen = true;
        openBuyTab = true;
    }

    // ---------- Buy tab ----------

    private bool openBuyTab;
    private string shopText = "";
    private bool shopTextLoaded;
    private static ShopPlan? shopPlan { get => Plugin.CurrentPlan; set => Plugin.CurrentPlan = value; }

    private bool DrawBuy(CharacterConfig ch)
    {
        var changed = false;
        if (!shopTextLoaded) { shopText = Plugin.Config.LastShopList; shopTextLoaded = true; }

        ImGui.TextWrapped("Paste a shopping list (MakePlace format). LunaSort works out the cheapest worlds in your region to buy it on, " +
                          "and buys what the housing merchant sells from the merchant instead. Only the Furniture and Dyes sections are bought; " +
                          "items you already have in your bags or on your retainers are left out. " +
                          $"Listings over {ShopList.MaxUnitPrice:N0} gil each, or more than {ShopList.MaxTimesAverage:0}x the usual price, are skipped and listed below.");
        DrawRouteSettings(ref changed);
        ImGui.Spacing();
        ImGui.InputTextMultiline("##shoplist", ref shopText, 50_000, new Vector2(-1, 140));
        var busy = Plugin.IsBusy;
        if (busy) ImGui.BeginDisabled();
        if (ImGui.Button("Make plan"))
        {
            Plugin.Config.LastShopList = shopText;
            changed = true;
            shopPlan = ShopList.Build(shopText, ch);
            var p = shopPlan;
            _ = System.Threading.Tasks.Task.Run(() => ShopList.LoadPricesAsync(p, System.Threading.CancellationToken.None));
        }
        if (busy) ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Paste from clipboard")) shopText = ImGui.GetClipboardText() ?? "";
        if (ch.Overview.Values.All(o => o.ItemCounts.Count == 0))
            ImGui.TextColored(new Vector4(0.95f, 0.6f, 0.3f, 1f), "Scan your retainers once (Overview tab) so items you already own there are counted.");

        var plan = shopPlan;
        if (plan != null)
        {
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextUnformatted($"Plan for {(plan.World.Length > 0 ? plan.World : "your world")}:");
            if (ImGui.BeginTable("##shopplan", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY
                                                 | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate,
                    new Vector2(0, Math.Min(320, ImGui.GetTextLineHeightWithSpacing() * (plan.Lines.Count + 2)))))
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2f);
                ImGui.TableSetupColumn("Want", ImGuiTableColumnFlags.WidthStretch, 0.45f);
                ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthStretch, 0.45f);
                ImGui.TableSetupColumn("Buy", ImGuiTableColumnFlags.WidthStretch, 0.45f);
                ImGui.TableSetupColumn("Est. gil", ImGuiTableColumnFlags.WidthStretch, 0.8f);
                ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoSort, 2.2f);
                ImGui.TableHeadersRow();
                foreach (var l in SortedPlanLines(plan))
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(l.ItemName);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(l.Wanted.ToString());
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(l.Have.ToString());
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(l.Marketable || l.NpcShop != null ? l.Need.ToString() : "-");
                    ImGui.TableNextColumn();
                    if (l.NpcShop != null && l.Need > 0) ImGui.TextUnformatted(((long)l.NpcPrice * l.Need).ToString("N0"));
                    else if (l.Marketable && l.Need > 0 && l.EstimatedCost > 0) ImGui.TextUnformatted(l.EstimatedCost.ToString("N0"));
                    else ImGui.TextDisabled("-");
                    ImGui.TableNextColumn();
                    var (note, warn) = PlanNote(plan, l);
                    if (warn) ImGui.TextColored(new Vector4(0.95f, 0.6f, 0.3f, 1f), note); else ImGui.TextDisabled(note);
                }
                ImGui.EndTable();
            }
            if (plan.NotFound.Count > 0)
            {
                ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.35f, 1f), $"Not recognised as an item ({plan.NotFound.Count}):");
                ImGui.SameLine();
                CopyButton("copynotfound", plan.NotFound);
                ImGui.TextWrapped(string.Join(", ", plan.NotFound));
            }
            ImGui.Spacing();
            if (!plan.PricesLoaded) ImGui.TextDisabled("Loading prices from Universalis…");
            else
            {
                ImGui.TextUnformatted($"Market board: estimated {plan.EstimatedTotal:N0} gil for {plan.ToBuy.Count()} item(s) (live prices in game can differ).");
                if (plan.PriceProblem != null) ImGui.TextColored(new Vector4(0.95f, 0.6f, 0.3f, 1f), plan.PriceProblem);
            }

            var free = Inventory.FreeSlots(Inventory.PlayerBags);
            var slots = plan.SlotsNeeded;
            var slotText = $"Needs up to {slots} free bag slot(s); you have {free} free" + (BuyRun.KeepFree > 0 ? $" (keeping {BuyRun.KeepFree} free)." : ".");
            if (free - BuyRun.KeepFree < slots)
                ImGui.TextColored(new Vector4(0.95f, 0.6f, 0.3f, 1f), slotText + " It will pause when the bags are full; empty them and press Continue.");
            else ImGui.TextDisabled(slotText);

            if (plan.PricesLoaded) DrawRoute(plan);
            DrawRouteRun(plan, busy);

            var run = Plugin.CurrentBuy;
            if (run is { IsRunning: true })
            {
                ImGui.TextUnformatted($"Buying… {run.Progress}");
                if (ImGui.Button("Stop buying")) run.RequestStop();
            }
            else if (Plugin.CurrentRoute is not { IsRunning: true })
            {
                var why = BuyRun.CheckCanStart(plan);
                var label = BuyRun.Last?.Stopped == BuyRun.BagsFull ? "Continue buying on this world" : "Buy this world's items";
                if (why != null || busy) ImGui.BeginDisabled();
                if (ImGui.Button(label)) Plugin.StartBuy(plan);
                if (why != null || busy) ImGui.EndDisabled();
                if (why != null) { ImGui.SameLine(); ImGui.TextDisabled(why); }
            }

            DrawNpcPart(plan, busy);
        }

        DrawBuyResult();
        DrawNpcResult();
        return changed;
    }

    private static void DrawRouteSettings(ref bool changed)
    {
        if (!ImGui.TreeNode("Route and buying settings##routeset")) return;
        var c = Plugin.Config;
        var hw = (int)Math.Min(int.MaxValue, c.HopCostWorld);
        ImGui.SetNextItemWidth(140);
        if (ImGui.InputInt("Add another world in my data center only if it saves at least (gil)", ref hw, 10_000)) { c.HopCostWorld = Math.Max(0, hw); changed = true; }
        var hd = (int)Math.Min(int.MaxValue, c.HopCostDataCenter);
        ImGui.SetNextItemWidth(140);
        if (ImGui.InputInt("Add a world in another data center only if it saves at least (gil)", ref hd, 10_000)) { c.HopCostDataCenter = Math.Max(0, hd); changed = true; }
        var drift = c.PriceDriftPercent;
        ImGui.SetNextItemWidth(140);
        if (ImGui.InputInt("Skip an item if the live price is more than this % over the plan", ref drift, 5)) { c.PriceDriftPercent = Math.Clamp(drift, 0, 500); changed = true; }
        var keep = c.BuyKeepFreeSlots;
        ImGui.SetNextItemWidth(140);
        if (ImGui.InputInt("Bag slots to keep free while buying", ref keep, 1)) { c.BuyKeepFreeSlots = Math.Clamp(keep, 0, 100); changed = true; }
        ImGui.TextDisabled("Press Make plan again after changing the route settings.");
        ImGui.TreePop();
    }

    private static void DrawRoute(ShopPlan plan)
    {
        if (plan.Route.Count == 0) return;
        var total = plan.EstimatedTotal;
        var saving = plan.SingleWorldTotal > total ? $", {plan.SingleWorldTotal - total:N0} less than buying it all on {plan.World}" : "";
        ImGui.TextUnformatted($"Route: {plan.Route.Count} world(s), estimated {total:N0} gil{saving}.");
        var here = BuyRun.CurrentWorld;
        foreach (var stop in plan.Route)
        {
            var lines = plan.ToBuyOn(stop.WorldId).ToList();
            var done = lines.Count == 0;
            var label = $"{stop.World} ({stop.DataCenter}): " + (done ? "done" : $"{lines.Count} item(s), {lines.Sum(l => l.EstimatedCost):N0} gil")
                        + (stop.WorldId == here ? "  <- you are here" : "");
            if (done) ImGui.TextDisabled("   " + label);
            else if (ImGui.TreeNode($"{label}##route{stop.WorldId}"))
            {
                CopyButton($"route{stop.WorldId}", lines.Select(l => $"{l.ListName}: {l.Need}"));
                foreach (var l in lines) ImGui.TextUnformatted($"{l.ItemName} x{l.Need}  ({l.EstimatedCost:N0} gil)");
                ImGui.TreePop();
            }
        }
    }

    private static void DrawRouteRun(ShopPlan plan, bool busy)
    {
        var route = Plugin.CurrentRoute;
        if (route is { IsRunning: true })
        {
            ImGui.TextUnformatted(route.Status);
            if (route.Paused)
            {
                if (ImGui.Button("Continue")) route.Continue();
                ImGui.SameLine();
            }
            if (ImGui.Button("Stop the route")) route.RequestStop();
            return;
        }
        if (route != null && route.Status.Length > 0) ImGui.TextDisabled(route.Status);
        if (route != null && route.Notes.Count > 0 && ImGui.TreeNode($"Route notes ({route.Notes.Count})##routenotes"))
        {
            foreach (var n in route.Notes) ImGui.TextWrapped(n);
            ImGui.TreePop();
        }
        if (!Lifestream.IsAvailable())
        {
            ImGui.TextDisabled("Install Lifestream (and MappingTheRealm for the housing merchant) to let LunaSort travel the route by itself.");
            return;
        }
        var why = RouteRun.CheckCanStart(plan);
        if (why != null || busy) ImGui.BeginDisabled();
        if (ImGui.Button("Run the whole route")) Plugin.StartRoute(plan);
        if (why != null || busy) ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(why ?? (Vnavmesh.IsAvailable()
            ? "Housing merchant (Mist, ward 1) first, then each world's market board, then home."
            : $"{Vnavmesh.Problem()} The housing merchant part is skipped."));
    }

    private static void DrawNpcPart(ShopPlan plan, bool busy)
    {
        var npc = plan.FromNpc.ToList();
        if (npc.Count == 0) return;
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted($"Housing merchant: {npc.Count} item(s), {plan.NpcTotal:N0} gil. These are skipped on the market board.");
        ImGui.TextDisabled("Talk to a housing merchant, open the shop window it's in, then press the button. Repeat for each window.");
        foreach (var g in npc.GroupBy(l => l.NpcShop))
        {
            ImGui.BulletText($"{g.Key}:");
            ImGui.SameLine();
            ImGui.TextWrapped(string.Join(", ", g.Select(l => $"{l.ItemName} x{l.Need}")));
        }
        CopyButton("copynpc", npc.Select(l => $"{l.ListName}: {l.Need}"));
        var run = Plugin.CurrentNpcBuy;
        if (run is { IsRunning: true })
        {
            ImGui.TextUnformatted($"Buying from the shop… {run.Progress}");
            if (ImGui.Button("Stop##npcstop")) run.RequestStop();
            return;
        }
        var why = NpcBuyRun.CheckCanStart(plan);
        if (why != null || busy) ImGui.BeginDisabled();
        if (ImGui.Button(NpcBuyRun.Last?.Stopped == BuyRun.BagsFull ? "Continue in the open shop window" : "Buy from the open shop window")) Plugin.StartNpcBuy(plan);
        if (why != null || busy) ImGui.EndDisabled();
        if (why != null) { ImGui.SameLine(); ImGui.TextDisabled(why); }
    }

    private static void DrawNpcResult()
    {
        var r = NpcBuyRun.Last;
        if (r == null) return;
        ImGui.Spacing();
        ImGui.TextUnformatted($"Last shop window run ({r.Finished:g}): {r.Bought.Count} item(s) for {r.Spent:N0} gil" +
                              (r.Stopped != null ? $", stopped: {r.Stopped}." : "."));
        if (r.Bought.Count > 0 && ImGui.TreeNode($"Bought from the shop ({r.Bought.Count})##nb"))
        {
            CopyButton("nb", r.Bought);
            foreach (var x in r.Bought) ImGui.TextUnformatted(x);
            ImGui.TreePop();
        }
    }

    /// <summary>Plan rows in the order of the clicked column header (click again to flip; a third click restores the list order).</summary>
    private static IEnumerable<ShopLine> SortedPlanLines(ShopPlan plan)
    {
        var specs = ImGui.TableGetSortSpecs();
        if (specs.SpecsCount == 0) return plan.Lines;
        var spec = specs.Specs;
        Func<ShopLine, IComparable> key = spec.ColumnIndex switch
        {
            0 => l => l.ItemName,
            1 => l => l.Wanted,
            2 => l => l.Have,
            3 => l => l.Marketable || l.NpcShop != null ? l.Need : -1,
            4 => l => EstGil(l),
            _ => l => 0,
        };
        return spec.SortDirection == ImGuiSortDirection.Descending
            ? plan.Lines.OrderByDescending(key).ToList()
            : plan.Lines.OrderBy(key).ToList();
    }

    private static long EstGil(ShopLine l) =>
        l.Need <= 0 ? 0 : l.NpcShop != null ? (long)l.NpcPrice * l.Need : l.Marketable ? l.EstimatedCost : 0;

    private static (string Text, bool Warn) PlanNote(ShopPlan plan, ShopLine l)
    {
        if (l.NpcShop != null)
            return l.Need == 0 ? ("you have enough", false) : ($"housing merchant: {l.NpcShop}, {l.NpcPrice:N0} each", false);
        if (!l.Marketable) return ("not sold on the market board", true);
        if (l.Need == 0) return ("you have enough", false);
        if (!plan.PricesLoaded) return ("", false);
        if (l.Stale) return ($"{l.Need} left over (not on the market board where planned); the route re-plans it, or press Make plan", true);
        var elsewhere = l.CheapestElsewhere > 0 ? $"; cheapest in data center: {ShopList.WorldName(l.CheapestElsewhereWorld)} {l.CheapestElsewhere:N0}" : "";
        if (l.RouteWorld == 0) return ("none listed in your region under the limits" + elsewhere, true);
        if (l.EstimatedCost == 0) return ($"only listings over the limits (average {l.AverageSale:N0})" + elsewhere, true);
        if (l.EstimatedQty < l.Need) return ($"only {l.EstimatedQty} on {ShopList.WorldName(l.RouteWorld)} (most in your region)", true);
        var parts = new List<string>();
        if (l.RouteWorld != 0 && l.RouteWorld != plan.WorldId) parts.Add($"on {ShopList.WorldName(l.RouteWorld)}");
        if (l.EstimatedQty > l.Need) parts.Add($"buys {l.EstimatedQty} (whole listings)");
        else if (l.AverageSale > 0) parts.Add($"average {l.AverageSale:N0} each");
        return (string.Join("; ", parts), false);
    }

    private static void CopyButton(string id, IEnumerable<string> lines)
    {
        if (ImGui.SmallButton($"Copy##{id}")) ImGui.SetClipboardText(string.Join("\n", lines));
    }

    private static void DrawBuyResult()
    {
        var r = BuyRun.Last;
        if (r == null) return;
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted($"Last buying run ({r.Finished:g}): {r.Bought.Count} item(s) bought for {r.Spent:N0} gil" +
                              (r.Stopped != null ? $", stopped: {r.Stopped}." : "."));
        void Section(string title, string id, List<string> items, string? help = null)
        {
            if (items.Count == 0) return;
            if (ImGui.TreeNode($"{title} ({items.Count})##{id}"))
            {
                CopyButton(id, items);
                if (help != null) { ImGui.SameLine(); ImGui.TextDisabled(help); }
                foreach (var x in items) ImGui.TextUnformatted(x);
                ImGui.TreePop();
            }
        }
        Section("Bought", "rb", r.Bought);
        Section("Not sold on the market board or by the housing merchant", "rn", r.NotOnMarket, "Gold Saucer, other vendors, crafting…");
        if (r.NoneListedHere.Count > 0 && ImGui.TreeNode($"None listed on this world ({r.NoneListedHere.Count})##rl"))
        {
            CopyButton("rl", r.NoneListedHere.Select(x => x.Line));
            foreach (var (line, note) in r.NoneListedHere)
            {
                ImGui.TextUnformatted(line);
                if (note.Length > 0) { ImGui.SameLine(); ImGui.TextDisabled($"({note})"); }
            }
            ImGui.TreePop();
        }
        if (r.PriceRose.Count > 0 && ImGui.TreeNode($"Price went up since the plan ({r.PriceRose.Count})##rp"))
        {
            CopyButton("rp", r.PriceRose.Select(x => x.Line));
            ImGui.SameLine();
            ImGui.TextDisabled("make the plan again to find another world");
            foreach (var (line, note) in r.PriceRose) { ImGui.TextUnformatted(line); ImGui.SameLine(); ImGui.TextDisabled($"({note})"); }
            ImGui.TreePop();
        }
        Section($"Over {ShopList.MaxUnitPrice:N0} gil each", "r1m", r.Over1M);
        Section($"More than {ShopList.MaxTimesAverage:0}x the usual price", "rx", r.TooExpensive);
        Section("Not enough bought", "rs", r.Short, "listings ran out or were sold before LunaSort got them");
        Section("Bought extra (whole listings)", "re", r.Extra);
        Section("Not recognised as an item", "rnf", r.NotFound);
    }

    private static readonly string[] ScopeShort = ["world", "data center", "region"];
    private static readonly string[] ScopeNames = ["My world", "My data center", "My region (e.g. all of Europe)"];
    private static readonly string[] ConditionNames = ["Below a gil price", "Below % of average price", "Above a gil price", "Watch only (no alert)"];
    private static readonly string[] SoundNames =
        ["Off", .. Enumerable.Range(1, 16).Select(i => $"Sound {i}  (<se.{i}>)")];

    private bool DrawMarket()
    {
        var changed = false;
        var c = Plugin.Config;
        ImGui.TextWrapped("Get a chat message, pop-up and sound when an item's cheapest listing crosses your line. " +
                          "Prices come from Universalis (community data) and are checked every few minutes while you are logged in.");
        ImGui.TextDisabled(Plugin.Market.Status);
        ImGui.SameLine();
        if (ImGui.SmallButton("Check now")) Plugin.Market.CheckSoon();
        ImGui.Spacing();

        // Watch list
        if (c.Watches.Count == 0)
        {
            ImGui.TextDisabled("No watches yet. Add one below.");
        }
        else if (ImGui.BeginTable("##watches", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, 30);
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2f);
            ImGui.TableSetupColumn("Alert when", ImGuiTableColumnFlags.WidthStretch, 2f);
            ImGui.TableSetupColumn("Last price", ImGuiTableColumnFlags.WidthStretch, 1.6f);
            ImGui.TableSetupColumn("Avg / sold a day", ImGuiTableColumnFlags.WidthStretch, 1.1f);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableHeadersRow();
            foreach (var w in c.Watches.ToList())
            {
                ImGui.PushID(w.Id.ToString());
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var on = w.Enabled;
                if (ImGui.Checkbox("##on", ref on)) { w.Enabled = on; w.LastPingPrice = 0; changed = true; }
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(w.ItemName + (w.Hq ? " (HQ)" : ""));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{MarketWatch.Describe(w)}, {ScopeShort[(int)w.Scope]}");
                ImGui.TableNextColumn();
                if (w.LastChecked == null) ImGui.TextDisabled("not checked yet");
                else if (w.LastPrice <= 0) ImGui.TextDisabled($"no listings ({w.LastChecked:t})");
                else
                {
                    var met = MarketWatch.Meets(w, w.LastPrice, w.LastAverage);
                    var txt = $"{w.LastPrice:N0} on {MarketWatch.Where(w)} ({w.LastChecked:t})";
                    if (met) ImGui.TextColored(new Vector4(0.4f, 0.9f, 0.4f, 1f), txt); else ImGui.TextUnformatted(txt);
                }
                ImGui.TableNextColumn();
                if (w.LastChecked == null) ImGui.TextDisabled("-");
                else
                {
                    ImGui.TextUnformatted($"{(w.LastAverage > 0 ? w.LastAverage.ToString("N0") : "-")} / {w.LastVelocity:0.#}");
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Average sale price and units sold per day, for the same area (Universalis estimate).");
                }
                ImGui.TableNextColumn();
                if (ImGui.SmallButton("edit")) StartEdit(w);
                ImGui.SameLine();
                if (ImGui.SmallButton("x"))
                {
                    c.Watches.Remove(w);
                    if (editingId == w.Id) CancelEdit();
                    changed = true;
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        // Add or edit a watch
        ImGui.Spacing();
        ImGui.Separator();
        var editing = editingId == null ? null : c.Watches.FirstOrDefault(x => x.Id == editingId);
        if (editingId != null && editing == null) CancelEdit();
        ImGui.TextUnformatted(editing == null ? "Add a watch" : $"Edit watch: {editing.ItemName}{(editing.Hq ? " (HQ)" : "")}");
        // Searchable drop-down: click it, type, pick.
        ImGui.SetNextItemWidth(320);
        if (ImGui.BeginCombo("Item##mkitem", marketPick?.Name ?? "Choose a market board item...", ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##mksearch", "Type at least 3 letters...", ref marketSearch, 64);
            if (marketSearch != marketLastSearch)
            {
                marketLastSearch = marketSearch;
                marketHits = marketSearch.Trim().Length < 3 ? new() : MarketWatch.Search(marketSearch.Trim());
            }
            if (marketSearch.Trim().Length < 3) ImGui.TextDisabled("Type at least 3 letters.");
            else if (marketHits.Count == 0) ImGui.TextDisabled("No market board item found.");
            foreach (var h in marketHits)
            {
                if (ImGui.Selectable($"{h.Name}##mk{h.Id}", marketPick?.Id == h.Id))
                {
                    if (marketPick?.Id != h.Id) newHq = false;
                    marketPick = h;
                    ImGui.CloseCurrentPopup();
                }
            }
            if (marketHits.Count >= 30) ImGui.TextDisabled("More results; type more letters.");
            ImGui.EndCombo();
        }
        if (marketPick != null)
        {
            var pick = marketPick.Value;
            if (pick.CanBeHq) ImGui.Checkbox("HQ only", ref newHq);
            ImGui.SetNextItemWidth(260);
            ImGui.Combo("Where", ref newScope, ScopeNames, ScopeNames.Length);
            ImGui.SetNextItemWidth(260);
            ImGui.Combo("Condition", ref newCondition, ConditionNames, ConditionNames.Length);
            var watchOnly = newCondition == (int)WatchCondition.WatchOnly;
            if (!watchOnly)
            {
                ImGui.SetNextItemWidth(140);
                ImGui.InputInt(newCondition == (int)WatchCondition.BelowPercentOfAverage ? "% of average" : "gil", ref newValue);
            }
            if (newValue < 0) newValue = 0;
            var ok = watchOnly || (newValue > 0 && (newCondition != (int)WatchCondition.BelowPercentOfAverage || newValue <= 1000));
            if (!ok) ImGui.BeginDisabled();
            if (ImGui.Button(editing == null ? "Add watch" : "Save changes"))
            {
                var w = editing ?? new PriceWatch();
                w.ItemId = pick.Id;
                w.ItemName = pick.Name;
                w.Hq = pick.CanBeHq && newHq;
                w.Scope = (MarketScope)newScope;
                w.Condition = (WatchCondition)newCondition;
                w.Value = watchOnly ? 0 : newValue;
                // New rules: forget the last alert so a match pings right away.
                w.LastPing = null;
                w.LastPingPrice = 0;
                if (editing == null) c.Watches.Add(w);
                CancelEdit();
                changed = true;
                Plugin.Market.CheckSoon();
            }
            if (!ok) ImGui.EndDisabled();
            if (editing != null)
            {
                ImGui.SameLine();
                if (ImGui.Button("Cancel")) CancelEdit();
            }
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Market settings"))
        {
            changed |= IntSetting("Minutes between checks", c.MarketIntervalMinutes, 2, 60, v => c.MarketIntervalMinutes = v);
            changed |= IntSetting("Minutes before the same watch alerts again", c.MarketCooldownMinutes, 0, 120, v => c.MarketCooldownMinutes = v);
            var se = Math.Clamp(c.MarketSound, 0, 16);
            ImGui.SetNextItemWidth(200);
            if (ImGui.BeginCombo("Alert sound", SoundNames[se]))
            {
                for (var i = 0; i < SoundNames.Length; i++)
                {
                    if (ImGui.Selectable(SoundNames[i], i == se))
                    {
                        c.MarketSound = i;
                        changed = true;
                        MarketWatch.PlaySound(i); // hear what you picked
                    }
                    if (i == se) ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            if (c.MarketSound == 0) ImGui.BeginDisabled();
            if (ImGui.SmallButton("Preview")) MarketWatch.PlaySound(c.MarketSound);
            if (c.MarketSound == 0) ImGui.EndDisabled();
        }
        ImGui.TextDisabled("Market data by Universalis (universalis.app).");
        return changed;
    }

    private const int NearFullSlots = 10;
    private static bool sortByFree;
    private static readonly HashSet<ulong> expanded = new();

    /// <summary>
    /// Read-only overview as one compact table: a row per retainer with a fill bar and its biggest
    /// categories; click a row for the full list. Optional sorting by free slots (fewest first).
    /// </summary>
    private static void DrawOverview(CharacterConfig ch, List<(ulong Id, string Name)> retainers)
    {
        ImGui.TextWrapped("Contents per category are from the last LunaSort run or scan. Used slots are live when the game has them " +
                          "(after the retainer list has been opened this session). Click a row for details.");
        ScanButton("overview");
        ImGui.SameLine();
        ImGui.Checkbox("Sort by free slots (fullest first)", ref sortByFree);
        ImGui.Spacing();

        var live = LiveUsedSlots();
        var rows = new List<(ulong Id, string Name, int Index, RetainerOverview? O, int Used, int Total)>();
        for (var i = 0; i < retainers.Count; i++)
        {
            var (id, name) = retainers[i];
            ch.Overview.TryGetValue(id, out var o);
            var total = o?.TotalSlots > 0 ? o.TotalSlots : 175;
            var usedNow = live.TryGetValue(id, out var l) ? l : o?.UsedSlots ?? -1;
            rows.Add((id, name, i, o, usedNow, total));
        }
        var ordered = sortByFree
            ? rows.OrderBy(r => r.Used < 0 ? int.MaxValue : r.Total - r.Used).ThenBy(r => r.Index).ToList()
            : rows;

        // Gil and market listings: live when the game has them, else as last seen at the bell.
        var market = new Dictionary<ulong, (long Gil, int Listings, long Expire, bool Known)>();
        foreach (var (id, _) in retainers)
        {
            var lv = RetainerMarket.Live(id);
            if (lv != null) market[id] = (lv.Value.Gil, lv.Value.Listings, lv.Value.Expire, true);
            else if (ch.Market.TryGetValue(id, out var m)) market[id] = (m.Gil, m.ListingCount, m.MarketExpire, true);
            else market[id] = (0, 0, 0, false);
        }
        if (market.Values.Any(v => v.Known))
        {
            ImGui.TextUnformatted($"Gil on retainers: {market.Values.Sum(v => v.Gil):N0}   Listings: {market.Values.Sum(v => v.Listings)}");
            ImGui.Spacing();
        }

        if (ImGui.BeginTable("##overview", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn("Slots", ImGuiTableColumnFlags.WidthStretch, 1.4f);
            ImGui.TableSetupColumn("Gil", ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn("Market", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Biggest categories", ImGuiTableColumnFlags.WidthStretch, 2.4f);
            ImGui.TableHeadersRow();

            foreach (var r in ordered)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var open = expanded.Contains(r.Id);
                if (ImGui.Selectable($"{(open ? "v" : ">")} {r.Name}##row{r.Id}", open, ImGuiSelectableFlags.SpanAllColumns))
                {
                    if (open) expanded.Remove(r.Id); else expanded.Add(r.Id);
                }

                ImGui.TableNextColumn();
                if (r.Used < 0)
                {
                    ImGui.TextDisabled("not scanned yet");
                }
                else
                {
                    var free = r.Total - r.Used;
                    var nearly = free < NearFullSlots;
                    if (nearly) ImGui.PushStyleColor(ImGuiCol.PlotHistogram, new Vector4(0.9f, 0.45f, 0.15f, 1f));
                    ImGui.ProgressBar(r.Used / (float)r.Total, new Vector2(-1, 0), $"{r.Used}/{r.Total} ({free} free)");
                    if (nearly) ImGui.PopStyleColor();
                }

                var mk = market[r.Id];
                ImGui.TableNextColumn();
                if (!mk.Known) ImGui.TextDisabled("-");
                else ImGui.TextUnformatted(mk.Gil.ToString("N0"));
                ImGui.TableNextColumn();
                if (!mk.Known) ImGui.TextDisabled("open the bell");
                else if (mk.Listings == 0) ImGui.TextDisabled("nothing listed");
                else
                {
                    var (txt, urgent) = ExpiryText(mk.Expire);
                    var line = $"{mk.Listings}/{RetainerMarket.MarketSlots}{(txt.Length > 0 ? ", " + txt : "")}";
                    if (urgent) ImGui.TextColored(new Vector4(0.95f, 0.5f, 0.4f, 1f), line); else ImGui.TextUnformatted(line);
                }

                ImGui.TableNextColumn();
                if (r.O == null)
                {
                    ImGui.TextDisabled("scan once");
                }
                else
                {
                    var top = r.O.SlotsByCategory.Where(kv => kv.Key != "(not sorted)")
                        .OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{kv.Key} {kv.Value}");
                    ImGui.TextUnformatted(string.Join(", ", top));
                }

                if (open)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    if (r.O != null) ImGui.TextDisabled($"Scanned {r.O.Updated:g}");
                    ImGui.TableNextColumn();
                    ImGui.TableNextColumn();
                    ImGui.TableNextColumn();
                    if (ch.Market.TryGetValue(r.Id, out var lm) && lm.ListingsScanned != null)
                        foreach (var l in lm.Listings)
                            ImGui.TextUnformatted($"{l.ItemName}{(l.Hq ? " HQ" : "")} x{l.Quantity} @ {l.UnitPrice:N0}");
                    ImGui.TableNextColumn();
                    foreach (var (cat, n) in (r.O?.SlotsByCategory ?? new()).OrderByDescending(kv => kv.Value))
                        ImGui.TextUnformatted($"{cat}: {n} slot{(n == 1 ? "" : "s")}");
                }
            }
            ImGui.EndTable();
        }

        DrawRoomCheck(ch, retainers, rows.ToDictionary(r => r.Id, r => (r.Used, r.Total, r.O)));
    }

    /// <summary>
    /// Room check (estimate, from the last run's contents): per category, the slots it uses across all
    /// retainers against the room on the retainers in its list (their slots minus what other categories
    /// and unsorted items use there). Also: per retainer, the slots planned for it as first choice.
    /// </summary>
    private static void DrawRoomCheck(CharacterConfig ch, List<(ulong Id, string Name)> retainers,
        Dictionary<ulong, (int Used, int Total, RetainerOverview? O)> info)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("Room check");
        if (info.Values.Any(v => v.O == null))
        {
            ImGui.TextDisabled("Run LunaSort once (all retainers get scanned) to see whether your categories fit.");
            return;
        }
        ImGui.TextDisabled("Estimate from the last run. Red = this category doesn't fit on the retainers in its list.");

        var last = retainers[^1].Id;
        var name = retainers.ToDictionary(r => r.Id, r => r.Name);
        int CatOn(ulong id, string cat) => info[id].O!.SlotsByCategory.GetValueOrDefault(cat);

        var firstChoice = retainers.ToDictionary(r => r.Id, r => CatOn(r.Id, "(not sorted)"));
        var anyRed = false;
        if (ImGui.BeginTable("##roomcheck", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthStretch, 1.4f);
            ImGui.TableSetupColumn("Needs / room", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Retainers", ImGuiTableColumnFlags.WidthStretch, 2.2f);
            ImGui.TableHeadersRow();
            foreach (var cat in Categories.All)
            {
                if (cat.IsGear && !Plugin.Config.SortGear) continue;
                if (cat.SinglesOnly && !Plugin.Config.SortSingles) continue;
                var needs = retainers.Sum(r => CatOn(r.Id, cat.Name));
                if (needs == 0) continue;
                var list = ch.EffectiveList(cat).Where(info.ContainsKey).Distinct().ToList();
                var staysPut = list.Count == 0 && (cat.IsGear || cat.SinglesOnly);
                if (!cat.IsGear && !cat.SinglesOnly && !list.Contains(last)) list.Add(last);
                if (!staysPut && list.Count > 0) firstChoice[list[0]] += needs;

                var room = list.Sum(id => info[id].Total - (info[id].O!.UsedSlots - CatOn(id, cat.Name)));
                var red = !staysPut && needs > room;
                anyRed |= red;

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(cat.Name);
                ImGui.TableNextColumn();
                var txt = staysPut ? $"{needs} (stays put)" : $"{needs} / {Math.Max(0, room)}";
                if (red) ImGui.TextColored(new Vector4(1f, 0.35f, 0.3f, 1f), txt); else ImGui.TextUnformatted(txt);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(staysPut ? "-" : string.Join(", ", list.Select(id => name[id])));
            }
            ImGui.EndTable();
        }
        if (!anyRed) ImGui.TextDisabled("Every category fits on its retainers (estimate).");

        // Retainers asked to hold more as first choice than they can.
        foreach (var (id, load) in firstChoice)
        {
            var total = info[id].Total;
            if (load > total)
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f),
                    $"{name[id]} is first choice for {load} slots but holds {total}; the rest spills to the next retainer in each list.");
        }
    }

    /// <summary>"ends in 12d" / "ends in 5h" / "ended"; urgent under 2 days.</summary>
    private static (string Text, bool Urgent) ExpiryText(long unix)
    {
        if (unix <= 0) return ("", false);
        var left = DateTimeOffset.FromUnixTimeSeconds(unix) - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) return ("ended", true);
        var t = left.TotalDays >= 1 ? $"ends in {(int)left.TotalDays}d" : $"ends in {Math.Max(1, (int)left.TotalHours)}h";
        return (t, left.TotalDays < 2);
    }

    /// <summary>Used slots per retainer from the game's retainer list data, without opening anything.</summary>
    private static Dictionary<ulong, int> LiveUsedSlots()
    {
        var d = new Dictionary<ulong, int>();
        var count = GameUi.RetainerCount();
        for (var i = 0; i < count; i++)
        {
            var r = GameUi.RetainerBySortedIndex(i);
            if (r != null) d[r->RetainerId] = r->ItemCount;
        }
        return d;
    }

    /// <summary>"Scan retainers" button: reads every retainer without moving anything.</summary>
    private static void ScanButton(string id)
    {
        var busy = Plugin.IsBusy;
        if (busy) ImGui.BeginDisabled();
        if (ImGui.Button($"Scan retainers (no moves)##{id}")) Plugin.StartRun(true);
        if (busy) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Opens every retainer once and records what is there. Nothing is moved. Open the retainer list at a summoning bell first.");
    }

    private LayoutSuggest.Result? suggestion;
    private bool confirmApply;

    /// <summary>"Suggest a layout": a preview of retainer lists worked out from the overview data, applied only on request.</summary>
    private bool DrawSuggest(CharacterConfig ch, List<(ulong Id, string Name)> retainers)
    {
        if (!ImGui.CollapsingHeader("Suggest a layout##suggesthdr")) return false;
        ImGui.Indent();
        ImGui.TextWrapped($"LunaSort works out retainer lists from what your retainers held at the last run: groups stay together on neighbouring " +
                          $"retainers, each retainer keeps {LayoutSuggest.FreeSlotsPerRetainer} slots free" +
                          (retainers.Count >= LayoutSuggest.OverflowFromRetainerCount ? $", and {retainers[^1].Name} stays free for overflow." : "."));
        ScanButton("suggesttop");
        ImGui.SameLine();
        if (ImGui.Button(suggestion == null ? "Work out a layout##suggestbtn" : "Work it out again##suggestbtn"))
        {
            suggestion = LayoutSuggest.Build(ch, retainers);
            confirmApply = false;
            Plugin.Log.Info($"[LunaSort] Layout suggestion: {(suggestion.Problem ?? $"{suggestion.CategoryLists.Count} categories, about {suggestion.EstimatedMoves} moves")}");
        }

        var changed = false;
        var r = suggestion;
        if (r != null)
        {
            string Name(ulong id) => retainers.FirstOrDefault(x => x.Id == id).Name ?? "?";
            if (r.Problem != null)
            {
                ImGui.TextColored(new Vector4(0.95f, 0.6f, 0.3f, 1f), r.Problem);
            }
            else
            {
                if (ImGui.BeginTable("##suggest", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
                {
                    ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                    ImGui.TableSetupColumn("Slots", ImGuiTableColumnFlags.WidthStretch, 0.5f);
                    ImGui.TableSetupColumn("Goes to", ImGuiTableColumnFlags.WidthStretch, 2f);
                    ImGui.TableHeadersRow();
                    foreach (var cat in Categories.All.Where(c => r.SlotsPerCategory.ContainsKey(c.Name)))
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{cat.Name}");
                        ImGui.SameLine();
                        ImGui.TextDisabled($"({cat.Group})");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(r.SlotsPerCategory[cat.Name].ToString());
                        ImGui.TableNextColumn();
                        var to = r.CategoryLists.TryGetValue(cat.Name, out var l) ? string.Join(" > ", l.Select(Name)) : "";
                        if (r.DoesNotFit.Contains(cat.Name))
                            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.35f, 1f), (to.Length > 0 ? to + ", rest: " : "") + "doesn't fit, overflow");
                        else ImGui.TextUnformatted(to);
                    }
                    ImGui.EndTable();
                }
                ImGui.Spacing();
                foreach (var (id, name) in retainers)
                {
                    if (r.OverflowRetainer == id) { ImGui.TextDisabled($"{name}: overflow / catch-all"); continue; }
                    ImGui.TextUnformatted($"{name}: {r.Planned[id]} of {r.Room[id]} slots planned");
                }
                ImGui.TextUnformatted($"The first run after applying moves about {r.EstimatedMoves} stacks (estimate).");

                if (!confirmApply)
                {
                    if (ImGui.Button("Apply this layout")) confirmApply = true;
                    ImGui.SameLine();
                    if (ImGui.Button("Discard")) suggestion = null;
                }
                else
                {
                    ImGui.TextColored(new Vector4(0.95f, 0.6f, 0.3f, 1f), "This replaces your current retainer lists for these categories.");
                    if (ImGui.Button("Yes, replace my lists"))
                    {
                        LayoutSuggest.Apply(ch, r);
                        suggestion = null;
                        confirmApply = false;
                        changed = true;
                        Plugin.Chat.Print("[LunaSort] New layout applied. Run /lsort run at a bell to sort.");
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel")) confirmApply = false;
                }
            }
        }
        ImGui.Unindent();
        return changed;
    }

    private bool DrawSetup(CharacterConfig ch, List<(ulong Id, string Name)> retainers)
    {
        var last = retainers[^1];
        ImGui.TextWrapped($"Pick which retainers each item type goes to, in order. Items fill the first retainer until it is full, then the next. " +
                          $"Types with no list, and overflow, go to your last retainer: {last.Name}.");
        ImGui.TextDisabled("A category's own list wins over its group's list. Crystals are never sorted.");
        if (Plugin.Config.SortGear || Plugin.Config.SortSingles)
            ImGui.TextDisabled("Gear and non-stacking items in a category without a list stay where they are.");
        ImGui.Spacing();

        var changed = DrawSuggest(ch, retainers);
        ImGui.Spacing();
        foreach (var group in Categories.Groups)
        {
            if (group == Categories.GearGroup && !Plugin.Config.SortGear) continue;
            if (Categories.All.Where(c => c.Group == group).All(c => c.SinglesOnly) && !Plugin.Config.SortSingles) continue;
            if (!ImGui.CollapsingHeader(group)) continue;
            if (group == Categories.GearGroup)
                ImGui.TextDisabled("Gear with materia melded or a glamour applied is never moved. Gear types without a list stay where they are.");
            ImGui.PushID(group);
            ImGui.Indent();

            changed |= ListEditor("Whole group", ch.GroupRetainers, group, retainers, null);
            ImGui.Separator();
            foreach (var cat in Categories.All.Where(c => c.Group == group && (!c.SinglesOnly || Plugin.Config.SortSingles)))
            {
                var fallback = ch.GroupRetainers.TryGetValue(group, out var g) && g.Count > 0 ? "uses group list"
                    : cat.IsGear || cat.SinglesOnly ? "stays where it is"
                    : Plugin.Config.SortSingles ? $"→ {last.Name} (non-stacking: stays)" : $"→ {last.Name}";
                changed |= ListEditor(cat.Name, ch.CategoryRetainers, cat.Name, retainers, fallback);
            }

            ImGui.Unindent();
            ImGui.PopID();
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Never move these items"))
        {
            ImGui.Indent();
            changed |= ExcludeEditor(ch);
            ImGui.Unindent();
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Run settings"))
        {
            var c = Plugin.Config;
            var gear = c.SortGear;
            if (ImGui.Checkbox("Sort gear too (weapons & tools, armour, accessories)", ref gear)) { c.SortGear = gear; changed = true; }
            var singles = c.SortSingles;
            if (ImGui.Checkbox("Sort non-stacking items too (furniture, minions, outfits, airship parts...)", ref singles)) { c.SortSingles = singles; changed = true; }
            var combine = c.CombineStacksFully;
            if (ImGui.Checkbox("Combine partial stacks fully (600 + 600 -> 999 + 201)", ref combine)) { c.CombineStacksFully = combine; changed = true; }
            changed |= IntSetting("Bag slots to keep free", c.KeepFreeBagSlots, 0, 100, v => c.KeepFreeBagSlots = v);
            changed |= IntSetting("Tries per move", c.MoveRetries, 1, 10, v => c.MoveRetries = v);
            changed |= IntSetting("Wait per try (ms)", c.MoveTimeoutMs, 1000, 30000, v => c.MoveTimeoutMs = v);
            changed |= IntSetting("Skips before the run stops", c.MaxSkipsPerRun, 1, 50, v => c.MaxSkipsPerRun = v);
            changed |= IntSetting("Delay between actions (ms)", c.BaseDelayMs, 150, 3000, v => c.BaseDelayMs = v);
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Commands: /lsort run (with the retainer list open), /lsort stop");

        return changed;
    }

    private string excludeSearch = "";
    private string lastSearch = "";
    private List<(uint Id, string Name)> searchHits = new();

    private bool ExcludeEditor(CharacterConfig ch)
    {
        var changed = false;
        ImGui.TextWrapped("LunaSort never moves these items on this character (NQ and HQ). Type at least 3 letters to search.");
        ImGui.SetNextItemWidth(260);
        ImGui.InputTextWithHint("##exsearch", "Search item name...", ref excludeSearch, 64);

        if (excludeSearch != lastSearch)
        {
            lastSearch = excludeSearch;
            searchHits = excludeSearch.Trim().Length < 3 ? new() : SearchItems(excludeSearch.Trim());
        }

        foreach (var (id, name) in searchHits)
        {
            if (ch.ExcludedItems.Contains(id)) continue;
            if (ImGui.Selectable($"+ {name}##ex{id}")) { ch.ExcludedItems.Add(id); changed = true; }
        }
        if (searchHits.Count >= 30) ImGui.TextDisabled("More results; type more letters.");

        ImGui.Spacing();
        if (ch.ExcludedItems.Count == 0) ImGui.TextDisabled("No items excluded.");
        foreach (var id in ch.ExcludedItems.OrderBy(i => Inventory.Meta(i).Name).ToList())
        {
            ImGui.PushID((int)id);
            if (ImGui.SmallButton("x")) { ch.ExcludedItems.Remove(id); changed = true; }
            ImGui.SameLine();
            ImGui.TextUnformatted(Inventory.Meta(id).Name);
            ImGui.PopID();
        }
        return changed;
    }

    /// <summary>Items of a kind LunaSort sorts, whose name contains the text (max 30).</summary>
    private static List<(uint, string)> SearchItems(string text)
    {
        var hits = new List<(uint, string)>();
        foreach (var row in Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>())
        {
            var name = row.Name.ExtractText();
            if (name.Length == 0 || !name.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Inventory.Meta(row.RowId).Sortable) continue;
            hits.Add((row.RowId, name));
            if (hits.Count >= 30) break;
        }
        return hits;
    }

    private static bool IntSetting(string label, int value, int min, int max, Action<int> set)
    {
        var v = value;
        ImGui.SetNextItemWidth(120);
        if (!ImGui.InputInt(label, ref v)) return false;
        set(Math.Clamp(v, min, max));
        return true;
    }

    private static bool ListEditor(string label, Dictionary<string, List<ulong>> store, string key,
        List<(ulong Id, string Name)> retainers, string? emptyHint)
    {
        var changed = false;
        if (!store.TryGetValue(key, out var list)) store[key] = list = new List<ulong>();
        var names = retainers.ToDictionary(r => r.Id, r => r.Name);

        ImGui.PushID(label);
        ImGui.TextUnformatted(label);
        ImGui.SameLine(200);

        if (list.Count == 0 && emptyHint != null)
        {
            ImGui.TextDisabled(emptyHint);
            ImGui.SameLine();
        }

        for (var i = 0; i < list.Count; i++)
        {
            ImGui.PushID(i);
            var n = names.TryGetValue(list[i], out var nm) ? nm : "(unknown)";
            ImGui.TextUnformatted($"{i + 1}. {n}");
            ImGui.SameLine();
            if (i > 0 && ImGui.SmallButton("<")) { (list[i - 1], list[i]) = (list[i], list[i - 1]); changed = true; }
            ImGui.SameLine();
            if (i < list.Count - 1 && ImGui.SmallButton(">")) { (list[i + 1], list[i]) = (list[i], list[i + 1]); changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("x")) { list.RemoveAt(i); changed = true; ImGui.PopID(); break; }
            ImGui.SameLine();
            ImGui.PopID();
        }

        var available = retainers.Where(r => !list.Contains(r.Id)).ToList();
        if (available.Count > 0)
        {
            ImGui.SetNextItemWidth(130);
            if (ImGui.BeginCombo("##add", "+ add"))
            {
                foreach (var r in available)
                {
                    if (ImGui.Selectable(r.Name)) { list.Add(r.Id); changed = true; }
                }
                ImGui.EndCombo();
            }
        }
        else
        {
            ImGui.NewLine();
        }

        ImGui.PopID();
        return changed;
    }
}
