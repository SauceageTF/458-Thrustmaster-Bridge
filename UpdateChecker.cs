using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace WheelBridge;

/// <summary>Outcome of asking GitHub for the latest release. <see cref="Error"/> is set when the check itself failed.</summary>
public sealed record UpdateCheckResult(bool UpdateAvailable, Version? LatestVersion, string? ReleaseUrl, string? Error)
{
    /// <summary>The release's WheelBridge-Setup.exe, if it has one; without it, updating falls back to the release page.</summary>
    public string? InstallerUrl { get; init; }
    public long InstallerSize { get; init; }
    /// <summary>Lower-case hex SHA-256 GitHub publishes for the asset, when it does.</summary>
    public string? InstallerSha256 { get; init; }
}

/// <summary>
/// Compares this build's version against the newest published GitHub release,
/// and on request downloads that release's installer and runs it (see
/// <see cref="DownloadAndStartInstallerAsync"/>). Checking never downloads
/// anything by itself.
/// </summary>
public static class UpdateChecker
{
    private const string Repo = "SauceageTF/458-Thrustmaster-Bridge";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{Repo}/releases/latest";
    public const string ReleasesPage = $"https://github.com/{Repo}/releases";

    /// <summary>This build's version as major.minor.patch (from &lt;Version&gt; in the .csproj).</summary>
    public static Version CurrentVersion { get; } =
        Normalize(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0));

    // Declared after CurrentVersion: static initializers run in order, and the client's User-Agent reads it.
    private static readonly HttpClient Http = CreateClient();

    /// <summary>For the installer itself: tens of MB, so a longer timeout than the API check.</summary>
    private static readonly HttpClient Download = new() { Timeout = TimeSpan.FromMinutes(10) };

    public static string CurrentVersionText => $"v{CurrentVersion.ToString(3)}";

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken token = default)
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseApi, token);
            if (!response.IsSuccessStatusCode)
                return Failed($"GitHub returned {(int)response.StatusCode}");

            await using var body = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: token);
            var root = json.RootElement;

            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (tag is null || !Version.TryParse(tag.TrimStart('v', 'V'), out var latest))
                return Failed($"Couldn't read the release version ({tag ?? "none"})");

            var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            latest = Normalize(latest);
            var result = new UpdateCheckResult(latest > CurrentVersion, latest, url ?? ReleasesPage, null);

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (!string.Equals(name, InstallerAssetName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
                    result = result with
                    {
                        InstallerUrl = asset.TryGetProperty("browser_download_url", out var b) ? b.GetString() : null,
                        InstallerSize = asset.TryGetProperty("size", out var z) && z.TryGetInt64(out var size) ? size : 0,
                        InstallerSha256 = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                            ? digest["sha256:".Length..].ToLowerInvariant()
                            : null,
                    };
                    break;
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Offline, GitHub down, rate-limited, or the request timed out.
            return Failed("Couldn't reach GitHub");
        }
    }

    /// <summary>The installer's file name on releases (OutputBaseFilename in installer/WheelBridge.iss).</summary>
    public const string InstallerAssetName = "WheelBridge-Setup.exe";

    /// <summary>
    /// Downloads the release's installer to %TEMP%, checks it against the size and
    /// SHA-256 GitHub published for it, and starts it silently with /UPDATE=yes:
    /// setup then closes this app, installs over it, and starts the new version.
    /// The caller should exit right after. Returns an error message, or null once
    /// the installer is running.
    /// </summary>
    public static async Task<string?> DownloadAndStartInstallerAsync(UpdateCheckResult update, IProgress<double>? progress, CancellationToken token = default)
    {
        var (path, error) = await DownloadInstallerAsync(update, progress, token);
        if (path is null)
            return error;
        try
        {
            Process.Start(new ProcessStartInfo(path, "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART /UPDATE=yes")
            {
                UseShellExecute = true,
            });
            return null;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"Couldn't start the installer: {ex.Message}";
        }
    }

    /// <summary>Downloads and verifies the release's installer; returns its path, or an error message.</summary>
    public static async Task<(string? Path, string? Error)> DownloadInstallerAsync(UpdateCheckResult update, IProgress<double>? progress, CancellationToken token = default)
    {
        if (update.InstallerUrl is null)
            return (null, "This release has no installer to download");

        var dir = Path.Combine(Path.GetTempPath(), "WheelBridge-update");
        var path = Path.Combine(dir, $"WheelBridge-Setup-{update.LatestVersion?.ToString(3)}.exe");
        try
        {
            // Earlier updates' installers are done with; don't let them pile up in %TEMP%.
            if (Directory.Exists(dir))
            {
                foreach (var old in Directory.EnumerateFiles(dir))
                {
                    try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            Directory.CreateDirectory(dir);
            using (var response = await Download.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, token))
            {
                if (!response.IsSuccessStatusCode)
                    return (null, $"Download failed: GitHub returned {(int)response.StatusCode}");
                var total = response.Content.Headers.ContentLength ?? update.InstallerSize;

                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using var file = File.Create(path);
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;
                    if (total > 0)
                        progress?.Report((double)done / total);
                }
            }

            // Only run what GitHub says it published.
            var length = new FileInfo(path).Length;
            if (update.InstallerSize > 0 && length != update.InstallerSize)
                return (null, "Download was incomplete; try again");
            if (update.InstallerSha256 is not null)
            {
                await using var check = File.OpenRead(path);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, token)).ToLowerInvariant();
                if (hash != update.InstallerSha256)
                    return (null, "Downloaded installer didn't match the release's checksum; not running it");
            }
            return (path, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            return (null, ex is TaskCanceledException ? "Download timed out; try again" : $"Download failed: {ex.Message}");
        }
    }

    /// <summary>Opens a release page in the default browser.</summary>
    public static void OpenInBrowser(string? url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url ?? ReleasesPage) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No default browser registered; nothing useful to do.
        }
    }

    private static UpdateCheckResult Failed(string error) => new(false, null, null, error);

    // Tags are "v1.2.0" (3 parts) but assembly versions are 1.2.0.0 (4 parts), and
    // Version treats a missing part as lower than 0 -- compare on 3 parts only.
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // GitHub's API rejects requests without a User-Agent.
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WheelBridge", CurrentVersion.ToString(3)));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
