using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToolsOfP.Settings;

public sealed class HotkeyBinding
{
    public int Key { get; set; }          // Windows virtual-key code
    public bool Ctrl { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }
}

/// <summary>A warp spot the user saved on the Warps > Custom tab.</summary>
public class CustomWarp
{
    public string Name { get; set; } = "";
    /// <summary>The game's persistent level (ULWorldSystem::CurrentLevelName) the spot is in.</summary>
    public string Level { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Yaw { get; set; }
    /// <summary>The nearest Stargazer or boss gate when it was saved: loaded first when warping from another area.</summary>
    public string Anchor { get; set; } = "";
}

/// <summary>The spot of the Save position / Load position buttons and hotkeys.</summary>
public sealed class SavedPosition : CustomWarp
{
    /// <summary>Height of the ground below the spot, or null if there was none.</summary>
    public float? GroundZ { get; set; }
    public float CameraPitch { get; set; }
    public float CameraYaw { get; set; }
}

public sealed class AppSettings
{
    public bool CheckUpdatesAtStartup { get; set; } = true;
    /// <summary>Update from the rolling "latest-test" pre-release instead of the latest release.</summary>
    public bool TestBuilds { get; set; }
    public bool AlwaysOnTop { get; set; } = true;
    public string? GameExe { get; set; }
    public string? GameAumid { get; set; }
    public bool HotkeysEnabled { get; set; } = true;
    public bool HotkeysOnlyWhenGameFocused { get; set; } = true;
    /// <summary>Ergo added by the "Add ergo" button and hotkey.</summary>
    public int ErgoAmount { get; set; } = 100_000;
    public int HpStep { get; set; } = 10;
    /// <summary>No Clip flying speed in m/s (JeanSansTerre wants it kept, in m/s). Builds 1.0.117-119 stored cm/s.</summary>
    public int NoClipSpeed { get; set; } = 10;
    /// <summary>Freecam flying speed in m/s (JeanSansTerre: like No Clip, in m/s).</summary>
    public int FreecamSpeed { get; set; } = 5;
    /// <summary>Game Speed in % of the normal speed.</summary>
    public int GameSpeed { get; set; } = 50;
    /// <summary>Character Speed in % of the normal speed.</summary>
    public int CharacterSpeed { get; set; } = 150;
    /// <summary>Debug tab: line thickness of the shapes drawn over the game.</summary>
    public int DebugLineThickness { get; set; } = 2;
    public bool DebugThroughWalls { get; set; }
    /// <summary>Debug tab: hitboxes only while they can hit (JeanSansTerre).</summary>
    public bool DebugActiveOnly { get; set; } = true;
    /// <summary>Boss overlay (Bosses tab): opacity of the whole window and of its backdrop, in %.</summary>
    public int BossOverlayOpacity { get; set; } = 100;
    public int BossOverlayBackground { get; set; } = 60;
    public bool BossOverlayHp { get; set; } = true;
    public bool BossOverlayPhase { get; set; } = true;
    public bool BossOverlayStagger { get; set; } = true;
    public bool BossOverlayReductions { get; set; } = true;
    public bool BossOverlayResists { get; set; } = true;
    public bool BossOverlayOverheat { get; set; } = true;
    public bool BossOverlayElectric { get; set; } = true;
    public bool BossOverlayDecay { get; set; } = true;
    public bool BossOverlayClickThrough { get; set; }
    /// <summary>The Bosses tab's overlay button, kept between sessions (JeanSansTerre).</summary>
    public bool BossOverlayOn { get; set; }
    public double? BossOverlayLeft { get; set; }
    public double? BossOverlayTop { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }

    /// <summary>The NG+ round each character had before the tool set NG+7, by character name, to undo it.</summary>
    public Dictionary<string, int> NgRoundBefore { get; set; } = new();
    /// <summary>Cheats tab, New game: the weapon to give (Item.CodeName), its upgrade level and its crank.</summary>
    public string NewGameWeapon { get; set; } = "";
    public int NewGameWeaponLevel { get; set; }
    public int NewGameWeaponCrank { get; set; }

    public List<CustomWarp> CustomWarps { get; set; } = new();
    /// <summary>Kept between sessions.</summary>
    public SavedPosition? Position { get; set; }

    /// <summary>Action id -> key. No defaults: the user picks every key.</summary>
    public Dictionary<string, HotkeyBinding> Hotkeys { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "ToolsOfP.settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings();
        }
        catch { /* corrupt file: start fresh */ }
        return new AppSettings();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions)); }
        catch { /* read-only folder: settings just aren't kept */ }
    }
}
