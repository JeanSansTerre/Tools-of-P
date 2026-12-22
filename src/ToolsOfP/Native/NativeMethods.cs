using System;
using System.Runtime.InteropServices;

namespace ToolsOfP.Native;

internal static unsafe class NativeMethods
{
    public const uint PROCESS_VM_READ = 0x0010;
    public const uint PROCESS_VM_WRITE = 0x0020;
    public const uint PROCESS_VM_OPERATION = 0x0008;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;

    public const uint MEM_COMMIT = 0x1000;
    public const uint PAGE_NOACCESS = 0x01;
    public const uint PAGE_GUARD = 0x100;
    public const uint PAGE_EXECUTE = 0x10;
    public const uint PAGE_EXECUTE_READ = 0x20;
    public const uint PAGE_EXECUTE_READWRITE = 0x40;
    public const uint PAGE_EXECUTE_WRITECOPY = 0x80;

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_BASIC_INFORMATION
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadProcessMemory(IntPtr process, ulong address, byte* buffer, nuint size, out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteProcessMemory(IntPtr process, ulong address, byte* buffer, nuint size, out nuint bytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern nuint VirtualQueryEx(IntPtr process, ulong address, out MEMORY_BASIC_INFORMATION info, nuint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern ulong VirtualAllocEx(IntPtr process, ulong address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FlushInstructionCache(IntPtr process, ulong address, nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    public const uint MEM_RESERVE = 0x2000;

    // Keyboard hook
    public const int WH_KEYBOARD_LL = 13;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc fn, IntPtr hMod, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}

internal static class XInput
{
    public const ushort Start = 0x0010, Back = 0x0020, A = 0x1000, B = 0x2000, X = 0x4000;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct State
    {
        public uint PacketNumber;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
    }

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint GetState14(uint index, out State state);

    [System.Runtime.InteropServices.DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint GetState910(uint index, out State state);

    private static bool _use910;
    private static bool _broken;

    /// <summary>Strongest trigger and left stick values over all connected controllers (triggers 0..1, stick -1..1).</summary>
    public static (float Left, float Right, float StickX, float StickY) Analog()
    {
        if (_broken) return default;
        float l = 0, r = 0, sx = 0, sy = 0;
        for (uint i = 0; i < 4; i++)
        {
            try
            {
                var res = _use910 ? GetState910(i, out var s) : GetState14(i, out s);
                if (res != 0) continue;
                l = Math.Max(l, s.LeftTrigger / 255f);
                r = Math.Max(r, s.RightTrigger / 255f);
                float x = s.ThumbLX / 32767f, y = s.ThumbLY / 32767f;
                if (x * x + y * y > sx * sx + sy * sy) { sx = x; sy = y; }
            }
            catch (DllNotFoundException) when (!_use910) { _use910 = true; i--; }
            catch { _broken = true; return default; }
        }
        return (l, r, sx, sy);
    }

    /// <summary>Triggers (0..1) and both sticks (-1..1) of the first connected controller that is being used.</summary>
    public static (float LT, float RT, float LX, float LY, float RX, float RY) Sticks()
    {
        if (_broken) return default;
        (float, float, float, float, float, float) best = default;
        float bestMag = -1;
        for (uint i = 0; i < 4; i++)
        {
            try
            {
                var res = _use910 ? GetState910(i, out var s) : GetState14(i, out s);
                if (res != 0) continue;
                float lx = s.ThumbLX / 32767f, ly = s.ThumbLY / 32767f, rx = s.ThumbRX / 32767f, ry = s.ThumbRY / 32767f;
                float lt = s.LeftTrigger / 255f, rt = s.RightTrigger / 255f;
                var mag = lx * lx + ly * ly + rx * rx + ry * ry + lt + rt;
                if (mag > bestMag) { bestMag = mag; best = (lt, rt, Math.Clamp(lx, -1, 1), Math.Clamp(ly, -1, 1), Math.Clamp(rx, -1, 1), Math.Clamp(ry, -1, 1)); }
            }
            catch (DllNotFoundException) when (!_use910) { _use910 = true; i--; }
            catch { _broken = true; return default; }
        }
        return best;
    }

    /// <summary>Buttons held on all connected Xbox-type controllers, OR-ed together.</summary>
    public static ushort HeldButtons()
    {
        if (_broken) return 0;
        ushort all = 0;
        for (uint i = 0; i < 4; i++)
        {
            try
            {
                var r = _use910 ? GetState910(i, out var s) : GetState14(i, out s);
                if (r == 0) all |= s.Buttons;
            }
            catch (DllNotFoundException) when (!_use910) { _use910 = true; i--; }
            catch { _broken = true; return 0; }
        }
        return all;
    }
}
