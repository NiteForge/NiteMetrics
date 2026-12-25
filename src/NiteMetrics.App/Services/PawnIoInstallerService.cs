using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace NiteMetrics.App.Services;

/// <summary>
/// Downloads, cryptographically verifies via Windows WinVerifyTrust (Authenticode digest + chain + revocation),
/// and silently installs the official signed PawnIO driver from GitHub Releases into an admin-protected directory.
/// </summary>
public static partial class PawnIoInstallerService
{
    private const string InstallerUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    // WINTRUST_ACTION_GENERIC_VERIFY_V2 ({00AAC56B-CD44-11d0-8CC2-00C04FC295EE})
    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"NiteMetrics/{UpdateCheckService.CurrentVersionString}");
        return http;
    }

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
            using HttpResponseMessage response = await SharedHttp.GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (FileStream fs = new(installerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await response.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            // Cryptographically verify Authenticode PE digest, certificate chain, revocation, and publisher.
            if (!VerifyAuthenticodeSignature(installerPath))
            {
                return (false, "Downloaded PawnIO installer failed WinVerifyTrust Authenticode verification.");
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

    private static unsafe bool VerifyAuthenticodeSignature(string filePath)
    {
        try
        {
            Guid actionId = WinTrustActionGenericVerifyV2;
            int status;

            fixed (char* pPath = filePath)
            {
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                    pcwszFilePath = pPath
                };

                var trustData = new WINTRUST_DATA
                {
                    cbStruct = (uint)sizeof(WINTRUST_DATA),
                    dwUIChoice = WtdUiNone,
                    fdwRevocationChecks = WtdRevokeWholeChain,
                    dwUnionChoice = WtdChoiceFile,
                    pFile = &fileInfo,
                    dwStateAction = WtdStateActionVerify
                };

                status = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);

                trustData.dwStateAction = WtdStateActionClose;
                _ = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
            }

            if (status != 0)
                return false;

            // Confirm signer certificate belongs to PawnIO / namazso (not an unrelated trusted binary).
#pragma warning disable SYSLIB0057
            using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(cert);
            string subject = cert2.Subject ?? string.Empty;
            return subject.Contains("PawnIO", StringComparison.OrdinalIgnoreCase) ||
                   subject.Contains("namazso", StringComparison.OrdinalIgnoreCase) ||
                   subject.Contains("Namazso", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public char* pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public WINTRUST_FILE_INFO* pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);
}
