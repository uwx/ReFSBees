using System.IO.Hashing;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class BlockHasher : IBlockHasher
{
    private readonly IVolumeHandle _volume;
    private readonly IHashTable _hashTable;

    public BlockHasher(IVolumeHandle volume, IHashTable hashTable)
    {
        _volume = volume;
        _hashTable = hashTable;
    }

    public IEnumerable<(HashEntry Existing, HashEntry New)> HashFile(FileId128 fileId)
    {
        using var handle = FileHelper.OpenById(_volume.Handle, fileId);
        if (handle is null)
            yield break;

        var fileSize = FileHelper.GetFileSize(handle);
        if (fileSize <= 0)
            yield break;

        var clusterSize = _volume.ClusterSize;
        var buf = new byte[clusterSize];

        // Query allocated ranges to skip sparse holes
        var allocatedRanges = FileHelper.QueryAllocatedRanges(handle, 0, fileSize);
        if (allocatedRanges.Count == 0)
        {
            // Entirely sparse or couldn't query — fall back to sequential read
            allocatedRanges = [(0, fileSize)];
        }

        foreach (var (rangeOffset, rangeLength) in allocatedRanges)
        {
            // Align to cluster boundaries
            var start = (rangeOffset / clusterSize) * clusterSize;
            var end = rangeOffset + rangeLength;

            for (long offset = start; offset < end; offset += clusterSize)
            {
                var bytesRead = ReadBlock(handle, buf, offset);
                if (bytesRead < clusterSize)
                    break;

                // Skip all-zero blocks
                if (IsAllZero(buf.AsSpan(0, bytesRead)))
                    continue;

                var hash = XxHash64.HashToUInt64(buf.AsSpan(0, bytesRead));
                var newEntry = new HashEntry(hash, fileId, offset);

                // Check hash table for existing match
                var existing = _hashTable.Lookup(hash);
                if (!existing.IsEmpty && (existing.FileId != fileId || existing.Offset != offset))
                {
                    // Hash hit — potential duplicate
                    yield return (existing, newEntry);
                }

                // Insert into hash table (regardless of hit/miss)
                _hashTable.Insert(newEntry);
            }
        }
    }

    private static int ReadBlock(Microsoft.Win32.SafeHandles.SafeFileHandle handle, byte[] buffer, long offset)
    {
        unsafe
        {
            var overlapped = new System.Threading.NativeOverlapped
            {
                OffsetLow = (int)(offset & 0xFFFFFFFF),
                OffsetHigh = (int)(offset >> 32),
            };

            uint bytesRead;
            if (!ReadFile(handle, buffer.AsSpan(), &bytesRead, &overlapped))
                return 0;

            return (int)bytesRead;
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        // Check in 8-byte chunks for speed
        var longs = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(data);
        foreach (var v in longs)
        {
            if (v != 0) return false;
        }
        // Check remaining bytes
        for (int i = longs.Length * 8; i < data.Length; i++)
        {
            if (data[i] != 0) return false;
        }
        return true;
    }
}
