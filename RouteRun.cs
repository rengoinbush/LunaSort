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
/// 1. housing merchant in Mist ward 1 (Lifestream there, then MappingTheRealm/vnavmesh to the merchant found nearby), one shop window at a time;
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

    // Mist (territory 339). The merchant's position is read live from the objects around you when you arrive;
    // the game data's Level positions for housing merchants are placeholders, not where they stand.
    private const uint MistTerritory = 339;
    private const string MistLifestream = "mist 1 1";
    /// <summary>ENpcResident ids named "Housing Merchant" (Mist, Goblet, Lavender Beds, Shirogane, Empyreum).</summary>
    public static readonly uint[] HousingMerchantNpcs = [1005634, 1005641, 1005648, 1019102, 1039488];
    private Vector3 merchantPos;
    /// <summary>Measured in game with /lsort where (Mist ward 1, merchant #1005634): used when the live lookup misses it.</summary>
    private static readonly Vector3 MistMerchantMeasured = new(-19.1f, 6.0f, 13.1f);
    private const uint MarketBoardObject = 2000442;   // the Ul'dah board Lifestream's "mb" walks to

    /// <summary>Extra rounds for items that fell short (Universalis can be hours behind).</summary>
    public const int MaxExtraRounds = 2;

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
    private RunLog? log;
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
        log = new RunLog();
        var ver = typeof(RouteRun).Assembly.GetName().Version?.ToString(3) ?? "?";
        log.Info($"LunaSort v{ver} ({(Plugin.PluginInterface.IsTesting ? "testing" : "stable")} channel). Shopping route.");
        log.Info($"Lifestream: {Lifestream.IsAvailable()}, walking: {(Vnavmesh.IsAvailable() ? Vnavmesh.Provider : "none")}. On {ShopList.WorldName(BuyRun.CurrentWorld)}, territory {Plugin.ClientState.TerritoryType}, at {Where()}.");
        log.Info($"Housing merchant items: {plan.FromNpc.Count()}. Route: {string.Join(" -> ", plan.Route.Select(r => $"{r.World} ({plan.ToBuyOn(r.WorldId).Count()})"))}.");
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
        if (log != null) log.Info(msg); else Plugin.Log.Info($"[LunaSort] route: {msg}");
    }

    private void Log(string msg) => log?.Info(msg);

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
        log?.Dispose();
        log = null;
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
            if (!Vnavmesh.IsAvailable()) Note($"{Vnavmesh.Problem()} The housing merchant is skipped; buy those in the Buy tab yourself.");
            else foreach (var s in Merchant()) yield return s;
            if (stopRequested) yield break;
        }

        // 2. Market board worlds, then up to MaxExtraRounds rounds for what's left (fresh prices, skipping worlds that fell short).
        for (var round = 0; round <= MaxExtraRounds && !stopRequested; round++)
        {
            if (round > 0)
            {
                var left = plan.ToBuy.Count();
                if (left == 0) break;
                Status = $"Round {round + 1}: fetching fresh prices for {left} item(s) that are still needed…";
                Say(Status);
                mb.NoneListedHere.Clear();
                mb.PriceRose.Clear();
                mb.Short.Clear();
                mb.Over1M.Clear();
                mb.TooExpensive.Clear();
                plan.PricesLoaded = false;
                plan.PriceProblem = null;
                var from = BuyRun.CurrentWorld;
                var task = System.Threading.Tasks.Task.Run(() => ShopList.LoadPricesAsync(plan, System.Threading.CancellationToken.None, from));
                yield return WaitFor(() => task.IsCompleted, 120_000);
                if (!task.IsCompleted || plan.PriceProblem != null)
                {
                    Note($"Couldn't fetch fresh prices for round {round + 1}: {plan.PriceProblem ?? "Universalis took too long"}.");
                    break;
                }
                Log($"Round {round + 1} route: {string.Join(" -> ", plan.Route.Select(r => $"{r.World} ({Pending(r.WorldId).Count()})"))}.");
            }

            var stops = plan.Route.Count > 0 ? plan.Route.ToList()
                : new List<RouteStop> { new() { WorldId = plan.WorldId, World = plan.World } };
            if (!stops.Any(st => Pending(st.WorldId).Any())) break;
            foreach (var stop in stops)
            {
                while (Pending(stop.WorldId).Any() && !stopRequested)
                {
                    Status = $"{(round > 0 ? $"Round {round + 1}: " : "")}going to the market board on {stop.World}…";
                    var reached = false;
                    foreach (var s in GoToMarketBoard(stop, ok => reached = ok)) yield return s;
                    if (stopRequested) yield break;
                    if (!reached)
                    {
                        Note($"Couldn't get to the market board on {stop.World}; its items are left over.");
                        foreach (var l in Pending(stop.WorldId).ToList()) l.FailedWorlds.Add(stop.WorldId);
                        break;
                    }

                    Status = $"{(round > 0 ? $"Round {round + 1}: " : "")}buying on {stop.World}…";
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
        }
        foreach (var l in plan.ToBuy.Where(l => l.RouteWorld == 0 || l.FailedWorlds.Contains(l.RouteWorld)))
            if (!mb.NoneListedHere.Any(x => x.Line.StartsWith(l.ListName + ":")) && !mb.PriceRose.Any(x => x.Line.StartsWith(l.ListName + ":")))
                mb.NoneListedHere.Add(($"{l.ListName}: {l.Need}", "no other world in your region had it under the limits"));

        // 3. Home.
        var home = Plugin.PlayerState.HomeWorld;
        if (home.IsValid && BuyRun.CurrentWorld != home.RowId)
        {
            Status = "Going back to your home world…";
            if (Lifestream.ChangeWorld(home.RowId))
                foreach (var s in WaitForLifestream(900_000)) yield return s;
        }
    }

    /// <summary>Items still to buy on a world this round (not ones that already fell short there).</summary>
    private IEnumerable<ShopLine> Pending(uint worldId) =>
        plan.ToBuyOn(worldId).Where(l => (l.RouteWorld != 0 || plan.Route.Count == 0) && !l.FailedWorlds.Contains(worldId));

    private IEnumerable<Step> WaitForLifestream(long timeoutMs, Func<bool>? stopWhen = null)
    {
        var t0 = Now;
        yield return WaitFor(Lifestream.IsBusy, 10_000);
        Log($"Lifestream busy: {Lifestream.IsBusy()} after {Now - t0} ms.");
        yield return WaitFor(() => (stopWhen != null && stopWhen()) ||
                                   (!Lifestream.IsBusy() && !Plugin.Condition[ConditionFlag.BetweenAreas] && Plugin.Objects.LocalPlayer != null), timeoutMs);
        Log($"Lifestream done after {(Now - t0) / 1000} s: busy {Lifestream.IsBusy()}, territory {Plugin.ClientState.TerritoryType}, world {ShopList.WorldName(BuyRun.CurrentWorld)}, at {Where()}.");
        yield return Delay(1500);
    }

    private IEnumerable<Step> GoToMarketBoard(RouteStop stop, Action<bool> done)
    {
        if (BuyRun.CurrentWorld == stop.WorldId && GameUi.IsReady("ItemSearch")) { done(true); yield break; }
        CloseMarketBoard();
        var cmd = BuyRun.CurrentWorld == stop.WorldId ? "mb" : $"{stop.World} mb";
        Log($"Lifestream: /li {cmd}");
        Lifestream.Command(cmd);
        foreach (var s in WaitForLifestream(900_000)) yield return s;
        yield return WaitFor(() => GameUi.IsReady("ItemSearch"), 8000);
        if (!GameUi.IsReady("ItemSearch") && BuyRun.CurrentWorld == stop.WorldId)
        {
            // Lifestream walked us there but didn't open it: try once ourselves.
            Interact(MarketBoardObject, 8f);
            yield return WaitFor(() => GameUi.IsReady("ItemSearch"), 6000);
        }
        var ok = GameUi.IsReady("ItemSearch") && BuyRun.CurrentWorld == stop.WorldId;
        Log($"Market board on {stop.World}: {(ok ? "open" : "not open")} (world now {ShopList.WorldName(BuyRun.CurrentWorld)}).");
        done(ok);
    }

    private IEnumerable<Step> Merchant()
    {
        Status = "Going to the housing merchant in Mist…";
        var there = false;
        foreach (var s in GoToMist(ok => there = ok)) yield return s;
        if (!there) yield break;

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
                    there = false;
                    foreach (var s in GoToMist(ok => there = ok)) yield return s;
                    if (!there) yield break;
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

    /// <summary>Travel to Mist ward 1 with Lifestream and stop it as soon as we arrive (the merchant stands by the arrival point).</summary>
    private IEnumerable<Step> GoToMist(Action<bool> done)
    {
        if (Plugin.ClientState.TerritoryType != MistTerritory)
        {
            Log($"Lifestream: /li {MistLifestream}");
            Lifestream.Command(MistLifestream);
            foreach (var s in WaitForLifestream(300_000, () => Plugin.ClientState.TerritoryType == MistTerritory
                                                               && !Plugin.Condition[ConditionFlag.BetweenAreas]
                                                               && Plugin.Objects.LocalPlayer != null)) yield return s;
            if (Lifestream.IsBusy()) { Log("Arrived in Mist: stopping Lifestream before it walks to the plot."); Lifestream.Abort(); }
        }
        var ok = Plugin.ClientState.TerritoryType == MistTerritory;
        if (!ok) Note("Couldn't get to Mist; the housing merchant items are left over.");
        done(ok);
    }

    /// <summary>Wait for vnavmesh to finish the ward's map, find the merchant among the objects around us, walk there.</summary>
    private IEnumerable<Step> WalkToMerchant(Action<bool> done)
    {
        // Objects and the navmesh need a moment after arriving.
        yield return Delay(2500);
        yield return WaitFor(Vnavmesh.IsFullyReady, 300_000);
        Log($"{Vnavmesh.Provider} ready: {Vnavmesh.IsReady()}, build progress {SafeProgress():0.00}.");
        if (!Vnavmesh.IsFullyReady()) { Note($"{Vnavmesh.Provider} didn't finish the map of Mist; the housing merchant items are left over."); done(false); yield break; }
        yield return Delay(1000);   // let it settle after a fresh build

        var found = FindMerchant();
        Log($"Housing merchant: {(found == null ? "not found nearby" : $"#{found.Value.Id} at {Fmt(found.Value.Pos)}, {Distance(found.Value.Pos):0.0} away")}. Me at {Where()}.");
        merchantPos = found?.Pos ?? MistMerchantMeasured;
        if (found == null) Log($"Using the measured position {Fmt(MistMerchantMeasured)}.");
        if (Distance(merchantPos) < 4f) { done(true); yield break; }

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var accepted = Vnavmesh.MoveCloseTo(merchantPos, 2.5f);
            Log($"Walk attempt {attempt}: {Vnavmesh.Provider} accepted {accepted}.");
            yield return WaitFor(() => !Vnavmesh.PathfindBusy(), 30_000);
            var points = Vnavmesh.Waypoints();
            Log($"  route: {points} waypoint(s).");
            if (points > 0 || Distance(merchantPos) < 4f)
            {
                yield return WaitFor(() => Distance(merchantPos) < 4f || (!Vnavmesh.IsMoving() && Vnavmesh.Waypoints() == 0), 90_000);
                break;
            }
            yield return Delay(3000);
        }
        Vnavmesh.Stop();
        var ok = Distance(merchantPos) < 6f;
        Log($"Walk done: {Distance(merchantPos):0.0} from the merchant, at {Where()}.");
        if (!ok) Note("Couldn't walk to the housing merchant; its items are left over.");
        done(ok);
    }

    private static float SafeProgress()
    {
        try { return Vnavmesh.BuildProgress(); } catch { return float.NaN; }
    }

    private IEnumerable<Step> OpenShop(uint shopId, Action<bool> done)
    {
        var targets = MenuTargets(shopId);
        for (var attempt = 0; attempt < 2 && !GameUi.IsReady(NpcBuyRun.ShopAddon); attempt++)
        {
            if (!AnyMenuOpen())
            {
                var hit = InteractAny(HousingMerchantNpcs, 8f);
                Log($"Talk to the merchant: {hit}.");
                yield return WaitFor(() => AnyMenuOpen() || GameUi.IsReady(GameUi.Talk), 5000);
            }
            for (var level = 0; level < 4 && !GameUi.IsReady(NpcBuyRun.ShopAddon); level++)
            {
                if (GameUi.IsReady(GameUi.Talk)) { GameUi.ClickTalk(); yield return Delay(600); continue; }
                var entries = MenuEntries();
                var clicked = ClickMenu(targets);
                Log($"  menu [{string.Join(" | ", entries)}] -> {(clicked ? "clicked" : "no match for " + string.Join(" / ", targets))}");
                if (!clicked) break;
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

    public static string Fmt(Vector3 p) => $"({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0})";

    public static string Where()
    {
        var me = Plugin.Objects.LocalPlayer;
        return me == null ? "?" : Fmt(me.Position);
    }

    /// <summary>The nearest housing merchant among the loaded objects.</summary>
    public static (uint Id, Vector3 Pos)? FindMerchant()
    {
        var me = Plugin.Objects.LocalPlayer;
        if (me == null) return null;
        var obj = Plugin.Objects.Where(o => HousingMerchantNpcs.Contains(o.BaseId))
            .OrderBy(o => Vector3.Distance(o.Position, me.Position)).FirstOrDefault();
        return obj == null ? null : (obj.BaseId, obj.Position);
    }

    private static bool InteractAny(uint[] baseIds, float maxDistance)
    {
        foreach (var id in baseIds)
            if (Interact(id, maxDistance)) return true;
        return false;
    }

    private static List<string> MenuEntries()
    {
        var list = new List<string>();
        foreach (var name in MenuAddons)
        {
            var a = GameUi.Get(name);
            if (!GameUi.IsReady(a)) continue;
            var menu = name == GameUi.SelectString
                ? &((AddonSelectString*)a)->PopupMenu.PopupMenu
                : &((AddonSelectIconString*)a)->PopupMenu.PopupMenu;
            for (var i = 0; i < menu->EntryCount; i++) list.Add(GameUi.ReadCString((byte*)menu->EntryNames[i].Value));
        }
        return list;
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
