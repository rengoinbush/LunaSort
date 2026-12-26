using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace LunaSort;

/// <summary>
/// Runs the whole shopping route by itself:
/// 1. housing merchant in the Goblet (walked to with vnavmesh), one shop window at a time;
/// 2. every world on the route: Lifestream's "/li &lt;world&gt; mb" (travel + walk to the Ul'dah market board + open it), then buy;
/// 3. back to your home world.
/// When the bags fill up it pauses; Continue carries on where it stopped.
/// </summary>
public sealed unsafe class RouteRun : IDisposable
{
    private sealed class Step
    {
        public long Until;
        public Func<bool>? Cond;
        public long Deadline;
    }

    // Goblet housing merchant (ENpcResident 1005641), from the Level sheet: territory 341.
    private const uint GobletTerritory = 341;
    private const uint GobletMerchant = 1005641;
    private static readonly Vector3 GobletMerchantPos = new(-616.747f, 0f, -692.938f);
    private const uint MarketBoardObject = 2000442;   // the Ul'dah board Lifestream's "mb" walks to

    public bool IsRunning { get; private set; }
    public bool Paused { get; private set; }
    public string Status { get; private set; } = "";
    public List<string> Notes { get; } = new();

    private readonly ShopPlan plan;
    private readonly CharacterConfig ch;
    private readonly BuyResult mb = new();
    private readonly NpcBuyResult npc = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private IEnumerator<Step>? flow;
    private Step? current;
    private bool stopRequested;
    private BuyRun? mbRun;
    private NpcBuyRun? npcRun;

    public RouteRun(ShopPlan plan, CharacterConfig ch)
    {
        this.plan = plan;
        this.ch = ch;
    }

    private long Now => clock.ElapsedMilliseconds;

    public static string? CheckCanStart(ShopPlan? plan)
    {
        if (plan == null || (!plan.ToBuy.Any() && !plan.FromNpc.Any())) return "Make a plan with something to buy first.";
        if (!plan.PricesLoaded) return "Wait for the prices to load.";
        if (!Lifestream.IsAvailable()) return "Needs the Lifestream plugin for travelling.";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "You're in combat.";
        if (Inventory.FreeSlots(Inventory.PlayerBags) < 1 + BuyRun.KeepFree) return "Your bags are full.";
        return null;
    }

    public void Start()
    {
        IsRunning = true;
        foreach (var l in plan.ToBuy.Where(l => l.RouteWorld == 0))
            mb.NoneListedHere.Add(($"{l.ListName}: {l.Need}", "none listed in your region under the limits"));
        foreach (var l in plan.Lines.Where(l => !l.Marketable && l.NpcShop == null && l.Need > 0)) mb.NotOnMarket.Add($"{l.ListName}: {l.Need}");
        mb.NotFound.AddRange(plan.NotFound);
        flow = Flow().GetEnumerator();
        Plugin.Framework.Update += Tick;
        Say("Shopping route started. Use /lsort stop to stop.");
    }

    public void RequestStop()
    {
        stopRequested = true;
        mbRun?.RequestStop();
        npcRun?.RequestStop();
        Lifestream.Abort();
        Vnavmesh.Stop();
        if (Paused) End("stopped by you");
    }

    public void Continue()
    {
        if (!Paused) return;
        if (Inventory.FreeSlots(Inventory.PlayerBags) < 1 + BuyRun.KeepFree)
        {
            Plugin.Chat.PrintError("[LunaSort] Your bags are still full.");
            return;
        }
        Paused = false;
        Say("Continuing the route.");
    }

    public void Dispose()
    {
        mbRun?.Dispose();
        npcRun?.Dispose();
        End("plugin unloaded");
    }

    private void Say(string msg)
    {
        Plugin.Chat.Print($"[LunaSort] {msg}");
        Plugin.Log.Info($"[LunaSort] route: {msg}");
    }

    private void Note(string msg)
    {
        Notes.Add(msg);
        Say(msg);
    }

    private void End(string? reason)
    {
        if (!IsRunning) return;
        IsRunning = false;
        Paused = false;
        Plugin.Framework.Update -= Tick;
        flow?.Dispose();
        flow = null;
        Status = reason == null ? "Route finished." : $"Route stopped: {reason}.";
        Say(reason == null
            ? $"Route finished: {mb.Bought.Count + npc.Bought.Count} item(s) bought for {mb.Spent + npc.Spent:N0} gil. See the Buy tab."
            : $"Route stopped ({reason}). Items bought so far stay counted; make the plan again to carry on later.");
    }

    private void Tick(IFramework _)
    {
        try
        {
            if (stopRequested && mbRun is not { IsRunning: true } && npcRun is not { IsRunning: true }) { End("stopped by you"); return; }
            if (!Paused && Plugin.Condition[ConditionFlag.InCombat]) { RequestStop(); End("combat started"); return; }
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
            Plugin.Log.Error(e, "[LunaSort] Route failed.");
            End($"error: {e.Message}");
        }
    }

    private Step Delay(int ms) => new() { Until = Now + ms };
    private Step WaitFor(Func<bool> cond, long timeoutMs) => new() { Cond = cond, Deadline = Now + timeoutMs };
    private Step WaitForever(Func<bool> cond) => new() { Cond = cond, Deadline = long.MaxValue };

    private IEnumerable<Step> PauseForBags(string where)
    {
        Paused = true;
        Status = $"Paused at {where}: bags full. Empty some bag slots, then press Continue (or /lsort continue).";
        Say(Status);
        yield return WaitForever(() => !Paused || stopRequested);
        Status = "";
    }

    // ---------- flow ----------

    private IEnumerable<Step> Flow()
    {
        // 1. Housing merchant.
        if (plan.FromNpc.Any())
        {
            if (!Vnavmesh.IsAvailable()) Note("vnavmesh isn't loaded, so the housing merchant is skipped; buy those in the Buy tab yourself.");
            else foreach (var s in Merchant()) yield return s;
            if (stopRequested) yield break;
        }

        // 2. Market board worlds.
        var stops = plan.Route.Count > 0 ? plan.Route.ToList()
            : new List<RouteStop> { new() { WorldId = plan.WorldId, World = plan.World } };
        foreach (var stop in stops)
        {
            while (plan.ToBuyOn(stop.WorldId).Any(l => l.RouteWorld != 0 || plan.Route.Count == 0) && !stopRequested)
            {
                Status = $"Going to the market board on {stop.World}…";
                var reached = false;
                foreach (var s in GoToMarketBoard(stop, ok => reached = ok)) yield return s;
                if (stopRequested) yield break;
                if (!reached) { Note($"Couldn't get to the market board on {stop.World}; its items are left over."); break; }

                Status = $"Buying on {stop.World}…";
                mbRun = new BuyRun(plan, ch, mb);
                var why = BuyRun.CheckCanStart(plan);
                if (why != null) { Note($"{stop.World}: {why}"); break; }
                mbRun.Start();
                yield return WaitForever(() => !mbRun.IsRunning);
                var reason = mb.Stopped;
                CloseMarketBoard();
                if (reason == BuyRun.BagsFull)
                {
                    foreach (var s in PauseForBags(stop.World)) yield return s;
                    continue;   // same world again
                }
                if (reason != null) { End(reason); yield break; }
                break;
            }
            if (stopRequested) yield break;
        }

        // 3. Home.
        var home = Plugin.PlayerState.HomeWorld;
        if (home.IsValid && BuyRun.CurrentWorld != home.RowId)
        {
            Status = "Going back to your home world…";
            if (Lifestream.ChangeWorld(home.RowId))
                foreach (var s in WaitForLifestream(900_000)) yield return s;
        }
    }

    private IEnumerable<Step> WaitForLifestream(long timeoutMs)
    {
        yield return WaitFor(Lifestream.IsBusy, 10_000);
        yield return WaitFor(() => !Lifestream.IsBusy() && !Plugin.Condition[ConditionFlag.BetweenAreas] && Plugin.Objects.LocalPlayer != null, timeoutMs);
        yield return Delay(1500);
    }

    private IEnumerable<Step> GoToMarketBoard(RouteStop stop, Action<bool> done)
    {
        if (BuyRun.CurrentWorld == stop.WorldId && GameUi.IsReady("ItemSearch")) { done(true); yield break; }
        CloseMarketBoard();
        var cmd = BuyRun.CurrentWorld == stop.WorldId ? "mb" : $"{stop.World} mb";
        Lifestream.Command(cmd);
        foreach (var s in WaitForLifestream(900_000)) yield return s;
        yield return WaitFor(() => GameUi.IsReady("ItemSearch"), 8000);
        if (!GameUi.IsReady("ItemSearch") && BuyRun.CurrentWorld == stop.WorldId)
        {
            // Lifestream walked us there but didn't open it: try once ourselves.
            Interact(MarketBoardObject, 8f);
            yield return WaitFor(() => GameUi.IsReady("ItemSearch"), 6000);
        }
        done(GameUi.IsReady("ItemSearch") && BuyRun.CurrentWorld == stop.WorldId);
    }

    private IEnumerable<Step> Merchant()
    {
        Status = "Going to the housing merchant in the Goblet…";
        if (Plugin.ClientState.TerritoryType != GobletTerritory)
        {
            Lifestream.Command("goblet 1 1");
            foreach (var s in WaitForLifestream(300_000)) yield return s;
        }
        if (Plugin.ClientState.TerritoryType != GobletTerritory)
        {
            Note("Couldn't get to the Goblet; the housing merchant items are left over.");
            yield break;
        }
        var walked = false;
        foreach (var s in WalkToMerchant(ok => walked = ok)) yield return s;
        if (!walked) yield break;

        var byShop = plan.FromNpc.GroupBy(l => HousingMerchant.Find(l.ItemId)?.ShopId ?? 0).Where(g => g.Key != 0).ToList();
        foreach (var g in byShop)
        {
            while (g.Any(l => l.Need > 0) && !stopRequested)
            {
                var shopName = Plugin.Data.GetExcelSheet<GilShop>().GetRowOrDefault(g.Key)?.Name.ExtractText() ?? "";
                Status = $"Housing merchant: {shopName}…";
                var opened = false;
                foreach (var s in OpenShop(g.Key, ok => opened = ok)) yield return s;
                if (!opened) { Note($"Couldn't open \"{shopName}\" at the housing merchant."); break; }

                npcRun = new NpcBuyRun(plan, npc);
                if (NpcBuyRun.CheckCanStart(plan) is { } why) { Note($"{shopName}: {why}"); CloseShop(); break; }
                npcRun.Start();
                yield return WaitForever(() => !npcRun.IsRunning);
                var reason = npc.Stopped;
                CloseShop();
                yield return Delay(1000);
                if (reason == BuyRun.BagsFull)
                {
                    foreach (var s in PauseForBags("the housing merchant")) yield return s;
                    if (stopRequested) yield break;
                    if (Plugin.ClientState.TerritoryType != GobletTerritory)
                    {
                        Lifestream.Command("goblet 1 1");
                        foreach (var s in WaitForLifestream(300_000)) yield return s;
                    }
                    walked = false;
                    foreach (var s in WalkToMerchant(ok => walked = ok)) yield return s;
                    if (!walked) yield break;
                    continue;
                }
                if (reason != null && reason != "the shop window was closed") { End(reason); yield break; }
                break;
            }
        }
        CloseMenus();
        yield return Delay(800);
    }

    private IEnumerable<Step> WalkToMerchant(Action<bool> done)
    {
        if (Distance(GobletMerchantPos) < 4f) { done(true); yield break; }
        yield return WaitFor(Vnavmesh.IsReady, 180_000);
        if (!Vnavmesh.IsReady()) { Note("vnavmesh wasn't ready; the housing merchant items are left over."); done(false); yield break; }
        Vnavmesh.MoveCloseTo(GobletMerchantPos, 2.5f);
        yield return WaitFor(() => Distance(GobletMerchantPos) < 4f, 90_000);
        Vnavmesh.Stop();
        var ok = Distance(GobletMerchantPos) < 6f;
        if (!ok) Note("Couldn't walk to the housing merchant; its items are left over.");
        done(ok);
    }

    private IEnumerable<Step> OpenShop(uint shopId, Action<bool> done)
    {
        var targets = MenuTargets(shopId);
        for (var attempt = 0; attempt < 2 && !GameUi.IsReady(NpcBuyRun.ShopAddon); attempt++)
        {
            if (!AnyMenuOpen())
            {
                Interact(GobletMerchant, 8f);
                yield return WaitFor(() => AnyMenuOpen() || GameUi.IsReady(GameUi.Talk), 5000);
            }
            for (var level = 0; level < 4 && !GameUi.IsReady(NpcBuyRun.ShopAddon); level++)
            {
                if (GameUi.IsReady(GameUi.Talk)) { GameUi.ClickTalk(); yield return Delay(600); continue; }
                if (!ClickMenu(targets)) break;
                yield return WaitFor(() => GameUi.IsReady(NpcBuyRun.ShopAddon) || AnyMenuOpen(), 2500);
                yield return Delay(400);
            }
            if (!GameUi.IsReady(NpcBuyRun.ShopAddon)) { CloseMenus(); yield return Delay(800); }
        }
        yield return WaitFor(() => GameUi.IsReady(NpcBuyRun.ShopAddon), 1500);
        done(GameUi.IsReady(NpcBuyRun.ShopAddon));
    }

    /// <summary>Menu texts that lead to a shop: the shop's own name, and the names of topic menus that contain it.</summary>
    private static List<string> MenuTargets(uint shopId)
    {
        var list = new List<string>();
        var shop = Plugin.Data.GetExcelSheet<GilShop>().GetRowOrDefault(shopId);
        if (shop != null) list.Add(shop.Value.Name.ExtractText());
        foreach (var t in Plugin.Data.GetExcelSheet<TopicSelect>())
            if (t.Shop.Any(r => r.RowId == shopId))
                list.Add(t.Name.ExtractText());
        return list.Where(x => x.Length > 0).Distinct().ToList();
    }

    // ---------- pointer helpers (kept out of the iterators) ----------

    private static float Distance(Vector3 p)
    {
        var me = Plugin.Objects.LocalPlayer;
        return me == null ? float.MaxValue : Vector3.Distance(me.Position, p);
    }

    private static bool Interact(uint baseId, float maxDistance)
    {
        var me = Plugin.Objects.LocalPlayer;
        if (me == null) return false;
        var obj = Plugin.Objects.Where(o => o.BaseId == baseId && o.IsTargetable)
            .OrderBy(o => Vector3.Distance(o.Position, me.Position)).FirstOrDefault();
        if (obj == null || Vector3.Distance(obj.Position, me.Position) > maxDistance) return false;
        TargetSystem.Instance()->InteractWithObject((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address, true);
        return true;
    }

    private static readonly string[] MenuAddons = [GameUi.SelectString, "SelectIconString"];

    private static bool AnyMenuOpen() => MenuAddons.Any(GameUi.IsReady);

    private static bool ClickMenu(List<string> targets)
    {
        foreach (var name in MenuAddons)
        {
            var a = GameUi.Get(name);
            if (!GameUi.IsReady(a)) continue;
            var menu = name == GameUi.SelectString
                ? &((AddonSelectString*)a)->PopupMenu.PopupMenu
                : &((AddonSelectIconString*)a)->PopupMenu.PopupMenu;
            // Prefer the shop itself, then a topic that contains it.
            foreach (var target in targets)
                for (var i = 0; i < menu->EntryCount; i++)
                {
                    var entry = GameUi.ReadCString((byte*)menu->EntryNames[i].Value);
                    if (entry.Equals(target, StringComparison.OrdinalIgnoreCase))
                    {
                        GameUi.Fire(a, true, i);
                        return true;
                    }
                }
        }
        return false;
    }

    private static void CloseMenus()
    {
        foreach (var name in MenuAddons)
        {
            var a = GameUi.Get(name);
            if (GameUi.IsReady(a)) a->Close(true);
        }
    }

    private static void CloseShop()
    {
        var a = GameUi.Get(NpcBuyRun.ShopAddon);
        if (GameUi.IsReady(a)) a->Close(true);
    }

    private static void CloseMarketBoard()
    {
        foreach (var name in new[] { "ItemSearchResult", "ItemSearch" })
        {
            var a = GameUi.Get(name);
            if (GameUi.IsReady(a)) a->Close(true);
        }
    }
}
