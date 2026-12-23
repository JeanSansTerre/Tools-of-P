using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Game speed: slows down or speeds up the whole game (JeanSansTerre). An experiment, kept in one place so it's easy to drop.
///
/// The engine multiplies three dilations of the world's AWorldSettings: TimeDilation (which the game's own slow motion
/// sets), MatineeTimeDilation (cutscenes) and DemoPlayTimeDilation (replays only, which this game doesn't play). The
/// tool writes the last one, so the game's own slow motion still works and never resets the chosen speed. It's a plain
/// value in memory: no game function is called to change the speed.
///
/// A new area has its own AWorldSettings at normal speed, so loads run normally and the speed comes back 3 s after the
/// character has appeared.
///
/// 0% freezes the game: the engine's own pause (UGameplayStatics::SetGamePaused, as the freecam does) on top of the
/// slowest speed the engine allows (0.0001; exactly 0 risks divisions by zero in game code). The slow speed keeps the
/// moment frozen while the pause is briefly lifted, for the camera to follow a freecam change.
/// </summary>
public sealed partial class GameConnection
{
    public const int MinGameSpeed = 0, MaxGameSpeed = 400;

    public volatile bool GameSpeedOn;
    /// <summary>In % of the normal speed.</summary>
    public volatile int GameSpeed = 50;

    private const float FrozenSpeed = 0.0001f;
    private bool _speedPaused, _speedPauserSeen;
    private ulong _speedPauser;      // address of AWorldSettings.PauserPlayerState (set while the game is paused), or 0
    private long _speedPauseAt;      // when the game may be paused (again)
    private int _speedCamera;        // the freecam mode at the last step

    private ulong _speedPlayer, _speedSettings, _speedAddress; // the character, its AWorldSettings and the value in it
    private int _speedApplied;                                 // %, for the log
    private int _speedRewrites;
    private ulong _speedFailedFor;                             // the character it couldn't be found for: don't retry each step
    private (long At, float Game)? _speedMeasure;
    private readonly StringBuilder _speedLog = new();

    /// <summary>Each worker step: keeps the chosen speed on the current world, or puts the normal one back.</summary>
    private void StepGameSpeed()
    {
        if (!GameSpeedOn) _speedFailedFor = 0;
        if (!GameSpeedOn || _player == 0 || (_speedPlayer != 0 && _speedPlayer != _player)) ResetGameSpeed();
        if (!GameSpeedOn || _player == 0) return;

        if (_speedPlayer == 0)
        {
            if (_speedFailedFor == _player || !Settled(_player)) return;
            if (!FindGameSpeed())
            {
                _speedFailedFor = _player;
                Message?.Invoke("Game Speed isn't available: the world's time settings weren't found.");
                return;
            }
        }
        if (!Alive(_speedSettings)) { ForgetGameSpeed(); return; } // the world is going away

        var percent = Math.Clamp(GameSpeed, MinGameSpeed, MaxGameSpeed);
        var wanted = percent == 0 ? FrozenSpeed : percent / 100f;
        var now = _ue!.R<float>(_speedAddress);
        if (now != wanted)
        {
            _memory!.TryWrite(_speedAddress, wanted);
            if (_speedApplied == percent) { if (++_speedRewrites <= 5) SpeedLog($"the game had put {now} back, {wanted} written again"); }
            else { SpeedLog($"{now} -> {wanted}"); Note($"game speed {percent}%"); _speedMeasure = null; _speedMeasureAt = Environment.TickCount64 + 500; }
            _speedApplied = percent;
        }
        StepSpeedPause(percent == 0);
        MeasureGameSpeed(percent);
    }

    /// <summary>Pauses the game at 0%, and lets it go at any other speed. While the freecam has the game paused, the
    /// pause is the freecam's.</summary>
    private void StepSpeedPause(bool freeze)
    {
        var now = Environment.TickCount64;
        if (_speedCamera != _cameraMode)
        {
            // A paused game doesn't move its view to the new camera: let it draw a few (standing still) frames first.
            _speedCamera = _cameraMode;
            UnpauseSpeed();
            _speedPauseAt = now + 250;
        }
        if (_frozenBy != FreezeKind.None)
        {
            UnpauseSpeed(); // hands the pause to the freecam, or lifts it if the freecam froze the game another way
            _speedPauseAt = now + 250;
            return;
        }
        if (!freeze) { UnpauseSpeed(); return; }

        if (_speedPaused)
        {
            if (_speedPauser == 0) return;
            if (_ue!.P(_speedPauser) != 0) { _speedPauserSeen = true; return; }
            if (!_speedPauserSeen) return;
            SpeedLog("the game lifted the pause");
            _speedPaused = false;
            _speedPauseAt = now + 250;
        }
        if (now < _speedPauseAt) return;
        _speedPauserSeen = false;
        _speedPaused = SetSpeedPause(true);
        if (!_speedPaused) _speedPauseAt = now + 5000; // still (almost) stopped by the slow speed
    }

    private void UnpauseSpeed()
    {
        if (!_speedPaused) return;
        if (_frozenBy == FreezeKind.Pause || SetSpeedPause(false)) _speedPaused = false; // else tried again next step
    }

    private bool SetSpeedPause(bool paused)
    {
        if (Gt() is not { } gt) { SpeedLog("no pause: " + _gameThreadInfo); return false; }
        var ok = SetPaused(gt, _speedSettings, paused, out var result);
        SpeedLog($"{(paused ? "pause" : "unpause")}: {result}");
        return ok;
    }

    /// <summary>
    /// UGameplayStatics::SetGamePaused, for Game Speed and the freecam. The engine has a single pause and answers
    /// "refused" when the game is already paused, so what counts is whether the game is paused afterwards: each
    /// feature used to think the other's pause wasn't there, and nobody lifted it (JeanSansTerre, 1.0.195).
    /// </summary>
    /// <returns>Whether the game is now in the wanted state.</returns>
    private bool SetPaused(GameThread gt, ulong worldContext, bool paused, out string result)
    {
        void World(byte[] b, Func<string, GameThread.Param> p) => BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), worldContext);
        bool? Returned(ulong fn, byte[]? r) =>
            r is null || gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue") is not { } ret ? null : r[ret.Offset] != 0;

        var set = gt.Function("GameplayStatics", "SetGamePaused");
        var r = gt.Call(StaticsCdo(), set, (b, p) => { World(b, p); b[p("bPaused").Offset] = paused ? (byte)1 : (byte)0; });
        if (r is null) { result = gt.LastError; return false; }
        var done = Returned(set, r) == true;
        var isPaused = gt.Function("GameplayStatics", "IsGamePaused");
        var now = isPaused == 0 ? null : Returned(isPaused, gt.Call(StaticsCdo(), isPaused, World));
        var ok = now is { } state ? state == paused : done || !paused;
        result = $"{(ok ? "ok" : "refused")} (engine said {(done ? "yes" : "no")}, paused now: {now?.ToString() ?? "unknown"})";
        return ok;
    }

    /// <summary>The character's level -> its world -> the persistent level -> AWorldSettings.DemoPlayTimeDilation.</summary>
    private bool FindGameSpeed()
    {
        var ue = _ue!;
        ulong Follow(ulong obj, string property) =>
            obj != 0 && Property(ue.ClassOf(obj), property) is (>= 0 and var offset, _) ? ue.P(obj + (ulong)offset) : 0;

        var level = ue.Outer(_player);
        var world = Follow(level, "OwningWorld");
        var settings = Follow(Follow(world, "PersistentLevel"), "WorldSettings");
        var (at, _) = settings == 0 ? (-1, 0UL) : Property(ue.ClassOf(settings), "DemoPlayTimeDilation");
        var value = at < 0 ? 0 : ue.R<float>(settings + (ulong)at);
        SpeedLog($"level {ue.ObjName(level)}, world {ue.ObjName(world)}, settings 0x{settings:X} ({ue.ObjName(ue.ClassOf(settings))}), DemoPlayTimeDilation +0x{at:X} = {value}");
        // Always 1 in an untouched world; a tool that was closed the hard way may have left its own speed there.
        if (at < 0 || !ue.IsLive(settings) || !(value >= FrozenSpeed / 2 && value <= MaxGameSpeed / 100f)) return false;
        (_speedPlayer, _speedSettings, _speedAddress) = (_player, settings, settings + (ulong)at);
        _speedApplied = _speedRewrites = 0;
        var (pauser, _) = Property(ue.ClassOf(settings), "PauserPlayerState");
        _speedPauser = pauser < 0 ? 0 : settings + (ulong)pauser;
        // Still frozen by a tool that was closed the hard way: that pause is ours to lift.
        _speedPaused = value < 0.001f && _speedPauser != 0 && ue.P(_speedPauser) != 0;
        _speedPauserSeen = _speedPaused;
        _speedCamera = _cameraMode;
        _speedPauseAt = 0;
        return true;
    }

    private void ResetGameSpeed()
    {
        if (_speedPlayer == 0) return;
        if (_ue!.IsLive(_speedSettings))
        {
            _memory!.TryWrite(_speedAddress, 1f);
            if (_speedPaused && _frozenBy != FreezeKind.Pause) SetSpeedPause(false);
            SpeedLog("back to normal speed");
            Note("game speed normal");
        }
        ForgetGameSpeed();
    }

    private void ForgetGameSpeed()
    {
        _items.Remove(_speedSettings);
        _speedPlayer = _speedSettings = _speedAddress = 0;
        _speedApplied = _speedRewrites = 0;
        _speedMeasure = null;
        _speedMeasureAt = 0;
        _speedPaused = _speedPauserSeen = false;
        _speedPauser = 0;
    }

    private long _speedMeasureAt;

    /// <summary>Test builds: compares the world's clock with the real one for 2 s after a change, to see in the log
    /// whether the game really runs at that speed.</summary>
    private void MeasureGameSpeed(int percent)
    {
        if (!Diag.Enabled || _speedMeasureAt == 0 || Environment.TickCount64 < _speedMeasureAt || Gt() is not { } gt) return;
        var player = _player;
        var ret = gt.Function("GameplayStatics", "GetTimeSeconds");
        var time = ret == 0 ? null : gt.Parameters(ret).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = time is null ? null : gt.Call(StaticsCdo(), ret, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player));
        var at = Environment.TickCount64;
        if (r is null) { _speedMeasureAt = 0; SpeedLog("not measured: " + gt.LastError); return; }
        var game = BitConverter.ToSingle(r, time!.Offset);
        if (_speedMeasure is not { } start) { _speedMeasure = (at, game); _speedMeasureAt = at + 2000; return; }
        _speedMeasureAt = 0;
        _speedMeasure = null;
        SpeedLog($"measured {(game - start.Game) / (at - start.At) * 100_000:0}% (chosen {percent}%)");
    }

    private void SpeedLog(string line)
    {
        if (!Diag.Enabled) return;
        _speedLog.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
        if (_speedLog.Length > 100_000) _speedLog.Remove(0, 50_000);
        try { File.WriteAllText(Diag.File("ToolsOfP-gamespeed.txt"), _speedLog.ToString()); } catch { }
    }
}
