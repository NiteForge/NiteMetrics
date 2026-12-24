// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) gOOvER, LibreHardwareMonitor and Contributors.
// All Rights Reserved.

namespace LibreHardwareMonitor.Software;

/// <summary>
/// Compile-time OS constants for Windows x64 (.NET 10), enabling JIT/R2R dead-code elimination.
/// </summary>
public static class OperatingSystem
{
    public const bool Is64Bit = true;
    public const bool IsUnix = false;
    public const bool IsWindows8OrGreater = true;
}
