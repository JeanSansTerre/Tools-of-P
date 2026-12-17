Test build: arrival lock crash fix.

- Warps: 1.0.86 could crash the game during the load (Savanna). It locked your old character's movement, and that character is destroyed by the load. Now only the new character is locked, until its arrival animation has played (6 s at most).
