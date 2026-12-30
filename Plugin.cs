using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LunaSort;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] public static ICommandManager Commands { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IDataManager Data { get; private set; } = null!;
    [PluginService] public static IChatGui Chat { get; private set; } = null!;
    [PluginService] public static IPluginLog Log { get; private set; } = null!;
    [PluginService] public static INotificationManager Notifications { get; private set; } = null!;
    [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] public static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] public static IObjectTable Objects { get; private set; } = null!;

    private const string Command = "/lsort";

    public static Configuration Config { get; private set; } = null!;

    private readonly WindowSystem windows = new("LunaSort");
    private readonly ConfigWindow configWindow;
    public static MarketWatch Market { get; private set; } = null!;
    private readonly RetainerMarket retainerMarket;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (Config.SettingsRevision < 2)
        {
            // 0.4.8: hop amounts lowered to 10,000 for every world, unless someone had already changed them.
            if (Config.HopCostWorld == 50_000) Config.HopCostWorld = 10_000;
            if (Config.HopCostDataCenter == 150_000) Config.HopCostDataCenter = 10_000;
            Config.SettingsRevision = 2;
        }
        Market = new MarketWatch();
        retainerMarket = new RetainerMarket();
        configWindow = new ConfigWindow();
        windows.AddWindow(configWindow);

        Commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open LunaSort settings. '/lsort run' sorts your retainers (retainer list must be open), '/lsort stop' stops, '/lsort market' opens price watches, '/lsort check' checks prices now.",
        });

        // Only UI draw callbacks: these do nothing unless the settings window is open.
        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += () => configWindow.IsOpen = true;
        PluginInterface.UiBuilder.OpenMainUi += () => configWindow.IsOpen = true;
    }

    public void Dispose()
    {
        run?.Dispose();
        buy?.Dispose();
        npcBuy?.Dispose();
        route?.Dispose();
        Market.Dispose();
        SaveConfigNow();
        retainerMarket.Dispose();
        Commands.RemoveHandler(Command);
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        windows.RemoveAllWindows();
    }

    private static readonly object SaveLock = new();
    private static int saveVersion;

    /// <summary>
    /// Save the settings without stalling the game: a copy is made here (in memory, fast) and Dalamud writes
    /// the file on a background thread (disk I/O took 170-300 ms in game). Only the newest pending save is written.
    /// </summary>
    public static void SaveConfig()
    {
        Configuration copy;
        try
        {
            var settings = new Newtonsoft.Json.JsonSerializerSettings { TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Auto };
            copy = Newtonsoft.Json.JsonConvert.DeserializeObject<Configuration>(
                Newtonsoft.Json.JsonConvert.SerializeObject(Config, settings), settings) ?? throw new InvalidOperationException("empty copy");
        }
        catch (Exception e)
        {
            Log.Warning(e, "[LunaSort] Could not copy the settings; saving directly.");
            PluginInterface.SavePluginConfig(Config);
            return;
        }
        var version = System.Threading.Interlocked.Increment(ref saveVersion);
        System.Threading.Tasks.Task.Run(() =>
        {
            lock (SaveLock)
            {
                if (version != System.Threading.Volatile.Read(ref saveVersion)) return; // a newer save follows
                try { PluginInterface.SavePluginConfig(copy); }
                catch (Exception e) { Log.Warning(e, "[LunaSort] Saving the settings failed."); }
            }
        });
    }

    /// <summary>Final save when the plugin unloads: waits for a background save, then writes the current settings.</summary>
    private static void SaveConfigNow()
    {
        lock (SaveLock)
        {
            System.Threading.Interlocked.Increment(ref saveVersion);
            PluginInterface.SavePluginConfig(Config);
        }
    }

    public static CharacterConfig? CurrentCharacter =>
        PlayerState.ContentId == 0 ? null : Config.For(PlayerState.ContentId);

    public static bool IsAutoRetainerBusy() => AutoRetainerIpc.IsBusy();

    private static SortRun? run;

    /// <summary>Start a sort run, or a scan that only reads every retainer (no moves).</summary>
    public static void StartRun(bool scanOnly)
    {
        if (IsBusy)
        {
            Chat.PrintError("[LunaSort] Already running.");
            return;
        }
        var ch = CurrentCharacter;
        if (ch == null) { Chat.PrintError("[LunaSort] No character logged in."); return; }
        var error = SortRun.CheckCanStart(Config, scanOnly);
        if (error != null)
        {
            Chat.PrintError($"[LunaSort] Can't {(scanOnly ? "scan" : "start")}: {error}");
            return;
        }
        run = new SortRun(Config, ch, scanOnly);
        run.Start();
    }

    public static bool IsBusy => run is { IsRunning: true } || buy is { IsRunning: true } || npcBuy is { IsRunning: true } || route is { IsRunning: true, Paused: false };

    private static BuyRun? buy;
    public static BuyRun? CurrentBuy => buy;

    /// <summary>Buy a shopping plan on the market board that is open in game.</summary>
    public static void StartBuy(ShopPlan? plan)
    {
        if (IsBusy) { Chat.PrintError("[LunaSort] Already running."); return; }
        var ch = CurrentCharacter;
        if (ch == null || plan == null) return;
        var error = BuyRun.CheckCanStart(plan);
        if (error != null) { Chat.PrintError($"[LunaSort] Can't buy: {error}"); return; }
        buy = new BuyRun(plan, ch);
        buy.Start();
    }

    /// <summary>The shopping plan made in the Buy tab.</summary>
    public static ShopPlan? CurrentPlan { get; set; }

    private static RouteRun? route;
    public static RouteRun? CurrentRoute => route;

    /// <summary>Travel the whole shopping route (needs Lifestream; MappingTheRealm or vnavmesh for the housing merchant).</summary>
    public static void StartRoute(ShopPlan? plan)
    {
        if (IsBusy || route is { IsRunning: true }) { Chat.PrintError("[LunaSort] Already running."); return; }
        var ch = CurrentCharacter;
        if (ch == null || plan == null) return;
        var error = RouteRun.CheckCanStart(plan);
        if (error != null) { Chat.PrintError($"[LunaSort] Can't start the route: {error}"); return; }
        route = new RouteRun(plan, ch);
        route.Start();
    }

    /// <summary>Carry on after the bags were full.</summary>
    public static void Continue()
    {
        if (route is { IsRunning: true, Paused: true }) { route.Continue(); return; }
        if (BuyRun.Last?.Stopped == BuyRun.BagsFull && GameUi.IsReady("ItemSearch")) { StartBuy(CurrentPlan); return; }
        if (NpcBuyRun.Last?.Stopped == BuyRun.BagsFull && GameUi.IsReady(NpcBuyRun.ShopAddon)) { StartNpcBuy(CurrentPlan); return; }
        Chat.Print("[LunaSort] Nothing is paused (for buying, open the market board or shop window again first).");
    }

    private static NpcBuyRun? npcBuy;
    public static NpcBuyRun? CurrentNpcBuy => npcBuy;

    /// <summary>Buy the plan's housing merchant items from the shop window that is open in game.</summary>
    public static void StartNpcBuy(ShopPlan? plan)
    {
        if (IsBusy) { Chat.PrintError("[LunaSort] Already running."); return; }
        if (plan == null) return;
        var error = NpcBuyRun.CheckCanStart(plan);
        if (error != null) { Chat.PrintError($"[LunaSort] Can't buy: {error}"); return; }
        npcBuy = new NpcBuyRun(plan);
        npcBuy.Start();
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "":
            case "config":
                configWindow.IsOpen = !configWindow.IsOpen;
                break;

            case "run":
                StartRun(false);
                break;

            case "scan":
                StartRun(true);
                break;

            case "market":
                configWindow.ShowMarket();
                break;

            case "where":
            {
                var m = RouteRun.FindMerchant();
                var me = Objects.LocalPlayer;
                var msg = $"Territory {ClientState.TerritoryType}, world {ShopList.WorldName(BuyRun.CurrentWorld)}, you at {RouteRun.Where()}. " +
                          (m == null ? "No housing merchant loaded nearby."
                              : $"Housing merchant #{m.Value.Id} at {RouteRun.Fmt(m.Value.Pos)}, {(me == null ? 0 : System.Numerics.Vector3.Distance(me.Position, m.Value.Pos)):0.0} away.");
                Chat.Print($"[LunaSort] {msg}");
                Log.Info($"[LunaSort] where: {msg}");
                break;
            }

            case "continue":
                Continue();
                break;

            case "route":
                StartRoute(CurrentPlan);
                break;

            case "buy":
                configWindow.ShowBuy();
                break;

            case "check":
                Market.CheckSoon();
                Chat.Print("[LunaSort] Checking market prices…");
                break;

            case "stop":
                if (route is { IsRunning: true }) route.RequestStop();
                else if (run is { IsRunning: true }) run.RequestStop();
                else if (buy is { IsRunning: true }) buy.RequestStop();
                else if (npcBuy is { IsRunning: true }) npcBuy.RequestStop();
                else Chat.Print("[LunaSort] Nothing is running.");
                break;

            default:
                Chat.PrintError("[LunaSort] Use /lsort, /lsort run, /lsort scan, /lsort stop, /lsort market, /lsort buy, /lsort route, /lsort continue or /lsort check.");
                break;
        }
    }
}
