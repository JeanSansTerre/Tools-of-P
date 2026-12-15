using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// A switchable detour: the first <see cref="OriginalLength"/> bytes at a signature are replaced with a jmp to a
/// stub written next to the game code. The stub ends with "jmp [rip+0]" followed by an 8-byte slot, which gets
/// the address right after the patched bytes. Used for patches found in the community Cheat Engine tables.
/// </summary>
public sealed class CodeDetour
{
    private readonly ProcessMemory _m;
    private readonly string _name, _pattern;
    private readonly int _siteOffset;
    private readonly byte[] _original, _stub;
    private ulong _site, _block;
    private bool _enabled;

    public string Info { get; private set; } = "";
    private int OriginalLength => _original.Length;

    /// <param name="original">The bytes at the site (5 or more, whole instructions); they're checked before patching.</param>
    /// <param name="stub">Stub code, ending with FF 25 00 00 00 00 and 8 bytes for the return address.</param>
    public CodeDetour(ProcessMemory m, string name, string pattern, int siteOffset, byte[] original, byte[] stub)
    {
        _m = m; _name = name; _pattern = pattern; _siteOffset = siteOffset; _original = original; _stub = stub;
    }

    /// <summary>Finds the game code and writes the stub. Doesn't change the game's code yet.</summary>
    public bool Find(ulong moduleBase, ulong moduleSize)
    {
        var code = _m.EnumerateRegions(moduleBase, moduleBase + moduleSize).Where(r => r.IsExecutable);
        var hits = AobScanner.Scan(_m, new AobPattern(_pattern), code, maxHits: 2);
        if (hits.Count != 1)
        {
            Info = hits.Count == 0
                ? $"{_name}: game code not found in this game version (or still patched from an earlier run: restart the game)."
                : $"{_name}: game code found twice, not patching.";
            return false;
        }
        _site = hits[0] + (ulong)_siteOffset;
        var current = new byte[_original.Length];
        if (!_m.Read(_site, current) || !current.AsSpan().SequenceEqual(_original)) { Info = $"{_name}: unexpected game code."; return false; }
        var block = _m.AllocExecutableNear(_site, 0x100);
        if (block == 0) { Info = $"{_name}: no memory near the game code."; return false; }
        _m.Write(block, _stub);
        _m.TryWrite(block + (ulong)_stub.Length - 8, _site + (ulong)_original.Length);
        _m.FlushCode(block, 0x100);
        _block = block;
        return true;
    }

    public void Enable()
    {
        if (_enabled || _block == 0) return;
        var jmp = Enumerable.Repeat((byte)0x90, _original.Length).ToArray();
        jmp[0] = 0xE9;
        BitConverter.TryWriteBytes(jmp.AsSpan(1), (int)((long)_block - (long)(_site + 5)));
        if (!_m.Write(_site, jmp)) return;
        _m.FlushCode(_site, jmp.Length);
        _enabled = true;
    }

    public void Disable()
    {
        if (!_enabled) return;
        _m.Write(_site, _original);
        _m.FlushCode(_site, _original.Length);
        _enabled = false;
    }
}
