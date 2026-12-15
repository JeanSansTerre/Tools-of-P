using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// Infinite Durability: a detour on the instruction where the game stores a weapon's durability
/// (ULWeaponItem::SharpnessPoint at +0xDC; found in the community Lies of P Cheat Engine table,
/// "Freeze Weapons Durability"). The stub only lets the value go up, so grinding still works
/// and the weapon never loses durability.
/// </summary>
public sealed class DurabilityPatch
{
    // mov [rbx+000000DC],eax  followed by a REX prefix
    private const string Pattern = "89 83 DC 00 00 00 45";
    private static readonly byte[] Original = { 0x89, 0x83, 0xDC, 0x00, 0x00, 0x00 };
    private const int BlockSize = 0x100;

    private static readonly byte[] Stub =
    {
        0x9C,                                   // pushfq
        0x3B, 0x83, 0xDC, 0x00, 0x00, 0x00,     // cmp eax,[rbx+DC]
        0x7C, 0x06,                             // jl skip  (lower: keep the old value)
        0x89, 0x83, 0xDC, 0x00, 0x00, 0x00,     // mov [rbx+DC],eax
        0x9D,                                   // skip: popfq
        0xFF, 0x25, 0x00, 0x00, 0x00, 0x00,     // jmp [rip+0]
        // + 8-byte return address
    };

    private readonly ProcessMemory _m;
    private ulong _site, _block;
    private bool _enabled;

    public string Info { get; private set; } = "";

    public DurabilityPatch(ProcessMemory m) { _m = m; }

    /// <summary>Finds the game code and writes the stub. Doesn't change the game's code yet.</summary>
    public bool Find(ulong moduleBase, ulong moduleSize)
    {
        var code = _m.EnumerateRegions(moduleBase, moduleBase + moduleSize).Where(r => r.IsExecutable);
        var hits = AobScanner.Scan(_m, new AobPattern(Pattern), code, maxHits: 2);
        if (hits.Count != 1)
        {
            Info = hits.Count == 0
                ? "Infinite Durability: durability code not found in this game version (or still patched from an earlier run: restart the game)."
                : "Infinite Durability: durability code found twice, not patching.";
            return false;
        }
        _site = hits[0];
        var block = _m.AllocExecutableNear(_site, BlockSize);
        if (block == 0) { Info = "Infinite Durability: no memory near the game code."; return false; }
        _m.Write(block, Stub);
        _m.TryWrite(block + (ulong)Stub.Length, _site + 6);
        _m.FlushCode(block, BlockSize);
        _block = block;
        return true;
    }

    public void Enable()
    {
        if (_enabled || _block == 0) return;
        var jmp = new byte[6];
        jmp[0] = 0xE9;
        BitConverter.TryWriteBytes(jmp.AsSpan(1), (int)((long)_block - (long)(_site + 5)));
        jmp[5] = 0x90;
        if (!_m.Write(_site, jmp)) return;
        _m.FlushCode(_site, 6);
        _enabled = true;
    }

    public void Disable()
    {
        if (!_enabled) return;
        _m.Write(_site, Original);
        _m.FlushCode(_site, 6);
        _enabled = false;
    }

    public void Uninstall() => Disable(); // the stub memory stays allocated in case a game thread is still inside it
}
