using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>What the Freecam button cycles through (JeanSansTerre): the game's camera, a frozen game with a flying camera,
/// then that camera left where it is while the game runs again.</summary>
public enum CameraMode { Normal, Free, Locked }

/// <summary>
/// Freecam. The game's own camera is left alone: the tool spawns an engine ACameraActor where the game's camera is
/// (UGameplayStatics::BeginDeferredActorSpawnFromClass + FinishSpawningActor), gives it the game's field of view and
/// makes it the view target (APlayerController::SetViewTargetWithBlend). The camera actor is moved from the
/// controller's sticks and triggers (read with XInput by the tool, not by the game).
///
/// Freezing: UGameplayStatics::SetGamePaused. A paused world skips the camera update, so the screen shows the camera
/// manager's cached view, which the tool writes directly. (Setting bShouldPerformFullTickWhenPaused instead let the
/// game keep turning the character, JeanSansTerre 1.0.173; it's only used when the cache isn't found.) If the pause isn't
/// available, the fallback is
/// the slowest global time dilation (0.0001) with the character's move and look input ignored and the trigger
/// attacks dropped (as with No Clip).
/// Normal again: the view target goes back to the character and the camera actor is destroyed.
/// </summary>
public sealed partial class GameConnection
{
    private volatile int _cameraMode;    // CameraMode, set by the worker only
    public CameraMode Camera => (CameraMode)_cameraMode;
    public event Action<CameraMode>? CameraChanged;

    /// <summary>Freecam flying speed in cm/s.</summary>
    public volatile int FreecamSpeed = 500;

    private ulong _camActor, _camPlayer, _camController;
    private float _camX, _camY, _camZ, _camPitch, _camYaw;
    private long _camLastTicks;
    private enum FreezeKind { None, Pause, Dilation }
    private FreezeKind _frozenBy;
    private float _savedDilation = 1f;
    private (ulong Address, byte Mask, bool Was) _fullTickFlag;
    private readonly StringBuilder _camLog = new();

    private const float LookSpeed = 140f; // degrees per second at full stick

    /// <summary>The Freecam button and hotkey: Normal -> Free -> Locked -> Normal.</summary>
    public void CycleCamera() => Enqueue(() =>
    {
        switch (Camera)
        {
            case CameraMode.Normal: StartFreecam(); break;
            case CameraMode.Free:
                Unfreeze();
                SetCamera(CameraMode.Locked);
                Message?.Invoke("Freecam: camera locked, the game runs.");
                break;
            default:
                EndFreecam(true);
                Message?.Invoke("Freecam off.");
                break;
        }
    });

    /// <summary>Back to the game's camera (Disable all).</summary>
    public void ResetCamera() => Enqueue(() => { if (Camera != CameraMode.Normal) { EndFreecam(true); Message?.Invoke("Freecam off."); } });

    private void SetCamera(CameraMode mode)
    {
        if (_cameraMode == (int)mode) return;
        _cameraMode = (int)mode;
        CameraChanged?.Invoke(mode);
    }

    private ulong StaticsCdo()
    {
        var ue = _ue!;
        return _staticsCdo != 0 ? _staticsCdo
            : _staticsCdo = ue.FindInstancesIncludingDefaults("GameplayStatics").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
    }
    private ulong _staticsCdo;

    private ulong ClassObject(string name)
    {
        var ue = _ue!;
        foreach (var o in ue.Objects())
            if (ue.ObjName(o) == name && ue.ObjName(ue.ClassOf(o)) == "Class") return o;
        return 0;
    }

    /// <summary>Calls a function that returns an object pointer.</summary>
    private ulong CallPtr(GameThread gt, ulong obj, ulong fn, Action<byte[], Func<string, GameThread.Param>>? fill = null)
    {
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = ret is null ? null : gt.Call(obj, fn, fill);
        return r is null ? 0 : BitConverter.ToUInt64(r, ret!.Offset);
    }

    private float[]? CallFloats(GameThread gt, ulong obj, ulong fn, int count)
    {
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = ret is null ? null : gt.Call(obj, fn);
        if (r is null) return null;
        var v = new float[count];
        for (var i = 0; i < count; i++) v[i] = BitConverter.ToSingle(r, ret!.Offset + i * 4);
        return v;
    }

    private void CamLog(string line)
    {
        if (!ToolsOfP.Diag.Enabled) return;
        _camLog.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
        try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-freecam.txt"), _camLog.ToString()); } catch { }
    }

    private void StartFreecam()
    {
        var ue = _ue!;
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Freecam isn't available: " + _gameThreadInfo); return; }
        if (_player == 0 || !Settled(_player)) { Message?.Invoke("Load a save first."); return; }
        var player = _player;
        var statics = StaticsCdo();
        void World(byte[] b, Func<string, GameThread.Param> p) => BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player);
        void First(byte[] b, Func<string, GameThread.Param> p) { World(b, p); BitConverter.TryWriteBytes(b.AsSpan(p("PlayerIndex").Offset), 0); }

        var pc = CallPtr(gt, statics, gt.Function("GameplayStatics", "GetPlayerController"), First);
        var pcm = CallPtr(gt, statics, gt.Function("GameplayStatics", "GetPlayerCameraManager"), First);
        var loc = pcm == 0 ? null : CallFloats(gt, pcm, gt.Function("PlayerCameraManager", "GetCameraLocation"), 3);
        var rot = pcm == 0 ? null : CallFloats(gt, pcm, gt.Function("PlayerCameraManager", "GetCameraRotation"), 3);
        var fov = pcm == 0 ? null : CallFloats(gt, pcm, gt.Function("PlayerCameraManager", "GetFOVAngle"), 1);
        CamLog($"start: player 0x{player:X} pc 0x{pc:X} ({ue.ObjName(ue.ClassOf(pc))}) camera manager 0x{pcm:X} ({ue.ObjName(ue.ClassOf(pcm))})" +
               $" loc {Fmt(loc)} rot {Fmt(rot)} fov {Fmt(fov)}");
        if (pc == 0 || loc is null || rot is null) { Message?.Invoke("Freecam: the game's camera wasn't found."); return; }

        float[] at = loc;
        var camClass = ClassObject("CameraActor");
        var begin = gt.Function("GameplayStatics", "BeginDeferredActorSpawnFromClass");
        var finish = gt.Function("GameplayStatics", "FinishSpawningActor");
        void Transform(byte[] b, int o)
        {
            BitConverter.TryWriteBytes(b.AsSpan(o + 0x0C), 1f);                       // Rotation (identity quaternion)
            for (var i = 0; i < 3; i++) BitConverter.TryWriteBytes(b.AsSpan(o + 0x10 + i * 4), at[i]); // Translation
            for (var i = 0; i < 3; i++) BitConverter.TryWriteBytes(b.AsSpan(o + 0x20 + i * 4), 1f);     // Scale3D
        }
        var cam = camClass == 0 ? 0 : CallPtr(gt, statics, begin, (b, p) =>
        {
            World(b, p);
            BitConverter.TryWriteBytes(b.AsSpan(p("ActorClass").Offset), camClass);
            Transform(b, p("SpawnTransform").Offset);
            b[p("CollisionHandlingOverride").Offset] = 1; // AlwaysSpawn
        });
        if (cam != 0) cam = CallPtr(gt, statics, finish, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("Actor").Offset), cam);
            Transform(b, p("SpawnTransform").Offset);
        }) is var done and not 0 ? done : cam;
        CamLog($"camera actor class 0x{camClass:X}, spawned 0x{cam:X} ({(cam == 0 ? gt.LastError : ue.ObjName(cam))})");
        if (cam == 0) { Message?.Invoke("Freecam: couldn't create the camera."); return; }

        var compClass = ClassObject("CameraComponent");
        var comp = compClass == 0 ? 0 : CallPtr(gt, cam, gt.Function("Actor", "GetComponentByClass"),
            (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("ComponentClass").Offset), compClass));
        if (comp != 0)
        {
            gt.Call(comp, gt.Function("CameraComponent", "SetConstraintAspectRatio"), (b, p) => b[p("bInConstrainAspectRatio").Offset] = 0);
            if (fov is { } f && f[0] > 5 && f[0] < 170)
                gt.Call(comp, gt.Function("CameraComponent", "SetFieldOfView"), (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("InFieldOfView").Offset), f[0]));
        }

        _camActor = cam; _camPlayer = player; _camController = pc;
        FindViewCache(pcm);
        (_camX, _camY, _camZ) = (loc[0], loc[1], loc[2]);
        (_camPitch, _camYaw) = (rot[0], rot[1]);
        MoveCamera(gt);

        var view = gt.Call(pc, gt.Function("PlayerController", "SetViewTargetWithBlend"), (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("NewViewTarget").Offset), cam);
            BitConverter.TryWriteBytes(b.AsSpan(p("BlendTime").Offset), 0f);
        });
        var target = CallPtr(gt, pc, gt.Function("Controller", "GetViewTarget"));
        CamLog($"camera component 0x{comp:X}; view target set: {(view is null ? gt.LastError : "ok")}, view target now 0x{target:X}");

        Freeze();
        _camLastTicks = Environment.TickCount64;
        SetCamera(CameraMode.Free);
        Message?.Invoke(_frozenBy == FreezeKind.None ? "Freecam on, but the game couldn't be frozen."
            : "Freecam: game frozen. Left stick moves, right stick looks, RT up, LT down.");
    }

    private static string Fmt(float[]? v) => v is null ? "null" : string.Join(", ", v.Select(x => x.ToString("0.#")));

    /// <summary>Puts the game's own camera back. <paramref name="sameWorld"/> = false after a load: the old objects are
    /// gone and must not be called (JeanSansTerre's Savanna crash, 1.0.86).</summary>
    private void EndFreecam(bool sameWorld)
    {
        var gt = _gt;
        if (sameWorld && gt is not null && _camPlayer == _player && _player != 0)
        {
            Unfreeze();
            if (_camController != 0)
                gt.Call(_camController, gt.Function("PlayerController", "SetViewTargetWithBlend"), (b, p) =>
                {
                    BitConverter.TryWriteBytes(b.AsSpan(p("NewViewTarget").Offset), _player);
                    BitConverter.TryWriteBytes(b.AsSpan(p("BlendTime").Offset), 0f);
                });
            if (_camActor != 0) gt.Call(_camActor, gt.Function("Actor", "K2_DestroyActor"));
            // Camera behind the character again (JeanSansTerre): the controller faces where the character faces.
            var rot = CallFloats(gt, _player, gt.Function("Actor", "K2_GetActorRotation"), 3);
            if (rot is not null && _camController != 0) SetControlRotation(gt, _camController, -10f, rot[1]);
            CamLog($"back to the game's camera, behind the character (yaw {Fmt(rot)})");
        }
        else if (_frozenBy != FreezeKind.None && gt is not null && _player != 0)
        {
            // The world changed while frozen: unpause the new one, nothing on the old objects.
            var newPlayer = _player;
            if (_frozenBy == FreezeKind.Pause)
                gt.Call(StaticsCdo(), gt.Function("GameplayStatics", "SetGamePaused"), (b, p) =>
                    BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), newPlayer));
            CamLog("world changed during freecam");
        }
        _frozenBy = FreezeKind.None;
        _camActor = _camPlayer = _camController = 0;
        SetCamera(CameraMode.Normal);
    }

    /// <summary>Finds a reflected bool (bitfield) property on an object's class: its byte and bit.</summary>
    private (ulong Address, byte Mask) BoolProperty(ulong obj, string name)
    {
        var ue = _ue!;
        for (var cls = ue.ClassOf(obj); cls != 0; cls = ue.P(cls + 0x40))       // UStruct::SuperStruct
            for (var p = ue.P(cls + 0x50); p != 0; p = ue.P(p + 0x20))          // ChildProperties, FField::Next
            {
                if (ue.FNameAt(p + 0x28) != name) continue;
                if (ue.FNameAt(ue.P(p + 0x08)) != "BoolProperty") return (0, 0);  // FField::ClassPrivate -> FFieldClass name
                // FBoolProperty after FProperty (0x78): FieldSize, ByteOffset, ByteMask, FieldMask.
                var offset = ue.R<int>(p + 0x4C) + ue.R<byte>(p + 0x79);
                return (obj + (ulong)offset, ue.R<byte>(p + 0x7B));
            }
        return (0, 0);
    }

    private void Freeze()
    {
        var gt = _gt!;
        var ue = _ue!;
        var statics = StaticsCdo();
        var player = _player;
        // Best: paused, with the controller's minimal paused tick. The view then comes from the camera manager's
        // cached view, which the tool writes itself (WriteViewCache). The full paused tick (1.0.171-173) let the
        // game's controller code keep turning the character with the left stick (JeanSansTerre).
        if (_camCache.Count > 0 && Pause(gt, statics, player)) { _frozenBy = FreezeKind.Pause; LockInput(true); WriteViewCache(); return; }

        var (flag, mask) = BoolProperty(_camController, "bShouldPerformFullTickWhenPaused");
        CamLog($"full tick flag at 0x{flag:X} mask 0x{mask:X2}");
        if (_camCache.Count == 0 && flag != 0 && mask != 0)
        {
            var was = ue.R<byte>(flag);
            _fullTickFlag = (flag, mask, (was & mask) != 0);
            _memory!.TryWrite(flag, (byte)(was | mask));
            if (Pause(gt, statics, player)) { _frozenBy = FreezeKind.Pause; LockInput(true); return; }
            RestoreFullTick();
        }

        // Fallback: (almost) stop time and keep the character still.
        var dil = CallFloats(gt, statics, gt.Function("GameplayStatics", "GetGlobalTimeDilation"), 1);
        _savedDilation = dil is { } d && d[0] > 0.001f && d[0] <= 20f ? d[0] : 1f;
        var set = gt.Call(statics, gt.Function("GameplayStatics", "SetGlobalTimeDilation"), (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player);
            BitConverter.TryWriteBytes(b.AsSpan(p("TimeDilation").Offset), 0.0001f);
        });
        CamLog($"time dilation {Fmt(dil)} -> 0.0001: {(set is null ? gt.LastError : "ok")}");
        if (set is null) return;
        _frozenBy = FreezeKind.Dilation;
        LockInput(true);
    }

    /// <summary>
    /// The character still turned with the left stick while the game was paused (JeanSansTerre, 1.0.171): the controller
    /// keeps ticking for the camera, and turning the pawn is part of that tick. So while frozen the controller ignores
    /// move and look input and the character's own input is off (AActor::DisableInput / EnableInput).
    /// </summary>
    private void LockInput(bool on)
    {
        var gt = _gt;
        if (gt is null || _camController == 0) return;
        var pc = _camController;
        byte v = on ? (byte)1 : (byte)0;
        gt.Call(pc, gt.Function("Controller", "SetIgnoreMoveInput"), (b, p) => b[p("bNewMoveInput").Offset] = v);
        gt.Call(pc, gt.Function("Controller", "SetIgnoreLookInput"), (b, p) => b[p("bNewLookInput").Offset] = v);
        if (_camPlayer != _player || _player == 0) return;
        var player = _player;
        gt.Call(player, gt.Function("Actor", on ? "DisableInput" : "EnableInput"),
            (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("PlayerController").Offset), pc));
        // The character still turned with the left stick behind a locked input (JeanSansTerre, 1.0.172): the game turns it
        // from its own code. So the character stops following the controller's rotation while frozen
        // (APawn::bUseControllerRotationYaw), and on unfreezing it and the controller get their rotation back.
        if (on)
        {
            _camPlayerRot = CallFloats(gt, player, gt.Function("Actor", "K2_GetActorRotation"), 3);
            _camControlRot = CallFloats(gt, pc, gt.Function("Controller", "GetControlRotation"), 3);
            var (a, mask) = BoolProperty(player, "bUseControllerRotationYaw");
            if (a != 0 && mask != 0)
            {
                var v0 = _ue!.R<byte>(a);
                _camYawFlag = (a, mask, (v0 & mask) != 0);
                _memory!.TryWrite(a, (byte)(v0 & ~mask));
            }
            CamLog($"input locked; character rotation {Fmt(_camPlayerRot)}, control rotation {Fmt(_camControlRot)}, controller-yaw flag 0x{a:X}/{mask:X2} was {_camYawFlag.Was}");
        }
        else
        {
            var (a, mask, was) = _camYawFlag;
            if (a != 0) { var v0 = _ue!.R<byte>(a); _memory!.TryWrite(a, was ? (byte)(v0 | mask) : (byte)(v0 & ~mask)); }
            _camYawFlag = default;
            if (_camPlayerRot is { } r) SetRotation(gt, player, r);
            if (_camControlRot is { } c) SetControlRotation(gt, pc, c[0], c[1]);
            var now = CallFloats(gt, player, gt.Function("Actor", "K2_GetActorRotation"), 3);
            CamLog($"input unlocked; character rotation back to {Fmt(_camPlayerRot)} (now {Fmt(now)})");
            _camPlayerRot = _camControlRot = null;
        }
    }

    private float[]? _camPlayerRot, _camControlRot;
    private (ulong Address, byte Mask, bool Was) _camYawFlag;

    private static void SetRotation(GameThread gt, ulong actor, float[] r) =>
        gt.Call(actor, gt.Function("Actor", "K2_SetActorRotation"), (b, p) =>
        {
            var o = p("NewRotation").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(o), r[0]); BitConverter.TryWriteBytes(b.AsSpan(o + 4), r[1]); BitConverter.TryWriteBytes(b.AsSpan(o + 8), r[2]);
            b[p("bTeleportPhysics").Offset] = 1;
        });

    private static void SetControlRotation(GameThread gt, ulong controller, float pitch, float yaw) =>
        gt.Call(controller, gt.Function("Controller", "SetControlRotation"), (b, p) =>
        {
            var o = p("NewRotation").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(o), pitch); BitConverter.TryWriteBytes(b.AsSpan(o + 4), yaw);
        });

    private bool Pause(GameThread gt, ulong statics, ulong player)
    {
        var fn = gt.Function("GameplayStatics", "SetGamePaused");
        var okP = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = gt.Call(statics, fn, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player);
            b[p("bPaused").Offset] = 1;
        });
        CamLog($"SetGamePaused: {(r is null ? gt.LastError : okP is null ? "?" : r[okP.Offset] != 0 ? "paused" : "refused")}" +
               (_fullTickFlag.Address != 0 ? " (full tick)" : " (minimal tick, view written by the tool)"));
        return r is not null && okP is not null && r[okP.Offset] != 0;
    }

    /// <summary>A reflected property of a class or struct (with its parents): its offset and the FProperty.</summary>
    private (int Offset, ulong Prop) Property(ulong structObj, string name)
    {
        var ue = _ue!;
        for (var cls = structObj; cls != 0; cls = ue.P(cls + 0x40))
            for (var p = ue.P(cls + 0x50); p != 0; p = ue.P(p + 0x20))
                if (ue.FNameAt(p + 0x28) == name) return (ue.R<int>(p + 0x4C), p);
        return (-1, 0);
    }

    /// <summary>The struct of an FStructProperty (+0x78), or 0.</summary>
    private ulong StructOfProperty(ulong prop) =>
        prop != 0 && _ue!.FNameAt(_ue.P(prop + 0x08)) == "StructProperty" ? _ue.P(prop + 0x78) : 0;

    /// <summary>Addresses of the camera manager's cached view (CameraCachePrivate and LastFrameCameraCachePrivate,
    /// FCameraCacheEntry.POV: FMinimalViewInfo Location, Rotation): what the screen shows while the game is paused.</summary>
    private readonly List<(ulong Location, ulong Rotation)> _camCache = new();

    private void FindViewCache(ulong pcm)
    {
        _camCache.Clear();
        var ue = _ue!;
        var sb = new StringBuilder("view cache:");
        foreach (var name in new[] { "CameraCachePrivate", "LastFrameCameraCachePrivate" })
        {
            var (off, prop) = Property(ue.ClassOf(pcm), name);
            var entry = StructOfProperty(prop);
            var (povOff, povProp) = entry == 0 ? (-1, 0UL) : Property(entry, "POV");
            var view = StructOfProperty(povProp);
            var (locOff, _) = view == 0 ? (-1, 0UL) : Property(view, "Location");
            var (rotOff, _) = view == 0 ? (-1, 0UL) : Property(view, "Rotation");
            sb.Append($" {name} +0x{off:X} POV +0x{povOff:X} Location +0x{locOff:X} Rotation +0x{rotOff:X};");
            if (off < 0 || povOff < 0 || locOff < 0 || rotOff < 0) continue;
            var pov = pcm + (ulong)(off + povOff);
            _camCache.Add((pov + (ulong)locOff, pov + (ulong)rotOff));
        }
        if (_camCache.Count > 0)
        {
            var (l, r) = _camCache[0];
            sb.Append($" now {ue.R<float>(l):0} {ue.R<float>(l + 4):0} {ue.R<float>(l + 8):0} / {ue.R<float>(r):0.#} {ue.R<float>(r + 4):0.#}");
        }
        CamLog(sb.ToString());
    }

    private void WriteViewCache()
    {
        if (_frozenBy != FreezeKind.Pause || _fullTickFlag.Address != 0) return;
        foreach (var (l, r) in _camCache)
        {
            _memory!.TryWrite(l, _camX); _memory.TryWrite(l + 4, _camY); _memory.TryWrite(l + 8, _camZ);
            _memory.TryWrite(r, _camPitch); _memory.TryWrite(r + 4, _camYaw); _memory.TryWrite(r + 8, 0f);
        }
    }

    private void RestoreFullTick()
    {
        var (a, mask, was) = _fullTickFlag;
        if (a == 0) return;
        var v = _ue!.R<byte>(a);
        _memory!.TryWrite(a, was ? (byte)(v | mask) : (byte)(v & ~mask));
        _fullTickFlag = default;
    }

    private void Unfreeze()
    {
        var gt = _gt;
        var player = _player;
        if (gt is null || player == 0) { _frozenBy = FreezeKind.None; return; }
        var statics = StaticsCdo();
        if (_frozenBy == FreezeKind.Pause)
        {
            gt.Call(statics, gt.Function("GameplayStatics", "SetGamePaused"), (b, p) =>
            {
                BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player);
                b[p("bPaused").Offset] = 0;
            });
            RestoreFullTick();
        }
        else if (_frozenBy == FreezeKind.Dilation)
        {
            var dil = _savedDilation;
            gt.Call(statics, gt.Function("GameplayStatics", "SetGlobalTimeDilation"), (b, p) =>
            {
                BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player);
                BitConverter.TryWriteBytes(b.AsSpan(p("TimeDilation").Offset), dil);
            });
        }
        if (_frozenBy != FreezeKind.None) LockInput(false);
        CamLog($"unfrozen ({_frozenBy})");
        _frozenBy = FreezeKind.None;
    }

    /// <summary>Each worker step: forget the freecam after a load, fly the camera while frozen.</summary>
    private void StepFreecam()
    {
        if (Camera == CameraMode.Normal || _player == 0) return; // _player is 0 for a moment while it's looked up again
        if (_player != _camPlayer) { EndFreecam(false); Message?.Invoke("Freecam off (new area)."); return; }
        if (_gt is not { } gt) return;
        var now = Environment.TickCount64;
        if (now >= _camNextViewCheck) { _camNextViewCheck = now + 100; KeepViewTarget(gt); }
        if (Camera != CameraMode.Free) return;

        var dt = Math.Clamp((now - _camLastTicks) / 1000f, 0f, 0.1f);
        _camLastTicks = now;
        var pad = ToolsOfP.Native.XInput.Sticks();
        static float Dz(float v) => Math.Abs(v) < 0.15f ? 0 : (v - Math.Sign(v) * 0.15f) / 0.85f;
        float lx = Dz(pad.LX), ly = Dz(pad.LY), rx = Dz(pad.RX), ry = Dz(pad.RY);
        float up = (pad.RT > 0.1f ? pad.RT : 0) - (pad.LT > 0.1f ? pad.LT : 0);
        if (lx == 0 && ly == 0 && rx == 0 && ry == 0 && up == 0) { WriteViewCache(); return; } // kept, in case the game writes it

        _camYaw += rx * LookSpeed * dt;
        _camPitch = Math.Clamp(_camPitch + ry * LookSpeed * dt, -89f, 89f);
        double yaw = _camYaw * Math.PI / 180, pitch = _camPitch * Math.PI / 180;
        float speed = Math.Clamp(FreecamSpeed, 10, 20000) * dt;
        // Forward follows where the camera looks (up and down too), right stays level, triggers go straight up/down.
        float fx = (float)(Math.Cos(pitch) * Math.Cos(yaw)), fy = (float)(Math.Cos(pitch) * Math.Sin(yaw)), fz = (float)Math.Sin(pitch);
        float rxv = (float)-Math.Sin(yaw), ryv = (float)Math.Cos(yaw);
        _camX += (fx * ly + rxv * lx) * speed;
        _camY += (fy * ly + ryv * lx) * speed;
        _camZ += (fz * ly + up) * speed;
        WriteViewCache(); // what the paused screen shows
        MoveCamera(gt);   // where Locked takes over
    }

    private long _camNextViewCheck;
    private bool _camViewLogged;

    /// <summary>
    /// Opening a menu gave the view back to the character while the freecam was on (JeanSansTerre, 1.0.171), so the game
    /// stayed frozen behind the normal camera. When the game puts the view back on the character, the freecam camera
    /// is put back. Any other view target (a cutscene camera) is left alone.
    /// </summary>
    private void KeepViewTarget(GameThread gt)
    {
        if (_camActor == 0 || _camController == 0) return;
        var target = CallPtr(gt, _camController, gt.Function("Controller", "GetViewTarget"));
        if (target == 0 || target == _camActor || target != _player) return;
        var cam = _camActor;
        gt.Call(_camController, gt.Function("PlayerController", "SetViewTargetWithBlend"), (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("NewViewTarget").Offset), cam);
            BitConverter.TryWriteBytes(b.AsSpan(p("BlendTime").Offset), 0f);
        });
        if (!_camViewLogged) { _camViewLogged = true; CamLog("the game took the view back (menu?): freecam camera set again"); }
    }

    private void MoveCamera(GameThread gt)
    {
        if (_camActor == 0) return;
        float x = _camX, y = _camY, z = _camZ, pitch = _camPitch, yaw = _camYaw;
        gt.Call(_camActor, gt.Function("Actor", "K2_SetActorLocationAndRotation"), (b, p) =>
        {
            var l = p("NewLocation").Offset; var r = p("NewRotation").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(l), x); BitConverter.TryWriteBytes(b.AsSpan(l + 4), y); BitConverter.TryWriteBytes(b.AsSpan(l + 8), z);
            BitConverter.TryWriteBytes(b.AsSpan(r), pitch); BitConverter.TryWriteBytes(b.AsSpan(r + 4), yaw); BitConverter.TryWriteBytes(b.AsSpan(r + 8), 0f);
            b[p("bTeleport").Offset] = 1;
        });
    }
}
