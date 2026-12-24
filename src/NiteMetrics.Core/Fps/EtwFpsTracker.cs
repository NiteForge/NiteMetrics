using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace NiteMetrics.Core.Fps;

public readonly record struct FpsMetrics(
    bool IsEtwActive,
    uint TrackedProcessId,
    string TrackedProcessName,
    float? Fps,
    float? Fps1PercentLow,
    float? Fps0Point1PercentLow,
    float? FrameTimeMs,
    string? StatusMessage);

/// <summary>
/// Anti-cheat-safe FPS, 1% Low, and 0.1% Low tracker based on Windows Kernel ETW Present events
/// (DXGI / D3D9 / DxgKrnl) with kernel-level EventID filtering, minimal 4 MB ETW buffer,
/// and zero DLL injection into game processes.
/// </summary>
public sealed partial class EtwFpsTracker : IDisposable
{
    private const string SessionName = "NiteMetrics_PresentETW";
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9ProviderGuid = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnlProviderGuid = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    // DXGI Present Start = Event ID 42, Present1 Start = 55; D3D9 Present Start = 1; DxgKrnl Present = 184
    private const int DxgiPresentStartId = 42;
    private const int DxgiPresent1StartId = 55;
    private const int D3D9PresentStartId = 1;
    private const int DxgKrnlPresentId = 184;

    private static readonly FrozenSet<string> IgnoredProcesses = new[]
    {
        "explorer",
        "dwm",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "ApplicationFrameHost",
        "LockApp",
        "Taskmgr",
        "Playnite.DesktopApp",
        "Playnite.FullscreenApp",
        "NiteMetrics",
        "NiteMetrics.App"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly object _lock = new();
    private readonly double[] _frameTimesMs = new double[2048];
    private readonly double[] _frameTimestampsMs = new double[2048];
    private int _frameWriteIndex;
    private int _frameCount;

    private uint _trackedPid;
    private uint _lastIgnoredPid;
    private string _trackedProcessName = string.Empty;
    private double _lastPresentTimestampMs = -1;

    private TraceEventSession? _session;
    private Thread? _processingThread;
    private volatile bool _isEtwActive;
    private volatile bool _disposed;
    private string? _statusMessage;

    public bool IsEtwActive => _isEtwActive;
    public string? StatusMessage => _statusMessage;

    public void Start()
    {
        if (_disposed || _session != null)
            return;

        if (!(TraceEventSession.IsElevated() ?? false))
        {
            _isEtwActive = false;
            _statusMessage = "Administrator privileges required for ETW FPS tracking.";
            return;
        }

        try
        {
            // Clean up any stale session with the same name from an abrupt termination.
            try
            {
                using var existing = new TraceEventSession(SessionName, TraceEventSessionOptions.Attach);
                existing.Stop(true);
            }
            catch
            {
                // No stale session exists.
            }

            // Use a compact 4 MB ETW buffer instead of the 64 MB default to minimize RAM usage.
            _session = new TraceEventSession(SessionName)
            {
                StopOnDispose = true,
                BufferSizeMB = 4
            };

            // Filter to Present Event IDs in the kernel so TraceEvent never parses unrelated schemas.
            _session.EnableProvider(
                DxgiProviderGuid,
                TraceEventLevel.Informational,
                ulong.MaxValue,
                new TraceEventProviderOptions { EventIDsToEnable = [DxgiPresentStartId, DxgiPresent1StartId] });

            _session.EnableProvider(
                D3D9ProviderGuid,
                TraceEventLevel.Informational,
                ulong.MaxValue,
                new TraceEventProviderOptions { EventIDsToEnable = [D3D9PresentStartId] });

            _session.EnableProvider(
                DxgKrnlProviderGuid,
                TraceEventLevel.Informational,
                0x40, // DxgKrnl Present keyword
                new TraceEventProviderOptions { EventIDsToEnable = [DxgKrnlPresentId] });

            _session.Source.Dynamic.All += OnTraceEvent;

            _isEtwActive = true;
            _statusMessage = "ETW Present tracking active (zero DLL injection).";

            _processingThread = new Thread(ProcessEventsLoop)
            {
                Name = "NiteMetrics.ETW",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _processingThread.Start();
        }
        catch (Exception ex)
        {
            _isEtwActive = false;
            _statusMessage = $"ETW startup failed: {ex.Message}";
            Stop();
        }
    }

    private void ProcessEventsLoop()
    {
        try
        {
            _session?.Source.Process();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _isEtwActive = false;
                _statusMessage = $"ETW session stopped: {ex.Message}";
            }
        }
    }

    private void OnTraceEvent(TraceEvent data)
    {
        int id = (int)data.ID;
        bool isPresent =
            (data.ProviderGuid == DxgiProviderGuid && (id == DxgiPresentStartId || id == DxgiPresent1StartId)) ||
            (data.ProviderGuid == D3D9ProviderGuid && id == D3D9PresentStartId) ||
            (data.ProviderGuid == DxgKrnlProviderGuid && id == DxgKrnlPresentId);

        if (!isPresent)
            return;

        uint pid = (uint)data.ProcessID;
        if (pid == 0)
            return;

        lock (_lock)
        {
            if (pid != _trackedPid)
                return;

            double nowMs = data.TimeStampRelativeMSec;
            if (_lastPresentTimestampMs > 0)
            {
                double deltaMs = nowMs - _lastPresentTimestampMs;
                if (deltaMs > 0.1 && deltaMs < 2000.0)
                {
                    _frameTimesMs[_frameWriteIndex] = deltaMs;
                    _frameTimestampsMs[_frameWriteIndex] = nowMs;
                    _frameWriteIndex = (_frameWriteIndex + 1) % _frameTimesMs.Length;
                    if (_frameCount < _frameTimesMs.Length)
                        _frameCount++;
                }
            }

            _lastPresentTimestampMs = nowMs;
        }
    }

    public FpsMetrics Sample()
    {
        RefreshForegroundProcess();

        lock (_lock)
        {
            if (!_isEtwActive || _trackedPid == 0 || _frameCount < 2)
            {
                return new FpsMetrics(
                    _isEtwActive,
                    _trackedPid,
                    _trackedProcessName,
                    null,
                    null,
                    null,
                    null,
                    _statusMessage);
            }

            int latestIdx = (_frameWriteIndex - 1 + _frameTimesMs.Length) % _frameTimesMs.Length;
            double latestTs = _frameTimestampsMs[latestIdx];

            double sum1s = 0;
            int count1s = 0;

            Span<double> recent5s = stackalloc double[_frameCount];
            int count5s = 0;

            for (int i = 0; i < _frameCount; i++)
            {
                int idx = (_frameWriteIndex - 1 - i + _frameTimesMs.Length) % _frameTimesMs.Length;
                double ageMs = latestTs - _frameTimestampsMs[idx];
                if (ageMs < 0 || ageMs > 5000.0)
                    break;

                double ft = _frameTimesMs[idx];
                recent5s[count5s++] = ft;

                if (ageMs <= 1000.0)
                {
                    sum1s += ft;
                    count1s++;
                }
            }

            if (count1s < 2 || sum1s <= 0)
            {
                return new FpsMetrics(
                    _isEtwActive,
                    _trackedPid,
                    _trackedProcessName,
                    null,
                    null,
                    null,
                    null,
                    _statusMessage);
            }

            double avgFrameTimeMs = sum1s / count1s;
            float avgFps = (float)(1000.0 / avgFrameTimeMs);

            float? low1 = null;
            float? low01 = null;

            if (count5s >= 20)
            {
                Span<double> sorted = recent5s.Slice(0, count5s);
                sorted.Sort();

                low1 = ComputeTailLowFps(sorted, 0.01);
                low01 = ComputeTailLowFps(sorted, 0.001);
            }

            return new FpsMetrics(
                _isEtwActive,
                _trackedPid,
                _trackedProcessName,
                avgFps,
                low1,
                low01,
                (float)avgFrameTimeMs,
                _statusMessage);
        }
    }

    private static float ComputeTailLowFps(ReadOnlySpan<double> ascendingFrameTimesMs, double tailFraction)
    {
        int tailCount = Math.Max(1, (int)Math.Ceiling(ascendingFrameTimesMs.Length * tailFraction));
        double sum = 0;
        int start = ascendingFrameTimesMs.Length - tailCount;
        for (int i = start; i < ascendingFrameTimesMs.Length; i++)
        {
            sum += ascendingFrameTimesMs[i];
        }

        double avgWorstMs = sum / tailCount;
        return avgWorstMs > 0 ? (float)(1000.0 / avgWorstMs) : 0f;
    }

    private void RefreshForegroundProcess()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _lastIgnoredPid)
            return;

        lock (_lock)
        {
            if (pid == _trackedPid)
                return;
        }

        string procName;
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
        }
        catch
        {
            return;
        }

        if (IgnoredProcesses.Contains(procName))
        {
            _lastIgnoredPid = pid;
            return;
        }

        lock (_lock)
        {
            _trackedPid = pid;
            _trackedProcessName = procName;
            _frameWriteIndex = 0;
            _frameCount = 0;
            _lastPresentTimestampMs = -1;
        }
    }

    public void Stop()
    {
        if (_session != null)
        {
            try
            {
                _session.Stop(true);
            }
            catch
            {
                // Ignore teardown errors.
            }

            _session.Dispose();
            _session = null;
        }

        _isEtwActive = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
