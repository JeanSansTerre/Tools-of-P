using ToolsOfP.Settings;

namespace ToolsOfP.Game;

/// <summary>
/// Save position / Load position (JeanSansTerre): one spot, loaded with no loading screen when the game already has its
/// area in memory.
///
/// Being in the same persistent level isn't enough for that: the game streams each level in pieces, and moving into a
/// piece that isn't there left JeanSansTerre in a blank area (see WarpToCustom). So saving also records the ground under
/// the character, and loading looks for that ground first (a line trace at the saved spot). Found: the character is moved
/// right away. Not found, or another level: WarpToCustom loads the area, then puts the character on the spot.
/// </summary>
public sealed partial class GameConnection
{
    private const float GroundReach = 20000f; // how far below a spot to look for the ground: 200 m
    private const float GroundSlack = 50f;

    private ulong _worldSystem;

    /// <summary>The game's ULWorldSystem, remembered: finding it means going through every object.</summary>
    private ulong WorldSystem()
    {
        if (_worldSystem == 0 || !_ue!.IsLive(_worldSystem) || !_ue.IsA(_ue.ClassOf(_worldSystem), "LWorldSystem"))
            _worldSystem = _ue!.FindInstances("LWorldSystem").FirstOrDefault();
        return _worldSystem;
    }

    /// <summary>Whether the player can be moved now; says why when not.</summary>
    private bool ReadyToMove()
    {
        if (_player != 0 && _pendingCustom is null) return true;
        Message?.Invoke(_pendingCustom is not null || DateTime.UtcNow < _pauseUntil
            ? "Still loading from the last warp: try again in a few seconds." : "Load a save first.");
        return false;
    }

    public void SavePosition(Action<SavedPosition> done) => Enqueue(() =>
    {
        if (!ReadyToMove()) return;
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Save position: " + _gameThreadInfo); return; }
        var player = _player;
        var at = CallFloats(gt, player, gt.Function("Actor", "K2_GetActorLocation"), 3);
        var facing = CallFloats(gt, player, gt.Function("Actor", "K2_GetActorRotation"), 3);
        var controller = CallPtr(gt, player, gt.Function("Pawn", "GetController"));
        var camera = controller == 0 ? null : CallFloats(gt, controller, gt.Function("Controller", "GetControlRotation"), 3);
        var world = WorldSystem();
        if (at is null || facing is null || world == 0) { Message?.Invoke("Couldn't read your position: " + gt.LastError); return; }

        // The nearest Stargazer or boss gate: the area to load first when coming from elsewhere.
        var anchor = "";
        var best = float.MaxValue;
        foreach (var spot in _ue!.FindInstances("LTeleportObjectSpot"))
        {
            var codeName = NameOf(_ue.R<ulong>(spot + 0x350)); // ALTeleportObjectSpot::TeleportObjectCodeName
            if (codeName.Length == 0 || codeName == "None" || Location(spot) is not { } l) continue;
            var d = Distance(l, (at[0], at[1], at[2]));
            if (d < best) { best = d; anchor = codeName; }
        }
        var saved = new SavedPosition
        {
            Name = "Saved position",
            Level = NameOf(_ue.R<ulong>(world + WorldCurrentLevelName)),
            X = at[0], Y = at[1], Z = at[2],
            Yaw = facing[1],
            Anchor = anchor,
            GroundZ = GroundBelow(gt, player, at[0], at[1], at[2], at[2] - GroundReach),
            CameraPitch = camera?[0] ?? 0,
            CameraYaw = camera?[1] ?? facing[1],
        };
        done(saved);
        Message?.Invoke("Position saved.");
    });

    public void LoadPosition(SavedPosition saved) => Enqueue(() =>
    {
        ToolUsed(RunCheat.LoadPosition);
        if (!ReadyToMove()) return;
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Load position: " + _gameThreadInfo); return; }
        var world = WorldSystem();
        var sameLevel = world != 0 && NameOf(_ue!.R<ulong>(world + WorldCurrentLevelName)).Equals(saved.Level, StringComparison.OrdinalIgnoreCase);
        if (sameLevel && IsAreaLoaded(gt, saved)) MoveToCustom(saved, 0);
        else WarpToCustom(saved);
    });

    private bool IsAreaLoaded(GameThread gt, SavedPosition saved)
    {
        if (saved.GroundZ is { } ground)
            return GroundBelow(gt, _player, saved.X, saved.Y, saved.Z, ground - GroundSlack) is not null;
        // Saved with nothing below (No Clip over a void): the area is there if its Stargazer is.
        return _ue!.FindInstances("LTeleportObjectSpot").Any(s => NameOf(_ue.R<ulong>(s + 0x350)).Equals(saved.Anchor, StringComparison.OrdinalIgnoreCase));
    }
}
