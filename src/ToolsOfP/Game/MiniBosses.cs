using ToolsOfP.Settings;

namespace ToolsOfP.Game;

/// <summary>
/// Spots in front of each mini boss (main game, then DLC), recorded by JeanSansTerre with the Custom tab (Dec 17). Warped to like
/// custom spots: load the nearest Stargazer, then move there.
/// </summary>
internal static class MiniBosses
{
    public const string Prefix = "MiniBoss_";

    public static readonly CustomWarp[] Spots =
    {
        new() { Name = "Mad Donkey", Level = "LV_Zone_B_P", X = 40149.414f, Y = -18095.904f, Z = 7143.411f, Yaw = -90.00002f, Anchor = "LD_Boutique_Apt" },
        new() { Name = "Puppet of the Future", Level = "LV_Zone_B_P", X = 62845.977f, Y = -41107.45f, Z = 6039.239f, Yaw = 85.58142f, Anchor = "LD_Factory_ControlRoom" },
        new() { Name = "Survivor", Level = "LV_Zone_B_P", X = 65551.84f, Y = -43616.05f, Z = 5962.101f, Yaw = -175.84816f, Anchor = "LD_Factory_ControlRoom" },
        new() { Name = "The Atoned", Level = "LV_Zone_B_P", X = 43587.324f, Y = -61925.19f, Z = 5294.7373f, Yaw = 6.1736226f, Anchor = "LD_Cathrdal_Village" },
        new() { Name = "White Lady", Level = "LV_Zone_A_P", X = 49238.78f, Y = 23500.863f, Z = 5202.275f, Yaw = 91.1645f, Anchor = "LD_CultureStreet_Subway" },
        new() { Name = "Mad Clown Puppet", Level = "LV_Zone_A_P", X = 54641.223f, Y = 11753.106f, Z = 7650.7124f, Yaw = 37.089066f, Anchor = "LD_CultureStreet_Opera_S" },
        new() { Name = "Owl Doctor", Level = "LV_Zone_E_P", X = 29512.05f, Y = 98163.87f, Z = 6006.002f, Yaw = -35.2226f, Anchor = "LD_Puppet_Grave_Swamp" },
        new() { Name = "Walker of Illusions", Level = "LV_Zone_E_P", X = 20951.393f, Y = 33732.676f, Z = 6557.881f, Yaw = 75.33791f, Anchor = "LD_Station_Breakdown" },
        new() { Name = "Robber Weasel", Level = "LV_Zone_E_P", X = 14749.479f, Y = 53649.566f, Z = 4458.275f, Yaw = -92.10964f, Anchor = "LD_Station_Lobby" },
        new() { Name = "Door Guardian", Level = "LV_Zone_D_P", X = 4979.1353f, Y = 42384.89f, Z = 10209.15f, Yaw = -88.3241f, Anchor = "LD_Monastery_A_Enterance" },
        new() { Name = "Black Cat", Level = "LV_Zone_D_P", X = 13809.457f, Y = 3585.0989f, Z = 22210.176f, Yaw = 148.29343f, Anchor = "LD_Monastery_A_BrokenTower" },
        new() { Name = "Red Fox", Level = "LV_Zone_D_P", X = 8833.445f, Y = -7455.2197f, Z = 45465.49f, Yaw = 143.90874f, Anchor = "LD_Monastery_B_InnerTower" },
        new() { Name = "Tyrannical Predator", Level = "DLC_LV_Zone_A_P", X = -25319.484f, Y = -23103.967f, Z = 472.93484f, Yaw = 125.3131f, Anchor = "DLC_LD_Krat_Zoo_Savana" },
        new() { Name = "Veronique, Leader of the Sweepers", Level = "DLC_LV_Zone_B_P", X = 530.3017f, Y = 13071.083f, Z = -8470.527f, Yaw = -93.62366f, Anchor = "DLC_LD_Underground_Lab_ControlRoom" },
        new() { Name = "Premetamorphic Green Hunter", Level = "DLC_LV_Zone_B_P", X = -10.7294035f, Y = 19129.15f, Z = -3929.267f, Yaw = -4.3105483f, Anchor = "DLC_LD_Underground_Ruin_GreenHunter" },
        new() { Name = "Lumacchio, Leader of The Bastards", Level = "DLC_LV_Zone_C_P", X = 57920.906f, Y = -14307.211f, Z = 374.24658f, Yaw = -23.076702f, Anchor = "DLC_LD_Winter_Sea_WreckedShip_Portal" },
    };

    public static CustomWarp? Find(string codeName) =>
        codeName.StartsWith(Prefix) ? Spots.FirstOrDefault(s => Prefix + s.Name == codeName) : null;

    public static IEnumerable<GameConnection.Warp> Warps() =>
        Spots.Select(s => s.Level.StartsWith("DLC_")
            ? new GameConnection.Warp(0, Prefix + s.Name, s.Name, 3, false, "DLC Mini Bosses")
            : new GameConnection.Warp(0, Prefix + s.Name, s.Name, 2, false, "Mini Bosses"));
}
