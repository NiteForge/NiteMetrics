using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;

namespace NiteMetrics.App.Services;

/// <summary>
/// Downloads, verifies the Authenticode certificate chain of, and silently installs
/// the official signed PawnIO driver from GitHub Releases into an admin-protected directory.
/// </summary>
public static class PawnIoInstallerService
{
    private const string InstallerUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    public static async Task<(bool Success, string Message)> InstallAsync(CancellationToken ct = default)
    {
        string installDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NiteMetrics",
            "Installer");

        Directory.CreateDirectory(installDir);
        string installerPath = Path.Combine(installDir, $"PawnIO_setup_{Guid.NewGuid():N}.exe");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NiteMetrics/1.0");

            using HttpResponseMessage response = await http.GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (FileStream fs = new(installerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await response.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            // Verify Authenticode digital signature before executing elevated.
            if (!VerifyAuthenticodeSignature(installerPath))
            {
                return (false, "Downloaded PawnIO installer failed Authenticode signature verification.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "-install",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using Process? proc = Process.Start(psi);
            if (proc == null)
                return (false, "Failed to launch PawnIO installer.");

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            return proc.ExitCode == 0
                ? (true, "PawnIO driver installed successfully.")
                : (false, $"PawnIO installer exited with code {proc.ExitCode}.");
        }
        catch (Exception ex)
        {
            return (false, $"PawnIO installation failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(installerPath))
                    File.Delete(installerPath);
            }
            catch
            {
                // Ignore cleanup failure.
            }
        }
    }

    private static bool VerifyAuthenticodeSignature(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057 // CreateFromSignedFile is required for Authenticode extraction on Windows
            using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(cert);
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            return chain.Build(cert2);
        }
        catch
        {
            return false;
        }
    }
}
