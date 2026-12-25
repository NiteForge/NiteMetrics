using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace NiteMetrics.App.Services;

public readonly record struct UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? SetupDownloadUrl,
    string? Sha256SumsUrl,
    string Message);

/// <summary>
/// Checks GitHub Releases (NiteForge/NiteMetrics) for newer versions and supports
/// verified silent auto-update via the Inno Setup installer.
/// </summary>
public static class UpdateCheckService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/NiteForge/NiteMetrics/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/NiteForge/NiteMetrics/releases";
    private const string AllowedDownloadPrefix = "https://github.com/NiteForge/NiteMetrics/releases/download/";

    private static readonly HttpClient SharedHttp = CreateSharedHttpClient();

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"NiteMetrics/{CurrentVersionString}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    public static Version CurrentAppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v
            ? new Version(v.Major, v.Minor, Math.Max(0, v.Build))
            : new Version(1, 0, 0);

    public static string CurrentVersionString => CurrentAppVersion.ToString(3);

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        Version current = CurrentAppVersion;
        string currentStr = current.ToString(3);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            using HttpResponseMessage response = await SharedHttp.GetAsync(LatestReleaseApiUrl, timeoutCts.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(false, currentStr, currentStr, ReleasesPageUrl, null, null, $"Up to date (v{currentStr}).");
            }

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            string rawTag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) ? (urlEl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

            string? setupUrl = null;
            string? shaSumsUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                    string dlUrl = asset.TryGetProperty("browser_download_url", out JsonElement dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;

                    if (!dlUrl.StartsWith(AllowedDownloadPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (name.StartsWith("NiteMetrics-Setup-", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        setupUrl = dlUrl;
                    }
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        shaSumsUrl = dlUrl;
                    }
                }
            }

            string normalized = rawTag.Trim().TrimStart('v', 'V');
            int dashIdx = normalized.IndexOf('-');
            if (dashIdx > 0)
                normalized = normalized.Substring(0, dashIdx);

            if (!Version.TryParse(normalized, out Version? latest))
            {
                return new UpdateCheckResult(false, currentStr, currentStr, ReleasesPageUrl, null, null, $"Up to date (v{currentStr}).");
            }

            Version latestNorm = new(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            string latestStr = latestNorm.ToString(3);

            if (latestNorm > current)
            {
                return new UpdateCheckResult(true, currentStr, latestStr, htmlUrl, setupUrl, shaSumsUrl, $"Update available: v{latestStr} (current: v{currentStr}).");
            }

            return new UpdateCheckResult(false, currentStr, latestStr, htmlUrl, setupUrl, shaSumsUrl, $"Up to date (v{currentStr}).");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, currentStr, currentStr, ReleasesPageUrl, null, null, $"Update check failed: {ex.Message}");
        }
    }

    public static async Task<(bool Launched, string Message)> DownloadAndInstallAsync(
        UpdateCheckResult update,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(update.SetupDownloadUrl) ||
            !update.SetupDownloadUrl.StartsWith(AllowedDownloadPrefix, StringComparison.OrdinalIgnoreCase))
        {
            OpenReleaseUrl(update.ReleaseUrl);
            return (false, "No Setup installer asset found in release — opened GitHub release page.");
        }

        // Fail-closed: never silently execute an elevated installer without a published SHA256SUMS.txt.
        if (string.IsNullOrEmpty(update.Sha256SumsUrl) ||
            !update.Sha256SumsUrl.StartsWith(AllowedDownloadPrefix, StringComparison.OrdinalIgnoreCase))
        {
            OpenReleaseUrl(update.ReleaseUrl);
            return (false, "Release is missing SHA256SUMS.txt — opened GitHub release page for manual verification.");
        }

        string updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NiteMetrics",
            "Updates");
        Directory.CreateDirectory(updatesDir);

        string fileName = Path.GetFileName(new Uri(update.SetupDownloadUrl).AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName) ||
            !fileName.StartsWith("NiteMetrics-Setup-", StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            OpenReleaseUrl(update.ReleaseUrl);
            return (false, "Unexpected installer filename — opened GitHub release page.");
        }

        string installerPath = Path.Combine(updatesDir, $"{Path.GetFileNameWithoutExtension(fileName)}_{Guid.NewGuid():N}.exe");

        try
        {
            onStatus?.Invoke($"Downloading NiteMetrics v{update.LatestVersion}...");
            using (HttpResponseMessage resp = await SharedHttp.GetAsync(update.SetupDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using FileStream fs = new(installerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            onStatus?.Invoke("Verifying SHA-256 checksum...");
            string sumsText = await SharedHttp.GetStringAsync(update.Sha256SumsUrl, ct).ConfigureAwait(false);
            if (!VerifySha256(installerPath, fileName, sumsText))
            {
                try { File.Delete(installerPath); } catch { }
                return (false, "Update aborted: SHA-256 checksum mismatch or missing entry.");
            }

            onStatus?.Invoke($"Installing NiteMetrics v{update.LatestVersion}...");
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
                UseShellExecute = true
            });

            return (true, $"Launching updater for v{update.LatestVersion}...");
        }
        catch (Exception ex)
        {
            return (false, $"Auto-update failed: {ex.Message}");
        }
    }

    private static bool VerifySha256(string filePath, string fileName, string sha256SumsContent)
    {
        string? expectedHex = null;
        foreach (string rawLine in sha256SumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
            {
                int sep = line.IndexOfAny([' ', '\t']);
                if (sep > 0)
                {
                    expectedHex = line.Substring(0, sep).Trim();
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(expectedHex))
            return false; // Fail-closed: require an explicit SHA-256 entry for the installer.

        using FileStream fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        string actualHex = Convert.ToHexString(hash);
        return string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    public static void OpenReleaseUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !url.StartsWith("https://github.com/NiteForge/NiteMetrics", StringComparison.OrdinalIgnoreCase))
        {
            url = ReleasesPageUrl;
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
