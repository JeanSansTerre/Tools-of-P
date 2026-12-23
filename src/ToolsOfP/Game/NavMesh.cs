using System.Numerics;
using System.Runtime.InteropServices;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// Reads the floor areas enemies can walk on, for the debug views. The game uses Unreal's own navmesh (ARecastNavMesh):
/// a grid of tiles, each a list of flat polygons (Detour's dtNavMesh).
///
/// The actor is reflected, what it points to isn't: ARecastNavMesh -> FPImplRecastNavMesh -> dtNavMesh -> dtMeshTile[].
/// The tile list is recognised by the tag every tile's data starts with ("DNAV"). A tile's pointers go header, polygons,
/// vertices, links; its data block holds header, vertices, polygons, links in that order, so the pointers also give the
/// counts.
/// </summary>
public sealed class NavMesh
{
    private const uint Magic = 0x444E4156; // DNAV
    private const int PolySize = 0x20, MaxVerts = 6;    // dtPoly: firstLink, verts[6] +4, neis[6] +0x10, flags +0x1C, vertCount +0x1E, areaAndtype +0x1F
    private const int TilesPerCall = 150, MaxTileData = 1 << 20;
    private const float Lift = 8f;                      // cm above the floor, or the floor would hide half of it

    private sealed class Tile
    {
        public ulong Header;
        public uint Salt;
        public Vector3 Min, Max;
        public List<(Vector3 A, Vector3 B, bool Edge)> Lines = new();
    }

    private readonly ProcessMemory _m;
    private readonly Unreal _ue;
    private readonly Func<ulong, string, int, int> _offset;
    private readonly Action<string, string> _once;

    private ulong _world, _actor, _mesh, _tiles;
    private int _first, _stride, _count;                // header pointer of tile 0, tile size, number of tiles
    private long _nextLook, _nextRefresh;
    private Tile?[] _known = Array.Empty<Tile?>();
    private int _misses;
    private int _pointerAt, _meshAt, _tilesAt;

    /// <param name="offset">Offset of a reflected property: object, name, the header dump's value.</param>
    /// <param name="once">Logs a line once per key.</param>
    public NavMesh(ProcessMemory m, Unreal ue, Func<ulong, string, int, int> offset, Action<string, string> once) =>
        (_m, _ue, _offset, _once) = (m, ue, offset, once);

    /// <summary>The lines within <paramref name="radius"/> of a point (and <paramref name="height"/> above or below), nearest
    /// tiles first. Edge: nothing walkable on the other side.</summary>
    public IEnumerable<(Vector3 A, Vector3 B, bool Edge)> Near(ulong world, Vector3 at, float radius, float height, int max, long now)
    {
        if (world != _world) { _world = world; _actor = 0; _nextLook = 0; _misses = 0; }
        if (_actor == 0 || !_ue.IsLive(_actor))
        {
            _actor = 0;
            if (now < _nextLook) yield break;
            _nextLook = now + (_misses++ < 5 ? 2000 : 15000); // a search takes a while
            if (!Find()) yield break;
            _misses = 0;
            _known = new Tile?[_count];
            _nextRefresh = 0;
        }
        if (now >= _nextRefresh) _nextRefresh = Refresh() ? now + 500 : now;

        var near = new List<(float Distance, Tile Tile)>();
        foreach (var t in _known)
        {
            if (t is null || t.Lines.Count == 0) continue;
            var d = Vector3.Clamp(at, t.Min, t.Max) - at;
            var flat = new Vector2(d.X, d.Y).Length();
            if (flat <= radius && MathF.Abs(d.Z) <= height) near.Add((flat, t));
        }
        near.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        foreach (var (_, t) in near)
            foreach (var l in t.Lines)
            {
                var d = (l.A + l.B) / 2 - at;
                if (MathF.Abs(d.Z) > height || d.X * d.X + d.Y * d.Y > radius * radius) continue;
                if (max-- <= 0) yield break;
                yield return l;
            }
    }

    // ---------- Finding the tiles ----------

    private bool Find()
    {
        var system = _ue.P(_world + (ulong)_offset(_world, "NavigationSystem", 0x110));
        if (system == 0) { _once("nav:none", "navmesh: this world has no navigation system"); return false; }
        var actors = new List<ulong> { _ue.P(system + (ulong)_offset(system, "MainNavData", 0x28)) };
        var set = system + (ulong)_offset(system, "NavDataSet", 0x90);
        var data = _ue.P(set);
        for (int i = 0, n = Math.Clamp(_ue.R<int>(set + 8), 0, 16); i < n; i++) actors.Add(_ue.P(data + (ulong)i * 8));

        // One navmesh per size of enemy. The main one, unless it's empty.
        foreach (var actor in actors.Where(a => a != 0).Distinct())
        {
            if (!_ue.IsLive(actor) || !_ue.IsA(_ue.ClassOf(actor), "RecastNavMesh")) continue;
            var name = _ue.ObjName(actor);
            if (!FindTiles(actor)) { _once("nav:" + name, $"navmesh {name}: no tiles found"); continue; }
            _once("nav:" + name, $"navmesh {name}: actor +0x{_pointerAt:X} > +0x{_meshAt:X} > +0x{_tilesAt:X}, {_count} tiles of 0x{_stride:X} bytes, " +
                                 $"for enemies {_ue.R<float>(actor + (ulong)_offset(actor, "AgentRadius", 0x404)):0} cm wide (radius); {actors.Distinct().Count(a => a != 0)} navmesh(es) in all");
            _actor = actor;
            return true;
        }
        _once("nav:empty", $"navmesh: nothing usable in {actors.Distinct().Count(a => a != 0)} navmesh(es)");
        return false;
    }

    private ulong Pointer(ulong at) => _ue.P(at) is var p && p is > 0x10000 and < 0x7FFF_FFFF_FFFF && (p & 7) == 0 ? p : 0;

    private bool FindTiles(ulong actor)
    {
        // The pointer sits after ARecastNavMesh's last reflected field (+0x464), before its end (0x498).
        for (var a = 0x468; a < 0x498; a += 8)
        {
            var impl = Pointer(actor + (ulong)a);
            if (impl == 0) continue;
            for (var b = 0; b < 0x60; b += 8)
            {
                var mesh = Pointer(impl + (ulong)b);
                if (mesh == 0 || mesh == actor) continue;
                // dtNavMesh also points to its next free tile, somewhere inside the same list: the list is the lowest one.
                var (best, at) = (0UL, 0);
                for (var c = 0x18; c < 0x100; c += 8)
                {
                    var tiles = Pointer(mesh + (ulong)c);
                    if (tiles != 0 && (best == 0 || tiles < best) && IsTileList(mesh, tiles)) (best, at) = (tiles, c);
                }
                if (best == 0 || !IsTileList(mesh, best)) continue;
                (_mesh, _tiles, _pointerAt, _meshAt, _tilesAt) = (mesh, best, a, b, at);
                return true;
            }
        }
        return false;
    }

    private bool IsTileList(ulong mesh, ulong tiles)
    {
        // Read as much as there is, up to 512 KB: the loaded tiles can be far apart.
        var raw = new byte[0x80000];
        var size = 0;
        while (size < raw.Length && _m.Read(tiles + (ulong)size, raw.AsSpan(size, 0x1000))) size += 0x1000;
        var words = MemoryMarshal.Cast<byte, ulong>(raw.AsSpan(0, size));
        var hits = new List<int>();
        for (var i = 1; i + 3 < words.Length && hits.Count < 40; i++)
        {
            var h = words[i];
            // Header, then three more pointers into the same block.
            if (h < 0x10000 || (h & 3) != 0 || words[i + 1] <= h || words[i + 2] <= h || words[i + 3] <= h || words[i + 3] - h > MaxTileData) continue;
            if (_ue.R<uint>(h) == Magic) hits.Add(i * 8);
            else if (i > 0x2000 && hits.Count == 0) return false; // looks alike, isn't
        }
        if (hits.Count < 2) return false;
        var stride = 0;
        for (var i = 1; i < hits.Count; i++) stride = Gcd(stride, hits[i] - hits[0]);
        if (stride < 0x60) return false;
        // Loaded tiles can all be at even places, for example: the real size is the smallest one that still fits.
        while (stride % 16 == 0 && stride / 2 >= 0x60 && (stride > 0x200 || AreTiles(raw, hits, stride / 2))) stride /= 2;
        if (stride > 0x200 || hits[0] % stride > 0x20) return false; // the header pointer is near a tile's start
        _stride = stride;
        _first = hits[0] % stride;

        // dtNavMeshParams::maxTiles, which dtNavMesh keeps a second time as m_maxTiles.
        var ints = new int[0x18];
        for (var i = 0; i < ints.Length; i++) ints[i] = _ue.R<int>(mesh + (ulong)i * 4);
        var least = hits[^1] / stride + 1;
        _count = ints.Where(v => v >= least && v <= 1 << 17).GroupBy(v => v).Where(g => g.Count() > 1).Select(g => g.Key).DefaultIfEmpty(0).Min();
        if (_count == 0) { _count = least; _once("nav:count", $"navmesh: number of tiles not found, using {least}"); }
        return true;
    }

    /// <summary>Is there a tile halfway between the known ones? Unused ones have a use count (from 1) and no header.</summary>
    private bool AreTiles(byte[] raw, List<int> hits, int half)
    {
        foreach (var h in hits)
        {
            if (h - half < 8) continue;
            var header = BitConverter.ToUInt64(raw, h - half);
            if (BitConverter.ToUInt32(raw, h - half - 8) is 0 or > 0xFFFF || header != 0 && _ue.R<uint>(header) != Magic) return false;
        }
        return true;
    }

    private static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }

    // ---------- Reading them ----------

    /// <summary>Picks up tiles that came or went as the map streams in. False = more to do on the next call.</summary>
    private bool Refresh()
    {
        if (_ue.P(_mesh + (ulong)_tilesAt) != _tiles) { _actor = 0; return true; } // rebuilt: look again
        var raw = new byte[_count * _stride];
        if (!_m.Read(_tiles, raw)) { _actor = 0; return true; }
        var budget = TilesPerCall;
        for (var i = 0; i < _count; i++)
        {
            var tile = raw.AsSpan(i * _stride, _stride);
            var header = BitConverter.ToUInt64(tile[_first..]);
            var salt = BitConverter.ToUInt32(tile);
            if (header == 0) { _known[i] = null; continue; }
            if (_known[i] is { } k && k.Header == header && k.Salt == salt) continue;
            if (budget-- <= 0) return false;
            _known[i] = ReadTile(header, salt, tile[_first..]);
        }
        _once("nav:read", $"navmesh: {_known.Count(t => t is not null)} tiles loaded, {_known.Sum(t => t?.Lines.Count ?? 0)} lines");
        return true;
    }

    private Tile ReadTile(ulong header, uint salt, ReadOnlySpan<byte> pointers)
    {
        var tile = new Tile { Header = header, Salt = salt };
        if (pointers.Length < 0x20) return tile;
        ulong polys = BitConverter.ToUInt64(pointers[8..]), verts = BitConverter.ToUInt64(pointers[0x10..]), links = BitConverter.ToUInt64(pointers[0x18..]);
        if (!(header < verts && verts < polys && polys <= links && links - header < MaxTileData) || _ue.R<uint>(header) != Magic)
        {
            _once("nav:order", $"navmesh: a tile isn't laid out as expected (header, vertices +0x{verts - header:X}, polygons +0x{polys - header:X}, links +0x{links - header:X})");
            return tile;
        }
        int vertCount = (int)(polys - verts) / 12, polyCount = (int)(links - polys) / PolySize;
        byte[] vb = new byte[vertCount * 12], pb = new byte[polyCount * PolySize];
        if (vertCount < 3 || polyCount < 1 || !_m.Read(verts, vb) || !_m.Read(polys, pb)) return tile;

        // Detour's axes: x = -X, y = Z, z = -Y.
        var v = new Vector3[vertCount];
        var f = MemoryMarshal.Cast<byte, float>(vb);
        for (var i = 0; i < vertCount; i++) v[i] = new Vector3(-f[i * 3], -f[i * 3 + 2], f[i * 3 + 1] + Lift);
        (tile.Min, tile.Max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        var bad = 0;
        for (var p = 0; p < polyCount; p++)
        {
            var poly = pb.AsSpan(p * PolySize, PolySize);
            var n = poly[0x1E];
            if (poly[0x1F] >> 6 != 0) continue; // a jump or ladder link, not a floor
            var corners = MemoryMarshal.Cast<byte, ushort>(poly.Slice(4, MaxVerts * 2));
            var neighbours = MemoryMarshal.Cast<byte, ushort>(poly.Slice(0x10, MaxVerts * 2));
            if (n is < 3 or > MaxVerts || !Fits(corners[..n], vertCount)) { bad++; continue; }
            for (var i = 0; i < n; i++)
            {
                Vector3 a = v[corners[i]], b = v[corners[(i + 1) % n]];
                tile.Min = Vector3.Min(tile.Min, a);
                tile.Max = Vector3.Max(tile.Max, a);
                // 0 = nothing there, high bit = goes on in the next tile, else the neighbour's number + 1: draw that one once.
                var next = neighbours[i];
                if ((next & 0x8000) != 0 || next == 0 || next - 1 > p) tile.Lines.Add((a, b, next == 0));
            }
        }
        if (bad > 0) _once("nav:bad", $"navmesh: {bad} of {polyCount} polygons in a tile not understood");
        return tile;

        static bool Fits(ReadOnlySpan<ushort> corners, int count) { foreach (var c in corners) if (c >= count) return false; return true; }
    }
}
