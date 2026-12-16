using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Starts Lies of P from the tool, whichever store it comes from. The tool remembers how the game was started the
/// last time it attached: a packaged (Game Pass / Microsoft Store) game is started through its app id, a Steam copy
/// through Steam, anything else through the launcher exe in the game folder. With nothing remembered, Steam is tried.
/// </summary>
public static class GameLauncher
{
    public const string SteamAppId = "1627720";

    /// <summary>Where the running game comes from: its exe and, for a packaged game, its app id (AUMID).</summary>
    public static (string Exe, string? Aumid) Describe(Process game)
    {
        var exe = game.MainModule?.FileName ?? "";
        string? aumid = null;
        try
        {
            uint len = 512;
            var sb = new StringBuilder((int)len);
            if (GetApplicationUserModelId(game.Handle, ref len, sb) == 0) aumid = sb.ToString();
        }
        catch { }
        return (exe, string.IsNullOrWhiteSpace(aumid) ? null : aumid);
    }

    /// <summary>Starts the game; returns what was done, for the status line.</summary>
    public static string Launch(string? exe, string? aumid)
    {
        if (GameConnection.FindGame() is not null) return "The game is already running.";
        if (!string.IsNullOrEmpty(aumid))
        {
            Start("explorer.exe", @"shell:AppsFolder\" + aumid);
            return "Starting the game (Microsoft Store / Game Pass)...";
        }
        if (!string.IsNullOrEmpty(exe) && exe.Contains(@"\steamapps\", StringComparison.OrdinalIgnoreCase))
        {
            Start("steam://rungameid/" + SteamAppId, null);
            return "Starting the game through Steam...";
        }
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
        {
            // ...\Lies of P\LiesofP\Binaries\Win64\LOP-Win64-Shipping.exe: the launcher exe sits in the game's root folder.
            var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exe)!, @"..\..\.."));
            var launcher = Directory.Exists(root) ? Directory.GetFiles(root, "*.exe").FirstOrDefault() : null;
            var target = launcher ?? exe;
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(target)! });
            return "Starting the game...";
        }
        Start("steam://rungameid/" + SteamAppId, null);
        return "Starting the game through Steam. For another store, start the game once yourself so the tool learns where it is.";
    }

    private static void Start(string file, string? args) =>
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Arguments = args ?? "" });

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr hProcess, ref uint applicationUserModelIdLength, StringBuilder applicationUserModelId);
}
