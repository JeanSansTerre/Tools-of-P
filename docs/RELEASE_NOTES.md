Test build: special weapons.

- Character Speed: a checkbox and a speed box in % (10 to 400) slow down or speed up your character only, while enemies and the world keep their speed. Can be combined with Game Speed. Hotkeys for on/off, faster and slower. Test builds write ToolsOfP-characterspeed.txt.

- Bosses: a Kill button next to the boss HP buttons kills the nearest boss, also with No Death on. Hotkey: Boss: kill.

- Debug tab: Map collision shows what stops characters and shots, up to 15 m around you. Pink lets shots through, red only stops shots.

- Bosses: Repeat attack. A boss keeps doing the last attack it did, combo included. "Pick next attack" takes the next one instead, and the Attack list picks one by name. The attack is kept when you retry the fight; a new phase picks a new one. Both have hotkeys. Test builds write ToolsOfP-bossrepeat.txt.

- Game Speed and Freecam: using Freecam while the game is frozen at 0% no longer leaves the game stuck.

- Debug tab: the box around an enemy you hit no longer turns into an active hitbox while the enemy recovers.

- Game Speed: goes down to 0%, which freezes the game. Raise the speed or turn Game Speed off to continue.

- Debug tab: Navmesh shows the floor enemies can walk on, up to 25 m around you. Bright lines are its edges: enemies can't walk past them.

- Debug tab: the box around an enemy that reels from your hit is no longer shown as an active hitbox (it's grey, and hidden with Active hitboxes only). It comes with the enemy's hit animation, not with an attack.

- Debug tab: your weapon's hitbox shows while you swing. The hit window is read from the attack animation; until one is found, the part of the swing that strikes sparks is used.

- Debug tab: Draw in the game uses the engine's list for lasting lines; the one tried first is emptied by the game every frame, so the overlay took over.

- Debug tab: the game now draws the shapes itself (Draw in the game, on by default), so walls, characters and menus cover them and they don't trail behind the camera. Show through walls keeps them visible. If the game can't do it, the overlay takes over, with less lag than before (Lag correction slider). Hitboxes are yellow and hurtboxes blue, for you and the enemies.

- Debug tab: shapes have the right size and place (the tool misread the camera's zoom, so they looked too small and far behind the characters). They now also follow the view the game really drew its last picture with. Active hitboxes only (on by default) shows a hitbox only while it can hit, read from the attack animation.

- Debug tab: views drawn over the game. Hitboxes (yours green, enemies' red, a weapon that isn't attacking grey), hurtboxes, character collision, enemy sight, trigger zones and invisible walls. Hide map, characters, effects or fog so they stand out. Each has a hotkey. Needs the game in borderless or windowed mode. Test builds write ToolsOfP-debugviews.txt.

- Game Speed (experimental): a checkbox and a speed box in % (10 to 400) slow down or speed up the whole game. Hotkeys for on/off, faster and slower. Loading screens run at normal speed. Test builds write ToolsOfP-gamespeed.txt.

- Bosses: Stay in phase and Next phase also look for HP checks inside a boss's behavior tree (Parade Master changed phase with Stay in phase on). ToolsOfP-bossphase.txt now holds each boss's whole tree.

- Boss overlay: the button remembers on/off between sessions, and the overlay only shows while a boss is near (the "Hide when no boss is near" option is gone).

- Bosses: boss phase. "Stay in phase" keeps a boss in its current phase however low its HP goes; "Next phase" sets its HP to where the next phase begins, so the game starts it (press it again for phase 3). Both have hotkeys. Bosses whose next phase is a new health bar stop at 1 HP with Stay in phase, and need one hit after Next phase. Test builds write ToolsOfP-bossphase.txt.

- Boss overlay: while one ailment runs, the tool also looks for the other ailments' gauges outside the list it read before (a second bar stayed empty until the first ailment ended). Test builds log each ailment gauge found to ToolsOfP-bossinfo.txt.

- Boss overlay: the ailment bars fill as the ailment builds up (read from the boss's own gauge, found in JeanSansTerre's log) and slowly drain as the game lets it wear off. The number after the slash is the boss's real proc mark, which rises after each proc.

- Boss overlay: each ailment bar (Overheat, Electric Shock, Decay) has its own checkbox. The bars always show, with the buildup and the boss's resistance as numbers (for example 0 / 274: the boss procs at 274). The boss's name and the phase change were confirmed on Parade Master. The buildup before a proc isn't found yet; test builds log the ailment data that changes to ToolsOfP-bossinfo.txt.

- Boss overlay: damage reductions read like the wiki (Slash 10, not 1000). Ailment numbers are replaced by one bar per ailment building up on the boss (Overheat, Electric Shock and Decay, the only ones a boss can get): it procs when the bar is full, then the bar shows the time left. Test builds log each ailment's gauge to ToolsOfP-bossinfo.txt.

- Bosses: boss overlay. A see-through window above the game shows the nearest boss's HP, phase, stagger gauge, damage reductions and ailment resistances. Each part can be turned off, and the window's opacity and backdrop have their own sliders. Drag it to move it; Click-through lets clicks reach the game. Needs the game in borderless or windowed mode. Hotkey: Boss overlay. Test builds write ToolsOfP-bossinfo.txt (every boss stat and phase change).

- Freecam: the game is paused the plain way again and the tool shows the flying camera itself, so the controller code that kept turning the character with the left stick no longer runs while frozen.

- Freecam: the character keeps its facing while frozen (it no longer follows the controller's rotation then, and gets its exact facing back when the game unfreezes). Going back to Normal puts the camera behind the character.

- Freecam: the character no longer turns with the sticks while the game is frozen (its input is off until the freecam unfreezes). Opening a menu no longer drops back to the normal camera behind a frozen game: the freecam camera is put back.

- Freecam: one button (and hotkey) cycles Normal, Free and Locked. Free freezes the game and flies the camera through walls (left stick moves, right stick looks, RT up, LT down); Locked leaves the camera where it is and the game runs again. Speed box in m/s with faster/slower hotkeys. Test builds write ToolsOfP-freecam.txt.

- Warps: owned Stargazers use the same warp as unowned ones (the menu warp crashed after spending Quartz at the P-Organ).
- Warps: the arrival lock is lifted through the controller the player has at that moment (a crash at "unlocking" after spending Quartz at the P-Organ). The warp log notes when the controller was replaced.
- Items: Quartz is listed again (in Materials); it was taken for an unnamed item.
- Items: Faded Whistle and Daylight-Wreathed Horn are in Key Items.
- Items: new categories Key Items (keys and recollections), Records, Exchange Materials, Wishstones, Activate Function; the rest of Core Items is now Grindstones.
- Items: Key Items category (the game's own key group: station, city hall, arcade, abbey keys and so on).
- Items: one entry per amulet, with a Level drop-down for its +1/+2/+3 versions.
- Items: gift copies show their sell price; the second copy of two letters is marked (with memo).
- Debug logs (ToolsOfP-*.txt) are written by test builds only; a public release needs only ToolsOfP.exe.
- No Ailments: Freeze (DLC) toggle.
- No Ailments: the applied-ailment list is read correctly now (it held pointers, not names), so Corruption and Disruption can be taken off. ToolsOfP-ailments-seen.txt lists real names.
- Warps: the tool asks the game again which Stargazers this save has activated before warping (a list from another save crashed the game).
- No Ailments: Overheat, Electric Shock and Decay also block that element's damage. Any ailment that still gets applied is taken off at once (for Corruption and Disruption); names seen go to ToolsOfP-ailments-seen.txt.
- No Clip: speed is in m/s (default 10), with faster/slower hotkeys (1 m/s per press).
- Items: the Level drop-down no longer shows "[3," or a red box. Golden and red records are read from the game's icons (_G / _R).
- No Clip: rising and sinking move the character smoothly (velocity instead of small jumps). Turning No Clip off in mid-air puts you on the ground below, so the fall can't kill you.
- No Clip: no more ice sliding (the character brakes), a Speed box kept between sessions, smooth up/down on the triggers (RT up, LT down; their attacks are off meanwhile). The rise/sink hotkeys glide too.
- Items: legion arm levels go - / I / II / III.
- Items: SURVIVOR's special copy is marked (red), not (golden).
- Items: the two King of Riddles' Surprise Boxes are marked (Fire) and (Decay); one Workshop Master's Workwear.
- Items: DLC golden records are told apart by their icon in the game data; the item log lists each record's icon.
- Items: golden records are marked "(golden)", main game and DLC.
- Items: only one "The Great Venigni's Glasses" (the accessory).
- Items > Legion Arms: a Level drop-down unlocks and activates the arm's upgrade tree up to that level (the tool stops at the arm's highest).
- Items: the Grinder is hidden (the tool had the wrong item before).
- Items > Defense Parts: one entry per part, with a Level drop-down for its upgrades. Press "Reload list" once.
- Items: blades get the Level drop-down and handles the Crank drop-down (each given one per item).
- Items: items the game has no English name for (blank letters, databox interpretations and other unused items) are no longer listed. Press "Reload list" once.
- Items > Blades / Handles: parts the game has no name for (cut content) and the parts of special weapons are no longer listed. Press "Reload list" once.
- Items > Weapons: cranking now uses the weapon's own crank function (no material cost). The crank menu's function did nothing.
- Items: the count is a spin box (arrows or mouse wheel, Shift for 10 at a time).
- Items > Weapons: the Crank drop-down shows for every weapon again, special ones included (they are cranked as a whole).
- Custom warps and mini bosses: after the move, the camera turns to face the way you were facing when you saved the spot.
- Items: key items every character has (Last Resort, Grinder, Monad's Lamp, Pulse Cell) are no longer listed. Wishstones are listed again.
- Custom warps and mini bosses: the tool now waits until the game has finished placing you (the arrival has played, 12 s at most) before moving you to the spot. Moving earlier left you in a blank, unloaded area (Puppet of the Future).
- Items > Weapons: the tool reads each weapon's upgrade table, so special weapons like Death's Talon only offer +0 to +5, and weapons that can't be cranked hide the Crank drop-down. Press "Reload list" once on the Items tab.
- ToolsOfP-items.txt now lists each weapon's max level and whether it can be cranked.
