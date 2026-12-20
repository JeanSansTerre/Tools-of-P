namespace ToolsOfP;

/// <summary>
/// Debug logs (ToolsOfP-*.txt next to the exe) are written by test builds only (JeanSansTerre: release users should only
/// need the exe). CI defines TEST_BUILD for every build except a hand-dispatched public release.
/// </summary>
public static class Diag
{
#if TEST_BUILD
    public const bool Enabled = true;
#else
    public const bool Enabled = false;
#endif

    /// <summary>Where a debug log goes: next to the exe in test builds; "" otherwise, so the write fails inside its try.</summary>
    public static string File(string name) => Enabled ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? ".", name) : "";
}
