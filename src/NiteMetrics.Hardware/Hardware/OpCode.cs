// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) gOOvER, LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Windows.Win32;
using Windows.Win32.System.Memory;

namespace LibreHardwareMonitor.Hardware;

internal static class OpCode
{
    private static readonly object SyncRoot = new();

    public static CpuidDelegate CpuId;
    public static RdtscDelegate Rdtsc;

    private static IntPtr _codeBuffer;

    private static readonly byte[] Rdtsc64 =
    [
        0x0F,
        0x31, // rdtsc
        0x48,
        0xC1,
        0xE2,
        0x20, // shl rdx, 20h
        0x48,
        0x0B,
        0xC2, // or rax, rdx
        0xC3  // ret
    ];

    public delegate bool CpuidDelegate(uint index, uint ecxValue, out uint eax, out uint ebx, out uint ecx, out uint edx);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate ulong RdtscDelegate();

    private static bool NativeCpuId(uint index, uint ecxValue, out uint eax, out uint ebx, out uint ecx, out uint edx)
    {
        if (X86Base.IsSupported)
        {
            (int a, int b, int c, int d) = X86Base.CpuId((int)index, (int)ecxValue);
            eax = unchecked((uint)a);
            ebx = unchecked((uint)b);
            ecx = unchecked((uint)c);
            edx = unchecked((uint)d);
            return true;
        }

        eax = ebx = ecx = edx = 0;
        return false;
    }

    public static unsafe void Open()
    {
        lock (SyncRoot)
        {
            CpuId = NativeCpuId;

            if (_codeBuffer != IntPtr.Zero)
                return;

            // Strict W^X allocation: allocate RW, write code, then transition to RX (never RWX).
            void* buffer = PInvoke.VirtualAlloc(
                null,
                (UIntPtr)Rdtsc64.Length,
                VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT | VIRTUAL_ALLOCATION_TYPE.MEM_RESERVE,
                PAGE_PROTECTION_FLAGS.PAGE_READWRITE);

            if (buffer == null)
                throw new InvalidOperationException("Could not allocate the RDTSC instruction buffer.");

            try
            {
                Marshal.Copy(Rdtsc64, 0, (IntPtr)buffer, Rdtsc64.Length);

                if (!PInvoke.VirtualProtect(buffer, (UIntPtr)Rdtsc64.Length, PAGE_PROTECTION_FLAGS.PAGE_EXECUTE_READ, out _))
                    throw new InvalidOperationException("Could not apply W^X RX protection to the RDTSC instruction buffer.");

                _codeBuffer = (IntPtr)buffer;
                Rdtsc = Marshal.GetDelegateForFunctionPointer<RdtscDelegate>(_codeBuffer);
            }
            catch
            {
                PInvoke.VirtualFree(buffer, UIntPtr.Zero, VIRTUAL_FREE_TYPE.MEM_RELEASE);
                throw;
            }
        }
    }

    public static unsafe void Close()
    {
        lock (SyncRoot)
        {
            Rdtsc = null;
            CpuId = null;

            IntPtr buffer = _codeBuffer;
            _codeBuffer = IntPtr.Zero;

            if (buffer == IntPtr.Zero)
                return;

            PInvoke.VirtualFree((void*)buffer, UIntPtr.Zero, VIRTUAL_FREE_TYPE.MEM_RELEASE);
        }
    }
}
