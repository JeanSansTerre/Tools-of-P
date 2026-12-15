using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ToolsOfP.Updates;

public sealed record UpdateInfo(Version Version, string Title, long AssetId, long Size);

/// <summary>
/// Downloads the newest release (or, with test builds on, the rolling "latest-test" pre-release) and replaces the running exe.
/// Every build is versioned MAJOR.MINOR.<CI run number>, so releases and test builds compare correctly.
/// No sign-in once the repo is public. A token saved by an earlier build (private repo, DPAPI) is still sent if present.
/// </summary>
public static partial class Updater
{
    private const string Repo = "JeanSansTerre/Tools-of-P";
    private const string TestTag = "latest-test";
    private const string AssetName = "ToolsOfP.exe";

    public static Version CurrentVersion => typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);

    // ----- token storage -----

    public static string? ProtectToken(string token) =>
        string.IsNullOrWhiteSpace(token) ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token.Trim()), null, DataProtectionScope.CurrentUser));

    public static string? UnprotectToken(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    // ----- GitHub -----

    private static HttpClient Client(string? token)
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ToolsOfP", CurrentVersion.ToString(3)));
        if (!string.IsNullOrWhiteSpace(token)) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return c;
    }

    [GeneratedRegex(@"\((\d+\.\d+\.\d+)\)")]
    private static partial Regex VersionInTitle();

    /// <summary>Asks GitHub for the latest release (or test build). Throws with a readable message on failure.</summary>
    public static async Task<UpdateInfo> CheckAsync(string? token, bool testBuilds, CancellationToken ct = default)
    {
        using var c = Client(token);
        var url = testBuilds ? $"https://api.github.com/repos/{Repo}/releases/tags/{TestTag}" : $"https://api.github.com/repos/{Repo}/releases/latest";
        using var resp = await c.GetAsync(url, ct);
        if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("GitHub refused the request. Try again later.");
        if (resp.StatusCode is System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(token)
                ? "No build found on GitHub. While the repository is private, add a GitHub token in Settings."
                : testBuilds ? "No test build found on GitHub." : "No release yet. Tick \"Get test builds\" in Settings.");
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var title = doc.RootElement.GetProperty("name").GetString() ?? "";
        var m = VersionInTitle().Match(title);
        if (!m.Success) throw new InvalidOperationException("Could not read the build number on GitHub.");
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() == AssetName)
                return new UpdateInfo(Version.Parse(m.Groups[1].Value), title, a.GetProperty("id").GetInt64(), a.GetProperty("size").GetInt64());
        }
        throw new InvalidOperationException("The build on GitHub has no exe attached yet. Try again in a few minutes.");
    }

    private static async Task DownloadOnceAsync(string? token, UpdateInfo info, string newPath, IProgress<double>? progress, CancellationToken ct)
    {
        using var c = Client(token);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/assets/{info.AssetId}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        using var resp = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? info.Size;
        long done = 0;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(newPath))
        {
            var buf = new byte[1 << 16];
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }
        if (total > 0 && done != total) throw new IOException($"Download cut off ({done:N0} of {total:N0} bytes).");
    }

    /// <summary>Downloads the update next to the running exe, swaps the files and restarts the tool.</summary>
    public static async Task DownloadAndRestartAsync(string? token, UpdateInfo info, bool testBuilds, IProgress<double>? progress, CancellationToken ct = default)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the tool's own exe.");
        var newPath = exe + ".new";
        var oldPath = exe + ".old";

        // A download can be cut off (flaky connection, or a new test build replacing the file mid-download), so try
        // a few times. Each try asks GitHub again: every test build gets a new asset id, an old one gives 404.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                info = await CheckAsync(token, testBuilds, ct);
                await DownloadOnceAsync(token, info, newPath, progress, ct);
                break;
            }
            catch (Exception ex) when (attempt < 4 && !ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
            {
                progress?.Report(0);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }

        if (new FileInfo(newPath).Length < 1_000_000)
        {
            File.Delete(newPath);
            throw new InvalidOperationException("The download looks incomplete. Try again.");
        }

        // Windows lets a running exe be renamed, not overwritten.
        if (File.Exists(oldPath)) File.Delete(oldPath);
        File.Move(exe, oldPath);
        File.Move(newPath, exe);

        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        System.Windows.Application.Current.Shutdown();
    }

    /// <summary>
    /// Removes the previous exe left by an update. Call at startup. Runs in the background and keeps trying
    /// for up to a minute, because the old instance (a self-extracting single-file exe) can take a while to exit.
    /// </summary>
    public static void CleanUpOldExe()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var old = exe + ".old";
        if (!File.Exists(old)) return;
        Task.Run(async () =>
        {
            for (var i = 0; i < 120 && File.Exists(old); i++)
            {
                try { File.Delete(old); }
                catch (IOException) { await Task.Delay(500); }        // previous instance still closing
                catch (UnauthorizedAccessException) { await Task.Delay(500); }
            }
        });
    }
}
