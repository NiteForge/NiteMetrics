using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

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
/// using the native Windows ETW API (StartTraceW / EnableTraceEx2 / OpenTraceW / ProcessTrace).
/// Reads only 4 fields from EVENT_RECORD directly — zero managed allocations per event,
/// zero TDH schema parsing, ~512 KB kernel buffer, and zero DLL injection.
/// </summary>
public sealed unsafe partial class EtwFpsTracker : IDisposable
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
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventControlCodeEnableProvider = 1;
    private const uint EventTraceControlStop = 1;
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
    private uint _lastIgnoredPid;
    private string _trackedProcessName = string.Empty;
    private double _lastPresentTimestampMs = -1;

    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidProcessTraceHandle;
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
                props->BufferSize = 64;         // 64 KB per buffer (tiny!)
                props->MinimumBuffers = 2;
                props->MaximumBuffers = 8;      // Max 512 KB total kernel ETW memory
                props->FlushTimer = 1;
                props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);

                uint err = StartTraceW(out ulong sessionHandle, SessionName, props);
                if (err != 0)
                {
                    _isEtwActive = false;
                    _statusMessage = $"ETW StartTrace failed (error {err}).";
                    return;
                }

                _sessionHandle = sessionHandle;
            }

            // Enable only Present-related keywords at Informational level.
            Guid dxgi = DxgiProviderGuid;
            Guid d3d9 = D3D9ProviderGuid;
            Guid dxgKrnl = DxgKrnlProviderGuid;

            EnableTraceEx2(_sessionHandle, ref dxgi, EventControlCodeEnableProvider, TraceLevelInformation, 0x1, 0, 0, IntPtr.Zero);
            EnableTraceEx2(_sessionHandle, ref d3d9, EventControlCodeEnableProvider, TraceLevelInformation, 0x1, 0, 0, IntPtr.Zero);
            EnableTraceEx2(_sessionHandle, ref dxgKrnl, EventControlCodeEnableProvider, TraceLevelInformation, 0x40, 0, 0, IntPtr.Zero);

            _selfHandle = GCHandle.Alloc(this);

            fixed (char* pSessionName = SessionName)
            {
                var logFile = new EVENT_TRACE_LOGFILEW
                {
                    LoggerName = pSessionName,
                    ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord,
                    EventRecordCallback = &OnEventRecord,
                    Context = GCHandle.ToIntPtr(_selfHandle)
                };

                _traceHandle = OpenTraceW(ref logFile);
                if (_traceHandle == InvalidProcessTraceHandle)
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
                Priority = ThreadPriority.BelowNormal // Never starve Windows or games!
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
            ulong handle = _traceHandle;
            if (handle != InvalidProcessTraceHandle)
            {
                _ = ProcessTrace(&handle, 1, IntPtr.Zero, IntPtr.Zero);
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

    [UnmanagedCallersOnly]
    private static void OnEventRecord(EVENT_RECORD* record)
    {
        if (record == null || record->UserContext == IntPtr.Zero)
            return;

        // Ultra-fast PID filter BEFORE touching any lock or provider GUID.
        var handle = GCHandle.FromIntPtr(record->UserContext);
        if (handle.Target is not EtwFpsTracker tracker)
            return;

        uint pid = record->EventHeader.ProcessId;
        if (pid == 0 || pid != tracker._trackedPid)
            return;

        ushort id = record->EventHeader.EventDescriptor.Id;
        Guid provider = record->EventHeader.ProviderId;

        bool isPresent =
            (id == DxgiPresentStartId || id == DxgiPresent1StartId) && provider == DxgiProviderGuid ||
            id == D3D9PresentStartId && provider == D3D9ProviderGuid ||
            id == DxgKrnlPresentId && provider == DxgKrnlProviderGuid;

        if (!isPresent)
            return;

        double nowMs = record->EventHeader.TimeStamp * QpcTicksToMs;
        tracker.RecordFrame(nowMs);
    }

    private void RecordFrame(double nowMs)
    {
        lock (_lock)
        {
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
            double nowMs = Stopwatch.GetTimestamp() * QpcTicksToMs;

            // If no frame arrived for >2s, the process is idle / not rendering.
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
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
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
        {
            EVENT_TRACE_PROPERTIES* props = (EVENT_TRACE_PROPERTIES*)pBuf;
            props->Wnode.BufferSize = propsSize;
            props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);
            _ = ControlTraceW(0, name, props, EventTraceControlStop);
        }
    }

    public void Stop()
    {
        _isEtwActive = false;

        if (_traceHandle != InvalidProcessTraceHandle)
        {
            _ = CloseTrace(_traceHandle);
            _traceHandle = InvalidProcessTraceHandle;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        public fixed char StandardName[32];
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        public fixed char DaylightName[32];
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public fixed byte Header[48];
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_LOGFILEW
    {
        public char* LogFileName;
        public char* LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public delegate* unmanaged<EVENT_RECORD*, void> EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint StartTraceW(out ulong traceHandle, string instanceName, EVENT_TRACE_PROPERTIES* properties);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ControlTraceW(ulong traceHandle, string instanceName, EVENT_TRACE_PROPERTIES* properties, uint controlCode);

    [LibraryImport("advapi32.dll")]
    private static partial uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logFile);

    [LibraryImport("advapi32.dll")]
    private static partial uint ProcessTrace(ulong* handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [LibraryImport("advapi32.dll")]
    private static partial uint CloseTrace(ulong traceHandle);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
