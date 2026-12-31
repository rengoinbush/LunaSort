# LunaShot

User guide for LunaShot 0.3 · updated 31 December 2026 · by Rengo

## What LunaShot does

LunaShot takes screenshots that are larger than your screen: 2K, 4K or 8K. It makes the game render at that size, takes the shot with your ReShade effects, and puts the size back.

- **Checks video memory first.** If a size doesn't fit on your graphics card, LunaShot says so and doesn't start.
- **Waits for ReShade.** The shot is taken when your effects have finished loading at the new size.
- **Can stay on.** In group pose you can keep the large size on and take shots whenever you like, for example of something that moves.

## Installing

LunaShot is in the same plugin repository as LunaSort. If you already have LunaSort, skip to step 3.

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this address, tick **Enabled**, click the **+** button and then **Save and Close**: `https://raw.githubusercontent.com/rengoinbush/LunaSort/main/repo.json`
3. Type `/xlplugins`, search for **LunaShot** and click **Install**.
4. Type `/lunashot` to open its window.

With ReShade you need version 6.6 or newer. The window should say **connected**. Without ReShade, LunaShot uses the game's own screenshot function; that has not been tested much yet.

## Before the first shot

- Turn off other tools that change the size of the game, such as Screenshot Improvements in SimpleTweaks.
- Turn off the plugin **MaskedCarnivale** if you have it. The game crashed once while going back from 8K with it on. It is not certain that it was the cause, but there were no crashes in the tests with it off.
- Save your pose, and start with 4K.

## Taking a shot

1. Type `/lunashot` and choose 2K, 4K or 8K. The shape of your window stays the same.
2. Click **Take screenshot**, or use your hotkey.

The first shot after starting the game takes longer, because LunaShot first tries a small step to measure how much video memory your preset needs. With ReShade, shots are saved in your normal ReShade screenshot folder.

## Keeping the large size on

This works in group pose only, and you need to choose a hotkey for **Take a shot** first.

1. Click **Keep upscale on**, or use your on/off hotkey. The game UI and other plugin windows are hidden; only a small LunaShot window stays, and it is left out of your shots.
2. Press your shot hotkey as often as you like. These shots get a number at the end of the file name.
3. Press **Backspace** to go back to normal. The on/off hotkey and the button in the small window also work.

It also goes back by itself when you leave group pose or when video memory is nearly full. Expect a lower frame rate while it is on.

## Hotkeys

Don't use the same key as ReShade's own screenshot key, or you get two shots. A good combination is F12 for ReShade and **Shift + F12** for LunaShot.

## Video memory

How much you need depends on your scene and ReShade preset, so LunaShot measures it on your own PC and shows a red warning behind sizes that don't fit. As an example, measured on one PC with a 1440p screen:

| Size | Video memory in use |
|---|---|
| 1440p (normal) | 2.8 GB |
| 4K | 4.3 GB |
| 8K | 10.3 GB |

For 8K you will probably need a 16 GB card.

## Commands

| Command | What it does |
|---|---|
| `/lunashot` | Opens the window |
| `/lunashot shot` | Takes a shot at the chosen size |
| `/lunashot 2k`, `4k`, `8k` | Takes a shot at that size |
| `/lunashot hold` | Turns the large size on or off |
| `/lunashot stop` | Stops and goes back to normal |

## If something goes wrong

- **ReShade "not connected":** update ReShade to 6.6 or newer, and check that the LunaShot add-on is not switched off in ReShade's Add-ons tab.
- **The shot looks different from your screen:** some effects work in fixed pixel sizes and look finer at 4K or 8K. A few shaders can't load at 8K at all.
- **Shots are not sharp:** LunaShot warns when 3D resolution scaling is on in the game's graphics settings.
- **The game crashed:** before you start it again, copy `last-run.txt` and `runs.csv` from `%AppData%\XIVLauncher\pluginConfigs\LunaShot`, and `ReShade.log` from the game folder. They show at which step it happened.

## Building

Releases are built by GitHub Actions (`.github/workflows/release-lunashot.yml`). To build it yourself:

1. Build the ReShade part: `x86_64-w64-mingw32-gcc -O2 -shared -static -s -o native/LunaShotBridge.dll native/bridge.c`
2. Run `dotnet build -c Release` in this folder, with Dalamud's dev folder in `%AppData%\XIVLauncher\addon\Hooks\dev\`.

`native/bridge.c` is a small ReShade add-on. It only tells LunaShot when effects are loaded and asks ReShade to save a screenshot; it doesn't change your presets.

## License

MIT, see `LICENSE` in the main folder.
