using System.Numerics;
using System.Runtime.InteropServices;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>How lines drawn in the game look: a color per <see cref="DebugInk"/> (linear, 0-1), thickness in cm.</summary>
public sealed record GameLineStyle(Vector3[] Colors, float Thickness, bool ThroughWalls);

/// <summary>
/// Lines the game draws itself, in its world: things in front hide them, menus stay on top, and they can't trail behind
/// the camera.
///
/// The engine has components for that in every world, ULineBatchComponent (UWorld::PersistentLineBatcher), with a list of
/// lines (BatchedLines) that is normally empty in the released game. The tool gives it a list and keeps it filled. The engine
/// only looks at the list again after a line's life time ran out, so each fill ends with a few empty lines that expire
/// right away: that is all it takes, no function has to be called per frame.
///
/// The list's memory comes from the game's own allocator (see GameConnection.StepGameLines), so the game can free it as
/// usual when the world goes away. What the tool must never do is write to it after that: every fill first checks that the
/// component still exists and still has this list.
/// </summary>
public sealed class GameLines
{
    [StructLayout(LayoutKind.Sequential, Size = LineSize)]
    private struct BatchedLine                  // FBatchedLine
    {
        public Vector3 Start, End;
        public Vector4 Color;
        public float Thickness, RemainingLifeTime; // 0 = stays
        public byte DepthPriority;              // 0 world, 1 in front of everything
    }

    public const int LineSize = 0x34, Capacity = 16_000, Bytes = Capacity * LineSize;
    // The list never gets short: under about 32 entries the game would move it to a smaller block.
    private const int MinLines = 64, Expiring = 4, ManyLines = 6000;

    private readonly ProcessMemory _m;
    private readonly Unreal _ue;
    private readonly ulong _component, _array, _data;
    private readonly BatchedLine[] _lines = new BatchedLine[Capacity];
    private bool _filled, _closed;

    public ulong World { get; }

    private GameLines(ProcessMemory m, Unreal ue, ulong world, ulong component, ulong array, ulong data) =>
        (_m, _ue, World, _component, _array, _data) = (m, ue, world, component, array, data);

    /// <summary>BatchedLines isn't reflected. Members in order: BatchedLines, BatchedPoints, DefaultLifeTime (always 1),
    /// BatchedMeshes; they start where UPrimitiveComponent ends. 0 if it doesn't look like that.</summary>
    public static ulong FindArray(Unreal ue, ulong component)
    {
        bool IsList(ulong a) => ue.R<int>(a + 8) is var num && ue.R<int>(a + 12) is var max && num >= 0 && num <= max && max < 1_000_000 && (ue.P(a) != 0) == (max > 0);
        for (var o = 0x430UL; o <= 0x458; o += 8)
            if (ue.R<float>(component + o + 0x20) == 1f && IsList(component + o) && IsList(component + o + 0x10) && IsList(component + o + 0x28)) return component + o;
        return 0;
    }

    /// <summary>Gives the component its list. <paramref name="data"/> is a block of the game's allocator of at least
    /// <see cref="Bytes"/> bytes, which belongs to the game from here on.</summary>
    public static GameLines? Install(ProcessMemory m, Unreal ue, ulong world, ulong component, ulong array, ulong data)
    {
        var g = new GameLines(m, ue, world, component, array, data);
        g._filled = true;
        // The lines first, then the pointer, then the count: the game never sees a list that isn't ready.
        if (!g.Write(0) || !m.TryWrite(array, data) || !m.TryWrite(array + 8, g.Count(MinLines))) return null;
        return g;
    }

    /// <summary>The expiring lines are gone from the list: the game runs the component and reads lines as expected.</summary>
    public bool GameTookThem => _ue.P(_array) == _data && _ue.R<int>(_array + 8) == MinLines - Expiring;

    public bool IsAlive => _ue.IsLive(_component) && _ue.P(_array) == _data;

    /// <summary>Num and Max in one write. Max says "full", so removing a few lines never makes the game shrink the list.</summary>
    private ulong Count(int n) => (uint)n | (ulong)(uint)n << 32;

    private bool Write(int n)
    {
        var total = Math.Max(n + Expiring, MinLines);
        for (var i = n; i < total; i++) _lines[i] = new BatchedLine { RemainingLifeTime = i >= total - Expiring ? 0.0001f : 0 };
        return _m.Write(_data, MemoryMarshal.AsBytes(_lines.AsSpan(0, total)));
    }

    /// <summary>Replaces the lines. <paramref name="stillSafe"/> is asked right before writing.</summary>
    public bool Fill(DebugFrame frame, GameLineStyle style, Func<bool> stillSafe)
    {
        lock (_lines)
        {
            var n = 0;
            var many = frame.World.Sum(l => l.Count) > ManyLines;
            for (var ink = 0; ink < frame.World.Length; ink++) // hitboxes first: they matter most if there are too many
            {
                var color = new Vector4(style.Colors[ink], 1);
                // Thin lines are far cheaper to draw. Hitboxes always get the full thickness.
                var thickness = ink == (int)DebugInk.Attack ? style.Thickness * 1.25f : many ? 0 : style.Thickness * ((DebugInk)ink is DebugInk.NavMesh or DebugInk.Map or DebugInk.MapCharacters or DebugInk.MapShots ? 0.4f : 0.75f);
                foreach (var (a, b) in frame.World[ink])
                {
                    if (n >= Capacity - MinLines) break;
                    _lines[n++] = new BatchedLine { Start = a, End = b, Color = color, Thickness = thickness, DepthPriority = (byte)(style.ThroughWalls ? 1 : 0) };
                }
            }
            if (n == 0 && !_filled) return true;
            if (_closed || !stillSafe() || !IsAlive) return false;
            _filled = n > 0;
            return Write(n) && _m.TryWrite(_array + 8, Count(Math.Max(n + Expiring, MinLines)));
        }
    }

    /// <summary>Takes all lines away; the list stays.</summary>
    public void Clear()
    {
        lock (_lines)
        {
            if (!_filled || !IsAlive) return;
            _filled = false;
            if (Write(0)) _m.TryWrite(_array + 8, Count(MinLines));
        }
    }

    /// <summary>Takes the lines away for good (the tool lets go of the game).</summary>
    public void Close()
    {
        lock (_lines) { _closed = true; Clear(); }
    }
}
