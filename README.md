# Tools of P

A practice tool for **Lies of P** on PC, made for runners (no-hit runs, speedruns): practice bosses and routes without losing time to deaths, shops and grinding.

> **Offline practice only.** Don't use it while playing online.

## What it does

- **Cheats:** no death, no damage, infinite gauges, items and durability, status immunity, No Clip, freecam, game speed, character speed.
- **Character:** HP, ergo, stats, weapon durability.
- **Warps:** Stargazers, bosses, your own saved spots.
- **Items** and **Menus:** any item, and the game's menus and shops from anywhere.
- **Bosses:** no death, HP, phases, repeat one attack, info overlay.
- **Debug:** hitboxes, hurtboxes, collision, enemy sight, trigger zones, navmesh.
- **Hotkeys** for nearly everything.

## Fair runs

While a cheat is on, the game's loading screens are slightly warmer in colour. Once a cheat has been used, they also show a small code in the corner until the game is restarted, even with everything off again, so a recording shows whether a run was practice. No Death on its own changes nothing.

Type the code in **Settings > Read a run code** to see which cheats were on, which were used before since the game started, when a cheat was last active, and with which version. Cheats last active before a run started are only practice. It deters cheating but isn't proof: the source is public, so a skilled person could fake a code or remove it.

## Download

Get `ToolsOfP.exe` from the [releases page](../../releases). Put it in its own folder (it saves `ToolsOfP.settings.json` next to itself).
Windows SmartScreen may warn that the exe isn't signed: click **More info**, then **Run anyway**.

The tool updates itself: **Check for updates** at the top right. In **Settings**, tick **Get test builds** for the newest build from every change.

## Requirements

- Windows 10 or 11, 64-bit.
- Lies of P on any PC store. The tool looks for the game's `LOP-*-Shipping.exe` process, so Steam and other store builds are recognised. Tested on Steam so far.

## How it works

The tool runs next to the game as its own window and reads and writes the game's memory; some features call the game's own functions.
Lies of P is built on Unreal Engine 4.27. The tool finds the engine's object list (`GUObjectArray`) and name table (`FNamePool`) by their shape in memory rather than by byte signatures, then finds game objects by class name. That keeps it working across store builds and most patches.
Field offsets come from a UE4SS header dump and are listed with their class and field names in `src/ToolsOfP/Game/Offsets.cs`.

## Build it yourself

Needs the .NET 8 SDK.

```
dotnet publish src/ToolsOfP/ToolsOfP.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

## Credits

Built on the foundation of [Hunter's Practice Tool](https://github.com/JeanSansTerre/Hunters-Practice-Tool).
Class layouts dumped with [RE-UE4SS](https://github.com/UE4SS-RE/RE-UE4SS) and its Lies of P game config.
Headings use Cormorant Garamond (SIL Open Font License).

## License

GPL-3.0. See `LICENSE`.
