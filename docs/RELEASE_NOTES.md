Test build: safer arrival lock.

- Warps: the tool now waits until the new character is fully set up (stats loaded, half a second old) before blocking its movement until the arrival animation. Calling into it earlier may be what crashed Coolant Control Room.
- Every warp writes ToolsOfP-warplog.txt (each step with its time). If a warp crashes the game, please send that file.
