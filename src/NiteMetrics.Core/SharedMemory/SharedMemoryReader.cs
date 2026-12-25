using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace NiteMetrics.Core.SharedMemory;

/// <summary>
/// Lock-free seqlock reader for <see cref="NiteMetricsSnapshot"/>.
/// </summary>
public static class SharedMemoryReader
{
    public static bool TryRead(out NiteMetricsSnapshot snapshot, int maxRetries = 4, string mapName = NiteMetricsSnapshot.MapName)
    {
        snapshot = default;
        try
        {
            using MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(
                mapName,
                MemoryMappedFileRights.Read);
            using MemoryMappedViewAccessor accessor = mmf.CreateViewAccessor(
                0,
                Marshal.SizeOf<NiteMetricsSnapshot>(),
                MemoryMappedFileAccess.Read);

            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                uint seq1 = accessor.ReadUInt32(8);
                if ((seq1 & 1) != 0)
                    continue; // Write in progress.

                Thread.MemoryBarrier();
                accessor.Read(0, out NiteMetricsSnapshot candidate);
                Thread.MemoryBarrier();

                uint seq2 = accessor.ReadUInt32(8);
                if (seq1 == seq2 &&
                    candidate.Magic == NiteMetricsSnapshot.ExpectedMagic &&
                    candidate.Version == NiteMetricsSnapshot.CurrentVersion)
                {
                    snapshot = candidate;
                    return true;
                }
            }
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch
        {
            return false;
        }

        return false;
    }
}
