using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace LunaSort;

/// <summary>What a buying run did; every list can be copied as "Name: count" lines.</summary>
public sealed class BuyResult
{
    public List<string> Bought { get; } = new();
    public List<string> NotOnMarket { get; } = new();
    public List<(string Line, string Note)> NoneListedHere { get; } = new();
    public List<string> Over1M { get; } = new();
    public List<string> TooExpensive { get; } = new();
    public List<string> Short { get; } = new();
    public List<string> NotFound { get; } = new();
    public List<string> Extra { get; } = new();
    public List<(string Line, string Note)> PriceRose { get; } = new();
    public long Spent { get; set; }
    public string? Stopped { get; set; }
    public DateTime Finished { get; set; }
}

/// <summary>
/// Buys a shopping plan on the market board that is open in game, item by item: search by name, open the
/// item's listings, pick the cheapest listings that cover what's still needed (within the limits), and buy
/// them one by one with the game's own purchase request. Runs on Framework.Update only while active.
/// You can only buy on the world you're on; anything not bought ends up on a list to copy.
/// </summary>
public sealed unsafe class BuyRun : IDisposable
{
    private sealed class Step
    {
        public long Until;
        public Func<bool>? Cond;
        public long Deadline;
        public bool Ok;
    }

    public static BuyResult? Last { get; private set; }
    public bool IsRunning { get; private set; }
    public string Progress { get; private set; } = "";

    private readonly ShopPlan plan;
    private readonly CharacterConfig ch;
    private readonly BuyResult result;
    private readonly bool addNotes;
    private readonly bool routeMode;

    private IEnumerable<ShopLine> Here() =>
        plan.ToBuyOn(world).Where(l => !routeMode || ((l.RouteWorld != 0 || plan.Route.Count == 0) && !l.FailedWorlds.Contains(world)));
    private uint world;

    public const string BagsFull = "your bags are full";
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Random rng = new();
    private IEnumerator<Step>? flow;
    private Step? current;
    private bool stopRequested;
    private bool waitingForPurchase;
    private uint purchasedItem;
    private uint purchasedQty;
    private RunLog? log;

    private const int MaxRefreshes = 2;
    private const long ListingWaitMs = 8000;
    private const long PurchaseWaitMs = 6000;

    /// <param name="into">Collect results here (the shopping route shares one result for all worlds).</param>
    public BuyRun(ShopPlan plan, CharacterConfig ch, BuyResult? into = null)
    {
        this.plan = plan;
        this.ch = ch;
        result = into ?? new BuyResult();
        routeMode = into != null;
        addNotes = into == null || (into.Bought.Count == 0 && into.NotOnMarket.Count == 0 && into.NotFound.Count == 0);
    }

    public BuyResult Result => result;

    public static uint CurrentWorld => Plugin.PlayerState.CurrentWorld.IsValid ? Plugin.PlayerState.CurrentWorld.RowId : 0;
    public static int KeepFree => Math.Max(0, Plugin.Config.BuyKeepFreeSlots);

    private long Now => clock.ElapsedMilliseconds;

    public static string? CheckCanStart(ShopPlan? plan)
    {
        if (plan == null || !plan.ToBuy.Any()) return "Make a plan with something to buy first.";
        var here = CurrentWorld;
        if (!plan.ToBuyOn(here).Any())
        {
            var next = plan.Route.FirstOrDefault(r => plan.ToBuyOn(r.WorldId).Any());
            return next != null ? $"Nothing on the route for this world; next is {next.World}." : "Nothing on the route for this world.";
        }
        if (!GameUi.IsReady("ItemSearch")) return "Open the market board first (the item search window).";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "You're in combat.";
        if (Inventory.FreeSlots(Inventory.PlayerBags) < 1 + KeepFree) return KeepFree > 0 ? $"Your bags are full (keeping {KeepFree} free)." : "Your bags are full.";
        return null;
    }

    public void Start()
    {
        log = new RunLog();
        var ver = typeof(BuyRun).Assembly.GetName().Version?.ToString(3) ?? "?";
        world = CurrentWorld;
        var here = Here().ToList();
        log.Info($"LunaSort v{ver} ({(Plugin.PluginInterface.IsTesting ? "testing" : "stable")} channel). Buying on {ShopList.WorldName(world)} (plan made on {plan.World}).");
        log.Info($"This world: {here.Count} item(s), estimated {here.Sum(l => l.EstimatedCost):N0} gil. Limits: {ShopList.MaxUnitPrice:N0} gil per item, {ShopList.MaxTimesAverage}x average, {Plugin.Config.PriceDriftPercent}% over plan.");
        if (addNotes)
        {
            foreach (var l in plan.Lines.Where(l => !l.Marketable && l.NpcShop == null && l.Need > 0)) result.NotOnMarket.Add($"{l.ListName}: {l.Need}");
            result.NotFound.AddRange(plan.NotFound);
        }
        Plugin.MarketBoard.ItemPurchased += OnItemPurchased;
        IsRunning = true;
        flow = Flow().GetEnumerator();
        Plugin.Framework.Update += Tick;
        Say("Buying started. Use /lsort stop to stop.");
    }

    public void RequestStop()
    {
        stopRequested = true;
        Say("Stopping after the current purchase…");
    }

    public void Dispose() => End(null);

    private void Say(string msg)
    {
        Plugin.Chat.Print($"[LunaSort] {msg}");
        log?.Info(msg);
    }

    private void OnItemPurchased(IMarketBoardPurchase p)
    {
        purchasedItem = p.CatalogId;
        purchasedQty = p.ItemQuantity;
    }

    private void End(string? reason)
    {
        if (!IsRunning) return;
        IsRunning = false;
        Plugin.Framework.Update -= Tick;
        Plugin.MarketBoard.ItemPurchased -= OnItemPurchased;
        flow?.Dispose();
        flow = null;
        result.Stopped = reason;
        result.Finished = DateTime.Now;
        Last = result;
        var bought = result.Bought.Count;
        if (reason == BagsFull)
            Say($"Paused: {reason}. Empty some bag slots, then press Continue in the Buy tab (or /lsort continue). It carries on where it stopped.");
        else Say(reason == null
            ? $"Buying done: {bought} item(s) bought for {result.Spent:N0} gil. See the Buy tab for what was skipped."
            : $"Buying stopped ({reason}): {bought} item(s) bought for {result.Spent:N0} gil. See the Buy tab.");
        log?.Dispose();
        log = null;
    }

    private void Tick(IFramework _)
    {
        try
        {
            if (!waitingForPurchase)
            {
                if (stopRequested) { End("stopped by you"); return; }
                if (Plugin.Condition[ConditionFlag.InCombat]) { End("combat started"); return; }
                if (!GameUi.IsReady("ItemSearch") && !GameUi.IsReady("ItemSearchResult")) { End("the market board was closed"); return; }
            }
            if (current != null)
            {
                if (current.Cond == null) { if (Now < current.Until) return; }
                else if (current.Cond()) current.Ok = true;
                else if (Now < current.Deadline) return;
                current = null;
            }
            if (flow == null) return;
            if (!flow.MoveNext()) { End(null); return; }
            current = flow.Current;
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "[LunaSort] Buying failed.");
            End($"error: {e.Message}");
        }
    }

    private Step Delay(int ms) => new() { Until = Now + ms };
    private Step Jitter(int min, int max) => Delay(rng.Next(min, max));
    private Step WaitFor(Func<bool> cond, long timeoutMs) => new() { Cond = cond, Deadline = Now + timeoutMs };

    // ---------- flow ----------

    private IEnumerable<Step> Flow()
    {
        var lines = Here().ToList();
        var estimate = lines.Sum(l => l.EstimatedCost);
        var spentBefore = result.Spent;
        for (var n = 0; n < lines.Count; n++)
        {
            var line = lines[n];
            var need = line.Need;
            Progress = $"{n + 1}/{lines.Count}: {line.ItemName}";
            log?.Info($"--- {line.ItemName} (#{line.ItemId}): want {line.Wanted}, have {line.Owned}, buy {need}.");

            // 1. Search the item and open its listings.
            var opened = false;
            foreach (var s in OpenListings(line, ok => opened = ok)) yield return s;
            if (!opened)
            {
                result.NoneListedHere.Add(($"{line.ListName}: {need}", ElsewhereNote(line)));
                log?.Info("Not found in the search, or no listings came in.");
                line.FailedWorlds.Add(world);
                line.Stale = true;
                continue;
            }

            var refreshes = 0;
            var bought = 0;
            while (need - bought > 0)
            {
                var all = ReadListings(line.ItemId);
                log?.Info($"  {ListingCount()} listing(s) on the board, {all.Count} usable (not on a mannequin or sold as a set).");
                if (all.Count == 0)
                {
                    log?.Info(bought == 0 ? "  Nothing to buy: the listings Universalis showed are gone." : "  No more listings.");
                    if (bought == 0) result.NoneListedHere.Add(($"{line.ListName}: {need}", ElsewhereNote(line)));
                    else result.Short.Add($"{line.ListName}: {need - bought}");
                    break;
                }
                var underLimits = all.Where(o => ShopList.Allowed(o.UnitPrice, line.AverageSale)).ToList();
                var maxUnit = line.RouteMaxUnit > 0 ? (long)line.RouteMaxUnit * (100 + Math.Max(0, Plugin.Config.PriceDriftPercent)) / 100 : long.MaxValue;
                var allowed = underLimits.Where(o => o.UnitPrice <= maxUnit).ToList();
                if (allowed.Count == 0 && underLimits.Count > 0)
                {
                    result.PriceRose.Add(($"{line.ListName}: {need - bought}", $"now {underLimits.Min(o => o.UnitPrice):N0} each, plan counted on up to {line.RouteMaxUnit:N0}"));
                    log?.Info($"Skipped: price went up (cheapest {underLimits.Min(o => o.UnitPrice):N0}, plan {line.RouteMaxUnit:N0}).");
                    break;
                }
                if (allowed.Count == 0)
                {
                    var under1M = all.Any(o => o.UnitPrice <= ShopList.MaxUnitPrice);
                    if (!under1M) result.Over1M.Add($"{line.ListName}: {need - bought}");
                    else result.TooExpensive.Add($"{line.ListName}: {need - bought}");
                    log?.Info($"Skipped: cheapest {all.Min(o => o.UnitPrice):N0} gil (average {line.AverageSale:N0}).");
                    break;
                }

                var chosen = ShopList.Choose(allowed, need - bought);
                var failed = false;
                foreach (var offer in chosen)
                {
                    // Safety checks before every purchase.
                    if (Gil() < offer.Total) { NotePartial(line, bought); End("not enough gil"); yield break; }
                    if (Inventory.FreeSlots(Inventory.PlayerBags) < 1 + KeepFree) { NotePartial(line, bought); End(BagsFull); yield break; }
                    if (estimate > 0 && result.Spent - spentBefore + offer.Total > estimate * 3 / 2 + 50_000)
                    {
                        End($"spending would go well over the estimate ({estimate:N0} gil)");
                        yield break;
                    }

                    var ok = false;
                    foreach (var s in Buy(line, offer, r => ok = r)) yield return s;
                    if (!ok) { failed = true; break; }
                    bought += (int)offer.Quantity;
                    line.BoughtOnMb += (int)offer.Quantity;
                    result.Spent += offer.Total;
                    yield return Jitter(900, 1500);
                    if (need - bought <= 0) break;
                }
                if (!failed) break;

                // A listing was gone or the purchase didn't register: fetch fresh listings and try again.
                if (++refreshes > MaxRefreshes)
                {
                    result.Short.Add($"{line.ListName}: {need - bought}");
                    break;
                }
                var again = false;
                foreach (var s in OpenListings(line, ok => again = ok, refresh: true)) yield return s;
                if (!again) { result.Short.Add($"{line.ListName}: {need - bought}"); break; }
            }

            line.Stale = true;
            if (bought < need) line.FailedWorlds.Add(world);
            if (bought > 0) result.Bought.Add($"{line.ListName}: {bought}");
            if (bought > need) result.Extra.Add($"{line.ListName}: {bought - need}");
            if (bought > 0 && bought < need && !result.Short.Any(x => x.StartsWith(line.ListName + ":")))
                result.Short.Add($"{line.ListName}: {need - bought}");
            yield return Jitter(1200, 2000);
        }
    }

    private void NotePartial(ShopLine line, int bought)
    {
        if (bought > 0) result.Bought.Add($"{line.ListName}: {bought}");
    }

    private string ElsewhereNote(ShopLine l) =>
        l.CheapestElsewhere > 0 ? $"cheapest in your data center: {ShopList.WorldName(l.CheapestElsewhereWorld)}, {l.CheapestElsewhere:N0} gil each" : "";

    // ---------- market board steps ----------

    private static AgentItemSearch* Agent => AgentItemSearch.Instance();
    private static InfoProxyItemSearch* Proxy => Agent == null ? null : Agent->InfoProxyItemSearch;

    /// <summary>Search by name, click the matching result, wait until its listings are in.</summary>
    private IEnumerable<Step> OpenListings(ShopLine line, Action<bool> done, bool refresh = false)
    {
        CloseResult();
        yield return Jitter(400, 700);

        int index = -1;
        for (var attempt = 0; attempt < 2 && index < 0; attempt++)
        {
            if (!RunSearch(line.ItemName)) { done(false); yield break; }
            var found = -1;
            yield return WaitFor(() => (found = ResultIndex(line.ItemId)) >= 0, 5000);
            index = found;
            if (index < 0) log?.Info($"Search for '{line.ItemName}' didn't show the item (attempt {attempt + 1}). {DescribeResults()}");
        }
        if (index < 0) { done(false); yield break; }

        // The window can list results in a different order than the game's item list (e.g. "Bluecap Mushroom Lamp"
        // before "Mushroom Lamp"), so check which item actually opened and try the other lines if it's the wrong one.
        var count = ResultCount();
        var order = new List<int> { index };
        order.AddRange(Enumerable.Range(0, Math.Min(count, 10)).Where(i => i != index));
        var opened = false;
        foreach (var i in order)
        {
            CloseResult();
            if (i != index) yield return Jitter(300, 500);
            if (!ClickResult(i)) break;
            yield return WaitFor(() => OpenedItem() == line.ItemId, 4000);
            var got = OpenedItem();
            if (got == line.ItemId)
            {
                log?.Info($"Opened listings for {line.ItemName} (result {i} of {count}).");
                opened = true;
                break;
            }
            log?.Info($"  Result {i} opened item #{got}, not #{line.ItemId}; trying the next line.");
        }
        if (!opened)
        {
            log?.Info($"Couldn't open {line.ItemName} from the search results. {DescribeResults()}");
            done(false);
            yield break;
        }

        // Wait for listings of this item, then until they stop changing (they arrive in pages of 10).
        var start = Now;
        if (refresh) yield return Delay(1500);
        yield return WaitFor(() => GameUi.IsReady("ItemSearchResult") && ListingsFor(line.ItemId) > 0, 4000);
        if (ListingsFor(line.ItemId) == 0)
        {
            // No listings, or they're slow: give it the rest of the time.
            yield return WaitFor(() => ListingsFor(line.ItemId) > 0, Math.Max(0, ListingWaitMs - (Now - start)));
            if (ListingsFor(line.ItemId) == 0) { log?.Info("  No listings came in for this item."); done(true); yield break; } // opened, nothing listed
        }
        var lastCount = -1;
        var stableSince = Now;
        yield return WaitFor(() =>
        {
            var c = ListingCount();
            if (c != lastCount) { lastCount = c; stableSince = Now; }
            return Now - stableSince >= 1200;
        }, 6000);
        done(true);
    }

    private static int ListingsFor(uint itemId)
    {
        var p = Proxy;
        if (p == null || p->SearchItemId != itemId || p->ListingCount == 0) return 0;
        return p->Listings[0].ItemId == itemId ? (int)p->ListingCount : 0;
    }

    private static bool RunSearch(string name)
    {
        var addon = (AddonItemSearch*)GameUi.Get("ItemSearch");
        if (addon == null) return false;
        addon->SearchText.SetString(name);
        if (addon->SearchTextInput != null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
            fixed (byte* p = bytes) addon->SearchTextInput->SetText(p);
        }
        addon->RunSearch(false);
        return true;
    }

    /// <summary>Index of the item in the search results (results can include similar names).</summary>
    private static int ResultIndex(uint itemId)
    {
        var addon = (AddonItemSearch*)GameUi.Get("ItemSearch");
        var a = Agent;
        if (addon == null || a == null || addon->ResultsList == null || addon->ResultsList->ListLength == 0) return -1;
        var len = addon->ResultsList->ListLength;
        if (a->ItemBuffer != null)
            for (var i = 0; i < Math.Min(len, (int)a->ItemCount); i++)
                if (a->ItemBuffer[i] == itemId) return i;
        for (var i = 0; i < Math.Min(len, (int)a->ListingPageItemCount); i++)
            if (a->ListingPageItemIds[i] == itemId) return i;
        return -1;
    }

    private static int ResultCount()
    {
        var addon = (AddonItemSearch*)GameUi.Get("ItemSearch");
        return addon == null || addon->ResultsList == null ? 0 : addon->ResultsList->ListLength;
    }

    /// <summary>The item whose listings the market board is showing or loading (0 = none).</summary>
    private static uint OpenedItem()
    {
        var p = Proxy;
        return p == null ? 0 : p->SearchItemId;
    }

    private static string DescribeResults()
    {
        var a = Agent;
        if (a == null) return "";
        var buf = a->ItemBuffer == null ? "" : string.Join(",", Enumerable.Range(0, (int)Math.Min(a->ItemCount, 10)).Select(i => a->ItemBuffer[i]));
        var page = string.Join(",", Enumerable.Range(0, (int)Math.Min(a->ListingPageItemCount, 10)).Select(i => a->ListingPageItemIds[i]));
        return $"Result ids: [{buf}] page: [{page}]";
    }

    private static void CloseResult()
    {
        var r = GameUi.Get("ItemSearchResult");
        if (r != null && r->IsVisible) r->Close(true);
    }

    /// <summary>Live listings of the item, skipping mannequins and sets.</summary>
    private List<Offer> ReadListings(uint itemId)
    {
        var list = new List<Offer>();
        var p = Proxy;
        if (p == null || p->SearchItemId != itemId) return list;
        for (var i = 0; i < Math.Min((int)p->ListingCount, p->Listings.Length); i++)
        {
            ref var l = ref p->Listings[i];
            if (l.ItemId != itemId || l.Quantity == 0 || l.IsMannequin || l.IsSellingAsSet) continue;
            list.Add(new Offer(l.ListingId, l.UnitPrice, l.Quantity, l.TotalTax));
        }
        return list;
    }

    /// <summary>Buy one listing by its id; done(true) once the game confirms the purchase.</summary>
    private IEnumerable<Step> Buy(ShopLine line, Offer offer, Action<bool> done)
    {
        var before = CountInBags(line.ItemId);
        purchasedItem = 0;
        purchasedQty = 0;
        log?.Info($"Buy {line.ItemName} x{offer.Quantity} at {offer.UnitPrice:N0} (+{offer.Tax:N0} tax) = {offer.Total:N0} gil.");
        var sent = SendPurchase(offer.ListingId);
        if (sent != null)
        {
            log?.Info($"  {sent}");
            done(false);
            yield break;
        }
        waitingForPurchase = true;
        yield return WaitFor(() => purchasedItem == line.ItemId || CountInBags(line.ItemId) >= before + offer.Quantity, PurchaseWaitMs);
        waitingForPurchase = false;
        var after = CountInBags(line.ItemId);
        var ok = purchasedItem == line.ItemId || after >= before + offer.Quantity;
        log?.Info(ok ? $"  bought (now {after} in bags and armoury)." : "  no confirmation; the listing may have been sold.");
        done(ok);
    }

    // ---------- pointer helpers (kept out of the iterators) ----------

    private static long Gil() => InventoryManager.Instance()->GetGil();

    private static int CountInBags(uint itemId)
    {
        var im = InventoryManager.Instance();
        return im->GetInventoryItemCount(itemId) + im->GetInventoryItemCount(itemId, true);
    }

    private static int ListingCount()
    {
        var p = Proxy;
        return p == null ? 0 : (int)p->ListingCount;
    }

    private static bool ClickResult(int index)
    {
        var addon = (AddonItemSearch*)GameUi.Get("ItemSearch");
        if (addon == null || addon->ResultsList == null) return false;
        addon->ResultsList->DispatchItemEvent(index, AtkEventType.ListItemClick);
        return true;
    }

    /// <summary>Send the game's purchase request for a listing; returns null when sent, else why not.</summary>
    private static string? SendPurchase(ulong listingId)
    {
        var p = Proxy;
        if (p == null) return "the market board data isn't available.";
        for (var i = 0; i < Math.Min((int)p->ListingCount, p->Listings.Length); i++)
        {
            if (p->Listings[i].ListingId != listingId) continue;
            var target = (MarketBoardListing*)Unsafe.AsPointer(ref p->Listings[i]);
            if (!p->SetLastPurchasedItem(target)) return "the game didn't accept the listing.";
            return p->SendPurchaseRequestPacket() ? null : "the game refused the purchase request.";
        }
        return "the listing is gone.";
    }
}
