using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.Etw;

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
/// Ultra-lightweight, zero-allocation, anti-cheat-safe FPS / 1% Low / 0.1% Low tracker
/// using the official CsWin32-generated Windows ETW API (StartTrace / EnableTraceEx2 / OpenTrace / ProcessTrace).
/// Reads only 4 fields from EVENT_RECORD directly — zero managed allocations per event,
/// zero TDH schema parsing, ~512 KB kernel buffer, and zero DLL injection.
/// </summary>
public sealed unsafe class EtwFpsTracker : IDisposable
{
    private const string SessionName = "NiteMetrics_PresentETW";
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9ProviderGuid = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnlProviderGuid = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    // DXGI Present Start = 42, Present1 Start = 55; D3D9 Present Start = 1; DxgKrnl Present = 184
    private const ushort DxgiPresentStartId = 42;
    private const ushort DxgiPresent1StartId = 55;
    private const ushort D3D9PresentStartId = 1;
    private const ushort DxgKrnlPresentId = 184;

    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeRawTimestamp = 0x00001000;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformation = 4;
    private const ulong InvalidProcessTraceHandle = ulong.MaxValue;

    private static readonly double QpcTicksToMs = 1000.0 / Stopwatch.Frequency;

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

    private volatile uint _trackedPid;
    private volatile int _lockedSource; // 0 = undecided, 1 = DXGI, 2 = D3D9, 3 = DxgKrnl (Vulkan/OpenGL fallback)
    private uint _lastIgnoredPid;
    private string _trackedProcessName = string.Empty;
    private double _lastPresentTimestampMs = -1;

    private ulong _sessionHandle;
    private PROCESSTRACE_HANDLE _traceHandle = new(InvalidProcessTraceHandle);
    private GCHandle _selfHandle;
    private Thread? _processingThread;
    private volatile bool _isEtwActive;
    private volatile bool _disposed;
    private string? _statusMessage;

    public bool IsEtwActive => _isEtwActive;
    public string? StatusMessage => _statusMessage;

    public void Start()
    {
        if (_disposed || _sessionHandle != 0)
            return;

        if (!IsElevated())
        {
            _isEtwActive = false;
            _statusMessage = "Administrator privileges required for ETW FPS tracking.";
            return;
        }

        try
        {
            // Stop any stale session left from an abrupt termination.
            StopSessionByName(SessionName);

            uint propsSize = (uint)(sizeof(EVENT_TRACE_PROPERTIES) + (SessionName.Length + 1) * sizeof(char));
            byte[] propsBuf = new byte[propsSize];

            fixed (byte* pBuf = propsBuf)
            {
                EVENT_TRACE_PROPERTIES* props = (EVENT_TRACE_PROPERTIES*)pBuf;
                props->Wnode.BufferSize = propsSize;
                props->Wnode.Flags = WnodeFlagTracedGuid;
                props->Wnode.ClientContext = 1; // QPC high-resolution timestamps
                props->LogFileMode = EventTraceRealTimeMode;
                props->BufferSize = 64;         // 64 KB per buffer
                props->MinimumBuffers = 2;
                props->MaximumBuffers = 8;      // Max 512 KB total kernel ETW memory
                props->FlushTimer = 1;
                props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);

                fixed (char* pName = SessionName)
                {
                    ulong sessionHandle = 0;
                    WIN32_ERROR err = PInvoke.StartTrace(&sessionHandle, new PCWSTR(pName), props);
                    if (err != WIN32_ERROR.ERROR_SUCCESS)
                    {
                        _isEtwActive = false;
                        _statusMessage = $"ETW StartTrace failed ({err}).";
                        return;
                    }

                    _sessionHandle = sessionHandle;
                }
            }

            // Enable DXGI & D3D9 with matchAnyKeyword = 0 (all keywords, required for Present Start IDs 42/55/1)
            // and DxgKrnl with Present keyword 0x40.
            Guid dxgi = DxgiProviderGuid;
            Guid d3d9 = D3D9ProviderGuid;
            Guid dxgKrnl = DxgKrnlProviderGuid;

            PInvoke.EnableTraceEx2(_sessionHandle, &dxgi, EventControlCodeEnableProvider, TraceLevelInformation, 0, 0, 0, null);
            PInvoke.EnableTraceEx2(_sessionHandle, &d3d9, EventControlCodeEnableProvider, TraceLevelInformation, 0, 0, 0, null);
            PInvoke.EnableTraceEx2(_sessionHandle, &dxgKrnl, EventControlCodeEnableProvider, TraceLevelInformation, 0x40, 0, 0, null);

            _selfHandle = GCHandle.Alloc(this);

            fixed (char* pSessionName = SessionName)
            {
                EVENT_TRACE_LOGFILEW logFile = default;
                logFile.LoggerName = new PWSTR(pSessionName);
                logFile.Anonymous1.ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord | ProcessTraceModeRawTimestamp;
                logFile.Anonymous2.EventRecordCallback = &OnEventRecord;
                logFile.Context = (void*)GCHandle.ToIntPtr(_selfHandle);

                _traceHandle = PInvoke.OpenTrace(ref logFile);
                if (_traceHandle.Value == InvalidProcessTraceHandle)
                {
                    int win32Err = Marshal.GetLastWin32Error();
                    _isEtwActive = false;
                    _statusMessage = $"ETW OpenTrace failed (error {win32Err}).";
                    Stop();
                    return;
                }
            }

            _isEtwActive = true;
            _statusMessage = "Native ETW Present tracking active (zero DLL injection, zero alloc).";

            _processingThread = new Thread(ProcessEventsLoop)
            {
                Name = "NiteMetrics.NativeETW",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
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
            PROCESSTRACE_HANDLE handle = _traceHandle;
            if (handle.Value != InvalidProcessTraceHandle)
            {
                _ = PInvoke.ProcessTrace(&handle, 1, null, null);
            }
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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnEventRecord(EVENT_RECORD* record)
    {
        if (record == null || record->UserContext == null)
            return;

        var handle = GCHandle.FromIntPtr((IntPtr)record->UserContext);
        if (handle.Target is not EtwFpsTracker tracker)
            return;

        uint pid = record->EventHeader.ProcessId;
        if (pid == 0 || pid != tracker._trackedPid)
            return;

        ushort id = record->EventHeader.EventDescriptor.Id;
        Guid provider = record->EventHeader.ProviderId;

        int source = 0;
        if ((id == DxgiPresentStartId || id == DxgiPresent1StartId) && provider == DxgiProviderGuid)
            source = 1; // DXGI (DX10/11/12)
        else if (id == D3D9PresentStartId && provider == D3D9ProviderGuid)
            source = 2; // D3D9
        else if (id == DxgKrnlPresentId && provider == DxgKrnlProviderGuid)
            source = 3; // DxgKrnl (Vulkan / OpenGL)

        if (source == 0)
            return;

        // Prevent 2x double-counting: DX10/11/12 games emit BOTH DXGI (42/55) AND DxgKrnl (184)
        // for the exact same frame! Lock onto the highest-priority API (DXGI > D3D9 > DxgKrnl).
        int locked = tracker._lockedSource;
        if (locked == 0 || (source < locked))
        {
            tracker.SwitchLockedSource(source);
            locked = source;
        }

        if (source != locked)
            return;

        double nowMs = record->EventHeader.TimeStamp * QpcTicksToMs;
        tracker.RecordFrame(nowMs);
    }

    private void SwitchLockedSource(int newSource)
    {
        lock (_lock)
        {
            if (_lockedSource == 0 || newSource < _lockedSource)
            {
                _lockedSource = newSource;
                _frameWriteIndex = 0;
                _frameCount = 0;
                _lastPresentTimestampMs = -1;
            }
        }
    }

    private void RecordFrame(double nowMs)
    {
        lock (_lock)
        {
            if (_lastPresentTimestampMs > 0)
            {
                double deltaMs = nowMs - _lastPresentTimestampMs;
                if (deltaMs > 0.8 && deltaMs < 2000.0)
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
            double nowMs = Stopwatch.GetTimestamp() * QpcTicksToMs;

            if (nowMs - latestTs > 2000.0)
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
        HWND hwnd = PInvoke.GetForegroundWindow();
        if (hwnd.IsNull)
            return;

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0 || pid == _lastIgnoredPid || pid == _trackedPid)
            return;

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
            _lockedSource = 0;
            _trackedProcessName = procName;
            _frameWriteIndex = 0;
            _frameCount = 0;
            _lastPresentTimestampMs = -1;
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static void StopSessionByName(string name)
    {
        uint propsSize = (uint)(sizeof(EVENT_TRACE_PROPERTIES) + (name.Length + 1) * sizeof(char));
        byte[] propsBuf = new byte[propsSize];
        fixed (byte* pBuf = propsBuf)
        fixed (char* pName = name)
        {
            EVENT_TRACE_PROPERTIES* props = (EVENT_TRACE_PROPERTIES*)pBuf;
            props->Wnode.BufferSize = propsSize;
            props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);
            _ = PInvoke.ControlTrace(0, new PCWSTR(pName), props, EVENT_TRACE_CONTROL.EVENT_TRACE_CONTROL_STOP);
        }
    }

    public void Stop()
    {
        _isEtwActive = false;

        if (_traceHandle.Value != InvalidProcessTraceHandle)
        {
            _ = PInvoke.CloseTrace(_traceHandle);
            _traceHandle = new PROCESSTRACE_HANDLE(InvalidProcessTraceHandle);
        }

        if (_sessionHandle != 0)
        {
            StopSessionByName(SessionName);
            _sessionHandle = 0;
        }

        try { _processingThread?.Join(TimeSpan.FromSeconds(1)); } catch { }
        _processingThread = null;

        if (_selfHandle.IsAllocated)
            _selfHandle.Free();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
    }
}
