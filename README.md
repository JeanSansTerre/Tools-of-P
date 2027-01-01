# Tools of P

A practice tool for **Lies of P** on PC, made for runners (no-hit runs, speedruns): practise bosses and routes without losing time to deaths, shops and grinding.

It runs next to the game as its own window and finds the game by itself.

> **Offline practice only.** Don't use it while playing online.

<img src="docs/cheats-tab-compact.png" alt="Tools of P, Cheats tab" width="620">

## Download

**[Download the latest release (ToolsOfP.exe)](https://github.com/JeanSansTerre/Tools-of-P/releases/latest/download/ToolsOfP.exe)**

A single exe: nothing to install or unzip. Put it in its own folder, because it keeps its settings and lists in small `ToolsOfP` `.json` files next to itself.
Windows SmartScreen may warn that the exe isn't signed: click **More info**, then **Run anyway**.

The tool updates itself: it looks for a new version when it starts (you can turn that off in **Settings**), or click **Check for updates** at the top right. Tick **Settings > Get test builds** for the newest test build instead of the latest release.

## Requirements

- Windows 10 or 11, 64-bit.
- Lies of P on PC. Tested on Steam. The tool is made to recognise other stores' builds (Game Pass, Epic) too, but nobody has tested them yet.

## How to use it

1. Start `ToolsOfP.exe`, then the game (or click **Start game**). Most features need a loaded save.
2. Tick what you need. **Disable all**, at the top right, turns every cheat off at once.
3. Set your keys in the **Hotkeys** tab. None are set at first: click a key to change it. They work whatever window is in front, unless you tick **Only in the game**.

Hover any option for details on what it does.

## Features

- **Cheats:** no death, no damage, one-shot kill, no roll; infinite stamina, Fable, Legion, durability, items and poise; immunity to each status ailment; no death or no damage for everyone; disable enemy AI; no clip, freecam, game speed and character speed.
- **New games:** start every new game at NG+7, the hardest level enemies reach, and get a weapon of your choice on every new game, for weapon-only runs. Both take effect once you've picked your starting weapon, stay on between sessions, and never change your existing saves.
- **Player:** HP, ergo and stats; repair or break your weapon; save your position and load it back.
- **Enemies:** for bosses, no death, no damage, set their HP, stay in a phase or skip to the next, repeat their last action, and an overlay with HP, phase, stagger, damage reduction and ailments (needs the game in borderless or windowed mode).
- **Warps:** Stargazers (DLC included), boss entrances, and your own saved spots.
- **Items:** give yourself items, with the upgrade level and crank of weapons.
- **Menus:** open the game's menus and shops from anywhere: level up, P-Organ, weapon upgrade, storage, Legion arms, merchants and more.
- **Debug:** see hitboxes, hurtboxes, collision, enemy sight, trigger zones, invisible walls and the navmesh; hide the map, characters, effects or fog.
- **Hotkeys:** for nearly everything, sorted by tab.

## Fair runs

Once the tool has been used, the game's loading screens show a small code in the bottom right corner until the game is restarted, even with everything off again. A recording then shows that the tool was used. No death, No roll, NG+7, the new game weapon, Quitout and saving a position don't count.

Type the code in **Settings > Read a run code** to see which cheats were on, which were used earlier since the game started, how long before a cheat was last active, and the tool's version. That way, practice before a run can be told apart from cheating in it.

It deters cheating but isn't proof: the source is public, so a skilled person could fake or remove a code.

## Build it yourself

Needs the .NET 8 SDK.

```
dotnet publish src/ToolsOfP/ToolsOfP.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

## How it works

The tool reads and writes the game's memory, and some features call the game's own functions.
Lies of P is built on Unreal Engine 4.27. The tool finds the engine's object list (`GUObjectArray`) and name table (`FNamePool`) by their shape in memory rather than by byte signatures, then finds game objects by class name. This is meant to keep it working across store builds and most patches.
Field offsets come from a UE4SS header dump and are listed with their class and field names in `src/ToolsOfP/Game/Offsets.cs`.

## Credits

Built on the foundation of [Hunter's Practice Tool](https://github.com/JeanSansTerre/Hunters-Practice-Tool).
Class layouts dumped with [RE-UE4SS](https://github.com/UE4SS-RE/RE-UE4SS) and its Lies of P game config.
Headings use Cormorant Garamond (SIL Open Font License).

## License

GPL-3.0. See `LICENSE`.
