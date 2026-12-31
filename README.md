# LunaSort

User guide for LunaSort 0.5 · updated 26 December 2026 · by Rengo

## What LunaSort does

LunaSort tidies your retainers: every item ends up stacked in one place, on the retainer you chose for its type. You decide, for example, that ore and metal go to retainer 1 and cooking ingredients to retainer 3; LunaSort opens your retainers at a summoning bell and moves everything there for you.

- **One stack per item.** Partial stacks are combined (600 + 600 becomes 999 + 201), never past the game’s stack limit.
- **Sorted by category.** Categories follow the game’s own item types (Ore & stone, Reagents, Meals, Materia and so on).
- **Fills in order.** If the first retainer for a category is full, the next one in your list takes the rest.
- **Nothing is ever thrown away or sold.** LunaSort only moves items between your retainers, using your bags as a stopover.
- **Shopping lists:** paste a MakePlace list and LunaSort buys it for you: the cheapest worlds in your region on the market board, and the housing merchant for what it sells.
- **Extras:** an overview of how full each retainer is, a market price watch with alerts, and a log of your market board sales.

LunaSort only does something when you tell it to. Between runs it sits idle and doesn’t touch the game.

This repository also has **LunaShot**, a separate plugin for 2K, 4K and 8K screenshots. It uses the same repository address; see the [LunaShot guide](LunaShot/README.md).

## Installing

LunaSort installs through Dalamud (XIVLauncher) from a custom plugin repository. You need no other plugins. AutoRetainer is optional (see Safety); Lifestream and MappingTheRealm are optional and only used by the automatic shopping route (see Buying a shopping list).

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this address, tick **Enabled**, click the **+** button and then **Save and Close**: `https://raw.githubusercontent.com/rengoinbush/LunaSort/main/repo.json`
3. Type `/xlplugins`, search for **LunaSort** and click **Install**.
4. Type `/lsort` to open its window.

Updates arrive like any other plugin update.

For the automatic shopping route, add these two repositories the same way and install the plugins from them:

- **Lifestream** (travel): `https://github.com/NightmareXIV/MyDalamudPlugins/raw/main/pluginmaster.json`
- **MappingTheRealm** (walking, for the housing merchant): `https://love.puni.sh/ment.json`

MappingTheRealm replaces vnavmesh. If you still have vnavmesh, disable it: MappingTheRealm only takes over vnavmesh's connections (which LunaSort uses) while vnavmesh is off. LunaSort still works with vnavmesh alone too.

## First setup

Tell LunaSort which retainers each item type goes to; this is saved per character, so each of your characters has its own setup.

**The easy way: let LunaSort set it up for you.**

1. Go to a summoning bell and open the retainer list.
2. Type `/lsort`, open the **Setup** tab and click **Suggest a layout** at the top.
3. Click **Scan retainers (no moves)**. LunaSort opens every retainer once to see what’s there, and moves nothing.
4. Click **Work out a layout**. You get a preview: which retainer each category goes to, how full each retainer gets, and roughly how many stacks the first run will move.
5. Click **Apply this layout**, then **Yes, replace my lists**.
6. Type `/lsort run` to sort (see Running a sort).

The suggestion keeps groups together on neighbouring retainers (all crafting materials side by side, for example) and leaves 10 free slots on every retainer. With 4 or more retainers, the last one gets no categories and stays free for overflow. You can still change any list by hand afterwards.

**Doing it yourself:**

1. Open the retainer list at a bell once, so LunaSort learns your retainers.
2. In the **Setup** tab, click a group to open it (Crafting materials, Food & fishing, Consumables and so on).
3. Use **+ add** to put retainers in a list. The order matters: items fill the first retainer, then the next. Use **<** and **>** to reorder and **x** to remove.

Where items go:

- A **Whole group** list covers every category in that group. A category’s own list wins over its group’s list.
- Items whose category has no list go to your **last retainer** (the last one in the game’s retainer list). So does anything that doesn’t fit on its own retainers.
- Crystals, shards and clusters are never sorted.

## Running a sort

Stand at a summoning bell, open the retainer list and type `/lsort run`; then let it work without touching the game until it says it’s done.

| Command | What it does |
| --- | --- |
| `/lsort` | Opens or closes the LunaSort window |
| `/lsort run` | Starts sorting (retainer list must be open) |
| `/lsort scan` | Reads every retainer without moving anything (retainer list must be open) |
| `/lsort stop` | Stops after the move in progress has finished |
| `/lsort market` | Opens the Market tab |
| `/lsort check` | Checks market prices right away |
| `/lsort buy` | Opens the Buy tab |
| `/lsort route` | Runs the whole shopping route (needs Lifestream) |
| `/lsort continue` | Carries on buying after your bags were full |
| `/lsort where` | Shows where you stand and the nearest housing merchant (for bug reports) |

Before it starts, LunaSort checks that the retainer list is open, you’re not in combat, AutoRetainer isn’t busy, and your bags have at least 11 free slots (5 always stay free, the rest are working space). If something is missing, it says what in chat.

What happens during a run:

1. It opens every retainer once to see what’s there (about 5 seconds each).
2. It works out where everything should go.
3. It visits the retainers again, taking items out and putting them in where they belong, a stack at a time.
4. It ends with a summary in chat, including an item check that confirms every item total is unchanged.

A run of about 130 stacks over 7 retainers takes around 4 minutes. **More free bag slots make it faster**: with fewer than 20, LunaSort warns that it will take many trips.

If you stop a run, an item it was carrying can still be in your bags. The summary in chat names it, so you can put it back by hand.

## Settings

Both settings sections are at the bottom of the Setup tab; the defaults work for most people.

**Never move these items.** Your own exclude list, per character. Type at least 3 letters to search and add an item; LunaSort will leave it exactly where it is, both NQ and HQ. Handy for things you keep on a specific retainer on purpose.

**Run settings:**

| Setting | Default | What it does |
| --- | --- | --- |
| Sort gear too | Off | Also sorts weapons, tools, armour and accessories. Gear with materia or a glamour is never moved. Gear types without a list stay where they are. |
| Sort non-stacking items too | Off | Also sorts furniture, minions, outfits, airship and submarine parts and similar. Types without a list stay where they are. |
| Combine partial stacks fully | On | Tops up partial stacks to the maximum (600 + 600 becomes 999 + 201). |
| Bag slots to keep free | 5 | Slots LunaSort never uses. It needs 6 more than this to start. |
| Tries per move / Wait per try | 3 / 5000 ms | How patiently a move is retried before the item is skipped. |
| Skips before the run stops | 5 | Safety stop when moves keep failing. |
| Delay between actions | 400 ms | Pause between moves, slightly randomised. |

When you turn on gear or non-stacking sorting, their categories (Gear, Housing, Minions, Outfits, Airship & sub parts) appear in the setup lists.

## Overview and Sales tabs

These tabs only show information; they never move anything.

**Overview** shows one row per retainer:

- **Scan retainers (no moves)** at the top refreshes everything without sorting.
- **Slots**: a bar with used, total and free slots. It turns orange under 10 free.
- **Gil** and **Market**: gil per retainer, items listed (out of 20) and when the listings end; red when that’s under 2 days away. The total gil and listings are above the table.
- **Biggest categories**: what takes up the most room. Click a row for the full list, plus what that retainer has listed and at what price.
- Tick **Sort by free slots** to see the fullest retainers first.

Slot counts are live once you’ve opened the retainer list this session; the categories come from your last LunaSort run or scan. Below the table, the **room check** shows per category whether it fits on its retainers, in red when it doesn’t. Check it before a big run.

**Sales** lists sales LunaSort spotted on the market board, per character:

- LunaSort reads a retainer’s listings each time you open that retainer, also during sorting runs and scans.
- At the next visit, a listing that’s gone while the retainer’s gil went up by its price (minus tax) counts as sold.
- Filter by retainer, and see the total for the last 7 days and overall. Hold **Ctrl** to clear the log.

The log starts empty: open each selling retainer once, and sales show up from the next visit. Taking gil out of a retainer, or pulling items off the market, between two visits can hide a sale.

## Market watch

The Market tab pings you when an item’s cheapest listing crosses a price you set: a chat line with a clickable item link, a pop-up and a sound. Prices come from [Universalis](https://universalis.app), the community market data site, and are checked every 5 minutes while you’re logged in.

To add a watch:

1. Open the item drop-down, type at least 3 letters and pick the item. Tick **HQ only** if you want HQ prices.
2. **Where**: your world, your data center, or your whole region (for example all of Europe). For data center and region, the price list shows which world has the cheapest listing.
3. **Condition**, then **Add watch**:

| Condition | Alerts when |
| --- | --- |
| Below a gil price | The cheapest listing is at or below your price |
| Below % of average price | It’s at or below that percentage of the average sale price |
| Above a gil price | It’s at or above your price (handy when you’re selling) |
| Watch only | Never; it just shows the price |

In the list, the checkbox turns a watch on or off, **edit** changes it and **x** deletes it. **Last price** turns green when the condition is met. Avg / sold a day shows the average sale price and how many sell per day.

After an alert, the same watch stays quiet while the price doesn’t change. If the price changes and still meets your condition, it alerts again after 5 minutes. **Market settings** at the bottom set the check interval, that wait, and the alert sound (picked from a drop-down that plays each sound as you choose it, plus a Preview button). Watches are shared by every character on the same PC.

The market watch only reads public prices from Universalis; it never buys, sells or touches your listings.

## Buying a shopping list

The Buy tab buys a whole shopping list for you. It's made for MakePlace lists: export your design's shopping list from MakePlace and paste it in. Only the **Furniture** and **Dyes** sections are bought ("Furniture (With Dye)" repeats the furniture and is ignored).

1. Scan your retainers once (`/lsort scan` at a summoning bell), so items you already own on them are counted.
2. Open the Buy tab (`/lsort buy`), paste the list (or press **Paste from clipboard**) and press **Make plan**.
3. Check the plan, then press **Run the whole route**, or buy world by world yourself (see below).

**The plan** lists every item with how many you want, have and still need to buy, the estimated gil and a note. Click a column header to sort by it; click again to flip the order, a third time for the list order.

- Items you already have in your bags or on your retainers are left out.
- **Housing merchant items** (for example Hingan furniture, partitions and screens) are bought from the housing merchant at the NPC price, never on the market board.
- **Market board items** get the cheapest world in your region (for EU: Chaos and Light), using prices from Universalis. A world is only added to the route if it saves at least 10,000 gil; the world you're on is always used when it's cheapest.
- Not bought: listings over 1,000,000 gil each, or more than 2x the usual price. Items that aren't sold on the market board or by the housing merchant (Gold Saucer, crafted-only, old dyes and so on) are listed with a **Copy** button.
- The plan shows how many free bag slots the list may need, next to how many you have.

**Run the whole route** (needs the Lifestream plugin; MappingTheRealm too for the housing merchant):

1. Travels to Mist, ward 1, walks to the housing merchant and buys from each shop window it needs.
2. Travels to every world on the route, walks to the market board and buys that world's items.
3. When something was gone or got more expensive (Universalis can be hours behind), it fetches fresh prices and does up to 2 extra rounds on other worlds.
4. Brings you back to your home world.

**By hand:** stand at an open market board and press **Buy this world's items**; the route list shows which world has what and marks where you are. For the housing merchant, open its shop window and press **Buy from the open shop window**; repeat for each window.

**Full bags:** buying pauses instead of stopping. Empty some bag slots, then press **Continue** (or `/lsort continue`) and it carries on where it stopped.

`/lsort stop` stops at any time. Items bought so far stay counted; press **Make plan** again to carry on later. The results at the bottom show what was bought and what was skipped and why, each list with a **Copy** button.

**Route and buying settings** (at the top of the tab): the minimum saving for an extra world (inside your data center, and in another one), how far the live price may be over the plan before an item is skipped (20%), and bag slots to keep free while buying. Press **Make plan** again after changing them.

## Safety and troubleshooting

LunaSort is built to never lose an item: it only moves items, checks every move, and stops rather than guess.

- It never discards, sells or trades anything.
- Every move is checked; a move that doesn’t register is retried 3 times, then skipped. After 5 skips the run stops.
- At the end, the item check compares every item total across your retainers and bags with the start.
- Gear with materia or a glamour, and gear your retainers are wearing, is never touched.
- With **AutoRetainer** installed, LunaSort won’t run while AutoRetainer is busy, and never moves items on AutoRetainer’s protected list. Without it, those two checks are skipped.

| Message in chat | What to do |
| --- | --- |
| Can’t start: Open the retainer list at a summoning bell first | Open the retainer list, then `/lsort run` again |
| Your bags have X free slots… | Free up bag slots (at least 11 with default settings) |
| N item(s) don’t fit on the retainers of their category | Those stay where they are. Check the room check in the Overview tab and give that category another retainer |
| A full round moved nothing; stopping to avoid a loop | Normal end when the rest can’t move. Read the lines above it for which items and why |
| Item check skipped | Open the retainer it names and check it; the run log shows every move |

Unique items, which you can only hold one of (such as Timeworn maps), stay where they are when you have a copy on several retainers or in your bags. That’s on purpose: the game won’t allow a second one.

Buying: every purchase is checked against your gil and bag space first and confirmed afterwards. A buying run stops when gil runs out, in combat, or when spending would go well over the estimate; full bags pause it.

**Run logs.** Every run, buying run and shopping route writes a log to `%AppData%\XIVLauncher\pluginConfigs\LunaSort\runs\`, and the last 30 are kept. Each one starts with the LunaSort version and lists the plan and every move. If something goes wrong, send the newest log to Rengo with a line about what you expected to happen.

## What LunaSort does and doesn't do

LunaSort's source code is in this repository, so anyone can check it. In short:

- **Reads** your retainers' inventories, your bags, your retainers' gil and market listings, and item
  data from the game files. It works only for the character you are logged in as.
- **Changes** two things in the game, and only when you start them:
  - it moves items between your retainers (with your bags as a stopover), using the game's own move
    function (`InventoryManager.MoveItemSlot`), only while you run `/lsort run`;
  - it buys items from your shopping list on the market board you have open, only after you press
    **Start buying** in the Buy tab, using the game's own purchase request
    (`InfoProxyItemSearch.SendPurchaseRequestPacket`). It skips listings over 1,000,000 gil each or more
    than 2x the usual price, and stops when your gil or bag space runs out;
  - it buys shopping-list items that the housing merchant sells from the shop window you have open,
    only after you press **Buy from the open shop window**, by clicking buy in that window
    (and "Yes" if the game asks to confirm). It stops when your gil or bag space runs out.

  It never discards, sells or trades anything, and never touches equipped gear.
- **Clicks** retainer windows (select a retainer, "Entrust or withdraw items", quit) during a run or scan,
  like AutoRetainer does, searches items in the market board window while buying, and clicks buy in a housing merchant's shop window when you ask it to.
- **Other plugins:** only if you press **Run the whole route** in the Buy tab, it asks Lifestream to travel
  (world and data center travel within your region, and its `/li <world> mb` market board trip) and
  MappingTheRealm (or vnavmesh) to walk to the housing merchant in Mist (ward 1), over their public IPC. Without them nothing travels.
- **Internet:** only the Universalis market API (`universalis.app`), and only for item ids on your
  market watch list or shopping list (plus its public list of data centers). Nothing about you or your character is sent anywhere.
- **Files:** its settings file and run logs in `%AppData%\XIVLauncher\pluginConfigs\LunaSort`.
- **Idle:** no work per frame unless a run or scan is active.

Where to look in the code:

| File | What it holds |
| --- | --- |
| `SortRun.cs` | A sort run or scan, step by step: opening retainers, every item move, the item check |
| `Planner.cs`, `Categories.cs` | Where each item should go |
| `Inventory.cs` | Reading inventories and the single move call |
| `GameUi.cs` | Clicking retainer windows |
| `MarketWatch.cs` | Universalis price checks and alerts |
| `RetainerMarket.cs` | Listings and sales log (read only) |
| `ShopList.cs`, `BuyRun.cs` | Reading a shopping list, choosing listings, and buying on the market board |
| `NpcShop.cs` | Which items the housing merchant sells, and buying them from its shop window |
| `Route.cs`, `RouteRun.cs`, `TravelIpc.cs` | Choosing the cheapest worlds, and travelling the route with Lifestream and MappingTheRealm (or vnavmesh) |
| `ConfigWindow.cs`, `LayoutSuggest.cs` | The settings window and layout suggestion |

## Building and releases

Every release is built by GitHub Actions (`.github/workflows/release.yml`) from the code in this
repository: the zip is attached to a GitHub Release and `repo.json` is updated to point at it. The
Actions tab shows every build.

Exception: 0.5.1.0 was built outside GitHub Actions (same code, commit ffc31e8) because the Actions build stayed queued for hours. Its zip is in `plugins/` in this repository instead of on the Releases page.

Locally: `dotnet build -c Release` with Dalamud's dev folder in `%AppData%\XIVLauncher\addon\Hooks\dev\`.

## License

MIT, see `LICENSE`. Parts adapted from ECommons are credited in `THIRD-PARTY-NOTICES.md`.
