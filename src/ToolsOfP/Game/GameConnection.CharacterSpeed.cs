using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Character speed: slows down or speeds up the player's character only (JeanSansTerre); enemies and the world keep
/// their speed. Works on top of Game Speed: the engine multiplies both.
///
/// Every actor has its own AActor.CustomTimeDilation, which the engine applies to the time the actor and its components
/// (movement, animation...) get each frame. The tool writes it on the character and on the weapon in its hands, which
/// is an actor of its own with its own animations. It's a plain value in memory: no game function is called.
///
/// A new area has a new character at normal speed; it gets the chosen one once it has settled (3 s).
/// </summary>
public sealed partial class GameConnection
{
    public const int MinCharacterSpeed = 10, MaxCharacterSpeed = 400;

    public volatile bool CharacterSpeedOn;
    /// <summary>In % of the normal speed.</summary>
    public volatile int CharacterSpeed = 150;

    private readonly Dictionary<ulong, float> _charSpeeds = new(); // the character and its weapon -> the value written last
    private int _charDilation = -1, _charWeapon = -1;              // offsets of CustomTimeDilation and CurrWeapon
    private ulong _charFailedFor;                                  // the character they weren't found for: don't retry each step
    private readonly HashSet<ulong> _charHeldByGame = new();       // for the log
    private readonly StringBuilder _charLog = new();

    /// <summary>Each worker step: keeps the chosen speed on the character and its weapon, or puts the normal one back.</summary>
    private void StepCharacterSpeed()
    {
        if (!CharacterSpeedOn) _charFailedFor = 0;
        var on = CharacterSpeedOn && _player != 0 && _charFailedFor != _player && Alive(_player)
                 && (_charSpeeds.ContainsKey(_player) || Settled(_player));
        if (on && !_charSpeeds.ContainsKey(_player) && !FindCharacterSpeed())
        {
            _charFailedFor = _player;
            Message?.Invoke("Character Speed isn't available: the character's time setting wasn't found.");
            on = false;
        }
        if (!on) { ResetCharacterSpeed(); return; }

        var weapon = _charWeapon < 0 ? 0 : _ue!.P(_player + (ulong)_charWeapon);
        if (!Alive(weapon)) weapon = 0;
        foreach (var old in _charSpeeds.Keys.Where(o => o != _player && o != weapon).ToList()) RestoreCharacterSpeed(old);

        // No Clip has its own speed, in m/s: the character's would multiply it.
        var wanted = NoClip ? 1f : Math.Clamp(CharacterSpeed, MinCharacterSpeed, MaxCharacterSpeed) / 100f;
        KeepCharacterSpeed(_player, wanted);
        if (weapon != 0) KeepCharacterSpeed(weapon, wanted);
    }

    private void KeepCharacterSpeed(ulong actor, float wanted)
    {
        var address = actor + (ulong)_charDilation;
        if (!_memory!.TryRead(address, out float now)) return;
        var known = _charSpeeds.TryGetValue(actor, out var last);
        // Neither the tool's value nor the normal one: the game is slowing the character down itself (a hit pause, for
        // example). Leave it alone until the game puts back what was there, or 1.
        if (known && now != last && now != 1f)
        {
            if (_charHeldByGame.Add(actor)) CharacterSpeedLog($"the game set {now} on {_ue!.ObjName(actor)}, left alone");
            return;
        }
        if (_charHeldByGame.Remove(actor)) CharacterSpeedLog($"the game is done with {_ue!.ObjName(actor)}, now {now}");
        if (now != wanted && !_memory.TryWrite(address, wanted)) return;
        if (!known || last != wanted)
        {
            CharacterSpeedLog($"{_ue!.ObjName(actor)}: {now} -> {wanted}");
            if (actor == _player) Note($"character speed {wanted * 100:0}%");
        }
        _charSpeeds[actor] = wanted;
    }

    private bool FindCharacterSpeed()
    {
        var ue = _ue!;
        var cls = ue.ClassOf(_player);
        (_charDilation, _) = Property(cls, "CustomTimeDilation");
        (_charWeapon, _) = Property(cls, "CurrWeapon");
        var value = _charDilation < 0 ? 0 : ue.R<float>(_player + (ulong)_charDilation);
        CharacterSpeedLog($"{ue.ObjName(cls)}: CustomTimeDilation +0x{_charDilation:X} = {value}, CurrWeapon +0x{_charWeapon:X}");
        // Normally 1; a tool that was closed the hard way may have left its own speed there.
        return _charDilation >= 0 && value is >= 0 and <= 20;
    }

    private void RestoreCharacterSpeed(ulong actor)
    {
        if (Alive(actor))
        {
            _memory!.TryWrite(actor + (ulong)_charDilation, 1f);
            CharacterSpeedLog($"{_ue!.ObjName(actor)}: back to normal speed");
        }
        _charSpeeds.Remove(actor);
        _charHeldByGame.Remove(actor);
        if (actor != _player) _items.Remove(actor);
    }

    private void ResetCharacterSpeed()
    {
        if (_charSpeeds.Count == 0) return;
        foreach (var actor in _charSpeeds.Keys.ToList()) RestoreCharacterSpeed(actor);
        Note("character speed normal");
    }

    private void ForgetCharacterSpeed()
    {
        _charSpeeds.Clear();
        _charHeldByGame.Clear();
        _charDilation = _charWeapon = -1;
        _charFailedFor = 0;
    }

    private void CharacterSpeedLog(string line)
    {
        if (!Diag.Enabled) return;
        _charLog.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
        if (_charLog.Length > 100_000) _charLog.Remove(0, 50_000);
        try { File.WriteAllText(Diag.File("ToolsOfP-characterspeed.txt"), _charLog.ToString()); } catch { }
    }
}
