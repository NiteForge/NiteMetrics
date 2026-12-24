namespace LibreHardwareMonitor.Hardware;

/// <summary>
/// Controls low-latency gaming polling optimizations to eliminate micro-stutters
/// caused by heavy kernel/driver polling (AMD per-core affinity/SMU, NVIDIA D3DKMT/PCIe throughput/MMIO).
/// </summary>
public static class HardwarePollingOptions
{
    /// <summary>
    /// When true (default), skips expensive per-core ThreadAffinity/MSR loops, Ryzen SMU PM tables,
    /// D3DKMT adapter/node dumps, PawnIO GPU MMIO, and 40ms blocking NVML PCIe throughput calls.
    /// </summary>
    public static volatile bool LowLatencyGamingMode = true;

    /// <summary>
    /// Controls GPU Power (W) polling via NVML/NVAPI. Some NVIDIA drivers exhibit micro-stutters
    /// when GPU power is polled continuously during gaming.
    /// </summary>
    public static volatile bool EnableGpuPowerPolling = true;
}
