using System.Numerics;
using System.Runtime.InteropServices;

namespace ToolsOfP.Game;

/// <summary>
/// Map collision: the shapes that stop characters and shots, near the player.
///
/// The map is made of static mesh components. Each says which kinds of objects it blocks (FBodyInstance: object type and a
/// response per channel), so a mesh can stop characters but let shots through, or the other way around. Its shape is either
/// simple (boxes and convex hulls in UBodySetup::AggGeom) or the mesh's own triangles, cooked for PhysX. The latter aren't
/// reflected: they are recognised by triangles that only use existing vertices, all inside the mesh's bounds.
///
/// Going through a level's thousands of actors takes a while, and the map hardly moves. So this works on its own thread, with
/// a second reader, and the views draw what it found last.
/// </summary>
public sealed partial class DebugScene
{
    private const float MapRadius = 1500f, GridRadius = 800f, GridHeight = 500f, GridStep = 100f; // cm
    private const int MapLineLimit = 6000, MapPause = 200;

    private sealed record MapLines(ulong World, List<(Vector3 A, Vector3 B)>[] Lines);

    /// <summary>Drawn in this order: stops both, characters only, shots only.</summary>
    private static readonly DebugInk[] MapInks = { DebugInk.Map, DebugInk.MapCharacters, DebugInk.MapShots };

    private DebugScene? _mapReader;
    private Task? _mapWork;
    private volatile MapLines? _mapLines;
    private long _mapNext;

    private void DrawMap(ulong player, long now)
    {
        if (_mapWork is not { IsCompleted: false } && now >= _mapNext)
        {
            _mapNext = long.MaxValue;
            _mapReader ??= new DebugScene(_m, _ue, _log);
            (_mapReader._actorsOff, _mapReader._c2wOff) = (_actorsOff, _c2wOff);
            var (reader, world, levels) = (_mapReader, _world, _levels.Values.Select(l => l.Known).ToList()); // a new list each time a level changes
            _mapWork = Task.Run(() =>
            {
                try { if (reader.ReadMap(world, player, levels) is { } lines) _mapLines = lines; }
                catch (Exception ex) { reader.Once("map:error", $"map collision: {ex}"); }
                finally { Volatile.Write(ref _mapNext, Environment.TickCount64 + MapPause); }
            });
        }
        if (_mapLines is not { } found || found.World != _world) return;
        for (var i = 0; i < MapInks.Length; i++)
            foreach (var (a, b) in found.Lines[i]) Line(a, b, MapInks[i]);
    }

    // ---------- From here on: the second reader, on its own thread ----------

    private sealed class MapMesh
    {
        public ulong Component, Mesh;
        public Matrix4x4[]? Instances;
        public Vector3 Center;                      // bounds, in the mesh's space
        public float Radius;
        public (Vector3 Center, float Radius)[] Spheres = Array.Empty<(Vector3, float)>(); // in the world, one per instance
        public Matrix4x4[] Places = Array.Empty<Matrix4x4>();
    }

    private sealed class MapShape
    {
        public List<(Vector3 A, Vector3 B)> Edges = new();
        public List<(Vector3 A, Vector3 B, Vector3 C)> Faces = new();
    }

    private Dictionary<ulong, (ulong Class, List<MapMesh> Meshes)> _mapActors = new();
    private readonly Dictionary<(ulong, bool), MapShape> _mapShapes = new();
    private readonly Dictionary<ulong, int> _meshClasses = new();
    private (byte Type, byte[] Blocks)? _shot;
    private bool _shotSearched;

    private MapLines? ReadMap(ulong world, ulong player, List<Dictionary<ulong, Tracked?>> levels)
    {
        if (world != _world)
        {
            Reset(world);
            _mapActors.Clear();
            _mapShapes.Clear();
            _meshClasses.Clear();
            _shotSearched = false;
        }
        var capsule = Follow(player, "RootComponent", 0xF0);
        if (!Placed(capsule, out var you)) return null;
        if (!_shotSearched) { _shot = FindShots(); _shotSearched = true; }
        var body = Body(capsule);
        if (body is null) return null;

        var actors = new Dictionary<ulong, (ulong, List<MapMesh>)>();
        foreach (var level in levels)
            foreach (var (actor, tracked) in level)
            {
                if (tracked is not null || actors.ContainsKey(actor)) continue; // characters, weapons, hitboxes, volumes: other views
                var cls = _ue.ClassOf(actor);
                actors[actor] = _mapActors.TryGetValue(actor, out var known) && known.Class == cls ? known : (cls, FindMeshes(actor));
            }
        _mapActors = actors;

        var near = new List<(float Distance, int Kind, MapShape Shape, Matrix4x4 Place)>();
        foreach (var (_, (_, meshes)) in actors)
            foreach (var mesh in meshes)
            {
                if (!mesh.Spheres.Any(s => Vector3.Distance(s.Center, you.T) - s.Radius < MapRadius * 2)) continue;
                if (!Place(mesh)) continue; // it may have moved: doors, lifts
                var kind = -1;
                for (var i = 0; i < mesh.Spheres.Length; i++)
                {
                    var distance = Vector3.Distance(mesh.Spheres[i].Center, you.T) - mesh.Spheres[i].Radius;
                    if (distance > MapRadius) continue;
                    if (kind < 0 && (kind = Stops(mesh.Component, body.Value)) < 0) break;
                    near.Add((distance, kind, ShapeOf(mesh), mesh.Places[i]));
                }
            }
        near.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        var result = MapInks.Select(_ => new List<(Vector3, Vector3)>()).ToArray();
        var left = MapLineLimit;
        foreach (var (_, kind, shape, place) in near)
        {
            foreach (var (a, b) in shape.Edges)
            {
                Vector3 p = Vector3.Transform(a, place), q = Vector3.Transform(b, place);
                if (left > 0 && Clip(ref p, ref q, you.T, MapRadius)) { result[kind].Add((p, q)); left--; }
            }
            foreach (var (a, b, c) in shape.Faces)
                if (left > 0) left -= Grid(result[kind], Vector3.Transform(a, place), Vector3.Transform(b, place), Vector3.Transform(c, place), you.T);
            if (left <= 0) break;
        }
        Once("map:read", $"map collision: {actors.Count} actors, {actors.Values.Sum(a => a.Item2.Count)} meshes, {near.Count} shapes near you, " +
                         $"lines: {string.Join(", ", MapInks.Zip(result, (ink, l) => $"{ink} {l.Count}"))}{(left <= 0 ? " (limit reached)" : "")}");
        return new MapLines(world, result);
    }

    // ---------- What blocks what ----------

    private const byte Block = 2;                   // ECollisionResponse

    /// <summary>FBodyInstance: ObjectType +0x1E, CollisionEnabled +0x20 (1 query, 3 query and physics), responses +0x78.</summary>
    private (byte Type, byte[] Blocks)? Body(ulong comp)
    {
        var b = new byte[0x98];
        if (comp == 0 || !_m.Read(comp + (ulong)Off(comp, "BodyInstance", 0x2B8), b) || b[0x20] is not (1 or 3) || b[0x1E] >= 32) return null;
        return (b[0x1E], b[0x78..0x98]);
    }

    /// <summary>0 characters and shots, 1 characters only, 2 shots only, -1 nothing.</summary>
    private int Stops(ulong comp, (byte Type, byte[] Blocks) character)
    {
        if (Body(comp) is not { } b) return -1;
        // An actor can have its collision switched off as a whole.
        var actor = _ue.Outer(comp);
        if (_ue.IsA(_ue.ClassOf(actor), "Actor") && BoolMask(actor, "bActorEnableCollision") is var (at, mask) && mask != 0 && (_ue.R<byte>(actor + (ulong)at) & mask) == 0) return -1;
        bool Blocks((byte Type, byte[] Blocks) other) => b.Blocks[other.Type] == Block && other.Blocks[b.Type] == Block;
        var characters = Blocks(character);
        var shots = _shot is { } s ? Blocks(s) : characters; // unknown: don't claim that shots pass
        if (Diag.Enabled)
            Once($"map:{_ue.FNameAt(comp + (ulong)Off(comp, "BodyInstance", 0x2B8) + 0x6C)}:{b.Type}:{characters}:{shots}",
                $"map collision: profile {_ue.FNameAt(comp + (ulong)Off(comp, "BodyInstance", 0x2B8) + 0x6C)}, type {b.Type}, stops characters {characters}, shots {shots} ({_ue.ObjName(actor)}), responses {Convert.ToHexString(b.Blocks)}");
        return characters ? shots ? 0 : 1 : shots ? 2 : -1;
    }

    private readonly Dictionary<ulong, (int At, byte Mask)> _bools = new();

    private (int At, byte Mask) BoolMask(ulong obj, string property)
    {
        var cls = _ue.ClassOf(obj);
        if (_bools.TryGetValue(cls, out var known)) return known;
        for (var c = cls; c != 0; c = _ue.P(c + 0x40))
            for (var p = _ue.P(c + 0x50); p != 0; p = _ue.P(p + 0x20))
                if (_ue.FNameAt(p + 0x28) == property) return _bools[cls] = (_ue.R<int>(p + 0x4C) + _ue.R<byte>(p + 0x79), _ue.R<byte>(p + 0x7B));
        return _bools[cls] = default;
    }

    /// <summary>Shots have a collision profile by name; the project's list of profiles says what it means.</summary>
    private (byte, byte[])? FindShots()
    {
        // FCollisionResponseTemplate: name, CollisionEnabled +8, ObjectType +9, bCanModify +0xA, responses +0xB, 0x48 bytes.
        var profiles = new Dictionary<string, (byte, byte[])>();
        var settings = _ue.FindInstancesIncludingDefaults("CollisionProfile").FirstOrDefault();
        if (settings != 0)
        {
            var list = settings + (ulong)Off(settings, "Profiles", 0x38);
            var data = _ue.P(list);
            for (int i = 0, n = Math.Clamp(_ue.R<int>(list + 8), 0, 500); i < n; i++)
            {
                var b = new byte[0x48];
                if (_m.Read(data + (ulong)i * 0x48, b) && b[9] < 32) profiles[_ue.FNameAt(data + (ulong)i * 0x48)] = (b[9], b[0xB..0x2B]);
            }
        }
        var used = _ue.FindInstancesIncludingDefaults("LProjectile").Select(p => _ue.FNameAt(p + (ulong)Off(p, "CollisionProfile", 0x238)))
            .Where(profiles.ContainsKey).GroupBy(n => n).OrderByDescending(g => g.Count()).ToList();
        var name = used.FirstOrDefault()?.Key ?? profiles.Keys.FirstOrDefault(n => n.Contains("Projectile", StringComparison.OrdinalIgnoreCase));
        _log($"map collision: shots use profile {name ?? "(unknown)"} [{string.Join(", ", used.Select(g => $"{g.Key} {g.Count()}"))}]; all profiles: {string.Join(", ", profiles.Select(p => $"{p.Key} ({p.Value.Item1})"))}");
        return name is null ? null : profiles[name];
    }

    // ---------- Meshes ----------

    /// <summary>1 static mesh, 2 many copies of one, 0 neither.</summary>
    private int MeshClass(ulong comp)
    {
        var cls = _ue.ClassOf(comp);
        if (cls == 0) return 0;
        if (_meshClasses.TryGetValue(cls, out var k)) return k;
        if (_ue.IsA(cls, "LandscapeHeightfieldCollisionComponent")) Once("map:landscape", "map collision: this level has a landscape, which isn't shown");
        return _meshClasses[cls] = _ue.IsA(cls, "InstancedStaticMeshComponent") ? 2 : _ue.IsA(cls, "StaticMeshComponent") ? 1 : 0;
    }

    private List<MapMesh> FindMeshes(ulong actor)
    {
        var found = new List<MapMesh>();
        var seen = new HashSet<ulong>();
        var open = new Stack<ulong>();
        open.Push(Follow(actor, "RootComponent", 0xF0));
        while (open.TryPop(out var comp) && seen.Count < 2000)
        {
            if (comp == 0 || !seen.Add(comp)) continue;
            var children = comp + (ulong)Off(comp, "AttachChildren", 0xD0);
            var data = _ue.P(children);
            for (int i = 0, n = Math.Clamp(_ue.R<int>(children + 8), 0, 1000); i < n; i++)
                if (_ue.P(data + (ulong)i * 8) is var child && _ue.Outer(child) == actor) open.Push(child); // others come with their own actor
            var kind = MeshClass(comp);
            if (kind == 0) continue;
            var mesh = new MapMesh { Component = comp };
            if (kind == 2)
            {
                var list = comp + (ulong)Off(comp, "PerInstanceSMData", 0x4E0);
                var raw = new byte[Math.Clamp(_ue.R<int>(list + 8), 0, 20_000) * 0x40];
                if (raw.Length == 0 || !_m.Read(_ue.P(list), raw)) continue;
                mesh.Instances = MemoryMarshal.Cast<byte, Matrix4x4>(raw).ToArray();
            }
            if (Place(mesh)) found.Add(mesh);
        }
        return found;
    }

    /// <summary>Reads where a mesh is and how big.</summary>
    private bool Place(MapMesh mesh)
    {
        if (MeshClass(mesh.Component) == 0 || !Placed(mesh.Component, out var x)) return false;
        var asset = Follow(mesh.Component, "StaticMesh", 0x478);
        if (asset == 0) return false;
        if (asset != mesh.Mesh)
        {
            Span<byte> b = stackalloc byte[0x1C]; // FBoxSphereBounds
            if (!_m.Read(asset + (ulong)Off(asset, "ExtendedBounds", 0x110), b)) return false;
            var center = MemoryMarshal.Read<Vector3>(b);
            var radius = MemoryMarshal.Read<float>(b[0x18..]);
            if (!Fits(radius) || !float.IsFinite(center.X + center.Y + center.Z)) return false;
            (mesh.Mesh, mesh.Center, mesh.Radius) = (asset, center, radius);
        }
        var world = Matrix4x4.CreateScale(x.S) * Matrix4x4.CreateFromQuaternion(x.R) * Matrix4x4.CreateTranslation(x.T);
        if (mesh.Places.Length > 0 && mesh.Instances is { Length: > 0 } && mesh.Places[0] == mesh.Instances[0] * world) return true;
        mesh.Places = mesh.Instances is null ? new[] { world } : mesh.Instances.Select(i => i * world).ToArray();
        mesh.Spheres = mesh.Places.Select(p =>
        {
            var scale = MathF.Sqrt(Math.Max(new Vector3(p.M11, p.M12, p.M13).LengthSquared(), Math.Max(new Vector3(p.M21, p.M22, p.M23).LengthSquared(), new Vector3(p.M31, p.M32, p.M33).LengthSquared())));
            return (Vector3.Transform(mesh.Center, p), mesh.Radius * scale);
        }).ToArray();
        return true;
    }

    /// <summary>What characters bump into. CollisionTraceFlag 3 (use complex as simple) means the mesh's own triangles.</summary>
    private MapShape ShapeOf(MapMesh mesh)
    {
        var setup = Follow(mesh.Mesh, "BodySetup", 0xA8);
        if (setup == 0) return new MapShape();
        var complex = _ue.R<byte>(setup + (ulong)Off(setup, "CollisionTraceFlag", 0x31)) == 3;
        if (_mapShapes.TryGetValue((setup, complex), out var shape)) return shape;
        shape = complex ? Triangles(setup, mesh) : new MapShape { Edges = Geometry(setup), Faces = SimpleFaces(setup) };
        return _mapShapes[(setup, complex)] = shape;
    }

    /// <summary>The flat sides of a body setup's boxes and convex hulls, for the grid.</summary>
    private List<(Vector3, Vector3, Vector3)> SimpleFaces(ulong setup)
    {
        var faces = new List<(Vector3, Vector3, Vector3)>();
        var geom = setup + (ulong)Off(setup, "AggGeom", 0x48);
        void Add(Vector3[] corners, Func<Vector3, Vector3> to)
        {
            foreach (var side in Hull.Faces(corners))
                for (var i = 2; i < side.Count; i++) faces.Add((to(corners[side[0]]), to(corners[side[i - 1]]), to(corners[side[i]])));
        }
        var b = new byte[0xB0];
        var data = _ue.P(geom + 0x10);
        for (int i = 0, n = Math.Clamp(_ue.R<int>(geom + 0x18), 0, 200); i < n; i++)
        {
            if (!_m.Read(data + (ulong)i * 0x58, b.AsSpan(0, 0x58))) continue;
            var size = MemoryMarshal.Read<Vector3>(b.AsSpan(0x48)) / 2;
            if (!Fits(size.X) || !Fits(size.Y) || !Fits(size.Z)) continue;
            var center = MemoryMarshal.Read<Vector3>(b.AsSpan(0x30));
            var (x, y, z) = Wire.Axes(MemoryMarshal.Read<Vector3>(b.AsSpan(0x3C)));
            Add(Enumerable.Range(0, 8).Select(c => new Vector3((c & 1) != 0 ? size.X : -size.X, (c & 2) != 0 ? size.Y : -size.Y, (c & 4) != 0 ? size.Z : -size.Z)).ToArray(),
                p => center + x * p.X + y * p.Y + z * p.Z);
        }
        data = _ue.P(geom + 0x30);
        for (int i = 0, n = Math.Clamp(_ue.R<int>(geom + 0x38), 0, 200); i < n; i++)
        {
            if (!_m.Read(data + (ulong)i * 0xB0, b)) continue;
            var x = Xform.Read(b.AsSpan(0x70));
            if (!x.IsSane) x = new Xform(Quaternion.Identity, Vector3.Zero, Vector3.One);
            Add(HullCorners(b), x.Apply);
        }
        return faces;
    }

    private Vector3[] HullCorners(byte[] elem)
    {
        var n = BitConverter.ToInt32(elem, 0x38);
        if (n is < 4 or > Hull.MaxCorners) return Array.Empty<Vector3>();
        var raw = new byte[n * 12];
        return _m.Read(BitConverter.ToUInt64(elem, 0x30), raw) ? MemoryMarshal.Cast<byte, Vector3>(raw).ToArray() : Array.Empty<Vector3>();
    }

    // ---------- PhysX triangles ----------

    private MapShape Triangles(ulong setup, MapMesh mesh)
    {
        // UBodySetup::TriMeshes, a TArray<PxTriangleMesh*> in one of the class's gaps between reflected fields.
        for (var o = 0xC0; o < 0x2A0; o = o == 0x120 ? 0x280 : o + 8)
        {
            var list = _ue.P(setup + (ulong)o);
            int num = _ue.R<int>(setup + (ulong)o + 8), max = _ue.R<int>(setup + (ulong)o + 12);
            if (list == 0 || num is < 1 or > 16 || max < num || max > 64) continue;
            var shape = new MapShape();
            for (var i = 0; i < num; i++)
                if (ReadTriangles(_ue.P(list + (ulong)i * 8), mesh) is var (v, t, at)) { AddTriangles(shape, v, t); Once("map:px", $"map collision: triangles at body setup +0x{o:X}, mesh +0x{at:X}"); }
            if (shape.Faces.Count > 0) return shape;
        }
        Once("map:nopx", $"map collision: no triangles found for {_ue.ObjName(mesh.Mesh)}");
        return new MapShape();
    }

    /// <summary>PxTriangleMesh: number of vertices and triangles, then the pointers to them.</summary>
    private (Vector3[] Vertices, int[] Triangles, int At)? ReadTriangles(ulong px, MapMesh mesh)
    {
        var head = new byte[0x80];
        if (px == 0 || !_m.Read(px, head)) return null;
        for (var o = 0x10; o + 0x18 <= head.Length; o += 8)
        {
            int nv = BitConverter.ToInt32(head, o), nt = BitConverter.ToInt32(head, o + 4);
            ulong va = BitConverter.ToUInt64(head, o + 8), ta = BitConverter.ToUInt64(head, o + 0x10);
            if (nv is < 3 or > 300_000 || nt is < 1 or > 600_000 || va < 0x10000 || ta < 0x10000) continue;
            var vb = new byte[nv * 12];
            if (!_m.Read(va, vb)) continue;
            var v = MemoryMarshal.Cast<byte, Vector3>(vb).ToArray();
            if (!v.All(p => Vector3.Distance(p, mesh.Center) <= mesh.Radius * 1.1f + 5)) continue; // false for NaN too
            var ib = new byte[nt * 12];
            if (_m.Read(ta, ib) && MemoryMarshal.Cast<byte, int>(ib).ToArray() is var wide && wide.All(i => i >= 0 && i < nv)) return (v, wide, o);
            if (nv > 0x10000 || !_m.Read(ta, ib.AsSpan(0, nt * 6))) continue;
            var narrow = MemoryMarshal.Cast<byte, ushort>(ib.AsSpan(0, nt * 6)).ToArray().Select(i => (int)i).ToArray();
            if (narrow.All(i => i < nv)) return (v, narrow, o);
        }
        return null;
    }

    /// <summary>Adds the triangles, and the edges where the surface ends or bends.</summary>
    private static void AddTriangles(MapShape shape, Vector3[] v, int[] t)
    {
        var same = new Dictionary<(int, int, int), int>();
        var id = new int[v.Length];
        for (var i = 0; i < v.Length; i++)
        {
            var key = ((int)MathF.Round(v[i].X * 5), (int)MathF.Round(v[i].Y * 5), (int)MathF.Round(v[i].Z * 5));
            if (!same.TryGetValue(key, out id[i])) same[key] = id[i] = i;
        }
        var edges = new Dictionary<(int, int), (Vector3 Normal, int Count, bool Bent)>();
        for (var i = 0; i + 2 < t.Length; i += 3)
        {
            Vector3 a = v[t[i]], b = v[t[i + 1]], c = v[t[i + 2]];
            var n = Vector3.Cross(b - a, c - a);
            if (n.LengthSquared() < 1e-6f) continue;
            n = Vector3.Normalize(n);
            shape.Faces.Add((a, b, c));
            for (var e = 0; e < 3; e++)
            {
                int p = id[t[i + e]], q = id[t[i + (e + 1) % 3]];
                var key = p < q ? (p, q) : (q, p);
                edges[key] = edges.TryGetValue(key, out var k) ? (n, k.Count + 1, k.Bent || Vector3.Dot(k.Normal, n) < 0.97f) : (n, 1, false);
            }
        }
        foreach (var ((p, q), e) in edges)
            if (e.Count == 1 || e.Bent) shape.Edges.Add((v[p], v[q]));
    }

    // ---------- Lines ----------

    /// <summary>Keeps the part of a line within a distance of a point.</summary>
    private static bool Clip(ref Vector3 a, ref Vector3 b, Vector3 center, float radius)
    {
        Vector3 d = b - a, m = a - center;
        float A = d.LengthSquared(), B = Vector3.Dot(m, d), C = m.LengthSquared() - radius * radius, D = B * B - A * C;
        if (!(A > 1e-4f) || !(D > 0)) return false;
        D = MathF.Sqrt(D);
        float from = Math.Max(0, (-B - D) / A), to = Math.Min(1, (-B + D) / A);
        if (from >= to) return false;
        (a, b) = (a + d * from, a + d * to);
        return true;
    }

    /// <summary>A 1 m grid lying on the surface, near you: a big floor has no edges close by. Returns the number of lines.</summary>
    private static int Grid(List<(Vector3, Vector3)> lines, Vector3 a, Vector3 b, Vector3 c, Vector3 you)
    {
        Vector3 min = Vector3.Min(a, Vector3.Min(b, c)), max = Vector3.Max(a, Vector3.Max(b, c));
        if (min.X > you.X + GridRadius || max.X < you.X - GridRadius || min.Y > you.Y + GridRadius || max.Y < you.Y - GridRadius
            || min.Z > you.Z + GridHeight || max.Z < you.Z - GridHeight) return 0;
        var n = Vector3.Cross(b - a, c - a);
        if (MathF.Abs(n.Z) < 0.3f * n.Length()) return 0; // walls have edges enough
        var added = 0;
        Span<Vector3> cut = stackalloc Vector3[3];
        for (var axis = 0; axis < 2; axis++)
        {
            float At(Vector3 p) => axis == 0 ? p.X : p.Y;
            var last = MathF.Min(At(max), At(you) + GridRadius);
            for (var k = MathF.Ceiling(MathF.Max(At(min), At(you) - GridRadius) / GridStep) * GridStep; k <= last; k += GridStep)
            {
                var hits = 0;
                for (var e = 0; e < 3; e++)
                {
                    var (p, q) = e == 0 ? (a, b) : e == 1 ? (b, c) : (c, a);
                    if (At(p) < k == At(q) < k) continue;
                    cut[hits++] = Vector3.Lerp(p, q, (k - At(p)) / (At(q) - At(p)));
                }
                if (hits != 2) continue;
                Vector3 from = cut[0], to = cut[1];
                if (!Clip(ref from, ref to, you, GridRadius)) continue;
                lines.Add((from + Vector3.UnitZ * 2, to + Vector3.UnitZ * 2)); // just above, or the floor would hide it
                added++;
            }
        }
        return added;
    }
}

/// <summary>The sides of a convex hull, from its corners alone.</summary>
internal static class Hull
{
    public const int MaxCorners = 128;

    /// <summary>Each side as a ring of corner numbers.</summary>
    public static List<List<int>> Faces(Vector3[] v)
    {
        var faces = new List<List<int>>();
        if (v.Length is < 4 or > MaxCorners) return faces;
        var size = v.Max(p => Vector3.Distance(p, v[0]));
        var off = Math.Max(0.05f, size * 0.0005f);
        var planes = new List<(Vector3 N, float D)>();
        for (var i = 0; i < v.Length; i++)
            for (var j = i + 1; j < v.Length; j++)
                for (var k = j + 1; k < v.Length; k++)
                {
                    var n = Vector3.Cross(v[j] - v[i], v[k] - v[i]);
                    if (n.LengthSquared() < 1e-3f) continue;
                    n = Vector3.Normalize(n);
                    var d = Vector3.Dot(n, v[i]);
                    bool above = false, below = false;
                    foreach (var p in v)
                    {
                        var s = Vector3.Dot(n, p) - d;
                        above |= s > off;
                        below |= s < -off;
                        if (above && below) break;
                    }
                    if (above == below) continue; // inside, or everything is flat
                    if (above) (n, d) = (-n, -d);
                    if (planes.Any(q => Vector3.Dot(q.N, n) > 0.9995f && MathF.Abs(q.D - d) < off * 2)) continue;
                    planes.Add((n, d));
                    var on = Enumerable.Range(0, v.Length).Where(c => MathF.Abs(Vector3.Dot(n, v[c]) - d) <= off).ToList();
                    var middle = on.Aggregate(Vector3.Zero, (sum, c) => sum + v[c]) / on.Count;
                    var x = Vector3.Normalize(v[i] - v[j]);
                    var y = Vector3.Cross(n, x);
                    faces.Add(on.OrderBy(c => MathF.Atan2(Vector3.Dot(v[c] - middle, y), Vector3.Dot(v[c] - middle, x))).ToList());
                }
        return faces;
    }

    public static List<(Vector3, Vector3)> Edges(Vector3[] v)
    {
        var edges = new HashSet<(int, int)>();
        foreach (var f in Faces(v))
            for (var i = 0; i < f.Count; i++)
            {
                int a = f[i], b = f[(i + 1) % f.Count];
                edges.Add(a < b ? (a, b) : (b, a));
            }
        return edges.Select(e => (v[e.Item1], v[e.Item2])).ToList();
    }
}
