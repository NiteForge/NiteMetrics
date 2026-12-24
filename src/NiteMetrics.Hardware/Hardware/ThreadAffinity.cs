// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) gOOvER, LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.SystemInformation;

namespace LibreHardwareMonitor.Hardware;

internal static class ThreadAffinity
{
    static ThreadAffinity()
    {
        ProcessorGroupCount = PInvoke.GetActiveProcessorGroupCount();
        if (ProcessorGroupCount < 1)
            ProcessorGroupCount = 1;
    }

    public static int ProcessorGroupCount { get; }

    public static unsafe GroupAffinity Set(GroupAffinity affinity)
    {
        if (affinity == GroupAffinity.Undefined)
            return GroupAffinity.Undefined;

        var groupAffinity = new GROUP_AFFINITY { Group = affinity.Group, Mask = (UIntPtr)affinity.Mask };
        GROUP_AFFINITY previousGroupAffinity = new();

        IntPtr currentThread = PInvoke.GetCurrentThread();

        return PInvoke.SetThreadGroupAffinity(new HANDLE(currentThread), &groupAffinity, &previousGroupAffinity)
            ? new GroupAffinity(previousGroupAffinity.Group, previousGroupAffinity.Mask)
            : GroupAffinity.Undefined;
    }
}
