// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) gOOvER, LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Linq;
using Windows.Wdk;
using Windows.Wdk.System.SystemInformation;
using Windows.Win32.Foundation;
using Windows.Win32.System.WindowsProgramming;

namespace LibreHardwareMonitor.Hardware.Cpu;

internal sealed class CpuLoad
{
    private readonly double[] _threadLoads;
    private SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[] _perfBuffer = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[64];
    private long[] _idleTimes;
    private long[] _totalTimes;
    private long[] _newIdleTimes;
    private long[] _newTotalTimes;
    private double _totalLoad;

    public CpuLoad(CpuId[][] cpuid)
    {
        _threadLoads = new double[cpuid.Sum(x => x.Length)];
        _totalLoad = 0;

        try
        {
            if (TryReadWindowsTimes(ref _idleTimes, ref _totalTimes, out _))
                IsAvailable = true;
        }
        catch (Exception)
        {
            _idleTimes = null;
            _totalTimes = null;
        }
    }

    public bool IsAvailable { get; }

    private unsafe bool TryReadWindowsTimes(ref long[] idle, ref long[] total, out int count)
    {
        count = 0;
        uint returnSize = 0;

        while (true)
        {
            uint bufferBytes = (uint)(_perfBuffer.Length * sizeof(SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION));
            NTSTATUS status;

            fixed (SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION* pBuffer = _perfBuffer)
            {
                status = PInvoke.NtQuerySystemInformation(
                    SYSTEM_INFORMATION_CLASS.SystemProcessorPerformanceInformation,
                    pBuffer,
                    bufferBytes,
                    &returnSize);
            }

            if (status == NTSTATUS.STATUS_INFO_LENGTH_MISMATCH)
            {
                int requiredCount = Math.Max(_perfBuffer.Length * 2, (int)(returnSize / sizeof(SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION)) + 1);
                _perfBuffer = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[requiredCount];
                continue;
            }

            if (status != NTSTATUS.STATUS_SUCCESS)
                return false;

            count = (int)(returnSize / sizeof(SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION));
            break;
        }

        if (idle == null || idle.Length < count)
            idle = new long[count];

        if (total == null || total.Length < count)
            total = new long[count];

        for (int i = 0; i < count; i++)
        {
            idle[i] = _perfBuffer[i].IdleTime;
            total[i] = _perfBuffer[i].KernelTime + _perfBuffer[i].UserTime;
        }

        return true;
    }

    public double GetTotalLoad() => _totalLoad;

    public double GetThreadLoad(int thread) => _threadLoads[thread];

    public void Update()
    {
        if (_idleTimes == null || !TryReadWindowsTimes(ref _newIdleTimes, ref _newTotalTimes, out int sampleCount))
            return;

        const int minDiff = 100000;
        int compareCount = Math.Min(sampleCount, _totalTimes.Length);
        for (int i = 0; i < compareCount; i++)
        {
            if (_newTotalTimes[i] - _totalTimes[i] < minDiff)
                return;
        }

        double total = 0;
        int count = 0;
        int limit = Math.Min(_threadLoads.Length, Math.Min(_idleTimes.Length, sampleCount));

        for (int i = 0; i < limit; i++)
        {
            double idle = (_newIdleTimes[i] - _idleTimes[i]) / (double)(_newTotalTimes[i] - _totalTimes[i]);
            idle = Math.Clamp(idle, 0.0, 1.0);

            double load = 100.0 * (1.0 - idle);
            _threadLoads[i] = Math.Round(load, 2);
            total += idle;
            count++;
        }

        _totalLoad = count > 0
            ? Math.Round(Math.Clamp(1.0 - (total / count), 0.0, 1.0) * 100.0, 2)
            : 0;

        // Swap reusable buffers without allocating.
        (_idleTimes, _newIdleTimes) = (_newIdleTimes, _idleTimes);
        (_totalTimes, _newTotalTimes) = (_newTotalTimes, _totalTimes);
    }
}
