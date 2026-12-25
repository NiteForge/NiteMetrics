using NiteMetrics.Core.Settings;
using NiteMetrics.Core.SharedMemory;
using Xunit;

namespace NiteMetrics.Tests;

public class CoreTests
{
    [Fact]
    public unsafe void SharedMemory_PublishAndRead_RoundTripsSnapshot()
    {
        string testMapName = $"NiteMetricsTest_{Guid.NewGuid():N}";
        using var publisher = new SharedMemoryPublisher(testMapName);

        NiteMetricsSnapshot input = default;
        input.TrackedProcessId = 4242;
        input.Fps = 144.5f;
        input.Fps1PercentLow = 98.2f;
        input.Fps0Point1PercentLow = 72.1f;
        input.FrameTimeMs = 6.92f;
        input.CpuUsage = 34.5f;
        input.CpuTemperature = 62.0f;
        input.CpuPower = 78.4f;
        input.GpuUsage = 97.0f;
        input.GpuTemperature = 68.5f;
        input.GpuPower = 312.0f;
        input.RamUsage = 51.2f;
        input.RamUsedGb = 16.4f;
        input.RamTotalGb = 32.0f;
        input.TelemetryFlags = TelemetryFlags.HasFps | TelemetryFlags.HasFpsLows |
                               TelemetryFlags.HasCpuUsage | TelemetryFlags.HasCpuTemp | TelemetryFlags.HasCpuPower |
                               TelemetryFlags.HasGpuUsage | TelemetryFlags.HasGpuTemp | TelemetryFlags.HasGpuPower |
                               TelemetryFlags.HasRamUsage | TelemetryFlags.IsEtwActive;

        NiteMetricsSnapshot.WriteUtf8(input.TrackedProcessName, "StarCitizen");
        NiteMetricsSnapshot.WriteUtf8(input.CpuName, "AMD Ryzen 9 9800X3D");
        NiteMetricsSnapshot.WriteUtf8(input.GpuName, "NVIDIA GeForce RTX 5080");

        publisher.Publish(ref input);

        Assert.True(SharedMemoryReader.TryRead(out NiteMetricsSnapshot output, mapName: testMapName));
        Assert.Equal(NiteMetricsSnapshot.ExpectedMagic, output.Magic);
        Assert.Equal(NiteMetricsSnapshot.CurrentVersion, output.Version);
        Assert.Equal(0u, output.Sequence & 1u);
        Assert.Equal(4242u, output.TrackedProcessId);
        Assert.Equal(144.5f, output.Fps);
        Assert.Equal(98.2f, output.Fps1PercentLow);
        Assert.Equal(72.1f, output.Fps0Point1PercentLow);
        Assert.Equal(68.5f, output.GpuTemperature);
        Assert.Equal("StarCitizen", NiteMetricsSnapshot.ReadUtf8(output.TrackedProcessName));
        Assert.Equal("AMD Ryzen 9 9800X3D", NiteMetricsSnapshot.ReadUtf8(output.CpuName));
        Assert.Equal("NVIDIA GeForce RTX 5080", NiteMetricsSnapshot.ReadUtf8(output.GpuName));
    }

    [Fact]
    public void Settings_SaveAndLoad_RoundTripsCleanly()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"nitemetrics_test_{Guid.NewGuid():N}.json");
        try
        {
            var settings = new NiteMetricsSettings
            {
                PollingIntervalMs = 500,
                EnableMotherboard = true,
                StartMinimized = false,
                CpuTempSensorId = "/amdcpu/0/temperature/2"
            };

            settings.Save(tempFile);
            NiteMetricsSettings loaded = NiteMetricsSettings.Load(tempFile);

            Assert.Equal(500, loaded.PollingIntervalMs);
            Assert.True(loaded.EnableMotherboard);
            Assert.False(loaded.StartMinimized);
            Assert.Equal("/amdcpu/0/temperature/2", loaded.CpuTempSensorId);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
