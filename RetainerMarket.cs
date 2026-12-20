using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;

namespace LunaSort;

/// <summary>One item a retainer has up on the market board.</summary>
[Serializable]
public class MarketListing
{
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public int Quantity { get; set; }
    public bool Hq { get; set; }
    public long UnitPrice { get; set; }
}

/// <summary>A listing that disappeared between two visits while the retainer's gil grew enough to cover it.</summary>
[Serializable]
public class RetainerSale
{
    public ulong RetainerId { get; set; }
    public string RetainerName { get; set; } = "";
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public int Quantity { get; set; }
    public bool Hq { get; set; }
    public long UnitPrice { get; set; }
    /// <summary>Sold some time between these two moments (last visit that still showed it, visit that noticed it).</summary>
    public DateTime SoldAfter { get; set; }
    public DateTime NoticedAt { get; set; }
}

/// <summary>Market state per retainer, as last seen at the summoning bell.</summary>
[Serializable]
public class RetainerMarketInfo
{
    public long Gil { get; set; }
    public int ListingCount { get; set; }
    /// <summary>Unix time when the retainer's listings run out (0 = nothing listed / unknown).</summary>
    public long MarketExpire { get; set; }
    public DateTime Updated { get; set; }

    /// <summary>The listings and the gil at the last visit that could read them (used to spot sales).</summary>
    public List<MarketListing> Listings { get; set; } = new();
    public long ListingsGil { get; set; }
    public DateTime? ListingsScanned { get; set; }
}

/// <summary>
/// Read-only: records gil, listings and expiry per retainer when the retainer list opens, and the
/// listings of a retainer when you open it, and works out what sold between two visits.
/// Uses addon events only (no per-frame work). Written for LunaSort; the idea follows AetherLove's
/// market desk, whose code (AGPL) is not copied.
/// </summary>
public sealed class RetainerMarket : IDisposable
{
    public const int MarketSlots = 20;
    public const int SalesKept = 200;
    /// <summary>Market tax is up to 5%; allow a little slack on top.</summary>
    private const double MinNetShare = 0.93;

    public RetainerMarket()
    {
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "RetainerList", OnRetainerList);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectString", OnRetainerOpened);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "RetainerSellList", OnRetainerOpened);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRefresh, "RetainerSellList", OnRetainerOpened);
    }

    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(OnRetainerList);
        Plugin.AddonLifecycle.UnregisterListener(OnRetainerOpened);
    }

    private void OnRetainerList(AddonEvent type, AddonArgs args)
    {
        try { if (CaptureRoster()) Plugin.SaveConfig(); }
        catch (Exception e) { Plugin.Log.Warning(e, "[LunaSort] Reading the retainer list failed."); }
    }

    private void OnRetainerOpened(AddonEvent type, AddonArgs args)
    {
        try
        {
            var a = CaptureRoster();
            var b = CaptureActiveRetainer();
            if (a || b) Plugin.SaveConfig();
        }
        catch (Exception e) { Plugin.Log.Warning(e, "[LunaSort] Reading retainer listings failed."); }
    }

    /// <summary>Live gil / listing count / expiry for a retainer, or null when the game has no data yet.</summary>
    public static unsafe (long Gil, int Listings, long Expire)? Live(ulong retainerId)
    {
        var count = GameUi.RetainerCount();
        for (var i = 0; i < count; i++)
        {
            var r = GameUi.RetainerBySortedIndex(i);
            if (r != null && r->RetainerId == retainerId) return (r->Gil, r->MarketItemCount, r->MarketExpire);
        }
        return null;
    }

    /// <summary>Gil, listing count and expiry of every retainer (available once the retainer list was opened).</summary>
    private static unsafe bool CaptureRoster()
    {
        var ch = Plugin.CurrentCharacter;
        if (ch == null) return false;
        var count = GameUi.RetainerCount();
        var changed = false;
        for (var i = 0; i < count; i++)
        {
            var r = GameUi.RetainerBySortedIndex(i);
            if (r == null || r->RetainerId == 0) continue;
            ch.KnownRetainers[r->RetainerId] = r->NameString;
            var m = Info(ch, r->RetainerId);
            m.Gil = r->Gil;
            m.ListingCount = r->MarketItemCount;
            m.MarketExpire = r->MarketExpire;
            m.Updated = DateTime.Now;
            changed = true;
        }
        return changed;
    }

    private static RetainerMarketInfo Info(CharacterConfig ch, ulong id)
    {
        if (!ch.Market.TryGetValue(id, out var m)) ch.Market[id] = m = new RetainerMarketInfo();
        return m;
    }

    /// <summary>Listings of the retainer that is open now; compares with the last visit to find sales.</summary>
    private static unsafe bool CaptureActiveRetainer()
    {
        var ch = Plugin.CurrentCharacter;
        if (ch == null) return false;
        var order = ItemOrderModule.Instance();
        if (order == null || order->ActiveRetainerId == 0) return false;
        var id = order->ActiveRetainerId;
        if (GameUi.LastSelectedRetainerId() != id) return false; // still switching retainers
        var live = Live(id);
        if (live == null) return false;

        var inv = InventoryManager.Instance();
        if (inv == null) return false;
        var container = inv->GetInventoryContainer(InventoryType.RetainerMarket);
        if (container == null || !container->IsLoaded) return false;

        var items = Plugin.Data.GetExcelSheet<Item>();
        var fresh = new List<MarketListing>();
        for (var slot = 0; slot < Math.Min(MarketSlots, (int)container->Size); slot++)
        {
            var it = container->GetInventorySlot(slot);
            if (it == null || it->ItemId == 0 || it->Quantity <= 0) continue;
            var price = (long)inv->GetRetainerMarketPrice((short)slot);
            if (price <= 0) continue;
            var itemId = it->ItemId;
            fresh.Add(new MarketListing
            {
                ItemId = itemId,
                ItemName = items.GetRowOrDefault(itemId)?.Name.ExtractText() is { Length: > 0 } n ? n : $"#{itemId}",
                Quantity = it->Quantity,
                Hq = it->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality),
                UnitPrice = price,
            });
        }
        // The game says how many are listed; if the container doesn't match yet, it hasn't loaded.
        if (fresh.Count != live.Value.Listings) return false;

        var m = Info(ch, id);
        var name = ch.KnownRetainers.GetValueOrDefault(id, "");
        if (m.ListingsScanned != null) FindSales(ch, id, name, m, fresh, live.Value.Gil);
        m.Listings = fresh;
        m.ListingsGil = live.Value.Gil;
        m.ListingsScanned = DateTime.Now;
        m.Gil = live.Value.Gil;
        m.ListingCount = fresh.Count;
        m.MarketExpire = live.Value.Expire;
        m.Updated = DateTime.Now;
        return true;
    }

    /// <summary>
    /// A listing counts as sold when it is gone (not even repriced) and the retainer's gil grew by at
    /// least its price minus tax. Taken out by hand, or gil withdrawn in between, means no sale is logged.
    /// </summary>
    private static void FindSales(CharacterConfig ch, ulong id, string name, RetainerMarketInfo m,
        List<MarketListing> fresh, long gilNow)
    {
        var gain = gilNow - m.ListingsGil;
        if (gain <= 0) return;

        var left = new List<MarketListing>(fresh);
        var gone = new List<MarketListing>();
        // Same listing, then the same item and amount at a new price (repriced, not sold).
        foreach (var old in m.Listings)
        {
            var same = left.FirstOrDefault(l => l.ItemId == old.ItemId && l.Hq == old.Hq && l.Quantity == old.Quantity && l.UnitPrice == old.UnitPrice);
            if (same != null) { left.Remove(same); continue; }
            gone.Add(old);
        }
        foreach (var old in gone.ToList())
        {
            var repriced = left.FirstOrDefault(l => l.ItemId == old.ItemId && l.Hq == old.Hq && l.Quantity == old.Quantity);
            if (repriced != null) { left.Remove(repriced); gone.Remove(old); }
        }

        foreach (var old in gone.OrderByDescending(g => g.UnitPrice * g.Quantity))
        {
            var gross = old.UnitPrice * old.Quantity;
            if (gross <= 0 || gain < (long)(gross * MinNetShare)) continue;
            gain -= Math.Min(gain, (long)Math.Round(gross * 0.95));
            ch.Sales.Insert(0, new RetainerSale
            {
                RetainerId = id, RetainerName = name, ItemId = old.ItemId, ItemName = old.ItemName,
                Quantity = old.Quantity, Hq = old.Hq, UnitPrice = old.UnitPrice,
                SoldAfter = m.ListingsScanned ?? DateTime.Now, NoticedAt = DateTime.Now,
            });
            Plugin.Log.Info($"[LunaSort] Sale spotted: {name} sold {old.ItemName} x{old.Quantity} at {old.UnitPrice:N0}.");
        }
        if (ch.Sales.Count > SalesKept) ch.Sales.RemoveRange(SalesKept, ch.Sales.Count - SalesKept);
    }
}
