using System.Text.Json;

namespace NiteMetrics.Core.Settings;

public sealed class NiteMetricsSettings
{
    public int PollingIntervalMs { get; set; } = 1000;
    public bool EnableCpu { get; set; } = true;
    public bool EnableGpu { get; set; } = true;
    public bool EnableMemory { get; set; } = true;
    public bool EnableMotherboard { get; set; } = false;
    public bool EnableEtwFps { get; set; } = true;
    public bool LowLatencyGamingMode { get; set; } = true;
    public bool EnableGpuPowerPolling { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool AutoInstallUpdates { get; set; } = false;

    // Anti-cheat-safe borderless click-through In-Game OSD settings
    public bool EnableOsd { get; set; } = false;
    public bool OsdOnlyWhenGameActive { get; set; } = false;
    public string OsdPosition { get; set; } = "TopLeft";
    public string OsdColor { get; set; } = "#76E000";
    public int OsdFontSize { get; set; } = 15;
    public double OsdBackgroundOpacity { get; set; } = 0.0;
    public string OsdHotkey { get; set; } = "Alt+R";
    public bool OsdShowFps { get; set; } = true;
    public bool OsdShowFpsLows { get; set; } = false;
    public bool OsdShowGpu { get; set; } = true;
    public bool OsdShowCpu { get; set; } = true;
    public bool OsdShowRam { get; set; } = false;
    public bool OsdShowFrametime { get; set; } = true;
    public bool OsdShowPower { get; set; } = false;

    // Optional manual sensor identifier overrides (empty = automatic detection).
    public string? CpuUsageSensorId { get; set; }
    public string? CpuTempSensorId { get; set; }
    public string? CpuPowerSensorId { get; set; }
    public string? GpuUsageSensorId { get; set; }
    public string? GpuTempSensorId { get; set; }
    public string? GpuPowerSensorId { get; set; }
    public string? RamUsageSensorId { get; set; }

    private static readonly object SaveLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Shared machine-level settings path (%ProgramData%\NiteMetrics\settings.json) so elevated,
    /// Task Scheduler, and installer post-install launches always read and persist the exact same config.
    /// </summary>
    public static string DefaultSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NiteMetrics", "settings.json");

    private static string LegacyRoamingSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NiteMetrics", "settings.json");

    public static NiteMetricsSettings Load(string? path = null)
    {
        bool useDefault = path == null;
        path ??= DefaultSettingsPath;

        try
        {
            // One-time seamless migration from legacy %AppData% path to %ProgramData%.
            if (useDefault && !File.Exists(path) && File.Exists(LegacyRoamingSettingsPath))
            {
                string legacyJson = File.ReadAllText(LegacyRoamingSettingsPath);
                NiteMetricsSettings migrated = JsonSerializer.Deserialize<NiteMetricsSettings>(legacyJson, JsonOptions) ?? new NiteMetricsSettings();
                migrated.Save(path);
                return migrated;
            }

            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<NiteMetricsSettings>(json, JsonOptions) ?? new NiteMetricsSettings();
            }
        }
        catch
        {
            // Fall back to defaults on corrupt file.
        }

        return new NiteMetricsSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultSettingsPath;
        lock (SaveLock)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, JsonOptions);
            string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
    }
}
