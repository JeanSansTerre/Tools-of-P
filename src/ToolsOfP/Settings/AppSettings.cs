using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToolsOfP.Settings;

public sealed class AppSettings
{
    /// <summary>GitHub token for updates while the repo is private, encrypted for this Windows user (DPAPI).</summary>
    public string? GitHubTokenProtected { get; set; }
    public bool CheckUpdatesAtStartup { get; set; } = true;
    /// <summary>Update from the rolling "latest-test" pre-release instead of the latest release.</summary>
    public bool TestBuilds { get; set; }
    public bool AlwaysOnTop { get; set; } = true;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "ToolsOfP.settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings();
        }
        catch { /* corrupt file: start fresh */ }
        return new AppSettings();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions)); }
        catch { /* read-only folder: settings just aren't kept */ }
    }
}
