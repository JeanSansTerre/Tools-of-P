Test build: crash fix for Stargazers you haven't activated.

- Right after a warp, the tool says "Still loading from the last warp" instead of "Load a save first". It waits a few seconds after each load before touching the new character.
- Warps: Stargazers you haven't activated crashed the game during the load (Shipwreck Exterior and Interior, Coolant Control Room). Since 1.0.83 the tool used the game's own Stargazer warp for them, and the game only expects that warp for Stargazers you've activated. They use the world teleport again. The arrival lock (1.0.87+) now handles the invisible walking instead.
- Every warp writes ToolsOfP-warplog.txt. If a warp still crashes, please send it.
