# LunaSort

A Dalamud plugin for Final Fantasy XIV that tidies your retainers: every item ends up in one stack, on the
retainer you chose for its type. It also has an overview of your retainers, a market price watch and a
sales log.

**How to install and use it:** see the user guide in the plugin repository,
https://github.com/rengoinbush/LunaSort-Repo

Dalamud repository link: `https://raw.githubusercontent.com/rengoinbush/LunaSort-Repo/main/repo.json`

## What LunaSort does and doesn't do

This source is public so anyone can check it. In short:

- **Reads** your retainers' inventories, your bags, your retainers' gil and market listings, and item
  data from the game files. It works only for the character you are logged in as.
- **Changes** one thing in the game: it moves items between your retainers (with your bags as a
  stopover), using the game's own move function (`InventoryManager.MoveItemSlot`), only while you run
  `/lsort run`. It never discards, sells, buys or trades anything, and never touches equipped gear.
- **Clicks** retainer windows (select a retainer, "Entrust or withdraw items", quit) during a run or scan,
  like AutoRetainer does.
- **Internet:** only the Universalis market API (`universalis.app`), and only for item ids on your
  market watch list. Nothing about you or your character is sent anywhere.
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
| `ConfigWindow.cs`, `LayoutSuggest.cs` | The settings window and layout suggestion |

## Building

Releases are built by GitHub Actions (`.github/workflows/release.yml`) from this source and published
to LunaSort-Repo, so each zip there comes from a commit here; the Actions tab shows every build.

Locally: `dotnet build -c Release` with Dalamud's dev folder in `%AppData%\XIVLauncher\addon\Hooks\dev\`.

## License

MIT, see `LICENSE`. Parts adapted from ECommons are credited in `THIRD-PARTY-NOTICES.md`.
