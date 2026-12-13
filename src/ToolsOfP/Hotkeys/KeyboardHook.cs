using System.Diagnostics;
using System.Runtime.InteropServices;
using static ToolsOfP.Native.NativeMethods;

namespace ToolsOfP.Hotkeys;

public readonly record struct KeyChord(int Key, bool Ctrl, bool Alt, bool Shift);

/// <summary>
/// Global low-level keyboard hook. Unlike RegisterHotKey it never swallows keys, so the game
/// still receives every keypress. Must be created on a thread with a message loop (the UI thread).
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    private readonly LowLevelKeyboardProc _proc; // keep a reference so the GC doesn't collect it
    private readonly HashSet<int> _down = new();
    private IntPtr _hook;

    /// <summary>Raised once per physical key press (auto-repeat filtered out). Modifier keys alone don't fire.</summary>
    public event Action<KeyChord>? KeyPressed;

    public KeyboardHook()
    {
        _proc = HookProc;
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(module?.ModuleName), 0);
    }

    public bool IsInstalled => _hook != IntPtr.Zero;

    private static bool IsModifier(int vk) => vk is 0x10 or 0x11 or 0x12 // Shift Ctrl Alt
        or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C; // L/R variants, Win

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = (int)info.vkCode;

            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                if (_down.Add(vk) && !IsModifier(vk))
                {
                    var chord = new KeyChord(vk, Down(0x11), Down(0x12), Down(0x10));
                    try { KeyPressed?.Invoke(chord); } catch { /* never break the hook chain */ }
                }
            }
            else if (msg is WM_KEYUP or WM_SYSKEYUP)
            {
                _down.Remove(vk);
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }
}
