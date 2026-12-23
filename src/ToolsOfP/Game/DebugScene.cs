using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>What the debug views can draw over the game.</summary>
[Flags]
public enum DebugLayers { None = 0, Hitboxes = 1, Hurtboxes = 2, Collision = 4, Sight = 8, Triggers = 16, Walls = 32,
    /// <summary>With Hitboxes: leave out weapons and shapes that aren't attacking.</summary>
    ActiveOnly = 64,
    NavMesh = 128, Map = 256 }

/// <summary>One colour per kind of line (see DebugOverlayWindow).</summary>
public enum DebugInk { Attack, Inactive, Body, Collision, Sight, Hearing, Trigger, Wall, NavEdge, NavMesh, Map, MapCharacters, MapShots }

public readonly record struct DebugLine(Vector2 A, Vector2 B);
public readonly record struct DebugLabel(Vector2 At, string Text, DebugInk Ink);

/// <summary>One picture to draw over the game: lines in pixels of the game's window, grouped by colour.</summary>
public sealed class DebugFrame
{
    public readonly List<DebugLine>[] Lines = Enumerable.Range(0, Enum.GetValues<DebugInk>().Length).Select(_ => new List<DebugLine>()).ToArray();
    public readonly List<DebugLabel> Labels = new();
    /// <summary>The same lines in the game's world (cm), when asked for that instead.</summary>
    public readonly List<(Vector3 A, Vector3 B)>[] World = Enumerable.Range(0, Enum.GetValues<DebugInk>().Length).Select(_ => new List<(Vector3, Vector3)>()).ToArray();
    public bool IsEmpty => Labels.Count == 0 && Lines.All(l => l.Count == 0);
}

/// <summary>An FTransform: scale, then rotate, then move.</summary>
public readonly record struct Xform(Quaternion R, Vector3 T, Vector3 S)
{
    public const int Size = 0x30; // Rotation +0, Translation +0x10, Scale3D +0x20
    public Vector3 Apply(Vector3 p) => Vector3.Transform(p * S, R) + T;

    public static Xform Read(ReadOnlySpan<byte> b)
    {
        var f = MemoryMarshal.Cast<byte, float>(b[..Size]);
        return new Xform(new Quaternion(f[0], f[1], f[2], f[3]), new Vector3(f[4], f[5], f[6]), new Vector3(f[8], f[9], f[10]));
    }

    public bool IsSane
    {
        get
        {
            var n = R.LengthSquared();
            return n is > 0.98f and < 1.02f && float.IsFinite(T.X + T.Y + T.Z) && float.IsFinite(S.X + S.Y + S.Z) && T.Length() < 1e7f && S.Length() < 1e4f;
        }
    }
}

/// <summary>
/// Reads what the debug views draw, straight from the game's memory. It only ever reads: no game function is called and
/// nothing is written, so it can't crash the game. It has its own thread (the overlay's) and its own name cache.
///
/// Where things are (UE 4.27, this game's build):
/// - Attack hitboxes: the game spawns an ALHitCollisionDynamic actor per hitbox while an attack is active; its
///   ShapeComponent is a box, capsule or sphere. Weapons (ALWeapon) also carry capsules along the handle and blade.
///   New actors are found by comparing each level's actor list (ULevel::Actors) with the one of the frame before.
/// - When a weapon attacks: its owner's animation is inside a "weapon hit check" window (UAnimInstance::
///   ActiveAnimNotifyState holds an LAnimNotifyState_WeaponHitCheck, with the hand it's for).
/// - Hurtboxes: the bodies of the character's physics asset, each attached to a bone.
/// - Body collision: the character's capsule.
/// - Navmesh: see <see cref="NavMesh"/>. Map collision: see DebugScene.Map.cs.
/// - Enemy sight: distance and angle in the NPC's data (FNPCInfo).
/// Three places aren't reflected (component transform, ULevel::Actors, bone transforms): they are recognised by what they
/// hold, once, and written to the log.
/// </summary>
public sealed partial class DebugScene
{
    private const float MaxDistance = 6000f, BodyDistance = 3000f, SightDistance = 8000f; // cm
    private const int CompRead = 0x470;

    private readonly ProcessMemory _m;
    private readonly Unreal _ue;
    private readonly Action<string> _log;

    public Unreal Source { get; }

    public DebugScene(ProcessMemory m, Unreal source, Action<string> log)
    {
        _m = m;
        Source = source;
        _ue = source.Fork();
        _log = log;
    }

    // ---------- Reflection ----------

    private readonly Dictionary<(ulong, string), int> _offsets = new();

    /// <summary>Offset of a reflected property of an object's class; the header dump's value if it isn't found.</summary>
    private int Off(ulong obj, string property, int dump)
    {
        var cls = _ue.ClassOf(obj);
        if (_offsets.TryGetValue((cls, property), out var o)) return o;
        o = -1;
        for (var c = cls; c != 0 && o < 0; c = _ue.P(c + 0x40))
            for (var p = _ue.P(c + 0x50); p != 0; p = _ue.P(p + 0x20))
                if (_ue.FNameAt(p + 0x28) == property) { o = _ue.R<int>(p + 0x4C); break; }
        if (o != dump) Once($"off:{property}", $"{property}: {(o < 0 ? "not found, header dump's" : $"+0x{o:X}, header dump had")} +0x{dump:X}");
        if (o < 0) o = dump;
        if (cls != 0) _offsets[(cls, property)] = o;
        return o;
    }

    private ulong Follow(ulong obj, string property, int dump) => obj == 0 ? 0 : _ue.P(obj + (ulong)Off(obj, property, dump));

    private readonly HashSet<string> _logged = new();
    private void Once(string key, string line) { if (_logged.Count < 400 && _logged.Add(key)) _log(line); }

    // ---------- Actors ----------

    private enum Kind { Other, Hitbox, Weapon, Character, Trigger, Wall }

    private sealed class Tracked
    {
        public ulong Address, Class, Root;
        public Kind Kind;
        public string ClassName = "";
        public long NextLook;                       // when to look its components up again
        public List<(ulong Comp, DebugInk Ink, string Name)> Shapes = new();
        public List<(Vector3 A, Vector3 B)>? Fixed; // world-space edges of a volume, which doesn't move
        public Vector3 FixedCenter;
        public string LastState = "";
        public ulong Reaction;                      // hitboxes: the skill it had when its owner was reeling from a hit
    }

    private sealed class LevelState
    {
        public byte[] Raw = Array.Empty<byte>();
        public Dictionary<ulong, Tracked?> Known = new();
        public List<Tracked> Actors = new();
        public long NextScan;
    }

    private readonly Dictionary<ulong, LevelState> _levels = new();
    private readonly Dictionary<ulong, Kind> _kinds = new();
    private ulong _world;
    private int _actorsOff = -1, _c2wOff = -1;
    private long _nextTry;

    private Kind KindOf(ulong cls)
    {
        if (_kinds.TryGetValue(cls, out var k)) return k;
        k = _ue.IsA(cls, "LHitCollisionDynamic") ? Kind.Hitbox
            : _ue.IsA(cls, "LWeapon") ? Kind.Weapon
            : _ue.IsA(cls, "LCharacter") ? Kind.Character
            : _ue.IsA(cls, "LVolume") || _ue.IsA(cls, "TriggerBase") || _ue.IsA(cls, "TriggerVolume") ? Kind.Trigger
            : _ue.IsA(cls, "BlockingVolume") ? Kind.Wall : Kind.Other;
        return _kinds[cls] = k;
    }

    private void Reset(ulong world)
    {
        _world = world;
        _levels.Clear();
        _kinds.Clear();     // blueprint classes come and go with the world
        _offsets.Clear();
        _meshes.Clear();
        _notifyKinds.Clear();
        _motions.Clear();
    }

    /// <summary>ULevel::Actors isn't reflected: it's the list whose entries are actors that live in this level.</summary>
    private bool FindActors(ulong level)
    {
        var best = 0;
        for (var o = 0x30; o < 0x200; o += 8)
        {
            var data = _ue.P(level + (ulong)o);
            int num = _ue.R<int>(level + (ulong)o + 8), max = _ue.R<int>(level + (ulong)o + 12);
            if (data == 0 || num <= 0 || num > max || max > 500_000) continue;
            int seen = 0, good = 0;
            for (var i = 0; i < num && i < 64 && seen < 12; i++)
            {
                var a = _ue.P(data + (ulong)i * 8);
                if (a == 0) continue;
                seen++;
                if (_ue.Outer(a) == level && _ue.IsA(_ue.ClassOf(a), "Actor")) good++;
            }
            // Actors comes before ActorsForGC, a shorter copy: keep the longer one.
            if (seen > 0 && good == seen && num > best) { best = num; _actorsOff = o; }
        }
        if (_actorsOff >= 0) _log($"level actors: +0x{_actorsOff:X} ({best} in {_ue.ObjName(_ue.Outer(level))})");
        return _actorsOff >= 0;
    }

    private void ScanLevel(ulong level, LevelState s)
    {
        Span<byte> head = stackalloc byte[16];
        if (!_m.Read(level + (ulong)_actorsOff, head)) return;
        var data = BitConverter.ToUInt64(head);
        var num = BitConverter.ToInt32(head[8..]);
        if (data == 0 || num <= 0 || num > 500_000) return;
        var raw = new byte[num * 8];
        if (!_m.Read(data, raw) || raw.AsSpan().SequenceEqual(s.Raw)) return;
        s.Raw = raw;
        var known = new Dictionary<ulong, Tracked?>(num);
        var actors = new List<Tracked>();
        foreach (var a in MemoryMarshal.Cast<byte, ulong>(raw))
        {
            if (a == 0 || known.ContainsKey(a)) continue;
            if (!s.Known.TryGetValue(a, out var t))
            {
                var cls = _ue.ClassOf(a);
                if (cls == 0) continue;
                var kind = KindOf(cls);
                if (kind != Kind.Other)
                {
                    t = new Tracked { Address = a, Class = cls, Kind = kind, ClassName = _ue.ObjName(cls) };
                    if (kind == Kind.Hitbox) LogHitbox(t);
                }
            }
            known[a] = t;
            if (t is not null) actors.Add(t);
        }
        s.Known = known;
        s.Actors = actors;
    }

    /// <summary>Lists of the levels: the ones where things spawn every time, the others twice a second.</summary>
    private void ScanLevels(ulong playerLevel, long now)
    {
        var persistent = Follow(_world, "PersistentLevel", 0x30);
        var list = _world + (ulong)Off(_world, "Levels", 0x138);
        var data = _ue.P(list);
        var num = Math.Clamp(_ue.R<int>(list + 8), 0, 2000);
        var levels = new byte[Math.Max(1, num) * 8];
        var present = new HashSet<ulong> { persistent, playerLevel };
        if (num > 0 && _m.Read(data, levels))
            foreach (var l in MemoryMarshal.Cast<byte, ulong>(levels)) present.Add(l);
        present.Remove(0);
        foreach (var gone in _levels.Keys.Where(l => !present.Contains(l)).ToList()) _levels.Remove(gone);
        foreach (var l in present)
        {
            if (!_levels.TryGetValue(l, out var s)) _levels[l] = s = new LevelState();
            var hot = l == persistent || l == playerLevel || s.Actors.Any(a => a.Kind is Kind.Character or Kind.Hitbox);
            if (!hot && now < s.NextScan) continue;
            s.NextScan = now + 500;
            ScanLevel(l, s);
        }
    }

    // ---------- Components ----------

    /// <summary>USceneComponent::ComponentToWorld isn't reflected: on a root component with no parent it holds the
    /// component's own RelativeLocation and scale.</summary>
    private bool FindTransform(ulong root)
    {
        var b = new byte[0x1F0];
        if (root == 0 || !_m.Read(root, b) || BitConverter.ToUInt64(b, Off(root, "AttachParent", 0xC0)) != 0) return false;
        var loc = MemoryMarshal.Read<Vector3>(b.AsSpan(Off(root, "RelativeLocation", 0x10C)));
        var scale = MemoryMarshal.Read<Vector3>(b.AsSpan(Off(root, "RelativeScale3D", 0x124)));
        for (var o = 0x140; o + Xform.Size <= b.Length; o += 0x10)
        {
            var x = Xform.Read(b.AsSpan(o));
            if (!x.IsSane || Vector3.Distance(x.T, loc) > 2f || Vector3.Distance(x.S, scale) > 0.01f) continue;
            _c2wOff = o;
            _log($"component transform: +0x{o:X} (at {x.T})");
            return true;
        }
        return false;
    }

    private bool Placed(ulong comp, out Xform x)
    {
        Span<byte> b = stackalloc byte[Xform.Size];
        x = default;
        if (comp == 0 || !_m.Read(comp + (ulong)_c2wOff, b)) return false;
        x = Xform.Read(b);
        if (!x.IsSane) return false;
        if (Lead(comp, x.T) is var ahead && ahead != default) x = x with { T = x.T + ahead };
        return true;
    }

    // ---------- Lag correction ----------
    //
    // The overlay reaches the screen a little after the game's own picture. So everything that moves, the camera included,
    // is drawn where it will be a few milliseconds later, going by its speed between the last two frames of the game.

    private const float MaxSpeed = 5000f, MaxTurn = 1000f;      // cm/s, deg/s: faster is a teleport or a cut
    private struct Motion { public float Stamp; public Vector3 Last, Speed; }
    private readonly Dictionary<ulong, Motion> _motions = new();
    private Motion _camMove, _camTurn;
    private float _frameTime;                                   // game seconds between the last two updates
    private float _stamp, _lead;                                // game time of the camera's last update; seconds ahead, 0 = off
    private long _stampAt;

    private static Vector3 Step(ref Motion m, float stamp, Vector3 at, float max, bool angles)
    {
        var dt = stamp - m.Stamp;
        if (dt == 0) return m.Speed;
        var d = at - m.Last;
        if (angles) d = new Vector3(MathF.IEEERemainder(d.X, 360), MathF.IEEERemainder(d.Y, 360), MathF.IEEERemainder(d.Z, 360));
        var speed = dt is > 0 and < 0.15f ? d / dt : default;
        if (!(speed.Length() < max)) speed = default;
        m = new Motion { Stamp = stamp, Last = at, Speed = speed };
        return speed;
    }

    private Vector3 Lead(ulong comp, Vector3 at)
    {
        if (_lead <= 0) return default;
        _motions.TryGetValue(comp, out var m);
        var speed = Step(ref m, _stamp, at, MaxSpeed, false);
        _motions[comp] = m;
        return speed * _lead;
    }

    /// <summary>Notes the game's clock and moves the camera ahead.</summary>
    private void LeadCamera(float stamp, Vector3 rotator, int leadMs)
    {
        var now = Environment.TickCount64;
        if (stamp != _stamp) { _frameTime = stamp - _stamp; _stamp = stamp; _stampAt = now; }
        // A clock that stands still is a paused game: nothing moves.
        _lead = float.IsFinite(stamp) && now - _stampAt < 100 ? Math.Clamp(_inWorld ? 1 : leadMs, 0, 100) / 1000f : 0;
        // Lines given to the game now show up in its next frame.
        if (_inWorld && _lead > 0) _lead = _frameTime is > 0 and < 0.05f ? _frameTime : 0;
        if (_lead <= 0) return;
        if (_motions.Count > 3000) _motions.Clear();
        _eye += Step(ref _camMove, stamp, _eye, MaxSpeed, false) * _lead;
        (_fwd, _right, _up) = Wire.Axes(rotator + Step(ref _camTurn, stamp, rotator, MaxTurn, true) * _lead);
    }

    private enum Shape { None, Box, Capsule, Sphere }
    private readonly Dictionary<ulong, Shape> _shapeKinds = new();

    private Shape ShapeOf(ulong comp)
    {
        var cls = _ue.ClassOf(comp);
        if (cls == 0) return Shape.None;
        if (_shapeKinds.TryGetValue(cls, out var s)) return s;
        s = _ue.IsA(cls, "BoxComponent") ? Shape.Box : _ue.IsA(cls, "CapsuleComponent") ? Shape.Capsule : _ue.IsA(cls, "SphereComponent") ? Shape.Sphere : Shape.None;
        return _shapeKinds[cls] = s;
    }

    /// <summary>Collision switched on for this component (FBodyInstance::CollisionEnabled)?</summary>
    private bool CollisionOn(ulong comp) => _ue.R<byte>(comp + (ulong)Off(comp, "BodyInstance", 0x2B8) + 0x20) != 0;

    private void DrawShape(ulong comp, DebugInk ink)
    {
        var shape = ShapeOf(comp);
        if (shape == Shape.None || !Placed(comp, out var x) || Vector3.Distance(x.T, _eye) > MaxDistance) return;
        var s = Vector3.Abs(x.S);
        var rigid = x with { S = Vector3.One };
        switch (shape)
        {
            case Shape.Box:
                var e = _ue.R<Vector3>(comp + (ulong)Off(comp, "BoxExtent", 0x458)) * s;
                if (Fits(e.X) && Fits(e.Y) && Fits(e.Z)) Draw(Wire.Box(e), rigid, ink);
                break;
            case Shape.Capsule:
                var r = _ue.R<float>(comp + (ulong)Off(comp, "CapsuleRadius", 0x45C)) * Math.Min(s.X, s.Y);
                var h = _ue.R<float>(comp + (ulong)Off(comp, "CapsuleHalfHeight", 0x458)) * s.Z;
                if (Fits(r) && Fits(h)) Draw(Wire.Capsule(r, Math.Max(0, h - r), 16), rigid, ink);
                break;
            case Shape.Sphere:
                var sr = _ue.R<float>(comp + (ulong)Off(comp, "SphereRadius", 0x458)) * Math.Min(s.X, Math.Min(s.Y, s.Z));
                if (Fits(sr)) Draw(Wire.Sphere(sr, 24), rigid, ink);
                break;
        }
    }

    private static bool Fits(float size) => size is > 0.01f and < 100_000f; // false for NaN too

    // ---------- Hitboxes ----------

    /// <summary>Test builds: who a hitbox works for this time.</summary>
    private string HitboxInfo(ulong hitbox, ulong comp) =>
        $", {_ue.ObjName(_ue.ClassOf(comp))} attached to {_ue.ObjName(_ue.Outer(Follow(comp, "AttachParent", 0xC0)))}, instigator {_ue.ObjName(Follow(hitbox, "Instigator", 0xD8))}, " +
        $"hit owner {_ue.ObjName(HitOwner(hitbox))}, skill {SkillOf(Follow(hitbox, "HitColMgrComponent", 0x1F8))}, its actions: {string.Join(" ", Actions(HitOwner(hitbox)).Select(a => _ue.ObjName(_ue.ClassOf(a))))}";

    /// <summary>FLHitContext: HitIndexInfo +0x44 (skill, index), OverrideSkillHitCodeName +0xA8.</summary>
    private string SkillOf(ulong manager)
    {
        if (manager == 0) return "?";
        var context = manager + (ulong)Off(manager, "Cached_HitContext", 0xB8);
        return $"{_ue.FNameAt(context + 0x44)} #{_ue.R<int>(context + 0x4C)} ({_ue.FNameAt(context + 0xA8)})";
    }

    private ulong HitOwner(ulong hitbox) => Follow(Follow(hitbox, "HitColMgrComponent", 0x1F8), "HitColOwner", 0xB0);

    /// <summary>What a character is doing (ULActMgrComponent::ActiveActionArray, a list of ULActBase).</summary>
    private List<ulong> Actions(ulong character)
    {
        var result = new List<ulong>();
        if (character == 0 || KindOf(_ue.ClassOf(character)) != Kind.Character) return result;
        var manager = Follow(character, "ActMgrComponent", Offsets.Character_ActMgrComponent);
        if (manager == 0) return result;
        var list = manager + (ulong)Off(manager, "ActiveActionArray", 0x2C8);
        var data = _ue.P(list);
        for (int i = 0, n = Math.Clamp(_ue.R<int>(list + 8), 0, 16); i < n; i++) if (_ue.P(data + (ulong)i * 8) is var a and not 0) result.Add(a);
        return result;
    }

    /// <summary>It plays the animation of being hit and no other one: an armoured enemy can go on attacking.</summary>
    private bool IsReeling(ulong character)
    {
        var hit = false;
        foreach (var a in Actions(character))
        {
            var cls = _ue.ClassOf(a);
            if (_ue.IsA(cls, "LAction_HitAnim")) hit = true;
            else if (_ue.IsA(cls, "LAction_SingleAnim")) return false;
        }
        return hit;
    }


    /// <summary>
    /// An enemy you hit gets a hitbox around its body, with the AI off too: it's no attack. It outlives the hit animation by
    /// about 0.25 s, so go by its skill: DMG_STAND, where attacks have their own (Buttler_Melee_Skill_02). In case other
    /// reactions are named differently, a skill seen while its owner reels counts as one until the hitbox gets another.
    /// </summary>
    private bool IsReaction(Tracked t, ulong owner)
    {
        var manager = Follow(t.Address, "HitColMgrComponent", 0x1F8);
        if (manager == 0) return false;
        var at = manager + (ulong)Off(manager, "Cached_HitContext", 0xB8) + 0x44;
        if (_ue.FNameAt(at).StartsWith("DMG_", StringComparison.OrdinalIgnoreCase)) return true;
        var skill = _ue.R<ulong>(at);
        if (IsReeling(owner)) { t.Reaction = skill; return true; }
        return skill != 0 && t.Reaction == skill;
    }

    private void DrawHitbox(Tracked t, bool activeOnly)
    {
        var comp = Follow(t.Address, "ShapeComponent", 0x1E8);
        if (comp == 0) comp = Follow(t.Address, "RootComponent", 0xF0);
        if (comp == 0) return;
        // ELCollisionOwnerType: 1 attack, 2 destruction only, 3 and up guards. The game keeps a few of these and
        // reuses them for every attack, yours and the enemies'; type 0 = not in use.
        var type = _ue.R<byte>(t.Address + (ulong)Off(t.Address, "CollisionOwnerType", 0x1F0));
        var collision = CollisionOn(comp);
        var on = type is 1 or 2 || (type == 0 && collision);
        var owner = HitOwner(t.Address);
        if (!on || type == 0) t.Reaction = 0; // switched off: its next use is a new one
        var reeling = on && owner != 0 && owner != _player && IsReaction(t, owner);
        on &= !reeling;
        State(t, $"type {type}, collision {(collision ? "on" : "off")}{(reeling ? ", from being hit" : "")}{((on || reeling) && Diag.Enabled ? HitboxInfo(t.Address, comp) : "")}");
        if (on || !activeOnly) DrawShape(comp, on ? DebugInk.Attack : DebugInk.Inactive);
    }

    private void DrawWeapon(Tracked t, ulong player, bool activeOnly)
    {
        var owner = Wielder(t.Address);
        var hand = _ue.R<byte>(t.Address + (ulong)Off(t.Address, "WeaponAttachPointType", 0x418));
        var hands = owner == 0 ? 0 : AttackingHands(owner);
        // You hold one weapon: any hit window of yours is its.
        var attacking = hands != 0 && (owner == player || hand == 0 || (hands & 1) != 0 || (hands & (1 << hand)) != 0);
        var broken = (_ue.R<byte>(t.Address + (ulong)Off(t.Address, "bBrokenBlade", 0x398)) & 2) != 0;
        var state = "";
        foreach (var (name, dump) in WeaponParts)
        {
            var comp = Follow(t.Address, name, dump);
            if (comp == 0) continue;
            var collision = CollisionOn(comp);
            if (collision) state += name + " ";
            if (Diag.Enabled) state += Traits(comp);
            if (!collision && name == (broken ? "BladeCollisionComponent" : "BrokenBladeCollisionComponent")) continue;
            var on = attacking || collision;
            if (on || !activeOnly) DrawShape(comp, on ? DebugInk.Attack : DebugInk.Inactive);
        }
        State(t, $"{(attacking ? "attacking" : "idle")}, hand {hand}, collision on: {state}");
    }

    /// <summary>Test builds: what could show that a shape is in use: collision profile, whether it reports overlaps, size.</summary>
    private string Traits(ulong comp) =>
        $"[{_ue.FNameAt(comp + (ulong)Off(comp, "BodyInstance", 0x2B8) + 0x6C)} {_ue.R<byte>(comp + (ulong)Off(comp, "bGenerateOverlapEvents", 0x201)):X2} " +
        $"{_ue.R<float>(comp + (ulong)Off(comp, "CapsuleRadius", 0x45C)):0} x {_ue.R<float>(comp + (ulong)Off(comp, "CapsuleHalfHeight", 0x458)):0}] ";

    private static readonly (string, int)[] WeaponParts =
        { ("HandleCollisionComponent", 0x340), ("BladeCollisionComponent", 0x348), ("BrokenBladeCollisionComponent", 0x350) };

    /// <summary>The character holding a weapon, or 0.</summary>
    private ulong Wielder(ulong weapon)
    {
        foreach (var c in new[] { Follow(weapon, "Owner", 0xA0), Follow(weapon, "Instigator", 0xD8) })
            if (c != 0 && KindOf(_ue.ClassOf(c)) == Kind.Character) return c;
        return 0;
    }

    private readonly Dictionary<ulong, int> _hands = new();     // this frame's answers
    private readonly Dictionary<ulong, string> _notifyKinds = new();

    /// <summary>Which hands of a character are in the part of their attack that hits: one bit per ELWeaponAttachPointType
    /// (1 right, 2 left, 3-5 extra; bit 0 = not specified), read from the running animation.</summary>
    private int AttackingHands(ulong character)
    {
        if (_hands.TryGetValue(character, out var hands)) return hands;
        var mesh = Follow(character, "Mesh", 0x240);
        if (mesh != 0)
        {
            hands = HitWindows(character, Follow(mesh, "AnimScriptInstance", 0x6A0));
            var linked = mesh + (ulong)Off(mesh, "LinkedInstances", 0x720);
            var data = _ue.P(linked);
            for (int i = 0, n = Math.Clamp(_ue.R<int>(linked + 8), 0, 16); i < n; i++) hands |= HitWindows(character, _ue.P(data + (ulong)i * 8));
        }
        return _hands[character] = hands;
    }

    private const int NotifyEventSize = 0xB8, NotifyStateClass = 0x50; // FAnimNotifyEvent

    private int HitWindows(ulong character, ulong anim)
    {
        if (anim == 0) return 0;
        var list = anim + (ulong)Off(anim, "ActiveAnimNotifyState", 0x170);
        var hands = Windows(character, _ue.P(list), _ue.R<int>(list + 8));
        // Exact notifies ("branching points") aren't in that list: each playing montage keeps its own.
        if (_montagesAt < 0 && !FindMontages(anim)) return hands;
        var montages = anim + (ulong)_montagesAt;
        var data = _ue.P(montages);
        for (int i = 0, n = Math.Clamp(_ue.R<int>(montages + 8), 0, 16); i < n; i++)
        {
            var montage = _ue.P(data + (ulong)i * 8);
            if (montage == 0) continue;
            if (_branchesAt < 0 && !FindBranches(montage)) continue;
            hands |= Windows(character, _ue.P(montage + (ulong)_branchesAt), _ue.R<int>(montage + (ulong)_branchesAt + 8));
        }
        return hands;
    }

    private int _montagesAt = -1, _branchesAt = -1;

    /// <summary>UAnimInstance::MontageInstances isn't reflected: a list of FAnimMontageInstance*, which start with their
    /// UAnimMontage*. Only filled while a montage plays.</summary>
    private bool FindMontages(ulong anim)
    {
        var b = new byte[0x2B0];
        if (!_m.Read(anim, b)) return false;
        for (var o = 0x78; o + 16 <= b.Length; o += 8)
        {
            int num = BitConverter.ToInt32(b, o + 8), max = BitConverter.ToInt32(b, o + 12);
            if (num is < 1 or > 16 || max < num || max > 64) continue;
            var montage = _ue.P(_ue.P(BitConverter.ToUInt64(b, o)));
            if (montage == 0 || !_ue.IsA(_ue.ClassOf(montage), "AnimMontage")) continue;
            _montagesAt = o;
            _log($"playing montages: +0x{o:X}");
            return true;
        }
        return false;
    }

    /// <summary>FAnimMontageInstance::ActiveStateBranchingPoints: a list of FAnimNotifyEvent whose notifies are all states.</summary>
    private bool FindBranches(ulong montage)
    {
        var b = new byte[0x200];
        if (!_m.Read(montage, b)) return false;
        for (var o = 8; o + 16 <= b.Length; o += 8)
        {
            int num = BitConverter.ToInt32(b, o + 8), max = BitConverter.ToInt32(b, o + 12);
            if (num is < 1 or > 16 || max < num || max > 64) continue;
            var data = BitConverter.ToUInt64(b, o);
            var ok = true;
            for (var i = 0; i < num && ok; i++)
                ok = _ue.P(data + (ulong)(i * NotifyEventSize + NotifyStateClass)) is var s and not 0 && _ue.IsA(_ue.ClassOf(s), "AnimNotifyState");
            if (!ok) continue;
            _branchesAt = o;
            _log($"montage's exact notifies: +0x{o:X}");
            return true;
        }
        return false;
    }

    private bool _exactWindows; // your hit windows can be read: no need to go by the sparks

    private int Windows(ulong character, ulong events, int count)
    {
        var hands = 0;
        for (int i = 0, n = Math.Clamp(count, 0, 64); i < n; i++)
        {
            var notify = _ue.P(events + (ulong)(i * NotifyEventSize + NotifyStateClass));
            var cls = notify == 0 ? 0 : _ue.ClassOf(notify);
            if (cls == 0) continue;
            if (!_notifyKinds.TryGetValue(cls, out var kind))
                _notifyKinds[cls] = kind = _ue.IsA(cls, "LAnimNotifyState_WeaponHitCheck") ? "weapon" : _ue.IsA(cls, "LAnimNotifyStateBase_HitCheck") ? "other"
                    : _ue.IsA(cls, "LAnimNotifyState_Spark") ? "spark" : "";
            var mine = character == _player;
            if (Diag.Enabled && mine) Once($"notify:{cls:X}", $"your animation: {_ue.ObjName(cls)}");
            var who = kind == "" ? "" : _ue.ObjName(_ue.ClassOf(character));
            switch (kind)
            {
                case "weapon":
                    int hand = _ue.R<byte>(notify + (ulong)Off(notify, "WeaponAttachPointType", 0x54)), dual = _ue.R<byte>(notify + (ulong)Off(notify, "DualHandType", 0x55));
                    if (hand < 8) hands |= 1 << hand;
                    if (dual is 1 or 2) hands |= 1 << dual;
                    _exactWindows |= mine;
                    Once($"window:{who}:{hand}:{dual}", $"{who}: weapon hit window, hand {hand}, dual {dual}");
                    break;
                case "other":
                    // FLHitCollisionInfo: attack +1, sweep +2, shape +0x2C, socket +0x38, box +0x48, capsule +0x54/+0x58, sphere +0x5C, hand +0x79
                    var info = notify + (ulong)Off(notify, "Info", 0x40);
                    Once($"window:{who}:{notify:X}", $"{who}: hit window {_ue.ObjName(cls)}, attack {_ue.R<byte>(info + 1)}, sweep {_ue.R<byte>(info + 2)}, shape {_ue.R<byte>(info + 0x2C)}, " +
                        $"socket {_ue.FNameAt(info + 0x38)}, box {_ue.R<Vector3>(info + 0x48)}, capsule {_ue.R<float>(info + 0x54)} x {_ue.R<float>(info + 0x58)}, sphere {_ue.R<float>(info + 0x5C)}, hand {_ue.R<byte>(info + 0x79)}");
                    break;
                case "spark" when mine:
                    // The part of your swing where the blade strikes sparks off walls. Until a real hit window has been
                    // seen, that's the closest thing.
                    if (!_exactWindows) hands |= 1 << (_ue.R<byte>(notify + (ulong)Off(notify, "WeaponAttachPoint", 0x40)) & 7);
                    Once($"spark:{notify:X}", $"your blade: hand {_ue.R<byte>(notify + 0x40)}, from {_ue.FNameAt(notify + 0x44)} to {_ue.FNameAt(notify + 0x4C)}, radius {_ue.R<float>(notify + 0x54)}");
                    break;
            }
        }
        return hands;
    }

    private int _stateLines;

    /// <summary>Test builds: logs when a hitbox switches on and off, to check that the colours are right.</summary>
    private void State(Tracked t, string state)
    {
        if (t.LastState == state) return;
        t.LastState = state;
        if (_stateLines++ < 500) _log($"{t.ClassName} {_ue.ObjName(t.Address)}: {state}");
    }

    private int _hitboxLines;

    private void LogHitbox(Tracked t)
    {
        if (!Diag.Enabled || _hitboxLines++ >= 200) return;
        var comp = Follow(t.Address, "ShapeComponent", 0x1E8);
        _log($"new hitbox {t.ClassName}: shape {_ue.ObjName(_ue.ClassOf(comp))}, owner type {_ue.R<byte>(t.Address + (ulong)Off(t.Address, "CollisionOwnerType", 0x1F0))}, " +
             $"attached to {_ue.ObjName(_ue.Outer(Follow(comp, "AttachParent", 0xC0)))}, " +
             $"instigator {_ue.ObjName(Follow(t.Address, "Instigator", 0xD8))}, owner {_ue.ObjName(Follow(t.Address, "Owner", 0xA0))}, " +
             $"profile {(comp == 0 ? "?" : _ue.FNameAt(comp + (ulong)Off(comp, "BodyInstance", 0x2B8) + 0x6C))}");
    }

    // ---------- Characters ----------

    /// <summary>Shapes attached to a character (its capsule's children), by what they're for.</summary>
    private void LookUpShapes(Tracked t)
    {
        t.Root = Follow(t.Address, "RootComponent", 0xF0);
        t.Shapes.Clear();
        var todo = new Queue<(ulong Comp, int Depth)>();
        todo.Enqueue((t.Root, 0));
        var budget = 150;
        while (todo.TryDequeue(out var n) && budget-- > 0)
        {
            var (c, depth) = n;
            if (c == 0) continue;
            if (depth > 0 && Follow(c, "AttachParent", 0xC0) == 0) continue;
            if (ShapeOf(c) != Shape.None)
            {
                var name = _ue.ObjName(_ue.ClassOf(c));
                if (depth == 0 || name.Contains("BlockCapsule")) t.Shapes.Add((c, DebugInk.Collision, name));
                else if (name.Contains("HitSphere") || name.StartsWith("LHitCollision")) t.Shapes.Add((c, DebugInk.Attack, name));
                Once($"shape:{t.ClassName}:{name}", $"{t.ClassName} has a {name} (collision {(CollisionOn(c) ? "on" : "off")})");
            }
            if (depth >= 4) continue;
            var kids = c + (ulong)Off(c, "AttachChildren", 0xD0);
            var data = _ue.P(kids);
            for (int i = 0, k = Math.Clamp(_ue.R<int>(kids + 8), 0, 64); i < k; i++) todo.Enqueue((_ue.P(data + (ulong)i * 8), depth + 1));
        }
    }

    private void DrawCharacter(Tracked t, ulong player, DebugLayers layers, long now)
    {
        if (now >= t.NextLook) { t.NextLook = now + 1000; LookUpShapes(t); }
        if (!Placed(t.Root, out var x)) return;
        var distance = Vector3.Distance(x.T, _eye);
        var mine = t.Address == player;
        if (distance < MaxDistance)
            foreach (var (comp, ink, name) in t.Shapes)
            {
                if (ink == DebugInk.Collision) { if (layers.HasFlag(DebugLayers.Collision) && CollisionOn(comp)) DrawShape(comp, ink); }
                else if (layers.HasFlag(DebugLayers.Hitboxes) && CollisionOn(comp))
                {
                    DrawShape(comp, ink);
                    Once($"on:{t.ClassName}:{name}", $"{t.ClassName}: its {name} is on, drawn as a hitbox");
                }
            }
        if (layers.HasFlag(DebugLayers.Hurtboxes) && distance < BodyDistance) DrawBody(Follow(t.Address, "Mesh", 0x240), DebugInk.Body);
        if (layers.HasFlag(DebugLayers.Sight) && !mine && distance < SightDistance && _ue.IsA(t.Class, Offsets.NpcClass)) DrawSight(t, x);
    }

    // FNPCInfo (ProjectPContentInfo.hpp)
    private const int SightFar = 0x17C, SightHeight = 0x188, SightAngle = 0x18C, HearingRange = 0x1F0;

    private void DrawSight(Tracked t, Xform x)
    {
        var info = _ue.P(t.Address + Offsets.Npc_NPCInfo);
        if (info == 0) return;
        float far = _ue.R<float>(info + SightFar), angle = _ue.R<float>(info + SightAngle), hear = _ue.R<float>(info + HearingRange);
        Once($"sight:{t.ClassName}", $"{t.ClassName} sight: distance {far}, height {_ue.R<float>(info + SightHeight)}, angle {angle}, " +
                                     $"sensitive range {hear} speed {_ue.R<float>(info + HearingRange + 4)} time {_ue.R<float>(info + HearingRange + 8)}");
        var fwd = Vector3.Transform(Vector3.UnitX, x.R);
        var flat = x with { R = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(fwd.Y, fwd.X)), S = Vector3.One };
        if (far is > 10 and < 20_000 && angle is > 0 and <= 360) Draw(Wire.Sector(far, angle * MathF.PI / 180), flat, DebugInk.Sight);
        if (hear is > 10 and < 20_000) Draw(Wire.Sector(hear, 2 * MathF.PI), flat, DebugInk.Hearing);
    }

    // ---------- Hurtboxes: the physics asset's bodies on their bones ----------

    private sealed class MeshBodies
    {
        public int Bones;
        public List<(int Bone, List<(Vector3 A, Vector3 B)> Wire)> Bodies = new();
    }

    private readonly Dictionary<(ulong Mesh, ulong Physics), MeshBodies> _meshes = new();
    private int _boneArrays = -1;
    private readonly List<int> _readIndexAt = new();        // places that may hold CurrentReadComponentTransforms
    private readonly Dictionary<int, int> _readIndexSeen = new();
    private int _readIndex = -1;

    private void DrawBody(ulong comp, DebugInk ink)
    {
        if (comp == 0) return;
        var mesh = Follow(comp, "SkeletalMesh", 0x470);
        if (mesh == 0) return;
        var physics = Follow(comp, "PhysicsAssetOverride", 0x598);
        if (physics == 0) physics = Follow(mesh, "PhysicsAsset", 0x168);
        if (physics == 0) { Once($"nophys:{mesh:X}", $"{_ue.ObjName(mesh)} has no physics asset: no hurtboxes"); return; }
        if (!_meshes.TryGetValue((mesh, physics), out var bodies)) _meshes[(mesh, physics)] = bodies = ReadBodies(mesh, physics);
        if (bodies.Bodies.Count == 0 || !Placed(comp, out var world)) return;

        if (_boneArrays < 0 && !FindBones(comp, bodies.Bones)) return;
        var array = comp + (ulong)_boneArrays + (ulong)(ReadIndex(comp) * 0x10);
        var data = _ue.P(array);
        var num = _ue.R<int>(array + 8);
        if (data == 0 || num <= 0 || num > 4000) return;
        var raw = new byte[num * Xform.Size];
        if (!_m.Read(data, raw)) return;
        foreach (var (bone, wire) in bodies.Bodies)
        {
            if (bone >= num) continue;
            var b = Xform.Read(raw.AsSpan(bone * Xform.Size));
            if (!b.IsSane) continue;
            foreach (var (p, q) in wire) Line(world.Apply(b.Apply(p)), world.Apply(b.Apply(q)), ink);
        }
    }

    /// <summary>USkinnedMeshComponent::ComponentSpaceTransformsArray (two arrays, written in turns) isn't reflected: two
    /// neighbouring lists of transforms, one per bone.</summary>
    private bool FindBones(ulong comp, int bones)
    {
        if (bones <= 0) return false;
        var from = Off(comp, "VertexOffsetUsage", 0x490) + 0x10;
        var to = Off(comp, "PhysicsAssetOverride", 0x598);
        bool Fits(int o)
        {
            var data = _ue.P(comp + (ulong)o);
            Span<byte> b = stackalloc byte[Xform.Size];
            return data != 0 && _ue.R<int>(comp + (ulong)o + 8) == bones && _ue.R<int>(comp + (ulong)o + 12) >= bones
                && _m.Read(data, b) && Xform.Read(b).IsSane
                && _m.Read(data + (ulong)(bones - 1) * Xform.Size, b) && Xform.Read(b).IsSane;
        }
        for (var o = from; o + 0x20 <= to; o += 8)
        {
            if (!Fits(o) || !Fits(o + 0x10)) continue;
            _boneArrays = o;
            // Behind them, two ints that are always 0/1 or 1/0: which array is being written, which one is read.
            for (var i = o + 0x20; i + 8 <= to; i += 4)
                if (_ue.R<int>(comp + (ulong)i) is 0 or 1 && _ue.R<int>(comp + (ulong)i + 4) == 1 - _ue.R<int>(comp + (ulong)i)) _readIndexAt.Add(i + 4);
            _log($"bone transforms: +0x{o:X} ({bones} bones), read index at one of {string.Join(", ", _readIndexAt.Select(i => $"+0x{i:X}"))}");
            return true;
        }
        Once($"nobones:{bones}", $"bone transforms not found ({bones} bones, searched +0x{from:X} to +0x{to:X})");
        return false;
    }

    /// <summary>Which of the two bone arrays the game shows. The place is known once it has been seen to alternate.</summary>
    private int ReadIndex(ulong comp)
    {
        if (_readIndex >= 0) return _ue.R<int>(comp + (ulong)_readIndex) & 1;
        for (var i = _readIndexAt.Count - 1; i >= 0; i--)
        {
            var at = _readIndexAt[i];
            int read = _ue.R<int>(comp + (ulong)at), edit = _ue.R<int>(comp + (ulong)at - 4);
            if (read is not (0 or 1) || edit != 1 - read) { _readIndexAt.RemoveAt(i); continue; }
            var seen = _readIndexSeen[at] = _readIndexSeen.GetValueOrDefault(at) | (1 << read);
            if (seen != 3) continue;
            _readIndex = at;
            _log($"bone read index: +0x{at:X}");
            return read;
        }
        return 0; // at worst one animation frame old
    }

    private MeshBodies ReadBodies(ulong mesh, ulong physics)
    {
        var result = new MeshBodies();
        var bones = BoneNames(mesh);
        result.Bones = bones.Count;
        var list = physics + (ulong)Off(physics, "SkeletalBodySetups", 0x40);
        var data = _ue.P(list);
        var num = Math.Clamp(_ue.R<int>(list + 8), 0, 500);
        var missing = 0;
        for (var i = 0; i < num; i++)
        {
            var setup = _ue.P(data + (ulong)i * 8);
            if (setup == 0) continue;
            if (!bones.TryGetValue(_ue.FNameAt(setup + (ulong)Off(setup, "BoneName", 0x28)), out var bone)) { missing++; continue; }
            var wire = Geometry(setup);
            if (wire.Count > 0) result.Bodies.Add((bone, wire));
        }
        _log($"{_ue.ObjName(mesh)}: {bones.Count} bones, {result.Bodies.Count} of {num} bodies from {_ue.ObjName(physics)}{(missing > 0 ? $", {missing} without a bone" : "")}");
        return result;
    }

    /// <summary>USkeletalMesh's reference skeleton isn't reflected: a list of FMeshBoneInfo (FName, parent index), where
    /// the first bone has no parent and every other parent comes before its child. The longest one includes virtual bones.</summary>
    private Dictionary<string, int> BoneNames(ulong mesh)
    {
        var best = new Dictionary<string, int>();
        for (var o = 0x188; o < 0x318; o += 8)
        {
            var data = _ue.P(mesh + (ulong)o);
            int num = _ue.R<int>(mesh + (ulong)o + 8), max = _ue.R<int>(mesh + (ulong)o + 12);
            if (data == 0 || num <= Math.Max(1, best.Count) || num > max || max > 5000) continue;
            var raw = new byte[num * 12];
            if (!_m.Read(data, raw)) continue;
            var ok = BitConverter.ToInt32(raw, 8) == -1;
            for (var i = 1; i < num && ok; i++) ok = BitConverter.ToInt32(raw, i * 12 + 8) is var parent && parent >= 0 && parent < i;
            if (!ok) continue;
            var names = new Dictionary<string, int>();
            for (var i = 0; i < num; i++) names.TryAdd(_ue.FNameAt(data + (ulong)i * 12), i);
            if (names.Count == num) best = names;
        }
        return best;
    }

    /// <summary>The simple shapes of a UBodySetup (AggGeom), as lines in its own space.</summary>
    private List<(Vector3, Vector3)> Geometry(ulong setup)
    {
        var wire = new List<(Vector3, Vector3)>();
        var geom = setup + (ulong)Off(setup, "AggGeom", 0x48);
        IEnumerable<byte[]> Elems(int at, int size)
        {
            var data = _ue.P(geom + (ulong)at);
            var num = Math.Clamp(_ue.R<int>(geom + (ulong)at + 8), 0, 200);
            for (var i = 0; i < num; i++)
            {
                var b = new byte[size];
                if (_m.Read(data + (ulong)(i * size), b)) yield return b;
            }
        }
        static float F(byte[] b, int o) => BitConverter.ToSingle(b, o);
        static Vector3 V(byte[] b, int o) => new(F(b, o), F(b, o + 4), F(b, o + 8));
        void Add(List<(Vector3 A, Vector3 B)> lines, Vector3 center, Vector3 rotator)
        {
            var (x, y, z) = Wire.Axes(rotator);
            Vector3 To(Vector3 p) => center + x * p.X + y * p.Y + z * p.Z;
            foreach (var (a, b) in lines) wire.Add((To(a), To(b)));
        }
        foreach (var b in Elems(0x00, 0x40)) if (Fits(F(b, 0x3C))) Add(Wire.Sphere(F(b, 0x3C), 12), V(b, 0x30), default);
        foreach (var b in Elems(0x10, 0x58)) if (Fits(F(b, 0x48)) && Fits(F(b, 0x4C)) && Fits(F(b, 0x50))) Add(Wire.Box(V(b, 0x48) / 2), V(b, 0x30), V(b, 0x3C));
        foreach (var b in Elems(0x20, 0x50)) if (Fits(F(b, 0x48)) && F(b, 0x4C) is >= 0 and < 100_000) Add(Wire.Capsule(F(b, 0x48), F(b, 0x4C) / 2, 8), V(b, 0x30), V(b, 0x3C));
        foreach (var b in Elems(0x40, 0x58))
            if (Fits(F(b, 0x48)) && F(b, 0x50) is >= 0 and < 100_000) Add(Wire.Capsule(Math.Max(F(b, 0x48), F(b, 0x4C)), F(b, 0x50) / 2, 8), V(b, 0x30), V(b, 0x3C));
        foreach (var b in Elems(0x30, 0xB0))
        {
            var x = Xform.Read(b.AsSpan(0x70));
            if (!x.IsSane) x = new Xform(Quaternion.Identity, Vector3.Zero, Vector3.One);
            foreach (var (p, q) in Convex(b)) wire.Add((x.Apply(p), x.Apply(q)));
        }
        return wire;
    }

    /// <summary>Edges of a convex hull from its triangles, without the ones inside a flat face; else its bounding box.</summary>
    private List<(Vector3 A, Vector3 B)> Convex(byte[] elem)
    {
        int nv = BitConverter.ToInt32(elem, 0x38), ni = BitConverter.ToInt32(elem, 0x48);
        var edges = new List<(Vector3, Vector3)>();
        if (nv is >= 4 and <= 2000 && ni is >= 12 and <= 12_000 && ni % 3 == 0)
        {
            byte[] vb = new byte[nv * 12], ib = new byte[ni * 4];
            if (_m.Read(BitConverter.ToUInt64(elem, 0x30), vb) && _m.Read(BitConverter.ToUInt64(elem, 0x40), ib))
            {
                var v = MemoryMarshal.Cast<byte, Vector3>(vb).ToArray();
                var idx = MemoryMarshal.Cast<byte, int>(ib).ToArray();
                if (idx.All(i => i >= 0 && i < nv))
                {
                    var faces = new Dictionary<(int, int), List<Vector3>>();
                    for (var i = 0; i < ni; i += 3)
                    {
                        var n = Vector3.Cross(v[idx[i + 1]] - v[idx[i]], v[idx[i + 2]] - v[idx[i]]);
                        if (n.LengthSquared() < 1e-6f) continue;
                        n = Vector3.Normalize(n);
                        for (var e = 0; e < 3; e++)
                        {
                            int a = idx[i + e], b = idx[i + (e + 1) % 3];
                            var key = a < b ? (a, b) : (b, a);
                            if (!faces.TryGetValue(key, out var l)) faces[key] = l = new();
                            l.Add(n);
                        }
                    }
                    foreach (var ((a, b), n) in faces)
                        if (n.Count != 2 || Vector3.Dot(n[0], n[1]) < 0.999f) edges.Add((v[a], v[b]));
                    if (edges.Count > 0) return edges;
                }
            }
        }
        // The game may leave the triangles out: the corners alone are enough.
        if (Hull.Edges(HullCorners(elem)) is { Count: > 0 } hull) return hull;
        var min = MemoryMarshal.Read<Vector3>(elem.AsSpan(0x50));
        var max = MemoryMarshal.Read<Vector3>(elem.AsSpan(0x5C));
        var half = (max - min) / 2;
        if (!Fits(half.X) || !Fits(half.Y) || !Fits(half.Z)) return edges;
        foreach (var (a, b) in Wire.Box(half)) edges.Add((a + min + half, b + min + half));
        return edges;
    }

    // ---------- Volumes ----------

    private void DrawVolume(Tracked t, long now)
    {
        var ink = t.Kind == Kind.Wall ? DebugInk.Wall : DebugInk.Trigger;
        if (now >= t.NextLook)
        {
            t.NextLook = now + 3000 + (long)(t.Address >> 4) % 1000; // spread out: there can be hundreds
            t.Fixed = null;
            t.Root = Follow(t.Address, "RootComponent", 0xF0);
            if (!Placed(t.Root, out var x)) return;
            t.FixedCenter = x.T;
            if (ShapeOf(t.Root) == Shape.None)
            {
                var setup = _ue.IsA(_ue.ClassOf(t.Root), "BrushComponent") ? Follow(t.Root, "BrushBodySetup", 0x448) : 0;
                var wire = setup == 0 ? new() : Geometry(setup);
                if (wire.Count == 0) Once($"brush:{t.ClassName}", $"{t.ClassName}: no shape found (root {_ue.ObjName(_ue.ClassOf(t.Root))}, body setup {(setup == 0 ? "none" : "empty")})");
                t.Fixed = wire.Select(l => (x.Apply(l.Item1), x.Apply(l.Item2))).ToList();
            }
        }
        if (t.Root == 0) return;
        var near = Vector3.Distance(t.FixedCenter, _eye) < MaxDistance;
        if (t.Fixed is null) { if (near) DrawShape(t.Root, ink); }
        else
        {
            if (!near) near = t.Fixed.Any(l => Vector3.Distance(l.A, _eye) < MaxDistance);
            if (!near) return;
            foreach (var (a, b) in t.Fixed) Line(a, b, ink);
        }
        if (near && t.Kind == Kind.Trigger && _frame.Labels.Count < 40 && Project(t.FixedCenter) is { } at)
            _frame.Labels.Add(new DebugLabel(at, Label(t.ClassName), ink));
    }

    /// <summary>"LKillZoneVolume" -> "KillZone".</summary>
    private static string Label(string cls)
    {
        if (cls.EndsWith("_C")) cls = cls[..^2];
        if (cls.Length > 2 && cls[0] == 'L' && char.IsUpper(cls[1])) cls = cls[1..];
        return cls.Length > 6 && cls.EndsWith("Volume") ? cls[..^6] : cls;
    }

    // ---------- Camera ----------

    private ulong _player;
    private NavMesh? _nav;
    private const float NavRadius = 2500f, NavHeight = 600f; // cm around you
    private const int NavLines = 3500;

    private void DrawNavMesh(ulong player, long now)
    {
        if (!Placed(Follow(player, "RootComponent", 0xF0), out var you)) return;
        _nav ??= new NavMesh(_m, _ue, Off, Once);
        foreach (var (a, b, edge) in _nav.Near(_world, you.T, NavRadius, NavHeight, NavLines, now)) Line(a, b, edge ? DebugInk.NavEdge : DebugInk.NavMesh);
    }

    private DebugFrame _frame = new();
    private Vector3 _eye, _fwd, _right, _up;
    private float _scaleX, _scaleY, _cx, _cy;
    private float _left, _top, _w, _h; // the part of the window the game draws in

    private ulong _stampFrom;

    private bool ReadCamera(ulong player, int width, int height, int leadMs)
    {
        var pc = Follow(player, "Controller", 0x218);
        var pcm = Follow(pc, "PlayerCameraManager", 0x278);
        if (pcm == 0) { Once("nocam", "no camera manager"); return false; }
        // FCameraCacheEntry.POV +0x10: Location, Rotation, FOV +0x18, AspectRatio +0x2C, bConstrainAspectRatio +0x30.
        // The entry starts with the game time it was updated at.
        var entry = new byte[0x44];
        _stampFrom = pcm + (ulong)Off(pcm, "CameraCachePrivate", 0x1C20);
        if (!_m.Read(_stampFrom, entry)) return false;
        var b = entry[0x10..];
        var f = MemoryMarshal.Cast<byte, float>(b.AsSpan());
        var fov = f[6];
        if (!float.IsFinite(f[0] + f[1] + f[2] + f[3] + f[4] + f[5]) || !(fov is > 1 and < 175)) return false;
        _eye = new Vector3(f[0], f[1], f[2]);
        (_fwd, _right, _up) = Wire.Axes(new Vector3(f[3], f[4], f[5]));
        (_left, _top, _w, _h) = (0, 0, width, height);
        var aspect = f[11];
        if ((b[0x30] & 1) != 0 && aspect is > 0.3f and < 5f)
        {
            if (_w / _h > aspect) { _w = _h * aspect; _left = (width - _w) / 2; }
            else { _h = _w / aspect; _top = (height - _h) / 2; }
        }
        // The FOV is always the horizontal one, for a picture of the view's own aspect ratio. When the player's setting keeps
        // the vertical angle (AspectRatio_MaintainYFOV = 0, this game's), a wider or narrower window doesn't change it.
        // Taking it for the vertical angle drew everything too small, as if far behind the characters (JeanSansTerre, 1.0.186).
        var local = Follow(pc, "Player", 0x258);
        var axis = local == 0 ? 1 : _ue.R<byte>(local + (ulong)Off(local, "AspectRatioAxisConstraint", 0x94));
        var vertical = axis == 0 || (axis == 2 && _w <= _h);
        var wide = vertical && aspect is > 0.3f and < 5f ? _h * aspect : _w;
        _scaleX = _scaleY = wide / 2 / MathF.Tan(fov * MathF.PI / 360);
        (_cx, _cy) = (_left + _w / 2, _top + _h / 2);
        Once("cam", $"camera: {width}x{height}, fov {fov:0.#}, axis setting {axis}, aspect {aspect:0.###}{((b[0x30] & 1) != 0 ? " (fixed)" : "")}");
        UseRenderedView(local, b, width, height);
        LeadCamera(BitConverter.ToSingle(entry), new Vector3(f[3], f[4], f[5]), leadMs);
        return true;
    }

    // ---------- The view the picture was really drawn with ----------
    //
    // The zoom comes from the drawn picture rather than from the FOV setting. Where the camera is doesn't: the drawn view
    // is a frame older than the camera manager's, which made the shapes trail behind camera movement (JeanSansTerre, 1.0.187).
    // The renderer keeps the matrices of the last frame it drew (FSceneViewState::PrevFrameViewInfo.ViewMatrices), reached
    // from the local player. None of it is reflected, so the matrices are recognised by their form, once.

    private const float ViewNear = 1000f;                       // cm between the two views, at most
    private (int Pointer, int Nested, int At, int View)? _rendered; // Nested -1: the pointer itself is the view state
    private long _nextViewScan, _viewSeen, _cameraMoved;
    private int _viewScans;
    private byte[] _lastView = Array.Empty<byte>(), _lastCamera = Array.Empty<byte>();

    private readonly record struct RenderedView(Vector3 Eye, Vector3 Fwd, Vector3 Right, Vector3 Up, float X, float Y, float OffX, float OffY);

    /// <summary>A perspective projection as the engine writes it: scale, optional shift, depth.</summary>
    private static bool IsProjection(ReadOnlySpan<float> m) =>
        m[0] is > 0.1f and < 20 && m[5] is > 0.1f and < 20 && m[5] / m[0] is > 0.9f and < 4.5f
        && m[1] == 0 && m[2] == 0 && m[3] == 0 && m[4] == 0 && m[6] == 0 && m[7] == 0 && m[12] == 0 && m[13] == 0 && m[15] == 0
        && MathF.Abs(m[8]) < 0.5f && MathF.Abs(m[9]) < 0.5f && MathF.Abs(m[11] - 1) < 1e-4f;

    /// <summary>World to view: right, up and forward are the columns, the last row moves the eye to the origin.</summary>
    private static bool IsView(ReadOnlySpan<float> m, out Vector3 eye, out Vector3 fwd, out Vector3 right, out Vector3 up)
    {
        right = new(m[0], m[4], m[8]); up = new(m[1], m[5], m[9]); fwd = new(m[2], m[6], m[10]);
        eye = -(right * m[12] + up * m[13] + fwd * m[14]);
        return m[3] == 0 && m[7] == 0 && m[11] == 0 && MathF.Abs(m[15] - 1) < 1e-4f && float.IsFinite(eye.X + eye.Y + eye.Z)
            && MathF.Abs(right.LengthSquared() - 1) < 0.01f && MathF.Abs(up.LengthSquared() - 1) < 0.01f && MathF.Abs(fwd.LengthSquared() - 1) < 0.01f
            && MathF.Abs(Vector3.Dot(right, up)) < 0.01f && MathF.Abs(Vector3.Dot(right, fwd)) < 0.01f;
    }

    private bool Matches(Vector3 eye, Vector3 fwd) => Vector3.Distance(eye, _eye) < ViewNear && Vector3.Dot(fwd, _fwd) > 0.8f;

    private void FindRenderedView(ulong local)
    {
        var module = _ue.ModuleBase;
        bool IsNative(ulong p) => p >= 0x10000 && (p & 7) == 0 && _ue.P(p) is var table && table > module && table - module < 0x2000_0000;
        var page = new byte[0x8000];
        var seen = new HashSet<ulong>();
        (float Distance, (int, int, int, int) Where)? best = null;
        void Look(ulong state, int pointer, int nested)
        {
            if (!seen.Add(state) || !IsNative(state)) return;
            var size = 0;
            while (size < page.Length && _m.Read(state + (ulong)size, page.AsSpan(size, 0x400))) size += 0x400;
            var f = MemoryMarshal.Cast<byte, float>(page.AsSpan(0, size));
            for (var o = 0; o + 16 <= f.Length; o += 4)
            {
                if (!IsProjection(f.Slice(o, 16))) continue;
                for (var v = 16; v <= 16 * 8 && o + v + 16 <= f.Length; v += 16)
                {
                    if (!IsView(f.Slice(o + v, 16), out var eye, out var fwd, out _, out _) || !Matches(eye, fwd)) continue;
                    var d = Vector3.Distance(eye, _eye);
                    _log($"drawn view: player +0x{pointer:X}{(nested < 0 ? "" : $" > +0x{nested:X}")} > +0x{o * 4:X}, view matrix +0x{v * 4:X}, {d:0.#} cm from the camera manager's");
                    if (best is null || d < best.Value.Distance - 0.5f) best = (d, (pointer, nested, o * 4, v * 4));
                    break;
                }
            }
        }
        for (var p = 0x60; p < 0x258; p += 8)
        {
            var a = _ue.P(local + (ulong)p);
            if (a < 0x10000 || (a & 7) != 0) continue;
            Look(a, p, -1);
            for (var n = 0; n < 0x40; n += 8) if (_ue.P(a + (ulong)n) is var b and >= 0x10000) Look(b, p, n);
        }
        _rendered = best?.Where;
        if (best is null) Once("noview", "drawn view not found: using the camera manager's");
    }

    private bool ReadRenderedView(ulong local, long now, out RenderedView view)
    {
        view = default;
        var (pointer, nested, at, viewAt) = _rendered!.Value;
        var state = _ue.P(local + (ulong)pointer);
        if (nested >= 0 && state != 0) state = _ue.P(state + (ulong)nested);
        var raw = new byte[viewAt + 0x40];
        if (state == 0 || !_m.Read(state + (ulong)at, raw)) return false;
        var f = MemoryMarshal.Cast<byte, float>(raw.AsSpan());
        if (!IsProjection(f[..16]) || !IsView(f.Slice(viewAt / 4, 16), out var eye, out var fwd, out var right, out var up)) return false;
        if (!raw.AsSpan().SequenceEqual(_lastView)) { _lastView = raw; _viewSeen = now; _cameraMoved = 0; }
        // The copy next to it is the same without the anti-aliasing shake.
        var p = viewAt > 0x40 && IsProjection(f.Slice(16, 16)) ? f.Slice(16, 16) : f[..16];
        view = new RenderedView(eye, fwd, right, up, p[0], p[5], p[8], p[9]);
        // Not kept up to date while the game is paused: once the camera has moved without it, it's an old view.
        return Matches(eye, fwd) && (_cameraMoved == 0 || now - _cameraMoved < 100);
    }

    private void UseRenderedView(ulong local, byte[] camera, int width, int height)
    {
        if (local == 0) return;
        var now = Environment.TickCount64;
        if (!camera.AsSpan().SequenceEqual(_lastCamera)) { _lastCamera = camera; if (_cameraMoved == 0) _cameraMoved = now; }
        if (_rendered is null)
        {
            if (now < _nextViewScan || _viewScans >= 30) return;
            _nextViewScan = now + 1000;
            _viewScans++;
            FindRenderedView(local);
            if (_rendered is null) return;
            _cameraMoved = 0;
        }
        if (!ReadRenderedView(local, now, out var v))
        {
            if (now - _viewSeen > 5000 && _cameraMoved != 0 && _viewScans < 30) _rendered = null; // moved, or a long pause: look again
            return;
        }
        // Black bars if the view isn't as wide as the window.
        float w = width, h = height, aspect = v.Y / v.X;
        if (w / h > aspect * 1.01f) w = h * aspect; else if (w / h < aspect / 1.01f) h = w / aspect;
        (_left, _top, _w, _h) = ((width - w) / 2, (height - h) / 2, w, h);
        (_scaleX, _scaleY) = (v.X * w / 2, v.Y * h / 2);
        (_cx, _cy) = (_left + w / 2 * (1 + v.OffX), _top + h / 2 * (1 - v.OffY));
    }

    private const float Near = 5f;

    private Vector3 ToView(Vector3 p) { var d = p - _eye; return new Vector3(Vector3.Dot(d, _fwd), Vector3.Dot(d, _right), Vector3.Dot(d, _up)); }
    private Vector2 ToScreen(Vector3 v) => new(_cx + v.Y / v.X * _scaleX, _cy - v.Z / v.X * _scaleY);

    private Vector2? Project(Vector3 p)
    {
        var v = ToView(p);
        if (v.X < Near) return null;
        var s = ToScreen(v);
        return s.X > _left && s.Y > _top && s.X < _left + _w && s.Y < _top + _h ? s : null;
    }

    private bool _inWorld; // lines for the game to draw (GameLines), not for the overlay

    private void Line(Vector3 a, Vector3 b, DebugInk ink)
    {
        if (_inWorld) { _frame.World[(int)ink].Add((a, b)); return; }
        Vector3 u = ToView(a), v = ToView(b);
        if (u.X < Near && v.X < Near) return;
        if (u.X < Near) u = Vector3.Lerp(u, v, (Near - u.X) / (v.X - u.X));
        else if (v.X < Near) v = Vector3.Lerp(v, u, (Near - v.X) / (u.X - v.X));
        Vector2 p = ToScreen(u), q = ToScreen(v);
        if (Clip(ref p, ref q)) _frame.Lines[(int)ink].Add(new DebugLine(p, q));
    }

    /// <summary>Cuts a line to the game's picture (Liang-Barsky).</summary>
    private bool Clip(ref Vector2 p, ref Vector2 q)
    {
        float t0 = 0, t1 = 1;
        var d = q - p;
        bool Edge(float dir, float dist)
        {
            if (dir == 0) return dist >= 0;
            var t = dist / dir;
            if (dir < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
            return true;
        }
        if (!Edge(-d.X, p.X - _left) || !Edge(d.X, _left + _w - p.X) || !Edge(-d.Y, p.Y - _top) || !Edge(d.Y, _top + _h - p.Y)) return false;
        q = p + d * t1;
        p += d * t0;
        return true;
    }

    private void Draw(List<(Vector3 A, Vector3 B)> wire, Xform x, DebugInk ink)
    {
        foreach (var (a, b) in wire) Line(x.Apply(a), x.Apply(b), ink);
    }

    // ---------- One frame ----------

    /// <summary>Reads the game and returns what to draw in a window of this size, or null when there's nothing to read
    /// (loading, main menu).</summary>
    public DebugFrame? Capture(ulong player, DebugLayers layers, int width, int height, int leadMs = 0, bool inWorld = false)
    {
        _inWorld = inWorld;
        if (player == 0 || layers == DebugLayers.None || width < 100 || height < 100) return null;
        _player = player;
        var now = Environment.TickCount64;
        var level = _ue.Outer(player);
        var world = Follow(level, "OwningWorld", 0xB8);
        if (world == 0) return null;
        if (world != _world) Reset(world);
        if (_actorsOff < 0 || _c2wOff < 0)
        {
            if (now < _nextTry) return null;
            _nextTry = now + 500;
            if (_c2wOff < 0 && !FindTransform(Follow(player, "RootComponent", 0xF0))) { Once("noc2w", "component transform not found yet"); return null; }
            if (_actorsOff < 0 && !FindActors(Follow(world, "PersistentLevel", 0x30))) { Once("noactors", "level actors not found yet"); return null; }
        }

        ScanLevels(level, now);
        // The game may start its next frame while this one is read, which would mix the two: read it again then.
        for (var attempt = 0; ; attempt++)
        {
            if (!ReadCamera(player, width, height, leadMs)) return null; // after the scan: as fresh as it gets
            DrawAll(player, layers, now);
            if (attempt == 1 || _ue.R<float>(_stampFrom) == _stamp) return _frame;
        }
    }

    public ulong World => _world;

    /// <summary>The game hasn't gone on to another frame since the last capture.</summary>
    public bool SameFrame => _stampFrom != 0 && _ue.R<float>(_stampFrom) == _stamp;

    /// <summary>Waits for the game to finish updating its next frame, 30 ms at most (it may be paused).</summary>
    public void WaitForFrame()
    {
        var end = Environment.TickCount64 + 30;
        while (SameFrame && Environment.TickCount64 < end) Thread.Sleep(1);
    }

    private void DrawAll(ulong player, DebugLayers layers, long now)
    {
        _frame = new DebugFrame();
        _hands.Clear();
        if (layers.HasFlag(DebugLayers.NavMesh)) DrawNavMesh(player, now);
        if (layers.HasFlag(DebugLayers.Map)) DrawMap(player, now);
        foreach (var s in _levels.Values)
            foreach (var t in s.Actors)
            {
                var wanted = t.Kind switch
                {
                    Kind.Hitbox or Kind.Weapon => layers.HasFlag(DebugLayers.Hitboxes),
                    Kind.Character => (layers & (DebugLayers.Hitboxes | DebugLayers.Hurtboxes | DebugLayers.Collision | DebugLayers.Sight)) != 0,
                    Kind.Trigger => layers.HasFlag(DebugLayers.Triggers),
                    Kind.Wall => layers.HasFlag(DebugLayers.Walls),
                    _ => false,
                };
                if (!wanted || _ue.ClassOf(t.Address) != t.Class) continue; // gone since the list was read
                switch (t.Kind)
                {
                    case Kind.Hitbox: DrawHitbox(t, layers.HasFlag(DebugLayers.ActiveOnly)); break;
                    case Kind.Weapon: DrawWeapon(t, player, layers.HasFlag(DebugLayers.ActiveOnly)); break;
                    case Kind.Character: DrawCharacter(t, player, layers, now); break;
                    default: DrawVolume(t, now); break;
                }
            }
    }
}

/// <summary>Wireframes around the origin.</summary>
internal static class Wire
{
    /// <summary>The axes of an FRotator (pitch, yaw, roll in degrees), as FRotationMatrix builds them.</summary>
    public static (Vector3 X, Vector3 Y, Vector3 Z) Axes(Vector3 rotator)
    {
        var (sp, cp) = MathF.SinCos(rotator.X * MathF.PI / 180);
        var (sy, cy) = MathF.SinCos(rotator.Y * MathF.PI / 180);
        var (sr, cr) = MathF.SinCos(rotator.Z * MathF.PI / 180);
        return (new Vector3(cp * cy, cp * sy, sp),
                new Vector3(sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, -sr * cp),
                new Vector3(-(cr * sp * cy + sr * sy), cy * sr - cr * sp * sy, cr * cp));
    }

    public static List<(Vector3 A, Vector3 B)> Box(Vector3 e)
    {
        var l = new List<(Vector3, Vector3)>(12);
        for (var i = 0; i < 8; i++)
            for (var bit = 1; bit < 8; bit <<= 1)
                if ((i & bit) == 0) l.Add((Corner(i), Corner(i | bit)));
        return l;
        Vector3 Corner(int c) => new((c & 1) != 0 ? e.X : -e.X, (c & 2) != 0 ? e.Y : -e.Y, (c & 4) != 0 ? e.Z : -e.Z);
    }

    private static void Arc(List<(Vector3, Vector3)> l, Vector3 center, Vector3 x, Vector3 y, float r, float from, float to, int steps)
    {
        Vector3 At(int i) { var (s, c) = MathF.SinCos(from + (to - from) * i / steps); return center + (x * c + y * s) * r; }
        for (var i = 0; i < steps; i++) l.Add((At(i), At(i + 1)));
    }

    public static List<(Vector3 A, Vector3 B)> Sphere(float r, int steps)
    {
        var l = new List<(Vector3, Vector3)>(steps * 3);
        Arc(l, default, Vector3.UnitX, Vector3.UnitY, r, 0, 2 * MathF.PI, steps);
        Arc(l, default, Vector3.UnitX, Vector3.UnitZ, r, 0, 2 * MathF.PI, steps);
        Arc(l, default, Vector3.UnitY, Vector3.UnitZ, r, 0, 2 * MathF.PI, steps);
        return l;
    }

    /// <summary>Along Z; <paramref name="half"/> is half the length of the straight part.</summary>
    public static List<(Vector3 A, Vector3 B)> Capsule(float r, float half, int steps)
    {
        var l = new List<(Vector3, Vector3)>(steps * 4 + 4);
        var up = Vector3.UnitZ * half;
        Arc(l, up, Vector3.UnitX, Vector3.UnitY, r, 0, 2 * MathF.PI, steps);
        Arc(l, -up, Vector3.UnitX, Vector3.UnitY, r, 0, 2 * MathF.PI, steps);
        foreach (var side in new[] { Vector3.UnitX, Vector3.UnitY })
        {
            Arc(l, up, side, Vector3.UnitZ, r, 0, MathF.PI, steps / 2);
            Arc(l, -up, side, -Vector3.UnitZ, r, 0, MathF.PI, steps / 2);
            l.Add((up + side * r, -up + side * r));
            l.Add((up - side * r, -up - side * r));
        }
        return l;
    }

    /// <summary>A flat slice of a circle in front (+X), <paramref name="angle"/> in radians; a full circle has no sides.</summary>
    public static List<(Vector3 A, Vector3 B)> Sector(float r, float angle)
    {
        var l = new List<(Vector3, Vector3)>();
        Arc(l, default, Vector3.UnitX, Vector3.UnitY, r, -angle / 2, angle / 2, Math.Max(6, (int)(angle / (2 * MathF.PI) * 64)));
        if (angle > 6.28f) return l;
        var (s, c) = MathF.SinCos(angle / 2);
        l.Add((default, new Vector3(c, s, 0) * r));
        l.Add((default, new Vector3(c, -s, 0) * r));
        return l;
    }
}
