using System.Windows.Input;
using ToolsOfP.Settings;

namespace ToolsOfP.Hotkeys;

public static class KeyNames
{
    public static string Describe(int vk, bool ctrl, bool alt, bool shift)
    {
        var key = KeyInterop.KeyFromVirtualKey(vk);
        var name = key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            Key.None => $"VK {vk:X2}",
            Key.Oem3 => "`",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            _ => key.ToString(),
        };
        var parts = new List<string>();
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(name);
        return string.Join(" + ", parts);
    }

    public static string Describe(HotkeyBinding? b) => b is null || b.Key == 0 ? "(none)" : Describe(b.Key, b.Ctrl, b.Alt, b.Shift);
}
