using System.Buffers.Binary;
using System.Text;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// Minimal Unreal Engine 4.27 object reader. Finds GUObjectArray and FNamePool by their shape in the game's
/// writable data (no byte signatures), so it works on every store's exe and survives most patches.
/// </summary>
public sealed class Unreal
{
    private const int ItemSize = 0x18;           // FUObjectItem
    private const int ChunkElems = 64 * 1024;    // FChunkedFixedUObjectArray chunk
    private const int OffClass = 0x10, OffName = 0x18, OffOuter = 0x20; // UObject
    private const int OffSuper = 0x40;           // UStruct::SuperStruct (shipping build)

    private readonly ProcessMemory _m;
    private readonly Dictionary<int, string> _names = new();

    public ulong ModuleBase { get; }
    public ulong ObjectArray { get; private set; }
    public ulong NamePool { get; private set; }
    public string CandidateInfo { get; private set; } = "";
    public bool IsValid => ObjectArray != 0 && NamePool != 0;

    public Unreal(ProcessMemory m, ulong moduleBase, ulong moduleSize, CancellationToken ct = default)
    {
        _m = m;
        ModuleBase = moduleBase;
        var arrays = new List<ulong>();
        var pools = new List<ulong>();
        foreach (var r in m.EnumerateRegions(moduleBase, moduleBase + moduleSize))
        {
            ct.ThrowIfCancellationRequested();
            var prot = r.Protect & 0xFF;
            if (prot is not (0x04 or 0x08 or 0x40 or 0x80)) continue; // writable data only
            var buf = new byte[r.Size];
            if (!m.Read(r.Start, buf)) continue;
            FindObjectArrays(buf, r.Start, arrays);
            FindNamePools(buf, r.Start, pools);
        }
        // Keep the pair where object #0 is a "/Script/..." package.
        foreach (var pool in pools)
        foreach (var arr in arrays)
        {
            NamePool = pool; ObjectArray = arr; _names.Clear();
            var first = Objects().FirstOrDefault();
            if (first != 0 && ObjName(first).StartsWith("/Script/")) return;
        }
        NamePool = ObjectArray = 0;
        CandidateInfo = $"{arrays.Count} object-array and {pools.Count} name-pool candidates, none validated";
    }

    private Unreal(ProcessMemory m, ulong moduleBase, ulong objectArray, ulong namePool)
    {
        _m = m;
        ModuleBase = moduleBase;
        ObjectArray = objectArray;
        NamePool = namePool;
    }

    /// <summary>A reader of the same game for another thread: the name cache isn't safe to share.</summary>
    public Unreal Fork() => new(_m, ModuleBase, ObjectArray, NamePool);

    private static int I32(byte[] b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));
    private static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o));
    private static bool IsPtr(ulong p) => p > 0x10000 && p < 0x7FFF_FFFF_FFFF;

    // FUObjectArray: 4 ints of GC bookkeeping, then Objects**, PreAllocated*, MaxElements, NumElements, MaxChunks, NumChunks.
    private static void FindObjectArrays(byte[] b, ulong start, List<ulong> hits)
    {
        for (var o = 0; o + 0x30 <= b.Length; o += 8)
        {
            int max = I32(b, o + 0x20), num = I32(b, o + 0x24), maxChunks = I32(b, o + 0x28), numChunks = I32(b, o + 0x2C);
            if (max <= 0 || max % ChunkElems != 0 || maxChunks != max / ChunkElems) continue;
            if (num < 10_000 || num > max || numChunks != (num + ChunkElems - 1) / ChunkElems) continue;
            if (!IsPtr(U64(b, o + 0x10))) continue;
            hits.Add(start + (ulong)o);
        }
    }

    // FNamePool: Lock (8), CurrentBlock, CurrentByteCursor, Blocks[8192]. Block 0 starts with the "None" entry.
    private void FindNamePools(byte[] b, ulong start, List<ulong> hits)
    {
        Span<byte> head = stackalloc byte[6];
        for (var o = 0; o + 0x20 <= b.Length; o += 8)
        {
            int cur = I32(b, o + 8), cursor = I32(b, o + 12);
            if (cur < 0 || cur > 8191 || cursor <= 0 || cursor > 0x40000) continue;
            var block0 = U64(b, o + 0x10);
            if (!IsPtr(block0) || !_m.Read(block0, head)) continue;
            if (head[2] == 'N' && head[3] == 'o' && head[4] == 'n' && head[5] == 'e')
                hits.Add(start + (ulong)o);
        }
    }

    public ulong P(ulong address) => _m.TryRead(address, out ulong v) ? v : 0;
    public T R<T>(ulong address) where T : unmanaged => _m.TryRead(address, out T v) ? v : default;

    public int NumObjects => R<int>(ObjectArray + 0x24);

    public string Name(int index)
    {
        if (_names.TryGetValue(index, out var s)) return s;
        var block = P(NamePool + 0x10 + (ulong)(index >> 16) * 8);
        var entry = block + (ulong)(index & 0xFFFF) * 2;
        var hdr = R<ushort>(entry);
        int len = hdr >> 6;
        var wide = (hdr & 1) != 0;
        if (block == 0 || len <= 0 || len > 1024) return $"<bad name {index}>"; // not cached: may become valid
        var bytes = new byte[wide ? len * 2 : len];
        _m.Read(entry + 2, bytes);
        return _names[index] = wide ? Encoding.Unicode.GetString(bytes) : Encoding.Latin1.GetString(bytes);
    }

    public string ObjName(ulong obj) => FNameAt(obj + OffName);

    /// <summary>Reads an FName (ComparisonIndex, Number) stored at an address.</summary>
    public string FNameAt(ulong address)
    {
        var n = Name(R<int>(address));
        var num = R<int>(address + 4);
        return num > 0 ? $"{n}_{num - 1}" : n;
    }

    public bool W<T>(ulong address, T value) where T : unmanaged => address != 0 && _m.TryWrite(address, value);

    public ulong ClassOf(ulong obj) => P(obj + OffClass);
    public ulong Outer(ulong obj) => P(obj + OffOuter);

    public bool IsA(ulong cls, string className)
    {
        for (var i = 0; cls != 0 && i < 32; i++, cls = P(cls + OffSuper))
            if (ObjName(cls) == className) return true;
        return false;
    }

    /// <summary>The object at a GUObjectArray index (what a TWeakObjectPtr stores), or 0.</summary>
    public ulong ObjectAt(int index)
    {
        if (index < 0 || index >= NumObjects) return 0;
        var chunk = P(P(ObjectArray + 0x10) + (ulong)(index / ChunkElems) * 8);
        return chunk == 0 ? 0 : P(chunk + (ulong)(index % ChunkElems) * ItemSize);
    }

    // ---------- Is an object still there? ----------
    // Memory of a deleted object keeps its class pointer for a while, so checking the class isn't enough: the object's
    // slot in GUObjectArray (UObject::InternalIndex +0xC) must still hold it, without the PendingKill or Unreachable flag.
    private const uint DeadFlags = 0x30000000;

    /// <summary>False if this game build keeps its object slots differently: live checks are then skipped.</summary>
    public bool CanCheckLive => _canCheckLive ??= TestLiveCheck();
    private bool? _canCheckLive;

    private bool TestLiveCheck()
    {
        int seen = 0, good = 0;
        foreach (var obj in Objects().Take(2000)) { seen++; if (LiveItem(obj) != 0) good++; }
        return seen > 0 && good >= seen * 9 / 10;
    }

    /// <summary>Address of the FUObjectItem that holds an object, or 0 if none does (deleted, or not an object).</summary>
    public ulong ItemOf(ulong obj)
    {
        if (obj < 0x10000 || !_m.TryRead(obj + 0x0C, out int index) || index < 0 || index >= NumObjects) return 0;
        var chunk = P(P(ObjectArray + 0x10) + (ulong)(index / ChunkElems) * 8);
        if (chunk == 0) return 0;
        var item = chunk + (ulong)(index % ChunkElems) * ItemSize;
        return P(item) == obj ? item : 0;
    }

    /// <summary>As <see cref="ItemOf"/>, and 0 too for an object the game has marked for deletion.</summary>
    public ulong LiveItem(ulong obj) => ItemOf(obj) is var item and not 0 && ItemHolds(item, obj) ? item : 0;

    /// <summary>One quick read: does this slot still hold this object?</summary>
    public bool ItemHolds(ulong item, ulong obj)
    {
        Span<byte> b = stackalloc byte[12];
        return _m.Read(item, b) && BinaryPrimitives.ReadUInt64LittleEndian(b) == obj
               && (BinaryPrimitives.ReadUInt32LittleEndian(b[8..]) & DeadFlags) == 0;
    }

    public bool IsLive(ulong obj) => obj != 0 && (!CanCheckLive || LiveItem(obj) != 0);

    /// <summary>
    /// The live pairs of a TMap whose key and value are 8 bytes each (e.g. TMap&lt;FName, UClass*&gt;, a data table's
    /// RowMap TMap&lt;FName, uint8*&gt;). TSparseArray: Data +0, Num +8; AllocationFlags TBitArray at +0x10 (4 inline
    /// dwords, heap pointer +0x20, MaxBits +0x2C). Elements are 0x18: key, value, hash links.
    /// </summary>
    public List<(ulong Key, ulong Value)> MapPairs(ulong map)
    {
        var result = new List<(ulong, ulong)>();
        var data = P(map);
        var num = R<int>(map + 8);
        if (data == 0 || num <= 0 || num > 200_000) return result;
        var flags = R<int>(map + 0x2C) > 128 ? P(map + 0x20) : map + 0x10;
        for (var i = 0; i < num; i++)
        {
            if (((R<uint>(flags + (ulong)(i / 32 * 4)) >> (i % 32)) & 1) == 0) continue;
            var e = data + (ulong)i * 0x18;
            result.Add((R<ulong>(e), R<ulong>(e + 8)));
        }
        return result;
    }

    /// <summary>Calls back with every slot of GUObjectArray in order: its index and the object in it (0 when empty).</summary>
    public void EachSlot(Action<int, ulong> slot)
    {
        var chunks = P(ObjectArray + 0x10);
        var num = NumObjects;
        _slotBuffer ??= new byte[ChunkElems * ItemSize];
        for (var c = 0; c * ChunkElems < num; c++)
        {
            var chunk = P(chunks + (ulong)c * 8);
            var count = Math.Min(ChunkElems, num - c * ChunkElems);
            if (chunk == 0 || !_m.Read(chunk, _slotBuffer.AsSpan(0, count * ItemSize))) continue;
            for (var i = 0; i < count; i++) slot(c * ChunkElems + i, U64(_slotBuffer, i * ItemSize));
        }
    }
    private byte[]? _slotBuffer;

    public IEnumerable<ulong> Objects()
    {
        var chunks = P(ObjectArray + 0x10);
        var num = NumObjects;
        var buf = new byte[ChunkElems * ItemSize];
        for (var c = 0; c * ChunkElems < num; c++)
        {
            var chunk = P(chunks + (ulong)c * 8);
            var count = Math.Min(ChunkElems, num - c * ChunkElems);
            if (chunk == 0 || !_m.Read(chunk, buf.AsSpan(0, count * ItemSize))) continue;
            for (var i = 0; i < count; i++)
            {
                var obj = U64(buf, i * ItemSize);
                if (obj != 0) yield return obj;
            }
        }
    }

    /// <summary>Live instances of a class or its subclasses, without the Default__ objects.</summary>
    public List<ulong> FindInstances(string className) => FindInstancesIncludingDefaults(className).Where(o => !ObjName(o).StartsWith("Default__")).ToList();

    public List<ulong> FindInstancesIncludingDefaults(string className)
    {
        var classCache = new Dictionary<ulong, bool>();
        var result = new List<ulong>();
        foreach (var obj in Objects())
        {
            var cls = ClassOf(obj);
            if (cls == 0) continue;
            if (!classCache.TryGetValue(cls, out var match))
                classCache[cls] = match = IsA(cls, className);
            if (match) result.Add(obj);
        }
        return result;
    }
}
