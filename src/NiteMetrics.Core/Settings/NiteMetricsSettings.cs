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
    public bool StartMinimized { get; set; } = false;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool AutoInstallUpdates { get; set; } = false;

    // Optional manual sensor identifier overrides (empty = automatic detection).
    public string? CpuUsageSensorId { get; set; }
    public string? CpuTempSensorId { get; set; }
    public string? CpuPowerSensorId { get; set; }
    public string? GpuUsageSensorId { get; set; }
    public string? GpuTempSensorId { get; set; }
    public string? GpuPowerSensorId { get; set; }
    public string? RamUsageSensorId { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string DefaultSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NiteMetrics", "settings.json");

    public static NiteMetricsSettings Load(string? path = null)
    {
        path ??= DefaultSettingsPath;
        try
        {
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
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }
}
