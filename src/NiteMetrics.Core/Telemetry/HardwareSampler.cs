using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.KernelDriver.PawnIo;
using NiteMetrics.Core.Settings;

namespace NiteMetrics.Core.Telemetry;

public readonly record struct SensorOption(string Identifier, string DisplayName, SensorType SensorType, HardwareType HardwareType);

public readonly record struct HardwareSample(
    bool IsDriverActive,
    string CpuName,
    string GpuName,
    float? CpuUsage,
    float? CpuTemperature,
    float? CpuPower,
    float? GpuUsage,
    float? GpuTemperature,
    float? GpuPower,
    float? RamUsage,
    float? RamUsedGb,
    float? RamTotalGb);

public sealed class HardwareSampler : IDisposable
{
    private readonly object _lock = new();
    private Computer? _computer;
    private bool _disposed;

    public bool IsDriverActive { get; private set; }

    public void Open(NiteMetricsSettings settings)
    {
        lock (_lock)
        {
            CloseInternal();

            var computer = new Computer
            {
                IsCpuEnabled = settings.EnableCpu,
                IsGpuEnabled = settings.EnableGpu,
                IsMemoryEnabled = settings.EnableMemory,
                IsMotherboardEnabled = settings.EnableMotherboard,
                IsControllerEnabled = false,
                IsNetworkEnabled = false,
                IsStorageEnabled = false,
                IsPsuEnabled = false,
                IsBatteryEnabled = false
            };

            computer.Open();
            _computer = computer;
            IsDriverActive = PawnIo.CanOpenDevice();
        }
    }

    public IReadOnlyList<SensorOption> GetAvailableSensors()
    {
        lock (_lock)
        {
            var list = new List<SensorOption>();
            if (_computer == null)
                return list;

            foreach (IHardware hw in _computer.Hardware)
            {
                CollectSensors(hw, list);
            }

            return list;
        }
    }

    private static void CollectSensors(IHardware hw, List<SensorOption> list)
    {
        foreach (ISensor s in hw.Sensors)
        {
            list.Add(new SensorOption(
                s.Identifier.ToString(),
                $"{hw.Name} — {s.Name} ({s.SensorType})",
                s.SensorType,
                hw.HardwareType));
        }

        foreach (IHardware sub in hw.SubHardware)
            CollectSensors(sub, list);
    }

    public HardwareSample Sample(NiteMetricsSettings settings)
    {
        lock (_lock)
        {
            if (_computer == null)
            {
                return new HardwareSample(false, string.Empty, string.Empty, null, null, null, null, null, null, null, null, null);
            }

            foreach (IHardware hw in _computer.Hardware)
            {
                hw.Update();
                foreach (IHardware sub in hw.SubHardware)
                    sub.Update();
            }

            string cpuName = string.Empty;
            string gpuName = string.Empty;

            float? cpuUsage = null, cpuTemp = null, cpuPower = null;
            float? gpuUsage = null, gpuTemp = null, gpuPower = null;
            float? ramUsage = null, ramUsedGb = null, ramAvailableGb = null;

            IHardware? primaryGpu = SelectPrimaryGpu(_computer.Hardware);
            if (primaryGpu != null)
                gpuName = primaryGpu.Name;

            foreach (IHardware hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    if (string.IsNullOrEmpty(cpuName))
                        cpuName = hw.Name;

                    cpuUsage ??= FindSensorValue(hw, settings.CpuUsageSensorId, SensorType.Load, "CPU Total");
                    cpuTemp ??= FindSensorValue(hw, settings.CpuTempSensorId, SensorType.Temperature, "CPU Package", "Core (Tctl/Tdie)", "Tctl/Tdie", "Core Average");
                    cpuPower ??= FindSensorValue(hw, settings.CpuPowerSensorId, SensorType.Power, "CPU Package", "Package", "CPU PPT");
                }
                else if (hw.HardwareType == HardwareType.Memory)
                {
                    ramUsage ??= FindSensorValue(hw, settings.RamUsageSensorId, SensorType.Load, "Memory");
                    ramUsedGb ??= FindSensorValue(hw, null, SensorType.Data, "Memory Used");
                    ramAvailableGb ??= FindSensorValue(hw, null, SensorType.Data, "Memory Available");
                }
            }

            if (primaryGpu != null)
            {
                gpuUsage = FindSensorValue(primaryGpu, settings.GpuUsageSensorId, SensorType.Load, "GPU Core", "D3D 3D");
                gpuTemp = FindSensorValue(primaryGpu, settings.GpuTempSensorId, SensorType.Temperature, "GPU Core", "GPU Hot Spot");
                gpuPower = FindSensorValue(primaryGpu, settings.GpuPowerSensorId, SensorType.Power, "GPU Package", "GPU PPT", "GPU Power", "GPU Core", "GPU Total");
            }

            // Also check manual overrides across all hardware if specified.
            cpuUsage = ResolveOverride(_computer.Hardware, settings.CpuUsageSensorId) ?? cpuUsage;
            cpuTemp = ResolveOverride(_computer.Hardware, settings.CpuTempSensorId) ?? cpuTemp;
            cpuPower = ResolveOverride(_computer.Hardware, settings.CpuPowerSensorId) ?? cpuPower;
            gpuUsage = ResolveOverride(_computer.Hardware, settings.GpuUsageSensorId) ?? gpuUsage;
            gpuTemp = ResolveOverride(_computer.Hardware, settings.GpuTempSensorId) ?? gpuTemp;
            gpuPower = ResolveOverride(_computer.Hardware, settings.GpuPowerSensorId) ?? gpuPower;
            ramUsage = ResolveOverride(_computer.Hardware, settings.RamUsageSensorId) ?? ramUsage;

            float? ramTotalGb = (ramUsedGb.HasValue && ramAvailableGb.HasValue)
                ? ramUsedGb.Value + ramAvailableGb.Value
                : null;

            return new HardwareSample(
                IsDriverActive,
                cpuName,
                gpuName,
                cpuUsage,
                cpuTemp,
                cpuPower,
                gpuUsage,
                gpuTemp,
                gpuPower,
                ramUsage,
                ramUsedGb,
                ramTotalGb);
        }
    }

    private static IHardware? SelectPrimaryGpu(IList<IHardware> hardware)
    {
        // Prefer discrete NVIDIA / AMD / Intel Arc GPUs over integrated graphics.
        IHardware? discrete = hardware.FirstOrDefault(h =>
            h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel &&
            !IsLikelyIntegratedGpu(h));

        return discrete ?? hardware.FirstOrDefault(h =>
            h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel);
    }

    private static bool IsLikelyIntegratedGpu(IHardware hw)
    {
        string id = hw.Identifier.ToString();
        if (id.Contains("integrated", StringComparison.OrdinalIgnoreCase))
            return true;

        string name = hw.Name;
        return name.Contains("UHD Graphics", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Iris", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase);
    }

    private static float? ResolveOverride(IList<IHardware> hardware, string? sensorId)
    {
        if (string.IsNullOrWhiteSpace(sensorId))
            return null;

        foreach (IHardware hw in hardware)
        {
            float? found = FindById(hw, sensorId);
            if (found.HasValue)
                return found;
        }

        return null;
    }

    private static float? FindById(IHardware hw, string sensorId)
    {
        foreach (ISensor s in hw.Sensors)
        {
            if (string.Equals(s.Identifier.ToString(), sensorId, StringComparison.OrdinalIgnoreCase))
                return Sanitize(s.Value);
        }

        foreach (IHardware sub in hw.SubHardware)
        {
            float? found = FindById(sub, sensorId);
            if (found.HasValue)
                return found;
        }

        return null;
    }

    private static float? FindSensorValue(IHardware hw, string? overrideId, SensorType type, params string[] preferredNames)
    {
        if (!string.IsNullOrWhiteSpace(overrideId))
        {
            float? ov = FindById(hw, overrideId);
            if (ov.HasValue)
                return ov;
        }

        foreach (string preferred in preferredNames)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType == type && string.Equals(s.Name, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    float? val = Sanitize(s.Value);
                    if (val.HasValue)
                        return val;
                }
            }
        }

        // Fallback to first valid sensor of matching type.
        foreach (ISensor s in hw.Sensors)
        {
            if (s.SensorType == type)
            {
                float? val = Sanitize(s.Value);
                if (val.HasValue)
                    return val;
            }
        }

        return null;
    }

    private static float? Sanitize(float? value) =>
        value.HasValue && !float.IsNaN(value.Value) && !float.IsInfinity(value.Value) ? value.Value : null;

    private void CloseInternal()
    {
        if (_computer != null)
        {
            try { _computer.Close(); } catch { }
            _computer = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        lock (_lock)
        {
            CloseInternal();
        }
    }
}
