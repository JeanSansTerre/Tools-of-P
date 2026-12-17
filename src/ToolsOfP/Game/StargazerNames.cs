namespace ToolsOfP.Game;

/// <summary>
/// English names for the Stargazers and chapters, used when the game's own text can't be read. Chapter numbers are
/// the teleport table's _torsioncoil_category (JeanSansTerre: area I's Stargazers make way for IX's). Stargazer names from
/// the community checklists, matched to the game's codes where each chapter's count lines up.
/// </summary>
public static class StargazerNames
{
    private static readonly string[] Chapters =
    {
        "Hotel Krat", "Krat Central Station", "Elysion Boulevard", "Venigni Works", "St. Frangelico Cathedral",
        "Malum District", "Estella Opera House", "Grand Exhibition", "Barren Swamp", "Krat Central Station",
        "Relic of Trismegistus", "Arche Abbey",
        // Overture (DLC)
        "Krat Zoo", "Zelator Underground Facility", "Ancient Ruins Excavation Site", "Sea Cliffs", "Monad Charity House",
    };

    public static string Chapter(int category, bool dlc)
    {
        if (dlc && category == 0) return "Overture";
        var name = category >= 0 && category < Chapters.Length ? Chapters[category] : $"Chapter {category}";
        // The DLC numbers its own chapters I to V (JeanSansTerre): table categories 12 to 16.
        var number = dlc ? category - 11 : category;
        return category == 0 ? name : $"{Roman(number)}. {name}";
    }

    public static string Roman(int n)
    {
        if (n <= 0 || n > 39) return n <= 0 ? "" : n.ToString();
        var tens = new[] { "", "X", "XX", "XXX" };
        var ones = new[] { "", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX" };
        return tens[n / 10] + ones[n % 10];
    }

    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LD_Hotel_Main"] = "Hotel Krat",
        ["LD_Hotel_I_Main"] = "Hotel Krat (attacked)",
        ["LD_Station_Plaza"] = "Krat Central Station Plaza",
        ["LD_Station_Festival"] = "Cerasani Alley",
        ["LD_Boutique_S"] = "Elysion Boulevard Entrance",
        ["LD_Boutique_Apt"] = "Inside the House on Elysion Boulevard",
        ["LD_TownHall_Road"] = "Krat City Hall",
        ["LD_TownHall_BossRoom"] = "Krat City Hall Courtyard",
        ["LD_Factory_S"] = "Workshop Union Entrance",
        ["LD_Factory_Channel"] = "Workshop Union Culvert",
        ["LD_Factory_ControlRoom"] = "Venigni Works Control Room",
        ["LD_Factory_BossRoom"] = "Center of Venigni Works",
        ["LD_Cathrdal_Village"] = "Moonlight Town",
        ["LD_Cathrdal_Road"] = "Path of Misery",
        ["LD_Cathrdal_S"] = "St. Frangelico Cathedral Chapel",
        ["LD_Cathrdal_Library"] = "St. Frangelico Cathedral Library",
        ["LD_Cathrdal_BossRoom"] = "Archbishop's Altar",
        ["LD_OldTown_Pilgrimage"] = "Path of the Pilgrim",
        ["LD_OldTown_S"] = "Malum District",
        ["LD_OldTown_BossRoom"] = "Malum District Town Hall",
        ["LD_CultureStreet_S"] = "Rosa Isabelle Street Entrance",
        ["LD_CultureStreet_Subway"] = "Rosa Isabelle Street Culvert",
        ["LD_CultureStreet_Opera_S"] = "Estella Opera House Entrance",
        ["LD_CultureStreet_Opera_BossRoom"] = "Estella Opera House Stage",
        ["LD_Arcade_S"] = "Lorenzini Arcade",
        ["LD_ExhibitionHall_Center"] = "Grand Exhibition Gallery", // Plaza sent JeanSansTerre out of bounds
        ["LD_ExhibitionHall_BossRoom"] = "Grand Exhibition Conference Room",
        ["LD_ExhibitionHall_Pieta"] = "Saintess of Mercy Statue",
        ["LD_Puppet_Grave_S"] = "Barren Swamp Entrance",
        ["LD_Puppet_Grave_Swamp"] = "Barren Swamp",
        ["LD_Puppet_Grave_Valley"] = "Barren Swamp Ravine",
        ["LD_Puppet_Grave_Bridge"] = "Barren Swamp Bridge",
        ["LD_Puppet_Grave_BossRoom"] = "Barren Swamp Nest",
        ["LD_Puppet_Grave_Mine"] = "Hermit's Cave",
        ["LD_Station_Platform"] = "Krat Central Station Platform",
        ["LD_Station_Lobby"] = "Krat Central Station Lobby",
        ["LD_Station_House"] = "Abandoned Apartment",
        ["LD_Station_Breakdown"] = "Collapsed Street",
        ["LD_Station_Street"] = "Krat Central Station Street",
        ["LD_Underdark_Ruin_Enterance"] = "Relic of Trismegistus Entrance", // lands on the Stargazer from any chapter (JeanSansTerre)
        ["LD_Underdark_Ruin_BossRoom"] = "Relic of Trismegistus Combat Field",
        ["LD_Monastery_A_BlackBeach"] = "Black Seaside",
        ["LD_Monastery_A_Enterance"] = "Arche Abbey Entrance",
        ["LD_Monastery_A_OuterWall"] = "Arche Abbey Outer Wall",
        ["LD_Monastery_A_BrokenTower"] = "Arche Abbey Broken Rift",
        ["LD_Monastery_A_BossRoomReady"] = "Arche Abbey Prayer Room",
        ["LD_Monastery_A_BossRoom"] = "Ascension Bridge",
        ["LD_Monastery_B_InnerTower"] = "Arche Abbey Upper Part - Inside",
        ["LD_Monastery_B_6F"] = "Arche Abbey Upper Part - Internal Bridge",
        ["LD_Monastery_B_BossRoom"] = "Arche Abbey Cradle of the Gods",
        ["LD_Monastery_B_HiddenBossRoom"] = "Under the Abyss",
        // Overture
        ["DLC_LD_Krat_Zoo_Enter_2nd"] = "DLC Entrance",
        ["DLC_LD_Krat_Zoo_FirstEntry"] = "Strange Forest",
        ["DLC_LD_Krat_Zoo_Main"] = "Hall of Adventure",
        ["DLC_LD_Krat_Zoo_RainForest"] = "Jungle Zone Walkway",
        ["DLC_LD_Krat_Zoo_Savana"] = "Savanna Experience Center",
        ["DLC_LD_Krat_Zoo_Swamp"] = "Greenhouse Outdoor Garden",
        ["DLC_LD_Krat_Zoo_GreenHouse"] = "Greenhouse Interior",
        ["DLC_LD_Krat_Zoo_BossRoom"] = "Markiona's Birdcage",
        ["DLC_LD_Krat_Zoo_Garden"] = "Carnival Garden",
        ["DLC_LD_Krat_Zoo_Tram"] = "Zoo Tram Station",
        ["DLC_LD_Deserted_Hotel_Main"] = "Eventide Hotel Krat",
        ["DLC_LD_Underground_Lab_Enterance"] = "Zelator Underground Facility",
        ["DLC_LD_Underground_Lab_Control"] = "Security Area",
        ["DLC_LD_Underground_Lab_ControlRoom"] = "Coolant Control Room",
        ["DLC_LD_Underground_Lab_Laboratory"] = "Elixir Research Zone",
        ["DLC_LD_Underground_Ruin_Enterance"] = "Ancient Ruins Excavation Site",
        ["DLC_LD_Underground_Ruin_Mine"] = "Ergo Mining Site",
        ["DLC_LD_Underground_Ruin_GreenHunter"] = "Closed Mine Tunnel",
        ["DLC_LD_Underground_Ruin_Dock"] = "Pistris Harbor",
        ["DLC_LD_Underground_Ruin_Boss"] = "Destroyed Tram Station",
        ["DLC_LD_Underground_Ruin_BossRoom"] = "Sealed Arm of God's Altar",
        ["DLC_LD_Winter_Sea_Enterance"] = "Sea Cliffs",
        ["DLC_LD_Winter_Sea_Beach"] = "Archon Fleet Shipwreck",
        ["DLC_LD_Winter_Sea_BeachCave"] = "Coastal Cave Hideout",
        ["DLC_LD_Winter_Sea_WreckedShip"] = "Shipwreck Exterior",
        ["DLC_LD_Winter_Sea_Whale"] = "Shipwreck Interior",
        ["DLC_LD_Winter_Sea_FrozenSea"] = "Frozen Coast",
        ["DLC_LD_Winter_Sea_LightHouse"] = "Krat Lighthouse",
        ["DLC_LD_Winter_Sea_Forest"] = "Pleroma Forest Cave",
        ["DLC_LD_Winter_Sea_Mansion"] = "Monad Charity House",
        ["DLC_LD_Winter_Sea_Mansion_Basement"] = "Monad Charity House Cellar",
        ["DLC_LD_Winter_Sea_Mansion_Library"] = "Valentinus's Study",
        ["DLC_LD_Winter_Sea_Mansion_2F"] = "Rose Garden Entrance",
    };

    /// <summary>The Boss Challenge entrances (DLC_BC_CHxx_Boss): the game's own teleport spot in front of each boss.</summary>
    public static readonly Dictionary<string, (string Name, bool Dlc)> Bosses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DLC_BC_CH01_Boss"] = ("Parade Master", false),
        ["DLC_BC_CH02_Boss"] = ("Scrapped Watchman", false),
        ["DLC_BC_CH03_Boss"] = ("King's Flame, Fuoco", false),
        ["DLC_BC_CH04_Boss"] = ("Fallen Archbishop Andreus", false),
        ["DLC_BC_CH05_Boss"] = ("Eldest of the Black Rabbit Brotherhood", false),
        ["DLC_BC_CH06_Boss"] = ("King of Puppets", false),
        ["DLC_BC_CH07_Boss"] = ("Champion Victor", false),
        ["DLC_BC_CH08_Boss"] = ("Green Monster of the Swamp", false),
        ["DLC_BC_CH09_Boss"] = ("Corrupted Parade Master", false),
        ["DLC_BC_CH11_Boss"] = ("Black Rabbit Brotherhood (rematch)", false),
        ["DLC_BC_CH12_Boss"] = ("Laxasia the Complete", false),
        ["DLC_BC_CH13_Boss"] = ("Simon Manus", false),
        ["DLC_BC_CH14_Boss"] = ("Nameless Puppet", false),
        ["DLC_BC_CH15_Boss"] = ("Markiona, Puppeteer of Death", true),
        ["DLC_BC_CH16_Boss"] = ("Anguished Guardian of the Ruins", true),
        ["DLC_BC_CH17_Boss"] = ("Arlecchino the Blood Artist", true),
        ["DLC_BC_CH18_Boss"] = ("Two-Faced Overseer", true),
    };

    /// <summary>The English name, or a readable form of the game's code (LD_Station_Plaza: "Station Plaza").</summary>
    public static string Name(string code)
    {
        if (Known.TryGetValue(code, out var n)) return n;
        var s = code.StartsWith("DLC_", StringComparison.OrdinalIgnoreCase) ? code[4..] : code;
        s = s.StartsWith("LD_", StringComparison.OrdinalIgnoreCase) ? s[3..] : s;
        s = s.Replace("Cathrdal", "Cathedral").Replace("Enterance", "Entrance").Replace('_', ' ');
        return System.Text.RegularExpressions.Regex.Replace(s, "(?<=[a-z])(?=[A-Z])", " ");
    }

    /// <summary>Entries that aren't real Stargazers (JeanSansTerre).</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "LD_Station_BossRoom",
        "LD_OldTown_Bridge",
        "LD_ExhibitionHall_Plaza", // out of bounds from another chapter (JeanSansTerre)
        "LD_Underdark_Lab",
        "LD_Underdark_Ruin_S",
        "LD_Monastery_A_SeedRoom",
        "DLC_LD_Winter_Sea_Boss",
        "LD_Underdark_S", // out of bounds when warping from another chapter (JeanSansTerre)
    };

    /// <summary>Chapter fixes: the game files Strange Forest under chapter 0.</summary>
    public static int Category(string code, int category) =>
        code.Equals("DLC_LD_Krat_Zoo_Enter_2nd", StringComparison.OrdinalIgnoreCase) ? 12 : category;

    /// <summary>Order fixes within a chapter: the DLC entrance goes first (JeanSansTerre).</summary>
    public static int Order(string code, int index) =>
        code.Equals("DLC_LD_Krat_Zoo_Enter_2nd", StringComparison.OrdinalIgnoreCase) ? -1
        : index;

    /// <summary>Boss list order: by chapter number, except the Two-Faced Overseer (CH18), which comes in the game
    /// right after Markiona (CH15) and before the Anguished Guardian (CH16) (JeanSansTerre).</summary>
    public static int BossOrder(string code, int index)
    {
        var m = System.Text.RegularExpressions.Regex.Match(code, @"_CH(\d+)_");
        if (!m.Success) return 10_000 + index;
        var ch = int.Parse(m.Groups[1].Value);
        return ch == 18 ? 155 : ch * 10;
    }

    /// <summary>Stargazers only offered once the save has activated them: warping there earlier breaks the game
    /// (Black Seaside on a low-progress save: wrong clothes, then a crash, JeanSansTerre 1.0.75).</summary>
    public static readonly HashSet<string> NeedsActivation = new(StringComparer.OrdinalIgnoreCase)
    {
        "LD_Monastery_A_BlackBeach",
    };

    public static bool IsTest(string code, string chapter) =>
        code.StartsWith("Test", StringComparison.OrdinalIgnoreCase) || chapter.Equals("Test", StringComparison.OrdinalIgnoreCase) || Hidden.Contains(code);
}
