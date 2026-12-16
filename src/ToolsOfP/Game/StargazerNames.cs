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
    };

    public static string Chapter(int category, bool dlc)
    {
        if (dlc) return $"Overture {Roman(category)}".Trim();
        var name = category >= 0 && category < Chapters.Length ? Chapters[category] : $"Chapter {category}";
        return category == 0 ? name : $"{Roman(category)}. {name}";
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
        ["LD_Hotel_I_Main"] = "Hotel Krat (later)",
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
        ["LD_Underdark_S"] = "Relic of Trismegistus Entrance",
        ["LD_Underdark_Ruin_BossRoom"] = "Relic of Trismegistus Combat Field",
        ["LD_Monastery_A_BlackBeach"] = "Black Seaside",
        ["LD_Monastery_A_Enterance"] = "Arche Abbey Entrance",
        ["LD_Monastery_A_OuterWall"] = "Arche Abbey Outer Wall",
        ["LD_Monastery_B_HiddenBossRoom"] = "Under the Abyss",
    };

    /// <summary>The English name, or a readable form of the game's code (LD_Station_Plaza: "Station Plaza").</summary>
    public static string Name(string code)
    {
        if (Known.TryGetValue(code, out var n)) return n;
        var s = code.StartsWith("LD_", StringComparison.OrdinalIgnoreCase) ? code[3..] : code;
        s = s.Replace("Cathrdal", "Cathedral").Replace("Enterance", "Entrance").Replace('_', ' ');
        return System.Text.RegularExpressions.Regex.Replace(s, "(?<=[a-z])(?=[A-Z])", " ");
    }

    public static bool IsTest(string code) => code.StartsWith("Test", StringComparison.OrdinalIgnoreCase);
}
