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
    private IHardware[] _trackedHardware = [];
    private bool _disposed;

    // Cached sensor references eliminate per-tick tree traversal and string allocations.
    private string _cpuName = string.Empty;
    private string _gpuName = string.Empty;
    private ISensor? _cpuUsage;
    private ISensor? _cpuTemp;
    private ISensor? _cpuPower;
    private ISensor? _gpuUsage;
    private ISensor? _gpuTemp;
    private ISensor? _gpuPower;
    private ISensor? _ramUsage;
    private ISensor? _ramUsedGb;
    private ISensor? _ramAvailableGb;

    public bool IsDriverActive { get; private set; }

    public void Open(NiteMetricsSettings settings)
    {
        lock (_lock)
        {
            HardwarePollingOptions.LowLatencyGamingMode = settings.LowLatencyGamingMode;
            HardwarePollingOptions.EnableGpuPowerPolling = settings.EnableGpuPowerPolling;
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

            // Perform one initial update so sensors report valid values for auto-selection.
            foreach (IHardware hw in computer.Hardware)
            {
                hw.Update();
                foreach (IHardware sub in hw.SubHardware)
                    sub.Update();
            }

            BindSensorsLocked(settings);
        }
    }

    public void RebindSensors(NiteMetricsSettings settings)
    {
        lock (_lock)
        {
            HardwarePollingOptions.LowLatencyGamingMode = settings.LowLatencyGamingMode;
            HardwarePollingOptions.EnableGpuPowerPolling = settings.EnableGpuPowerPolling;
            if (_computer != null)
                BindSensorsLocked(settings);
        }
    }

    private void BindSensorsLocked(NiteMetricsSettings settings)
    {
        if (_computer == null)
            return;

        IList<IHardware> allHw = _computer.Hardware;
        var flatList = new List<IHardware>(allHw.Count * 2);
        foreach (IHardware hw in allHw)
        {
            flatList.Add(hw);
            foreach (IHardware sub in hw.SubHardware)
                flatList.Add(sub);
        }

        _trackedHardware = flatList.ToArray();

        _cpuName = string.Empty;
        _gpuName = string.Empty;
        _cpuUsage = _cpuTemp = _cpuPower = null;
        _gpuUsage = _gpuTemp = _gpuPower = null;
        _ramUsage = _ramUsedGb = _ramAvailableGb = null;

        IHardware? primaryGpu = SelectPrimaryGpu(allHw);
        if (primaryGpu != null)
            _gpuName = primaryGpu.Name;

        foreach (IHardware hw in allHw)
        {
            if (hw.HardwareType == HardwareType.Cpu)
            {
                if (string.IsNullOrEmpty(_cpuName))
                    _cpuName = hw.Name;

                _cpuUsage ??= FindSensor(hw, settings.CpuUsageSensorId, SensorType.Load, "CPU Total");
                _cpuTemp ??= FindSensor(hw, settings.CpuTempSensorId, SensorType.Temperature, "CPU Package", "Core (Tctl/Tdie)", "Tctl/Tdie", "Core Average");
                _cpuPower ??= FindSensor(hw, settings.CpuPowerSensorId, SensorType.Power, "CPU Package", "Package", "CPU PPT");
            }
            else if (hw.HardwareType == HardwareType.Memory &&
                     !hw.Identifier.ToString().Equals("/vram", StringComparison.OrdinalIgnoreCase) &&
                     !hw.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            {
                _ramUsage ??= FindSensor(hw, settings.RamUsageSensorId, SensorType.Load, "Memory");
                _ramUsedGb ??= FindSensor(hw, null, SensorType.Data, "Memory Used");
                _ramAvailableGb ??= FindSensor(hw, null, SensorType.Data, "Memory Available");
            }
        }

        if (primaryGpu != null)
        {
            _gpuUsage = FindSensor(primaryGpu, settings.GpuUsageSensorId, SensorType.Load, "GPU Core", "D3D 3D");
            _gpuTemp = FindSensor(primaryGpu, settings.GpuTempSensorId, SensorType.Temperature, "GPU Core", "GPU Hot Spot");
            _gpuPower = FindSensor(primaryGpu, settings.GpuPowerSensorId, SensorType.Power, "GPU Package", "GPU PPT", "GPU Power", "GPU Core", "GPU Total");
        }

        _cpuUsage = ResolveOverride(allHw, settings.CpuUsageSensorId) ?? _cpuUsage;
        _cpuTemp = ResolveOverride(allHw, settings.CpuTempSensorId) ?? _cpuTemp;
        _cpuPower = ResolveOverride(allHw, settings.CpuPowerSensorId) ?? _cpuPower;
        _gpuUsage = ResolveOverride(allHw, settings.GpuUsageSensorId) ?? _gpuUsage;
        _gpuTemp = ResolveOverride(allHw, settings.GpuTempSensorId) ?? _gpuTemp;
        _gpuPower = ResolveOverride(allHw, settings.GpuPowerSensorId) ?? _gpuPower;
        _ramUsage = ResolveOverride(allHw, settings.RamUsageSensorId) ?? _ramUsage;

        // Only poll hardware objects that actually own at least one bound sensor!
        // Never waste cycles or trigger SMBus/PCI locks polling VirtualMemory, DIMM sticks, or unused sub-hardware.
        var activeHardware = new HashSet<IHardware>();
        void TrackOwner(ISensor? s)
        {
            if (s?.Hardware != null)
                activeHardware.Add(s.Hardware);
        }

        TrackOwner(_cpuUsage);
        TrackOwner(_cpuTemp);
        TrackOwner(_cpuPower);
        TrackOwner(_gpuUsage);
        TrackOwner(_gpuTemp);
        TrackOwner(_gpuPower);
        TrackOwner(_ramUsage);
        TrackOwner(_ramUsedGb);
        TrackOwner(_ramAvailableGb);

        _trackedHardware = activeHardware.Count > 0 ? activeHardware.ToArray() : flatList.ToArray();
    }

    public IReadOnlyList<SensorOption> GetAvailableSensors()
    {
        lock (_lock)
        {
            var list = new List<SensorOption>();
            if (_computer == null)
                return list;

            foreach (IHardware hw in _computer.Hardware)
                CollectSensors(hw, list);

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
                return new HardwareSample(false, string.Empty, string.Empty, null, null, null, null, null, null, null, null, null);

            // Fast flat-array iteration with zero allocations.
            IHardware[] tracked = _trackedHardware;
            for (int i = 0; i < tracked.Length; i++)
                tracked[i].Update();

            float? ramUsedGb = ToGigabytes(Sanitize(_ramUsedGb?.Value));
            float? ramAvailGb = ToGigabytes(Sanitize(_ramAvailableGb?.Value));
            float? ramTotalGb = (ramUsedGb.HasValue && ramAvailGb.HasValue) ? ramUsedGb.Value + ramAvailGb.Value : null;

            return new HardwareSample(
                IsDriverActive,
                _cpuName,
                _gpuName,
                Sanitize(_cpuUsage?.Value),
                Sanitize(_cpuTemp?.Value),
                Sanitize(_cpuPower?.Value),
                Sanitize(_gpuUsage?.Value),
                Sanitize(_gpuTemp?.Value),
                Sanitize(_gpuPower?.Value),
                Sanitize(_ramUsage?.Value),
                ramUsedGb,
                ramTotalGb);
        }
    }

    private static IHardware? SelectPrimaryGpu(IList<IHardware> hardware)
    {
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

    private static ISensor? ResolveOverride(IList<IHardware> hardware, string? sensorId)
    {
        if (string.IsNullOrWhiteSpace(sensorId))
            return null;

        foreach (IHardware hw in hardware)
        {
            ISensor? found = FindById(hw, sensorId);
            if (found != null)
                return found;
        }

        return null;
    }

    private static ISensor? FindById(IHardware hw, string sensorId)
    {
        foreach (ISensor s in hw.Sensors)
        {
            if (string.Equals(s.Identifier.ToString(), sensorId, StringComparison.OrdinalIgnoreCase))
                return s;
        }

        foreach (IHardware sub in hw.SubHardware)
        {
            ISensor? found = FindById(sub, sensorId);
            if (found != null)
                return found;
        }

        return null;
    }

    private static ISensor? FindSensor(IHardware hw, string? overrideId, SensorType type, params string[] preferredNames)
    {
        if (!string.IsNullOrWhiteSpace(overrideId))
        {
            ISensor? ov = FindById(hw, overrideId);
            if (ov != null)
                return ov;
        }

        foreach (string preferred in preferredNames)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType == type && string.Equals(s.Name, preferred, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }

        foreach (ISensor s in hw.Sensors)
        {
            if (s.SensorType == type)
                return s;
        }

        return null;
    }

    private static float? Sanitize(float? value) =>
        value.HasValue && !float.IsNaN(value.Value) && !float.IsInfinity(value.Value) ? value.Value : null;

    private static float? ToGigabytes(float? value)
    {
        if (!value.HasValue)
            return null;

        // Upstream LibreHardwareMonitorLib 0.9.6 reports Memory Used/Available in bytes.
        const float BytesPerGiB = 1024f * 1024f * 1024f;
        return value.Value > 1_000_000f ? value.Value / BytesPerGiB : value.Value;
    }

    private void CloseInternal()
    {
        _trackedHardware = [];
        _cpuUsage = _cpuTemp = _cpuPower = null;
        _gpuUsage = _gpuTemp = _gpuPower = null;
        _ramUsage = _ramUsedGb = _ramAvailableGb = null;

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
