using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ToolsOfP.Game;

/// <summary>
/// Test builds: when the game closes, adds to ToolsOfP-crash.txt what the tool was doing (cheats on, what changed
/// lately, the last game functions called), and the call stack from the game's own crash report if it wrote one.
/// </summary>
public sealed partial class GameConnection
{
    private readonly Queue<string> _notes = new();
    private string _cheatsOn = "";

    private void Note(string what)
    {
        if (!Diag.Enabled) return;
        _notes.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {what}");
        while (_notes.Count > 60) _notes.Dequeue();
    }

    /// <summary>Notes every change of the set of cheats that are on.</summary>
    private void NoteCheats()
    {
        if (!Diag.Enabled) return;
        var on = CheatsOn();
        if (on == _cheatsOn) return;
        _cheatsOn = on;
        Note("cheats on: " + on);
    }

    private string CheatsOn() => CheatNames() is { Count: > 0 } on ? string.Join(", ", on) : "none";

    private List<string> CheatNames()
    {
        var list = new List<string>();
        void Add(bool on, string name) { if (on) list.Add(name); }
        Add(NoDamage, "No Damage"); Add(NoDeath, "No Death");
        Add(BossesNoDamage, "Bosses: No Damage"); Add(BossesCantDie, "Bosses: No Death");
        Add(AllNoDamage, "All: No Damage"); Add(AllNoDeath, "All: No Death");
        Add(InfiniteStamina, "Infinite Stamina"); Add(InfiniteFable, "Infinite Fable"); Add(InfiniteLegion, "Infinite Legion");
        Add(InfiniteDurability, "Infinite Durability"); Add(InfiniteItems, "Infinite Items"); Add(InfinitePoise, "Infinite Poise");
        Add(OneShotKill, "One-Shot Kill"); Add(NoRoll, "No Roll"); Add(DisableAi, "Disable AI"); Add(NoClip, "No Clip");
        Add(HoldBossPhase, "Stay in phase"); Add(RepeatBossAttack, "Repeat attack"); Add(BossInfoWanted, "Boss overlay");
        Add(Camera != CameraMode.Normal, "Freecam " + Camera);
        for (var i = 0; i < _hide.Length; i++) Add(_hide[i], HideNames[i]);
        Add(GameSpeedOn, $"Game Speed {GameSpeed}%");
        Add(CharacterSpeedOn, $"Character Speed {CharacterSpeed}%");
        for (var i = 0; i < AilmentImmune.Length; i++) Add(AilmentImmune[i], "No " + AilmentLabels[i]);
        return list;
    }

    private void WriteCrashReport()
    {
        if (!Diag.Enabled || _ue is null) return;
        var closed = DateTime.Now;
        var code = _memory?.ExitCode;
        var sb = new StringBuilder();
        sb.AppendLine($"==== {closed:yyyy-MM-dd HH:mm:ss} the game closed, exit code {(code is { } c ? $"0x{c:X}" : "unknown")}{(code == 0 ? " (normal exit)" : "")} ====");
        sb.AppendLine($"Tools of P {typeof(GameConnection).Assembly.GetName().Version}, game module base 0x{_ue.ModuleBase:X}, live checks {(_ue.CanCheckLive ? "on" : "OFF")}");
        sb.AppendLine("Cheats on: " + CheatsOn());
        sb.AppendLine("Lately:");
        foreach (var n in _notes) sb.AppendLine("  " + n);
        sb.AppendLine("Last game functions called:");
        foreach (var n in _gt?.LastCalls ?? Array.Empty<string>()) sb.AppendLine("  " + n);
        sb.AppendLine();
        AppendCrashFile(sb.ToString());
        _notes.Clear();
        _cheatsOn = "";
        // The game's crash reporter may still be writing its files.
        _ = Task.Delay(8000).ContinueWith(_ => AppendGameCrash(closed), TaskScheduler.Default);
    }

    /// <summary>Unreal's own crash report (CrashContext.runtime-xml): only its error message and call stack, nothing
    /// about the user or the PC.</summary>
    private static void AppendGameCrash(DateTime closed)
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiesofP", "Saved", "Crashes");
            var file = !Directory.Exists(root) ? null : new DirectoryInfo(root)
                .EnumerateFiles("CrashContext.runtime-xml", SearchOption.AllDirectories)
                .Where(f => f.LastWriteTime > closed.AddMinutes(-3)).MaxBy(f => f.LastWriteTime);
            if (file is null) { AppendCrashFile($"  (no crash report from the game itself for {closed:HH:mm:ss})\r\n\r\n"); return; }
            var xml = File.ReadAllText(file.FullName);
            var sb = new StringBuilder($"The game's own crash report for {closed:HH:mm:ss}:\r\n");
            foreach (var tag in new[] { "ErrorMessage", "CrashType", "PCallStack", "CallStack" })
                if (Regex.Match(xml, $"<{tag}>(.*?)</{tag}>", RegexOptions.Singleline) is { Success: true } m && m.Groups[1].Value.Trim() is { Length: > 0 } text)
                    sb.AppendLine($"{tag}:\r\n{text[..Math.Min(text.Length, 6000)]}");
            AppendCrashFile(sb.AppendLine().ToString());
        }
        catch (Exception ex) { AppendCrashFile($"  (couldn't read the game's crash report: {ex.GetType().Name})\r\n\r\n"); }
    }

    private static void AppendCrashFile(string text)
    {
        try
        {
            var path = Diag.File("ToolsOfP-crash.txt");
            if (File.Exists(path) && new FileInfo(path).Length > 300_000) File.Delete(path);
            File.AppendAllText(path, text);
        }
        catch { }
    }
}
