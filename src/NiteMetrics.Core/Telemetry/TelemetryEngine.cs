using NiteMetrics.Core.Fps;
using NiteMetrics.Core.Settings;
using NiteMetrics.Core.SharedMemory;

namespace NiteMetrics.Core.Telemetry;

public readonly record struct LiveTelemetryView(
    HardwareSample Hardware,
    FpsMetrics Fps,
    DateTime TimestampUtc);

/// <summary>
/// Orchestrates periodic hardware sampling, ETW FPS calculation, and Shared Memory publishing.
/// </summary>
public sealed class TelemetryEngine : IDisposable
{
    private readonly HardwareSampler _sampler = new();
    private readonly EtwFpsTracker _fpsTracker = new();
    private readonly SharedMemoryPublisher _publisher = new();
    private readonly object _lifecycleLock = new();

    private NiteMetricsSettings _settings;
    private CancellationTokenSource? _cts;
    private Thread? _loopThread;
    private bool _disposed;

    public TelemetryEngine(NiteMetricsSettings settings)
    {
        _settings = settings;
    }

    public event Action<LiveTelemetryView>? SnapshotUpdated;
    public event Action? HardwareInitialized;

    public LiveTelemetryView? Latest { get; private set; }

    public IReadOnlyList<SensorOption> GetAvailableSensors() => _sampler.GetAvailableSensors();

    public void ReinitializeHardware()
    {
        _sampler.Open(_settings);
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _cts != null)
                return;

            _sampler.Open(_settings);
            HardwareInitialized?.Invoke();

            if (_settings.EnableEtwFps)
                _fpsTracker.Start();

            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            _loopThread = new Thread(() => RunLoop(ct))
            {
                Name = "NiteMetrics.TelemetryLoop",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _loopThread.Start();
        }
    }

    public void ApplySettings(NiteMetricsSettings updated)
    {
        bool hardwareGroupsChanged =
            updated.EnableCpu != _settings.EnableCpu ||
            updated.EnableGpu != _settings.EnableGpu ||
            updated.EnableMemory != _settings.EnableMemory ||
            updated.EnableMotherboard != _settings.EnableMotherboard;

        bool etwChanged = updated.EnableEtwFps != _settings.EnableEtwFps;
        _settings = updated;

        if (hardwareGroupsChanged)
            _sampler.Open(_settings);
        else
            _sampler.RebindSensors(_settings);

        if (etwChanged)
        {
            if (_settings.EnableEtwFps)
                _fpsTracker.Start();
            else
                _fpsTracker.Stop();
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        var waitHandle = ct.WaitHandle;

        while (!ct.IsCancellationRequested)
        {
            long startTs = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                TickOnce();
            }
            catch
            {
                // Keep telemetry loop resilient.
            }

            int desiredInterval = Math.Clamp(_settings.PollingIntervalMs, 250, 10000);
            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            int remainingMs = Math.Max(50, desiredInterval - (int)elapsedMs);

            if (waitHandle.WaitOne(remainingMs))
                break;
        }
    }

    private unsafe void TickOnce()
    {
        HardwareSample hw = _sampler.Sample(_settings);
        FpsMetrics fps = _settings.EnableEtwFps
            ? _fpsTracker.Sample()
            : new FpsMetrics(false, 0, string.Empty, null, null, null, null, "ETW FPS tracking disabled.");

        NiteMetricsSnapshot snap = default;
        TelemetryFlags flags = TelemetryFlags.None;

        if (fps.IsEtwActive) flags |= TelemetryFlags.IsEtwActive;
        if (hw.IsDriverActive) flags |= TelemetryFlags.IsDriverActive;

        if (fps.Fps.HasValue)
        {
            snap.Fps = fps.Fps.Value;
            flags |= TelemetryFlags.HasFps;
        }

        if (fps.Fps1PercentLow.HasValue)
        {
            snap.Fps1PercentLow = fps.Fps1PercentLow.Value;
            flags |= TelemetryFlags.HasFpsLows;
        }

        if (fps.Fps0Point1PercentLow.HasValue)
        {
            snap.Fps0Point1PercentLow = fps.Fps0Point1PercentLow.Value;
        }

        if (fps.FrameTimeMs.HasValue)
            snap.FrameTimeMs = fps.FrameTimeMs.Value;

        if (hw.CpuUsage.HasValue) { snap.CpuUsage = hw.CpuUsage.Value; flags |= TelemetryFlags.HasCpuUsage; }
        if (hw.CpuTemperature.HasValue) { snap.CpuTemperature = hw.CpuTemperature.Value; flags |= TelemetryFlags.HasCpuTemp; }
        if (hw.CpuPower.HasValue) { snap.CpuPower = hw.CpuPower.Value; flags |= TelemetryFlags.HasCpuPower; }
        if (hw.GpuUsage.HasValue) { snap.GpuUsage = hw.GpuUsage.Value; flags |= TelemetryFlags.HasGpuUsage; }
        if (hw.GpuTemperature.HasValue) { snap.GpuTemperature = hw.GpuTemperature.Value; flags |= TelemetryFlags.HasGpuTemp; }
        if (hw.GpuPower.HasValue) { snap.GpuPower = hw.GpuPower.Value; flags |= TelemetryFlags.HasGpuPower; }
        if (hw.RamUsage.HasValue) { snap.RamUsage = hw.RamUsage.Value; flags |= TelemetryFlags.HasRamUsage; }
        if (hw.RamUsedGb.HasValue) snap.RamUsedGb = hw.RamUsedGb.Value;
        if (hw.RamTotalGb.HasValue) snap.RamTotalGb = hw.RamTotalGb.Value;

        snap.TrackedProcessId = fps.TrackedProcessId;
        snap.TelemetryFlags = flags;

        NiteMetricsSnapshot.WriteUtf8(snap.TrackedProcessName, fps.TrackedProcessName);
        NiteMetricsSnapshot.WriteUtf8(snap.CpuName, hw.CpuName);
        NiteMetricsSnapshot.WriteUtf8(snap.GpuName, hw.GpuName);

        _publisher.Publish(ref snap);

        var view = new LiveTelemetryView(hw, fps, DateTime.UtcNow);
        Latest = view;
        SnapshotUpdated?.Invoke(view);
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (_cts == null)
                return;

            _cts.Cancel();
            try { _loopThread?.Join(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
            _cts = null;
            _loopThread = null;
            _fpsTracker.Stop();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        _fpsTracker.Dispose();
        _sampler.Dispose();
        _publisher.Dispose();
    }
}
