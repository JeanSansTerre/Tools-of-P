Test build: No Roll stops the dodge command itself, Repair uses the game's own full restore.

- No Roll: the game's dodge commands (the normal and locked-on ones) are now dropped before the game picks an action, so the roll shouldn't start at all and no stamina is used. The first time you turn it on, the tool writes ToolsOfP-noroll.txt next to itself; if it doesn't work, please send that file.
- Repair: also runs the game's own full weapon restore (the one used when resting), which should stop the first hit from bouncing off.
