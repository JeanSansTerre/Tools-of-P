using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// No Death that the HP bar follows: a detour on the instruction where the game stores a stat's new value
/// (found in the community Lies of P Cheat Engine table, "God mode" script). For the HP entries we list,
/// the new value is floored at 1. With One-Shot Kill on, any other HP drop (not the player's) goes to 0.
/// Every other stat write goes through untouched. See NoDeathStub.asm.
/// </summary>
public sealed class DamagePatch
{
    // ... FF 02 75 0A | mov ecx,-100 | cmp eax,ecx | cmovle eax,ecx | mov [rdi+0C],eax | mov rcx,rdi
    private const string Pattern = "FF 02 75 0A B9 9C FF FF FF 3B C1 0F 4E C1 89 47 0C 48 8B CF";
    private const int SiteOffset = 0x0E;
    private static readonly byte[] Original = { 0x89, 0x47, 0x0C, 0x48, 0x8B, 0xCF };

    private const int ListOff = 0x100, ListMax = 15, ReturnOff = 0x180, KillOff = 0x188, AllNoDeathOff = 0x18C, PlayerOff = 0x190, AllNoDamageOff = 0x198, KeepOff = 0x1A0, BlockSize = 0x200;

    private static readonly byte[] Stub =
    {
        0x48, 0x8D, 0x0D, 0xF9, 0x00, 0x00, 0x00, 0x48, 0x83, 0x39, 0x00, 0x74, 0x17, 0x48, 0x39, 0x39, 0x74, 0x06, 0x48, 0x83, 0xC1,
        0x08, 0xEB, 0xEF, 0x83, 0xF8, 0x01, 0x7D, 0x55, 0xB8, 0x01, 0x00, 0x00, 0x00, 0xEB, 0x4E, 0x48, 0x3B, 0x3D, 0x75, 0x01, 0x00,
        0x00, 0x75, 0x0A, 0x3B, 0x47, 0x0C, 0x7D, 0x40, 0x8B, 0x47, 0x0C, 0xEB, 0x3B, 0x80, 0x7F, 0x08, 0x01, 0x75, 0x35, 0x83, 0x3D,
        0x54, 0x01, 0x00, 0x00, 0x00, 0x74, 0x0A, 0x3B, 0x47, 0x0C, 0x7D, 0x27, 0x8B, 0x47, 0x0C, 0xEB, 0x22, 0x83, 0x3D, 0x35, 0x01,
        0x00, 0x00, 0x00, 0x75, 0xBF, 0x83, 0x3D, 0x28, 0x01, 0x00, 0x00, 0x00, 0x74, 0x10, 0x48, 0x3B, 0x3D, 0x27, 0x01, 0x00, 0x00,
        0x74, 0x07, 0x3B, 0x47, 0x0C, 0x7D, 0x02, 0x31, 0xC0, 0x89, 0x47, 0x0C, 0x48, 0x89, 0xF9, 0xFF, 0x25, 0x02, 0x01, 0x00, 0x00,
    };

    private readonly ProcessMemory _m;
    private ulong _site, _block;
    private ulong[] _lastList = Array.Empty<ulong>();

    public bool IsInstalled => _block != 0;
    public bool SupportsOneShotKill { get; private set; }
    private ulong _lastPlayer;
    private bool _lastKill;

    /// <summary>
    /// One-Shot Kill: any HP drop on a stat entry other than the player's goes to 0. Only turned on while the
    /// player's HP entry is known, so the player can never be caught by it.
    /// </summary>
    private int _lastAll = -1;
    private ulong _lastKeep;

    /// <summary>A stat entry whose value may rise but never drop (0 = none). Used for the player's poise.</summary>
    public void SetKeep(ulong entry)
    {
        if (_block == 0 || !SupportsOneShotKill || entry == _lastKeep) return;
        _m.TryWrite(_block + KeepOff, entry);
        _lastKeep = entry;
    }

    /// <summary>All: No Damage / All: No Death, for every character's HP (player and NPCs).</summary>
    public void SetAll(bool noDamage, bool noDeath)
    {
        if (_block == 0 || !SupportsOneShotKill) return;
        var key = (noDamage ? 1 : 0) | (noDeath ? 2 : 0);
        if (key == _lastAll) return;
        _m.TryWrite(_block + AllNoDamageOff, noDamage ? 1 : 0);
        _m.TryWrite(_block + AllNoDeathOff, noDeath ? 1 : 0);
        _lastAll = key;
    }

    public void SetOneShotKill(bool on, ulong playerHpEntry)
    {
        if (_block == 0 || !SupportsOneShotKill) return;
        on &= playerHpEntry != 0;
        if (on == _lastKill && playerHpEntry == _lastPlayer) return;
        if (!on) _m.TryWrite(_block + KillOff, 0);           // flag off first
        _m.TryWrite(_block + PlayerOff, playerHpEntry);
        if (on) _m.TryWrite(_block + KillOff, 1);            // player set before the flag goes on
        _lastKill = on;
        _lastPlayer = playerHpEntry;
    }
    public string Info { get; private set; } = "";

    public DamagePatch(ProcessMemory m) { _m = m; }

    public bool Install(ulong moduleBase, ulong moduleSize)
    {
        var code = _m.EnumerateRegions(moduleBase, moduleBase + moduleSize).Where(r => r.IsExecutable);
        var hits = AobScanner.Scan(_m, new AobPattern(Pattern), code, maxHits: 2);
        if (hits.Count == 0)
        {
            // Already patched by an earlier run? The site then starts with our jmp.
            var again = AobScanner.Scan(_m, new AobPattern("FF 02 75 0A B9 9C FF FF FF 3B C1 0F 4E C1 E9"), code, maxHits: 2);
            if (again.Count == 1)
            {
                _site = again[0] + SiteOffset;
                _m.TryRead(_site + 1, out int rel);
                _block = (ulong)((long)_site + 5 + rel);
                // A stub from an older version of the tool doesn't know One-Shot Kill: leave it alone.
                var old = new byte[Stub.Length];
                SupportsOneShotKill = _m.Read(_block, old) && old.AsSpan().SequenceEqual(Stub);
                Info = "No Death patch: reusing the one from an earlier run.";
                return true;
            }
            Info = "No Death patch: damage code not found in this game version.";
            return false;
        }
        if (hits.Count > 1) { Info = "No Death patch: damage code found twice, not patching."; return false; }

        _site = hits[0] + SiteOffset;
        var block = _m.AllocExecutableNear(_site, BlockSize);
        if (block == 0) { Info = "No Death patch: no memory near the game code."; return false; }

        _m.Write(block, Stub);
        _m.Write(block + ListOff, new byte[(ListMax + 1) * 8]);
        _m.Write(block + KillOff, new byte[32]);
        _m.TryWrite(block + ReturnOff, _site + 6);
        _m.FlushCode(block, BlockSize);

        var rel32 = (int)((long)block - (long)(_site + 5));
        var jmp = new byte[6];
        jmp[0] = 0xE9;
        BitConverter.TryWriteBytes(jmp.AsSpan(1), rel32);
        jmp[5] = 0x90;
        if (!_m.Write(_site, jmp)) { Info = "No Death patch: couldn't write the game code."; return false; }
        _m.FlushCode(_site, 6);
        _block = block;
        SupportsOneShotKill = true;
        Info = "No Death patch on.";
        return true;
    }

    /// <summary>Sets which HP stat entries are floored at 1 (at most 15).</summary>
    public void SetProtected(IReadOnlyList<ulong> entries)
    {
        if (_block == 0) return;
        var list = entries.Where(e => e != 0).Take(ListMax).ToArray();
        if (list.SequenceEqual(_lastList)) return;
        // If the game reads the list mid-write, at worst one hit isn't floored.
        var bytes = new byte[(ListMax + 1) * 8];
        for (var i = 0; i < list.Length; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 8), list[i]);
        _m.Write(_block + ListOff, bytes);
        _lastList = list;
    }

    public void Uninstall()
    {
        if (_block == 0) return;
        SetProtected(Array.Empty<ulong>());
        SetOneShotKill(false, 0);
        SetAll(false, false);
        SetKeep(0);
        _m.Write(_site, Original);
        _m.FlushCode(_site, 6);
        _block = 0; // the stub memory stays allocated in case a game thread is still inside it
    }
}
