using System.Runtime.InteropServices;
using System.Text;

namespace NiteMetrics.Core.SharedMemory;

[Flags]
public enum TelemetryFlags : uint
{
    None = 0,
    HasFps = 1 << 0,
    HasFpsLows = 1 << 1,
    HasCpuUsage = 1 << 2,
    HasCpuTemp = 1 << 3,
    HasCpuPower = 1 << 4,
    HasGpuUsage = 1 << 5,
    HasGpuTemp = 1 << 6,
    HasGpuPower = 1 << 7,
    HasRamUsage = 1 << 8,
    IsEtwActive = 1 << 9,
    IsDriverActive = 1 << 10
}

/// <summary>
/// Fixed-size, blittable telemetry snapshot shared via Memory-Mapped File.
/// Uses a seqlock-style <see cref="Sequence"/> counter (odd = writing, even = consistent).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct NiteMetricsSnapshot
{
    public const string MapName = "NiteMetricsSharedMemory_v1";
    public const uint ExpectedMagic = 0x4E4D5452; // 'NMTR'
    public const uint CurrentVersion = 1;
    public const int NameBufferSize = 64;

    public uint Magic;
    public uint Version;
    public uint Sequence;
    public uint Flags;
    public long TimestampUtcTicks;
    public uint TrackedProcessId;

    public float Fps;
    public float Fps1PercentLow;
    public float Fps0Point1PercentLow;
    public float FrameTimeMs;

    public float CpuUsage;
    public float CpuTemperature;
    public float CpuPower;

    public float GpuUsage;
    public float GpuTemperature;
    public float GpuPower;

    public float RamUsage;
    public float RamUsedGb;
    public float RamTotalGb;

    public fixed byte TrackedProcessName[NameBufferSize];
    public fixed byte CpuName[NameBufferSize];
    public fixed byte GpuName[NameBufferSize];

    public TelemetryFlags TelemetryFlags
    {
        readonly get => (TelemetryFlags)Flags;
        set => Flags = (uint)value;
    }

    public static void WriteUtf8(byte* destination, string? value)
    {
        Span<byte> dest = new(destination, NameBufferSize);
        dest.Clear();
        if (string.IsNullOrEmpty(value))
            return;

        int written = Encoding.UTF8.GetBytes(value.AsSpan(), dest.Slice(0, NameBufferSize - 1));
        dest[written] = 0;
    }

    public static string ReadUtf8(byte* source)
    {
        ReadOnlySpan<byte> span = new(source, NameBufferSize);
        int nullIdx = span.IndexOf((byte)0);
        if (nullIdx >= 0)
            span = span.Slice(0, nullIdx);

        return span.IsEmpty ? string.Empty : Encoding.UTF8.GetString(span);
    }
}
