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
/// </summary>
public sealed partial class GameConnection
{
    public const int MinGameSpeed = 10, MaxGameSpeed = 400;

    public volatile bool GameSpeedOn;
    /// <summary>In % of the normal speed.</summary>
    public volatile int GameSpeed = 50;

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
        var wanted = percent / 100f;
        var now = _ue!.R<float>(_speedAddress);
        if (now != wanted)
        {
            _memory!.TryWrite(_speedAddress, wanted);
            if (_speedApplied == percent) { if (++_speedRewrites <= 5) SpeedLog($"the game had put {now} back, {wanted} written again"); }
            else { SpeedLog($"{now} -> {wanted}"); Note($"game speed {percent}%"); _speedMeasure = null; _speedMeasureAt = Environment.TickCount64 + 500; }
            _speedApplied = percent;
        }
        MeasureGameSpeed(percent);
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
        if (at < 0 || !ue.IsLive(settings) || !(value >= MinGameSpeed / 100f && value <= MaxGameSpeed / 100f)) return false;
        (_speedPlayer, _speedSettings, _speedAddress) = (_player, settings, settings + (ulong)at);
        _speedApplied = _speedRewrites = 0;
        return true;
    }

    private void ResetGameSpeed()
    {
        if (_speedPlayer == 0) return;
        if (_ue!.IsLive(_speedSettings))
        {
            _memory!.TryWrite(_speedAddress, 1f);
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
