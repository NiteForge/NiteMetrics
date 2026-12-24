using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NiteMetrics.Core.SharedMemory;

/// <summary>
/// Publishes <see cref="NiteMetricsSnapshot"/> into a Windows Memory-Mapped File
/// with an explicit DACL granting Read access to Authenticated Users so non-elevated
/// Playnite plugins can read telemetry while NiteMetrics runs elevated.
/// </summary>
public sealed class SharedMemoryPublisher : IDisposable
{
    private const uint PageReadWrite = 0x04;
    private const uint SddlRevision1 = 1;
    // Administrators: Generic All; Authenticated Users: Generic Read; Current User (Owner): Generic All
    private const string SectionSddl = "D:(A;;GA;;;BA)(A;;GA;;;OW)(A;;GR;;;AU)";

    private readonly IntPtr _sectionHandle;
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private uint _sequence;
    private bool _disposed;

    public SharedMemoryPublisher()
    {
        int capacity = Marshal.SizeOf<NiteMetricsSnapshot>();

        IntPtr securityDescriptor = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                SectionSddl, SddlRevision1, out securityDescriptor, out _))
            {
                // Fallback to default security if SDDL conversion fails.
                _mmf = MemoryMappedFile.CreateOrOpen(
                    NiteMetricsSnapshot.MapName,
                    capacity,
                    MemoryMappedFileAccess.ReadWrite);
                _sectionHandle = IntPtr.Zero;
            }
            else
            {
                var sa = new SECURITY_ATTRIBUTES
                {
                    nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    lpSecurityDescriptor = securityDescriptor,
                    bInheritHandle = false
                };

                IntPtr rawHandle = CreateFileMappingW(
                    new IntPtr(-1), // INVALID_HANDLE_VALUE (pagefile-backed)
                    ref sa,
                    PageReadWrite,
                    0,
                    (uint)capacity,
                    NiteMetricsSnapshot.MapName);

                if (rawHandle == IntPtr.Zero)
                {
                    // Fallback to standard CreateOrOpen
                    _mmf = MemoryMappedFile.CreateOrOpen(
                        NiteMetricsSnapshot.MapName,
                        capacity,
                        MemoryMappedFileAccess.ReadWrite);
                    _sectionHandle = IntPtr.Zero;
                }
                else
                {
                    _sectionHandle = rawHandle;
                    _mmf = MemoryMappedFile.OpenExisting(
                        NiteMetricsSnapshot.MapName,
                        MemoryMappedFileRights.ReadWrite);
                }
            }
        }
        finally
        {
            if (securityDescriptor != IntPtr.Zero)
                LocalFree(securityDescriptor);
        }

        _accessor = _mmf.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
    }

    public void Publish(ref NiteMetricsSnapshot snapshot)
    {
        if (_disposed)
            return;

        snapshot.Magic = NiteMetricsSnapshot.ExpectedMagic;
        snapshot.Version = NiteMetricsSnapshot.CurrentVersion;
        snapshot.TimestampUtcTicks = DateTime.UtcNow.Ticks;

        // Odd sequence signals write in progress.
        uint oddSeq = _sequence + 1;
        _accessor.Write(8, oddSeq);
        Thread.MemoryBarrier();

        snapshot.Sequence = oddSeq;
        _accessor.Write(0, ref snapshot);
        Thread.MemoryBarrier();

        // Even sequence signals consistent snapshot.
        _sequence = oddSeq + 1;
        _accessor.Write(8, _sequence);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _accessor.Dispose();
        _mmf.Dispose();
        if (_sectionHandle != IntPtr.Zero)
            CloseHandle(_sectionHandle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(
        IntPtr hFile,
        ref SECURITY_ATTRIBUTES lpFileMappingAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
