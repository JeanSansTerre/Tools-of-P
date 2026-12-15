Test build: Repair rebuilds the blade, combo table dump.

- Repair: also puts a broken blade back together (the game's own JoinHandleAndBlade) and tells the HUD the new durability right away, instead of waiting for the next hit.
- Settings > Dump combo table: writes ToolsOfP-combo.txt next to the tool, listing what the game checks before it starts each action. This is to block the dodge (and the locked-on dash) before it starts instead of cancelling it.
