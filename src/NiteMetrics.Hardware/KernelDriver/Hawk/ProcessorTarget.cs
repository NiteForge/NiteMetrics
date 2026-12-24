// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) gOOvER, Blacktempel, LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System.Numerics;
using BlackSharp.Driver.Interop.Structures;
using LibreHardwareMonitor.Hardware;
using Windows.Win32;

namespace LibreHardwareMonitor.KernelDriver.Hawk;

internal static class ProcessorTarget
{
    public static CPULogicalProcessorTarget Default { get; } = new(0, 0);

    public static bool TryForMsr(GroupAffinity affinity, out CPULogicalProcessorTarget target)
    {
        if (affinity != GroupAffinity.Undefined && affinity.Mask != 0)
        {
            target = FromAffinity(affinity);
            return true;
        }

        PInvoke.GetCurrentProcessorNumberEx(out var processor);
        target = new CPULogicalProcessorTarget(processor.Group, processor.Number);
        return true;
    }

    public static CPULogicalProcessorTarget FromAffinity(GroupAffinity affinity)
    {
        if (affinity == GroupAffinity.Undefined || affinity.Mask == 0)
            return Default;

        // .NET 10 hardware-intrinsic TZCNT instead of bit-shift loop.
        ushort number = (ushort)BitOperations.TrailingZeroCount(affinity.Mask);
        return new CPULogicalProcessorTarget(affinity.Group, number);
    }
}
