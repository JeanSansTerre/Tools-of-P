Test build: HP bar fixes.

- Refill HP with No Damage on: the HP bar now fills. Before, the tool set HP to full before calling the game's heal, so the heal had nothing to do and the bar never heard about it.
- HP box: setting HP now goes through the game's heal too, so the bar follows (except when setting exactly 1). The box can no longer go above your max HP.
- From 1.0.36: No Roll can be turned off properly; Settings > Record actions.
