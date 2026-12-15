Test build: No Roll fix, Repair uses the game's own full restore.

- No Roll: 1.0.42 hooked the wrong game function (your ToolsOfP-noroll.txt showed it). This build finds the right one, so the roll shouldn't start at all and no stamina is used. It still writes ToolsOfP-noroll.txt the first time you turn it on.
- Repair: also runs the game's own full weapon restore (the one used when resting), which should stop the first hit from bouncing off.
