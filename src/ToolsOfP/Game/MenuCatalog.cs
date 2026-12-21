namespace ToolsOfP.Game;

/// <summary>
/// The menus of the Menu tab, from JeanSansTerre's ToolsOfP-menus.txt (Dec 20): widget table rows and the NPC dialog
/// options that open them (DialogQuestInfoAsset). Shop names are first guesses from the game's code names.
/// </summary>
public static class MenuCatalog
{
    public static readonly MenuEntry[] All =
    {
        // Hotel Krat NPCs: Sophia, Eugénie (BlackSmith), the P-Organ.
        new("Hotel Krat", "Level Up", "Sophia: Level up", "CharacterUpgrade", ""),
        new("Hotel Krat", "P-Organ", "P-Organ: Activate P-Organ", "Quartz", ""),
        new("Hotel Krat", "Activate P-Organ Phase", "Stargazer: Activate P-Organ (spends Quartz, ULQuartzSystem::RequestUpgradeCoreLevel)", "@CoreLevel", ""),
        new("Hotel Krat", "Recalibrate P-Organ", "Pieta / golden tree: Recalibrate P-Organ", "Quartz_Custom", ""),
        new("Hotel Krat", "Weapon Upgrade", "Eugénie: Upgrade Weapon", "BladeReinforced", ""),
        new("Hotel Krat", "Crank", "Eugénie: Alter handle", "HandleCorrection", ""),
        new("Hotel Krat", "Assemble Weapons", "Eugénie / Stargazer: Assemble Weapons", "WeaponCustom", ""),
        new("Hotel Krat", "Storage", "Stargazer: Use Storage", "Locker", ""),

        new("Legion Arm", "Switch Legion Arm", "Stargazer / Woodpecker: Switch Legion Arm", "SlaveArmEquipment", ""),
        new("Legion Arm", "Modify Legion Arm", "Woodpecker: Modify Legion Arm", "SlaveArmReinforce", ""),
        new("Legion Arm", "Reset Legion Arm", "Pieta / golden tree: Reset Legion Arm", "SlaveArmReinforce_Reset", ""),
        new("Legion Arm", "Craft Legion Arm", "Woodpecker: Craft Legion Arm (special shop legion_arms_shop)", "ExchangeShop", "legion_arms_shop"),

        new("Stargazer", "Teleport", "Stargazer: Teleport to another Stargazer", "Teleport", ""),
        new("Stargazer", "Switch Grindstone", "Stargazer / Venigni: Switch Grindstone of Grinder", "GrinderTransition", ""),
        new("Stargazer", "Switch Wishstone", "Stargazer / Giangio: Switch the Cube's Wishstone", "MonardTransition", ""),
        new("Stargazer", "Boss Rematch", "Hotel Stargazer after an ending: Boss Rematch", "BossChallenge", ""),
        new("Stargazer", "Boss Rush", "Boss Rush: Select another boss", "BossRush", ""),
        new("Stargazer", "Boss Rush Progress", "Boss Rush: Check progress", "BossRushStatus", ""),

        // Shops (window row Shop + shop code). Tiers are not separate codes: goods unlock with the global variables
        // Shop_Krat / Shop_Venigni (0-3) and with the NG+ round.
        new("Shops", "Polendina's Shop", "Polendina, Hotel Krat (ShopKeeper)", "Shop", "ShopKeeper", "Shop_Krat", 4),
        new("Shops", "Pulcinella's Shop", "Pulcinella, Hotel Krat (Venignishop)", "Shop", "Venignishop", "Shop_Venigni", 4),
        new("Shops", "Elysion Boulevard Merchant", "Wandering merchant, Elysion Boulevard (CH02_ShopKeeper)", "Shop", "CH02_ShopKeeper"),
        // Same merchant as Elysion Boulevard (q_merchant_nst), second stock. JeanSansTerre: a shop by the Cerasani Alley Stargazer
        // that's gone after the Green Monster of the Swamp; best match, unconfirmed.
        new("Shops", "Cerasani Alley Merchant", "Wandering merchant by the Cerasani Alley Stargazer, gone later in the story (dummy_market)", "Shop", "dummy_market"),
        new("Shops", "Malum District Merchant", "Black market, Malum District (CH05_ShopKeeper)", "Shop", "CH05_ShopKeeper"),
        new("Shops", "Test Subject 826's Shop", "Test Subject 826 (CH06_ShopKeeper)", "Shop", "CH06_ShopKeeper"),
        new("Shops", "Lorenzini Arcade Merchant", "Merchant, Lorenzini Arcade (CH07_ShopKeeper)", "Shop", "CH07_ShopKeeper"),
        new("Shops", "Abandoned Apartment Merchant", "Merchant, Abandoned Apartment (CH09_ShopKeeper)", "Shop", "CH09_ShopKeeper"),
        new("Shops", "Black Cat's Shop", "Black Cat (Catshop, 1 item)", "Shop", "Catshop"),

        new("Special Shops", "Alidoro", "Alidoro: special weapons for Rare Ergo (epic_weapon_shop)", "ExchangeShop", "epic_weapon_shop"),
        new("Special Shops", "Giangio", "Giangio: golden shop (Goldenshop)", "ExchangeShop", "Goldenshop"),

        new("DLC", "Carnival Garden Merchant", "DLC merchant, Carnival Garden (DLC_CH01_Zoo_Shop)", "Shop", "DLC_CH01_Zoo_Shop"),
        new("DLC", "Archon Fleet Merchant", "DLC merchant, Archon Fleet (DLC_CH03_Sea_Shop)", "Shop", "DLC_CH03_Sea_Shop"),
        new("DLC", "Eugénie's Station Shop", "Eugénie, DLC station (DLC_Stone_Shop)", "Shop", "DLC_Stone_Shop"),
        new("DLC", "Klaus", "Collector Klaus: Trade Ancient Disks (LionShop)", "ExchangeShop", "LionShop", "DLC_Collector_Shop", 3),
    };
}
