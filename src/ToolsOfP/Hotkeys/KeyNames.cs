using System.Runtime.InteropServices;
using System.Windows.Input;
using ToolsOfP.Settings;

namespace ToolsOfP.Hotkeys;

public static class KeyNames
{
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);

    /// <summary>For the keys that differ between keyboards (AZERTY, QWERTY...): the character this PC's layout has on that key.</summary>
    private static string? LayoutChar(int vk)
    {
        if (vk is not ((>= 0xBA and <= 0xC0) or (>= 0xDB and <= 0xDF) or 0xE2)) return null;
        var c = (char)(MapVirtualKeyW((uint)vk, 2) & 0xFFFF);   // the top bit of the whole answer marks a dead key
        return c > ' ' && !char.IsControl(c) ? c.ToString() : null;
    }

    public static string Describe(int vk, bool ctrl, bool alt, bool shift)
    {
        var key = KeyInterop.KeyFromVirtualKey(vk);
        var name = key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            Key.None => $"VK {vk:X2}",
            Key.PageUp => "Page Up",
            Key.PageDown => "Page Down",
            Key.Enter => "Enter",
            Key.CapsLock => "Caps Lock",
            >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (int)(key - Key.NumPad0),
            _ => LayoutChar(vk) ?? key.ToString(),
        };
        var parts = new List<string>();
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(name);
        return string.Join("+", parts);
    }

    public static string Describe(HotkeyBinding? b) => b is null || b.Key == 0 ? "(none)" : Describe(b.Key, b.Ctrl, b.Alt, b.Shift);
}
