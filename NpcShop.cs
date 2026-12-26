using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace LunaSort;

/// <summary>
/// What the housing merchants sell. The shop ids are the gil shops reached from the "Housing Merchant"
/// NPCs in the game data (found by following ENpcBase → TopicSelect/PreHandler → GilShop).
/// The items in them are read from the game's GilShopItem sheet, so new items in those shops are picked up.
/// </summary>
public static class HousingMerchant
{
    public static readonly uint[] ShopIds =
    [
        262419, 262420, 262421,            // Furnishings (Exterior, Garden, Orchestrion) — one per city
        262654, 262655, 262656, 262657, 262658,  // Interior / Chairs, Beds / Tables, Food / Shelves, Rugs, Lighting / Other
        262690,                            // Garden, Orchestrion
        262952,                            // Partitions, Wall Decorations
        263170,                            // Phasmascapes
        263233,                            // Pillars, Decorations
    ];

    public readonly record struct Offer(uint ShopId, string ShopName, uint Price);

    private static Dictionary<uint, Offer>? items;

    /// <summary>Item id → the housing merchant shop that sells it and the NPC price.</summary>
    public static Dictionary<uint, Offer> Items()
    {
        if (items != null) return items;
        var d = new Dictionary<uint, Offer>();
        var shops = Plugin.Data.GetExcelSheet<GilShop>();
        var shopItems = Plugin.Data.GetSubrowExcelSheet<GilShopItem>();
        foreach (var id in ShopIds)
        {
            var shop = shops.GetRowOrDefault(id);
            if (shop == null || !shopItems.TryGetRow(id, out var rows)) continue;
            var name = shop.Value.Name.ExtractText();
            if (name.StartsWith("Purchase ", StringComparison.OrdinalIgnoreCase)) name = name[9..];
            foreach (var r in rows)
            {
                var it = r.Item.ValueNullable;
                if (it == null || r.Item.RowId == 0 || d.ContainsKey(r.Item.RowId)) continue;
                d[r.Item.RowId] = new Offer(id, name, it.Value.PriceMid);
            }
        }
        return items = d;
    }

    public static Offer? Find(uint itemId) => Items().TryGetValue(itemId, out var o) ? o : null;
}

public sealed class NpcBuyResult
{
    public List<string> Bought { get; } = new();
    public List<string> NotInThisShop { get; } = new();
    public long Spent { get; set; }
    public string? Stopped { get; set; }
    public DateTime Finished { get; set; }
}

/// <summary>
/// Buys the plan's housing merchant items from the gil shop window that is open in game.
/// One purchase at a time (at most 99, or one stack), checked against gil and bag space first,
/// and confirmed by the item count in the bags going up.
/// Shop window values (item count at 2, item ids from 441, buy callback 0/index/amount) follow ECommons' AddonMaster.Shop (MIT).
/// </summary>
public sealed unsafe class NpcBuyRun : IDisposable
{
    public const string ShopAddon = "Shop";
    private const int MaxPerPurchase = 99;

    private sealed class Step
    {
        public long Until;
        public Func<bool>? Cond;
        public long Deadline;
    }

    public static NpcBuyResult? Last { get; private set; }
    public bool IsRunning { get; private set; }
    public string Progress { get; private set; } = "";

    private readonly ShopPlan plan;
    private readonly NpcBuyResult result;
    public NpcBuyResult Result => result;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Random rng = new();
    private IEnumerator<Step>? flow;
    private Step? current;
    private bool stopRequested;
    private RunLog? log;

    public NpcBuyRun(ShopPlan plan, NpcBuyResult? into = null)
    {
        this.plan = plan;
        result = into ?? new NpcBuyResult();
    }

    private long Now => clock.ElapsedMilliseconds;

    public static string? CheckCanStart(ShopPlan? plan)
    {
        if (plan == null || !plan.FromNpc.Any()) return "Nothing in the plan comes from the housing merchant.";
        if (!GameUi.IsReady(ShopAddon)) return "Talk to a housing merchant and open one of its shop windows first.";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "You're in combat.";
        if (Inventory.FreeSlots(Inventory.PlayerBags) < 1 + BuyRun.KeepFree) return "Your bags are full.";
        if (!plan.FromNpc.Any(l => ShopIndex(l.ItemId) >= 0)) return "None of the plan's items are in this shop window; open another category.";
        return null;
    }

    public void Start()
    {
        log = new RunLog();
        var ver = typeof(NpcBuyRun).Assembly.GetName().Version?.ToString(3) ?? "?";
        log.Info($"LunaSort v{ver} ({(Plugin.PluginInterface.IsTesting ? "testing" : "stable")} channel). Buying from the housing merchant.");
        log.Info($"Shop window items: {string.Join(", ", ShopItemIds())}");
        IsRunning = true;
        flow = Flow().GetEnumerator();
        Plugin.Framework.Update += Tick;
        Say("Buying from the shop window. Use /lsort stop to stop.");
    }

    public void RequestStop() => stopRequested = true;

    public void Dispose() => End(null);

    private void Say(string msg)
    {
        Plugin.Chat.Print($"[LunaSort] {msg}");
        log?.Info(msg);
    }

    private void End(string? reason)
    {
        if (!IsRunning) return;
        IsRunning = false;
        Plugin.Framework.Update -= Tick;
        flow?.Dispose();
        flow = null;
        result.Stopped = reason;
        result.Finished = DateTime.Now;
        Last = result;
        if (reason == BuyRun.BagsFull)
            Say($"Paused: {reason}. Empty some bag slots, then press Continue in the Buy tab (or /lsort continue).");
        else Say(reason == null
            ? $"Shop buying done: {result.Bought.Count} item(s) for {result.Spent:N0} gil."
            : $"Shop buying stopped ({reason}): {result.Bought.Count} item(s) for {result.Spent:N0} gil.");
        log?.Dispose();
        log = null;
    }

    private void Tick(IFramework _)
    {
        try
        {
            if (stopRequested) { End("stopped by you"); return; }
            if (Plugin.Condition[ConditionFlag.InCombat]) { End("combat started"); return; }
            if (!GameUi.IsReady(ShopAddon) && !GameUi.IsReady(GameUi.SelectYesno)) { End("the shop window was closed"); return; }
            if (current != null)
            {
                if (current.Cond == null) { if (Now < current.Until) return; }
                else if (!current.Cond() && Now < current.Deadline) return;
                current = null;
            }
            if (flow == null) return;
            if (!flow.MoveNext()) { End(null); return; }
            current = flow.Current;
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "[LunaSort] Shop buying failed.");
            End($"error: {e.Message}");
        }
    }

    private Step Delay(int ms) => new() { Until = Now + ms };
    private Step WaitFor(Func<bool> cond, long timeoutMs) => new() { Cond = cond, Deadline = Now + timeoutMs };

    private IEnumerable<Step> Flow()
    {
        var lines = plan.FromNpc.ToList();
        for (var n = 0; n < lines.Count; n++)
        {
            var line = lines[n];
            var index = ShopIndex(line.ItemId);
            if (index < 0) { result.NotInThisShop.Add($"{line.ListName}: {line.Need}"); continue; }
            Progress = $"{n + 1}/{lines.Count}: {line.ItemName}";
            var price = ShopPrice(index);
            if (price == 0) price = line.NpcPrice;
            var stack = Math.Max(1u, Plugin.Data.GetExcelSheet<Item>().GetRowOrDefault(line.ItemId)?.StackSize ?? 1u);
            log?.Info($"--- {line.ItemName} (#{line.ItemId}) at index {index}, {price:N0} gil each, stack {stack}: buy {line.Need}.");
            var bought = 0;
            var want = line.Need;
            while (bought < want)
            {
                var qty = Math.Min(want - bought, (int)Math.Min(stack, MaxPerPurchase));
                var free = Inventory.FreeSlots(Inventory.PlayerBags) - BuyRun.KeepFree;
                if (stack == 1) qty = Math.Min(qty, free);
                if (qty <= 0 || free < 1) { if (bought > 0) result.Bought.Add($"{line.ListName}: {bought}"); End(BuyRun.BagsFull); yield break; }
                if (price > 0 && Gil() < (long)price * qty)
                {
                    qty = (int)Math.Min(qty, Gil() / price);
                    if (qty <= 0) { if (bought > 0) result.Bought.Add($"{line.ListName}: {bought}"); End("not enough gil"); yield break; }
                }

                var before = CountInBags(line.ItemId);
                log?.Info($"Buy x{qty} ({(long)price * qty:N0} gil).");
                if (!FireBuy(index, qty)) { End("the shop window wasn't ready"); yield break; }
                // Some purchases ask "Are you sure?" first; answer yes only to a dialog that appears right after our click.
                yield return WaitFor(() => CountInBags(line.ItemId) > before || GameUi.IsReady(GameUi.SelectYesno), 3000);
                if (CountInBags(line.ItemId) <= before && GameUi.IsReady(GameUi.SelectYesno))
                {
                    log?.Info("Confirm dialog: yes.");
                    GameUi.ClickYes();
                }
                yield return WaitFor(() => CountInBags(line.ItemId) >= before + qty, 5000);
                var got = CountInBags(line.ItemId) - before;
                if (got <= 0)
                {
                    log?.Info("  nothing arrived in the bags.");
                    End($"the purchase of {line.ItemName} didn't go through");
                    yield break;
                }
                bought += got;
                line.BoughtFromNpc += got;
                result.Spent += (long)price * got;
                log?.Info($"  got {got}.");
                yield return Delay(rng.Next(500, 900));
            }
            result.Bought.Add($"{line.ListName}: {bought}");
        }
    }

    // ---------- pointer helpers (kept out of the iterator) ----------

    private static long Gil() => InventoryManager.Instance()->GetGil();

    private static int CountInBags(uint itemId)
    {
        var im = InventoryManager.Instance();
        return im->GetInventoryItemCount(itemId) + im->GetInventoryItemCount(itemId, true);
    }

    private static uint Value(AtkUnitBase* a, int i)
    {
        if (a == null || i < 0 || i >= a->AtkValuesCount) return 0;
        var v = a->AtkValues[i];
        return v.Type switch
        {
            AtkValueType.UInt => v.UInt,
            AtkValueType.Int => (uint)Math.Max(0, v.Int),
            _ => 0,
        };
    }

    /// <summary>Item ids in the open shop window, in list order.</summary>
    public static List<uint> ShopItemIds()
    {
        var ids = new List<uint>();
        var a = GameUi.Get(ShopAddon);
        if (!GameUi.IsReady(a)) return ids;
        var count = (int)Math.Min(Value(a, 2), 300u);
        for (var i = 0; i < count; i++) ids.Add(Value(a, 441 + i));
        return ids;
    }

    public static int ShopIndex(uint itemId) => ShopItemIds().IndexOf(itemId);

    private static uint ShopPrice(int index) => Value(GameUi.Get(ShopAddon), 75 + index);

    private static bool FireBuy(int index, int qty)
    {
        var a = GameUi.Get(ShopAddon);
        if (!GameUi.IsReady(a)) return false;
        GameUi.Fire(a, true, 0, index, qty);
        return true;
    }
}
