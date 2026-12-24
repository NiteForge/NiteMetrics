using System;
using System.Buffers;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PInvoke = Windows.Win32.PInvoke;

namespace LibreHardwareMonitor.KernelDriver.PawnIo;

public sealed class PawnIo : IDisposable
{
    private const uint DEVICE_TYPE = 41394u << 16;
    private const int FN_NAME_LENGTH = 32;
    private const uint IOCTL_PIO_EXECUTE_FN = 0x841 << 2;
    private const uint IOCTL_PIO_LOAD_BINARY = 0x821 << 2;
    private const int StackAllocThresholdBytes = 256;

    private readonly SafeFileHandle _handle;

    private static Version GetInstalledVersion()
    {
        using RegistryKey subKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");

        if (Version.TryParse(subKey?.GetValue("DisplayVersion") as string, out Version version))
        {
            return version;
        }

        using RegistryKey registryKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey subKeyWow64 = registryKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");

        return Version.TryParse(subKeyWow64?.GetValue("DisplayVersion") as string, out version) ? version : null;
    }

    private PawnIo(SafeFileHandle handle) => _handle = handle;

    public static bool IsInstalled => Version is not null;

    public static Version Version => GetInstalledVersion();

    public bool IsLoaded => _handle is { IsInvalid: false, IsClosed: false };

    public void Close() => Dispose();

    public void Dispose()
    {
        _handle?.Dispose();
    }

    public long[] Execute(string name, long[] input, int outLength)
    {
        long[] result = new long[outLength];
        if (!IsLoaded)
            return result;

        int hr = ExecuteHr(name, input, (uint)input.Length, result, (uint)outLength, out uint returnSize);
        if (hr == 0 && returnSize < (uint)outLength)
        {
            Array.Resize(ref result, (int)returnSize);
        }

        return result;
    }

    public unsafe int ExecuteHr(string name, long[] inBuffer, uint inSize, long[] outBuffer, uint outSize, out uint returnSize)
    {
        if (inBuffer.Length < inSize)
            throw new ArgumentOutOfRangeException(nameof(inSize));

        if (outBuffer.Length < outSize)
            throw new ArgumentOutOfRangeException(nameof(outSize));

        if (!IsLoaded)
        {
            returnSize = 0;
            return unchecked((int)0x80070006); // HRESULT_FROM_WIN32(ERROR_INVALID_HANDLE)
        }

        int inputByteCount = checked((int)inSize * sizeof(long));
        int totalInputBytes = checked(FN_NAME_LENGTH + inputByteCount);
        int totalOutputBytes = checked((int)outSize * sizeof(long));

        byte[] rentedInput = null;
        byte[] rentedOutput = null;

        Span<byte> inputSpan = totalInputBytes <= StackAllocThresholdBytes
            ? stackalloc byte[totalInputBytes]
            : (rentedInput = ArrayPool<byte>.Shared.Rent(totalInputBytes)).AsSpan(0, totalInputBytes);

        Span<byte> outputSpan = totalOutputBytes <= StackAllocThresholdBytes
            ? stackalloc byte[Math.Max(1, totalOutputBytes)]
            : (rentedOutput = ArrayPool<byte>.Shared.Rent(totalOutputBytes)).AsSpan(0, totalOutputBytes);

        bool refAdded = false;
        try
        {
            inputSpan.Slice(0, FN_NAME_LENGTH).Clear();
            ReadOnlySpan<char> nameSpan = name.AsSpan(0, Math.Min(FN_NAME_LENGTH - 1, name.Length));
            Encoding.ASCII.GetBytes(nameSpan, inputSpan.Slice(0, FN_NAME_LENGTH - 1));

            if (inputByteCount > 0)
            {
                MemoryMarshal.AsBytes(inBuffer.AsSpan(0, (int)inSize)).CopyTo(inputSpan.Slice(FN_NAME_LENGTH));
            }

            _handle.DangerousAddRef(ref refAdded);

            uint read = 0;
            fixed (byte* pIn = inputSpan, pOut = outputSpan)
            {
                if (PInvoke.DeviceIoControl(
                    (HANDLE)_handle.DangerousGetHandle(),
                    (uint)ControlCode.Execute,
                    pIn,
                    (uint)totalInputBytes,
                    totalOutputBytes > 0 ? pOut : null,
                    (uint)totalOutputBytes,
                    &read,
                    null))
                {
                    int bytesToCopy = Math.Min((int)read, outBuffer.Length * sizeof(long));
                    if (bytesToCopy > 0)
                    {
                        outputSpan.Slice(0, bytesToCopy).CopyTo(MemoryMarshal.AsBytes(outBuffer.AsSpan()));
                    }

                    returnSize = read / sizeof(long);
                    return 0;
                }
            }

            returnSize = 0;
            return PInvoke.HRESULT_FROM_WIN32((WIN32_ERROR)Marshal.GetLastWin32Error());
        }
        finally
        {
            if (refAdded)
                _handle.DangerousRelease();

            if (rentedInput != null)
                ArrayPool<byte>.Shared.Return(rentedInput);

            if (rentedOutput != null)
                ArrayPool<byte>.Shared.Return(rentedOutput);
        }
    }

    public static bool CanOpenDevice()
    {
        if (Software.OperatingSystem.IsUnix)
            return false;

        using SafeFileHandle handle = OpenDevice();
        return !handle.IsInvalid;
    }

    private static SafeFileHandle OpenDevice() =>
        PInvoke.CreateFile(@"\\?\GLOBALROOT\Device\PawnIO",
                           (uint)FileAccess.ReadWrite,
                           FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
                           null,
                           FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                           FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL);

    internal static unsafe PawnIo LoadModuleFromResource(Assembly assembly, string resourceName)
    {
        SafeFileHandle handle = OpenDevice();

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return new PawnIo(null);
        }

        byte[] bin;
        try
        {
            using (Stream stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    handle.Dispose();
                    return new PawnIo(null);
                }

                using MemoryStream memory = new();
                stream.CopyTo(memory);
                bin = memory.ToArray();
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        fixed (byte* pIn = bin)
        {
            if (PInvoke.DeviceIoControl((HANDLE)handle.DangerousGetHandle(), (uint)ControlCode.LoadBinary, pIn, (uint)bin.Length, null, 0u, null, null))
                return new PawnIo(handle);
        }

        handle.Dispose();
        return new PawnIo(null);
    }

    private enum ControlCode : uint
    {
        LoadBinary = DEVICE_TYPE | IOCTL_PIO_LOAD_BINARY,
        Execute = DEVICE_TYPE | IOCTL_PIO_EXECUTE_FN
    }
}
