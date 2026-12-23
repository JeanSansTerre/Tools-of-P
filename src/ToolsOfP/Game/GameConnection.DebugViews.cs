using System.IO;
using System.Numerics;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>Things the game can stop drawing, so hitboxes stand out.</summary>
public enum HideGroup { Map, Characters, Effects, Fog }

/// <summary>
/// Debug views. <see cref="DebugScene"/> reads the shapes, on the overlay window's thread. The game draws them itself
/// (<see cref="GameLines"/>); the overlay window does it when that isn't possible or not wanted.
///
/// Hiding things: the engine has a switch per kind of thing it draws (FEngineShowFlags, in the UGameViewportClient). The
/// tool finds each switch by running the engine's own "show X" console command twice and looking for the one bit that
/// flips and flips back; from then on it writes that bit, so the state is always known. The game ships without a
/// console, but the command goes through UKismetSystemLibrary::ExecuteConsoleCommand.
/// </summary>
public sealed partial class GameConnection
{
    private DebugScene? _debugScene;
    private readonly StringBuilder _debugLog = new();

    /// <summary>Called from the overlay's own thread: only reads the game.</summary>
    public DebugFrame? ReadDebugFrame(DebugLayers layers, int width, int height, int leadMs, GameLineStyle? inGame)
    {
        var (m, ue, player) = (_memory, _ue, _player);
        if (m is null || ue is null || player == 0) return null;
        Volatile.Write(ref _debugViewsAt, Environment.TickCount64);
        if (inGame is not null) Volatile.Write(ref _linesAsked, Environment.TickCount64);
        if (_debugScene is not { } scene || scene.Source != ue) _debugScene = scene = new DebugScene(m, ue, DebugLog);
        if (inGame is not null && _lines is { } lines && lines.World == scene.World)
        {
            scene.WaitForFrame();
            var frame = scene.Capture(player, layers, width, height, 0, inWorld: true);
            if (frame is null) return null;
            if (scene.World == lines.World && lines.Fill(frame, inGame, () => scene.SameFrame || _linesLate >= 2)) { _linesLate = 0; return frame; } // only the names are left for the overlay
            _linesLate++; // the game was faster: skip this one, but never several in a row
            if (!lines.IsAlive) _lines = null;
            return frame;
        }
        return scene.Capture(player, layers, width, height, leadMs);
    }

    // ---------- Drawing inside the game (GameLines) ----------

    private volatile GameLines? _lines;
    private long _linesAsked = -10_000;
    private int _linesLate;
    private ulong _linesTried;              // the world the last try was in
    public bool DrawsInGame => _lines is not null;

    /// <summary>On the worker: sets the lines up once per world, takes them away when the views are off.</summary>
    private void StepGameLines()
    {
        var wanted = Environment.TickCount64 - Volatile.Read(ref _linesAsked) < 400;
        if (_lines is { } lines)
        {
            if (!lines.IsAlive || (_debugScene is { World: not 0 } s && s.World != lines.World)) _lines = null;
            else if (!wanted) lines.Clear();
            return;
        }
        var ue = _ue!;
        if (!wanted || _player == 0 || !Settled(_player)) return;
        var world = _debugScene?.World ?? 0;
        if (world == 0 || world == _linesTried || !ue.IsLive(world) || Gt() is not { } gt) return;
        _linesTried = world;
        // LineBatcher itself is no use: the game empties it every frame (JeanSansTerre's 1.0.188 log). The other two are for lines
        // that stay.
        foreach (var name in new[] { "PersistentLineBatcher", "ForegroundLineBatcher" })
        {
            var component = Property(ue.ClassOf(world), name) is (>= 0 and var at, _) ? ue.P(world + (ulong)at) : 0;
            if (SetUpLines(gt, name, world, component) is not { } made) continue;
            _linesTried = 0; // the next world may get the same address
            _lines = made;
            return;
        }
        if (_linesTried != 0) DebugLog("lines in the game: not possible, using the overlay");
    }

    private GameLines? SetUpLines(GameThread gt, string name, ulong world, ulong component)
    {
        var ue = _ue!;
        void Log(string s) => DebugLog($"lines in the game ({name}): {s}");
        if (!ue.IsLive(component)) { Log("the world doesn't have it"); return null; }
        var array = GameLines.FindArray(ue, component);
        if (array == 0) { Log("line list not recognised"); return null; }

        // A block from the game's own allocator: the text of LeftPad("", n), which the caller gets to keep.
        var fn = gt.Function("KismetStringLibrary", "LeftPad");
        var lib = ue.FindInstancesIncludingDefaults("KismetStringLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        const int chars = GameLines.Bytes / 2;
        var result = 0;
        var text = gt.Call(lib, fn, (b, p) => { BitConverter.TryWriteBytes(b.AsSpan(p("ChCount").Offset), chars); result = p("ReturnValue").Offset; }, owner: component);
        if (text is null) { Log($"no memory ({gt.LastError})"); _linesTried = 0; return null; }
        var data = BitConverter.ToUInt64(text, result);
        var (num, max) = (BitConverter.ToInt32(text, result + 8), BitConverter.ToInt32(text, result + 12));
        if (data == 0 || num < chars || max < num) { Log($"odd memory block (0x{data:X}, {num} of {max})"); return null; }
        if (!ue.IsLive(component) || GameLines.Install(_memory!, ue, world, component, array, data) is not { } made) { Log("couldn't set the list"); return null; }

        // The game must take the expired lines out, and then leave the others alone.
        for (var i = 0; i < 50 && made.IsAlive && !made.GameTookThem; i++) Thread.Sleep(10);
        var took = made.GameTookThem;
        if (took) Thread.Sleep(150);
        if (took && made.GameTookThem) { Log($"on (list at +0x{array - component:X}, {GameLines.Capacity} lines)"); return made; }
        Log($"{(!made.IsAlive ? "the game emptied the list" : "the game doesn't update the list")} (expired lines taken out: {(took ? "yes" : "no")}, count {ue.R<int>(array + 8)})");
        made.Close();
        return null;
    }

    private void DebugLog(string line)
    {
        if (!Diag.Enabled) return;
        lock (_debugLog)
        {
            _debugLog.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
            if (_debugLog.Length > 300_000) _debugLog.Remove(0, 100_000);
            _debugLogDirty = true;
        }
    }

    private bool _debugLogDirty;
    private DateTime _nextDebugLog;

    /// <summary>Written by the worker once a second: a file write on the overlay's thread would make the lines stutter.</summary>
    private void FlushDebugLog(DateTime now)
    {
        if (!Diag.Enabled || !_debugLogDirty || now < _nextDebugLog) return;
        _nextDebugLog = now.AddSeconds(1);
        string text;
        lock (_debugLog) { text = _debugLog.ToString(); _debugLogDirty = false; }
        try { File.WriteAllText(Diag.File("ToolsOfP-debugviews.txt"), text); } catch { }
    }

    // ---------- Hiding ----------

    private static readonly string[][] HideFlags =
    {
        new[] { "StaticMeshes", "InstancedStaticMeshes", "InstancedFoliage", "InstancedGrass", "Landscape" },
        new[] { "SkeletalMeshes" },
        new[] { "Particles", "Niagara" },
        new[] { "Fog", "VolumetricFog" },
    };
    private static readonly string[] HideNames = { "Hide map", "Hide characters", "Hide effects", "Hide fog" };

    private readonly bool[] _hide = new bool[HideFlags.Length];       // wanted, set by the UI
    private readonly bool[] _hideApplied = new bool[HideFlags.Length];
    private readonly Dictionary<string, (int Offset, byte Mask)> _showBits = new(); // Offset -1: no such switch here
    private ulong _viewport;
    private DateTime _nextHideCheck;

    public bool IsHidden(HideGroup g) => Volatile.Read(ref _hide[(int)g]);
    public void SetHidden(HideGroup g, bool on) => Volatile.Write(ref _hide[(int)g], on);
    public void HideNothing() { for (var i = 0; i < _hide.Length; i++) Volatile.Write(ref _hide[i], false); }
    /// <summary>A hide option turned itself off because this build of the game doesn't have the switch.</summary>
    public event Action? HiddenChanged;

    // After the reflected fields of UGameViewportClient (World +0x78, GameInstance +0x80), before its end (0x360).
    private const int FlagsFrom = 0x88, FlagsTo = 0x360;

    private void StepHide(DateTime now)
    {
        var changed = false;
        for (var i = 0; i < _hide.Length; i++) changed |= Volatile.Read(ref _hide[i]) != _hideApplied[i];
        if (!changed && (now < _nextHideCheck || !_hideApplied.Any(h => h))) return;
        _nextHideCheck = now.AddSeconds(1);
        if (_viewport != 0 && !_ue!.IsLive(_viewport)) { _viewport = 0; _showBits.Clear(); }
        for (var i = 0; i < _hide.Length; i++)
        {
            var want = Volatile.Read(ref _hide[i]);
            if (!want && !_hideApplied[i]) continue;
            if (want && (_player == 0 || !Settled(_player)) && !_hideApplied[i]) continue; // once the game has loaded
            var done = 0;
            foreach (var flag in HideFlags[i])
            {
                if (!_showBits.TryGetValue(flag, out var bit))
                {
                    if (!want || FindShowBit(flag) is not { } found) continue;
                    _showBits[flag] = bit = found;
                }
                if (bit.Offset < 0) continue;
                WriteShowBit(bit, !want);
                done++;
            }
            if (want && done == 0)
            {
                Volatile.Write(ref _hide[i], false);
                _hideApplied[i] = false;
                Message?.Invoke($"{HideNames[i]} isn't available: the game's switch wasn't found.");
                HiddenChanged?.Invoke();
                continue;
            }
            _hideApplied[i] = want;
        }
    }

    private void WriteShowBit((int Offset, byte Mask) bit, bool shown)
    {
        var a = _viewport + (ulong)bit.Offset;
        if (_viewport == 0 || !_memory!.TryRead(a, out byte b)) return;
        var v = shown ? (byte)(b | bit.Mask) : (byte)(b & ~bit.Mask);
        if (v != b) _memory.TryWrite(a, v);
    }

    /// <summary>Finds a show flag's bit. Null = couldn't try now; Offset -1 = the command changes nothing here.</summary>
    private (int Offset, byte Mask)? FindShowBit(string flag)
    {
        var ue = _ue!;
        if (Gt() is not { } gt) return null;
        ulong Follow(ulong obj, string property) =>
            obj != 0 && Property(ue.ClassOf(obj), property) is (>= 0 and var offset, _) ? ue.P(obj + (ulong)offset) : 0;
        var pc = Follow(_player, "Controller");
        var viewport = Follow(Follow(pc, "Player"), "ViewportClient");
        if (!ue.IsLive(viewport)) { DebugLog($"show flags: viewport not found (controller 0x{pc:X})"); return null; }
        if (viewport != _viewport) { _viewport = viewport; _showBits.Clear(); }

        byte[]? Snap() { var b = new byte[FlagsTo - FlagsFrom]; return _memory!.Read(viewport + FlagsFrom, b) ? b : null; }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = Snap();
            if (before is null || !ConsoleCommand(gt, pc, "show " + flag)) { DebugLog($"show {flag}: {gt.LastError}"); return null; }
            var flipped = Snap();
            if (!ConsoleCommand(gt, pc, "show " + flag)) { DebugLog($"show {flag} (back): {gt.LastError}"); return null; }
            var after = Snap();
            if (flipped is null || after is null) return null;
            var hits = new List<(int Offset, byte Mask)>();
            for (var i = 0; i < before.Length; i++)
                if (before[i] == after[i] && BitOperations.PopCount((uint)(before[i] ^ flipped[i])) == 1)
                    hits.Add((FlagsFrom + i, (byte)(before[i] ^ flipped[i])));
            DebugLog($"show {flag}: {(hits.Count == 0 ? "changes nothing" : string.Join(", ", hits.Select(h => $"+0x{h.Offset:X} bit 0x{h.Mask:X2} ({((before[h.Offset - FlagsFrom] & h.Mask) != 0 ? "was shown" : "was hidden")})")))}");
            if (hits.Count == 1) return hits[0];
            if (hits.Count == 0) return (-1, 0);
        }
        return (-1, 0); // something else kept changing: don't write on a guess
    }

    /// <summary>UKismetSystemLibrary::ExecuteConsoleCommand; the text is placed after the parameters.</summary>
    private bool ConsoleCommand(GameThread gt, ulong pc, string command)
    {
        var ue = _ue!;
        var fn = gt.Function("KismetSystemLibrary", "ExecuteConsoleCommand");
        if (_consoleLib == 0) _consoleLib = ue.FindInstancesIncludingDefaults("KismetSystemLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        if (fn == 0 || _consoleLib == 0 || gt.ParamsAddress == 0) return false;
        const int textOff = 0x100;
        var chars = Encoding.Unicode.GetBytes(command + "\0");
        return gt.Call(_consoleLib, fn, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), pc);
            BitConverter.TryWriteBytes(b.AsSpan(p("SpecificPlayer").Offset), pc);
            var s = p("Command").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(s), gt.ParamsAddress + textOff);   // FString: Data, Num, Max
            BitConverter.TryWriteBytes(b.AsSpan(s + 8), command.Length + 1);
            BitConverter.TryWriteBytes(b.AsSpan(s + 12), command.Length + 1);
            chars.CopyTo(b, textOff);
        }, textOff + chars.Length) is not null;
    }
    private ulong _consoleLib;

    /// <summary>Shows everything again before the tool lets go of the game.</summary>
    private void ReleaseHidden()
    {
        Volatile.Write(ref _linesAsked, -10_000);
        _lines?.Close();
        if (_ue is null || !_ue.IsLive(_viewport)) return;
        for (var i = 0; i < _hideApplied.Length; i++)
            if (_hideApplied[i])
                foreach (var flag in HideFlags[i])
                    if (_showBits.TryGetValue(flag, out var bit) && bit.Offset >= 0) WriteShowBit(bit, true);
    }

    private void ForgetHidden()
    {
        _viewport = _consoleLib = 0;
        _showBits.Clear();
        Array.Clear(_hideApplied);
        _debugScene = null;
        _lines = null;
        _linesTried = 0;
    }
}
