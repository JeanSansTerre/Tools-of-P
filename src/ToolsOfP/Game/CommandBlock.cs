using System.Text;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// No Roll, before the dodge starts: every button press reaches the player's action manager as a command name
/// ("dash" for the dodge) through ULActMgrComponent::ProcessCommand, which picks and starts the action and spends
/// the stamina. This hooks the C++ function behind that UFunction and drops the blocked commands for the player's
/// action manager only. The function is found from the UFunction's native thunk (UFunction::Func), so no signature
/// is needed. Stub: CommandBlockStub.asm.
/// </summary>
public sealed class CommandBlock
{
    private const int UFunction_Func = 0xD8;
    private const int D_Enabled = 0x08, D_Mode = 0x0C, D_ActMgr = 0x10, D_Name0 = 0x18;

    private static readonly byte[] Stub =
    {
        0xEB, 0x2E, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x83, 0x3D, 0xD1, 0xFF, 0xFF, 0xFF, 0x00, 0x74, 0x53, 0x48, 0x3B, 0x0D,
        0xD0, 0xFF, 0xFF, 0xFF, 0x75, 0x4A, 0x83, 0x3D, 0xC3, 0xFF, 0xFF, 0xFF, 0x00, 0x75, 0x1D, 0x4C, 0x3B, 0x05, 0xC6, 0xFF,
        0xFF, 0xFF, 0x74, 0x37, 0x4C, 0x3B, 0x05, 0xC5, 0xFF, 0xFF, 0xFF, 0x74, 0x2E, 0x4C, 0x3B, 0x05, 0xC4, 0xFF, 0xFF, 0xFF,
        0x74, 0x25, 0xEB, 0x24, 0x50, 0x49, 0x8B, 0x00, 0x48, 0x3B, 0x05, 0xA5, 0xFF, 0xFF, 0xFF, 0x74, 0x15, 0x48, 0x3B, 0x05,
        0xA4, 0xFF, 0xFF, 0xFF, 0x74, 0x0C, 0x48, 0x3B, 0x05, 0xA3, 0xFF, 0xFF, 0xFF, 0x74, 0x03, 0x58, 0xEB, 0x02, 0x58, 0xC3,
    };

    private readonly ProcessMemory _m;
    private ulong _site, _block;
    private byte[] _original = Array.Empty<byte>();
    private bool _patched;

    public string Info { get; private set; } = "";
    /// <summary>What was found, for ToolsOfP-noroll.txt when something doesn't work.</summary>
    public string Report { get; private set; } = "";
    public bool IsInstalled => _patched;

    public CommandBlock(ProcessMemory m) { _m = m; }

    public bool Install(ulong processCommandFn, ulong moduleBase, ulong moduleSize)
    {
        var sb = new StringBuilder();
        try
        {
            if (!_m.TryRead(processCommandFn + UFunction_Func, out ulong thunk) || thunk < moduleBase || thunk >= moduleBase + moduleSize)
                return Fail(sb, $"thunk 0x{thunk:X} is outside the game module");
            var t = new byte[0x1000];
            if (!_m.Read(thunk, t)) return Fail(sb, "couldn't read the thunk");
            sb.AppendLine($"thunk base+0x{thunk - moduleBase:X}");
            sb.AppendLine(Hex(t, 0x1000));

            var end = ThunkEnd(t);
            // The thunk keeps Context (rcx) in a register, reads each parameter (FFrame::Step and the property
            // classes are calls too), then calls the implementation with rcx = Context. So the implementation is the
            // last direct call that follows a "mov rcx, <that register>".
            var thisReg = ThisRegister(t);
            sb.AppendLine($"this register: {(thisReg < 0 ? "not found" : thisReg.ToString())}, thunk ends at +0x{end:X}");
            if (thisReg < 0) return Fail(sb, "the thunk's Context register wasn't found");
            var impl = (At: -1, Target: 0UL);
            for (var i = 0x10; i + 3 <= end; i++)
            {
                if (!(t[i] is 0x48 or 0x49) || t[i + 1] != 0x8B) continue;
                var m = t[i + 2];
                if (m >> 6 != 3 || ((m >> 3) & 7) != 1 || (m & 7) + (t[i] == 0x49 ? 8 : 0) != thisReg) continue;
                for (var j = i + 3; j + 5 <= Math.Min(end, i + 0x30); j++)
                {
                    if (t[j] != 0xE8 && t[j] != 0xE9) continue;
                    var target = (ulong)((long)thunk + j + 5 + BitConverter.ToInt32(t, j + 1));
                    if (target < moduleBase || target >= moduleBase + moduleSize || (target & 0xF) != 0) continue;
                    sb.AppendLine($"  candidate: mov rcx at +0x{i:X}, call at +0x{j:X} -> base+0x{target - moduleBase:X}");
                    impl = (j, target);
                    break;
                }
            }
            if (impl.Target == 0) return Fail(sb, "implementation call not found in the thunk");
            var byRef = R8IsPointer(t, impl.At);
            sb.AppendLine($"impl base+0x{impl.Target - moduleBase:X}, command {(byRef ? "by reference" : "by value")}");

            var p = new byte[32];
            if (!_m.Read(impl.Target, p)) return Fail(sb, "couldn't read the implementation");
            sb.AppendLine("prologue " + Hex(p, 32));
            var len = 0;
            while (len < 5)
            {
                var n = InstructionLength(p, len);
                if (n <= 0) return Fail(sb, $"unsupported instruction at prologue +{len}");
                len += n;
            }
            _original = p.AsSpan(0, len).ToArray();

            var block = _m.AllocExecutableNear(impl.Target, 0x100);
            if (block == 0) return Fail(sb, "no memory near the game code");
            var code = new List<byte>(Stub);
            code.AddRange(_original);
            code.AddRange(new byte[] { 0xFF, 0x25, 0, 0, 0, 0 });
            code.AddRange(BitConverter.GetBytes(impl.Target + (ulong)len));
            _m.Write(block, code.ToArray());
            _m.TryWrite(block + D_Mode, byRef ? 1 : 0);
            _m.FlushCode(block, 0x100);

            var jmp = Enumerable.Repeat((byte)0x90, len).ToArray();
            jmp[0] = 0xE9;
            BitConverter.TryWriteBytes(jmp.AsSpan(1), (int)((long)block - (long)(impl.Target + 5)));
            _site = impl.Target;
            _block = block;
            if (!_m.Write(_site, jmp)) return Fail(sb, "couldn't patch the game code");
            _m.FlushCode(_site, len);
            _patched = true;
            sb.AppendLine("installed");
            Report = sb.ToString();
            return true;
        }
        catch (Exception ex) { return Fail(sb, ex.Message); }
    }

    /// <summary>Turns the block on or off. Names are full FNames (ComparisonIndex | Number &lt;&lt; 32), up to 3.</summary>
    public void Set(bool on, ulong actMgr, IReadOnlyList<ulong> names)
    {
        if (!_patched) return;
        if (on)
        {
            for (var i = 0; i < 3; i++)
                _m.TryWrite(_block + D_Name0 + (ulong)(i * 8), names.Count == 0 ? ulong.MaxValue : names[Math.Min(i, names.Count - 1)]);
            _m.TryWrite(_block + D_ActMgr, actMgr);
        }
        _m.TryWrite(_block + D_Enabled, on ? 1 : 0);
    }

    public void Uninstall()
    {
        if (!_patched) return;
        _m.TryWrite(_block + D_Enabled, 0);
        _m.Write(_site, _original);
        _m.FlushCode(_site, _original.Length);
        _patched = false; // the stub block stays allocated: a game thread may still be inside it
    }

    private bool Fail(StringBuilder sb, string why)
    {
        Info = "No Roll: " + why + ".";
        sb.AppendLine("FAILED: " + why);
        Report = sb.ToString();
        return false;
    }

    private static string Hex(byte[] b, int n)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < n; i += 16)
            sb.AppendLine($"  +{i:X3} " + string.Join(" ", b.Skip(i).Take(Math.Min(16, n - i)).Select(x => x.ToString("X2"))));
        return sb.ToString();
    }

    /// <summary>The register the thunk copies Context (rcx) into near its start: mov reg, rcx. -1 if none.</summary>
    private static int ThisRegister(byte[] t)
    {
        for (var i = 0; i + 3 <= 0x60; i++)
        {
            if (!(t[i] is 0x48 or 0x4C) || t[i + 1] != 0x8B) continue;
            var m = t[i + 2];
            if (m >> 6 != 3 || (m & 7) != 1) continue;          // mod=3, rm=rcx
            var reg = ((m >> 3) & 7) + (t[i] == 0x4C ? 8 : 0);
            if (reg is 1 or 4 or 5) continue;                     // rcx itself, rsp, rbp
            return reg;
        }
        return -1;
    }

    /// <summary>End of the thunk: the first ret or tail jump followed by int3 padding.</summary>
    private static int ThunkEnd(byte[] t)
    {
        for (var i = 0; i + 2 < t.Length; i++)
        {
            if (t[i] == 0xC3 && t[i + 1] == 0xCC) return i + 1;
            if (t[i] == 0xE9 && i + 6 < t.Length && t[i + 5] == 0xCC && t[i + 6] == 0xCC) return i + 5;
        }
        return t.Length;
    }

    /// <summary>Whether the last thing that sets r8 before the call is a lea (the command's address) rather than a mov.</summary>
    private static bool R8IsPointer(byte[] t, int callAt)
    {
        for (var i = callAt - 3; i >= Math.Max(0, callAt - 0x60); i--)
        {
            if (t[i] != 0x4C && t[i] != 0x4D) continue;
            var op = t[i + 1];
            var reg = (t[i + 2] >> 3) & 7;
            if (t[i] == 0x4C && (op == 0x8D || op == 0x8B) && reg == 0) return op == 0x8D;   // lea/mov r8, [...]
            if (op == 0x8B && (t[i + 2] & 0xF8) == 0xC0 && t[i] == 0x4D) return false;      // mov r8, r8..r15
        }
        for (var i = callAt - 3; i >= Math.Max(0, callAt - 0x60); i--)
            if (t[i] == 0x4C && t[i + 1] == 0x8B && (t[i + 2] & 0xF8) == 0xC0) return false; // mov r8, rax..rdi
        return false;
    }

    /// <summary>Length of the common prologue instructions; 0 for anything else (including rip-relative ones).</summary>
    private static int InstructionLength(byte[] b, int start)
    {
        var i = start;
        var opsize = false;
        if (b[i] == 0x66) { opsize = true; i++; }
        var w = false;
        if ((b[i] & 0xF0) == 0x40) { w = (b[i] & 8) != 0; i++; }
        var op = b[i++];
        if (op >= 0x50 && op <= 0x5F) return i - start;
        if (op == 0x0F)
        {
            var op2 = b[i++];
            if (op2 is 0x10 or 0x11 or 0x28 or 0x29) return ModRm(b, ref i) ? i - start : 0;
            return 0;
        }
        switch (op)
        {
            case 0x89: case 0x8B: case 0x8D: case 0x33: case 0x31: case 0x2B: case 0x29: case 0x03: case 0x01:
            case 0x85: case 0x3B: case 0x39: case 0x0B: case 0x09: case 0x23: case 0x21:
                return ModRm(b, ref i) ? i - start : 0;
            case 0x83: case 0xC6:
                return ModRm(b, ref i) ? i + 1 - start : 0;
            case 0x81: case 0xC7:
                return ModRm(b, ref i) ? i + (opsize ? 2 : 4) - start : 0;
            case >= 0xB8 and <= 0xBF:
                return i + (w ? 8 : opsize ? 2 : 4) - start;
            default:
                return 0;
        }
    }

    private static bool ModRm(byte[] b, ref int i)
    {
        var m = b[i++];
        int mod = m >> 6, rm = m & 7;
        if (mod == 3) return true;
        if (mod == 0 && rm == 5) return false; // rip-relative: can't be copied as is
        if (rm == 4)
        {
            var sib = b[i++];
            if (mod == 0 && (sib & 7) == 5) i += 4;
        }
        i += mod == 1 ? 1 : mod == 2 ? 4 : 0;
        return true;
    }
}
