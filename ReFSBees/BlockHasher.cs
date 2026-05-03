using System.IO.Hashing;
using System.Runtime.CompilerServices;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

public sealed class BlockHasher(IVolumeHandle volume, IHashTable hashTable) : IBlockHasher
{
    private static readonly ThreadLocal<byte[]> _4kClusterBuf = new(static () => new byte[4096]);
    private static readonly ThreadLocal<byte[]> _64kClusterBuf = new(static () => new byte[65536]);
    public IEnumerable<(HashEntry Existing, HashEntry New)> HashFile(FILE_ID_128 fileId)
    {
        using var handle = FileHelper.OpenById(volume.Handle, fileId);
        if (handle is null)
            yield break;

        var fileSize = FileHelper.GetFileSize(handle);
        if (fileSize <= 0)
            yield break;

        var clusterSize = volume.ClusterSize;
        var buf = clusterSize switch
        {
            4096 => _4kClusterBuf.Value,
            65536 => _64kClusterBuf.Value,
            _ => new byte[clusterSize]
        };

        // Query allocated ranges to skip sparse holes
        var allocatedRanges = FileHelper.QueryAllocatedRanges(handle, 0, fileSize);

        // TODO improve the logic here to avoid the code duplication

        bool gotRange = false;
        foreach (var (rangeOffset, rangeLength) in allocatedRanges)
        {
            gotRange = true;
            
            // Align to cluster boundaries
            var start = (rangeOffset / clusterSize) * clusterSize;
            var end = rangeOffset + rangeLength;

            for (var offset = start; offset < end; offset += clusterSize)
            {
                if (!FileHelper.ReadBlock(handle, buf, offset))
                    break;

                // Skip all-zero blocks
                if (IsAllZero(buf))
                    continue;

                var hash = XxHash64.HashToUInt64(buf);
                var newEntry = new HashEntry(hash, fileId, offset);

                // Check hash table for existing match
                var existing = hashTable.Lookup(hash);
                if (!existing.IsEmpty && (existing.FileId != fileId || existing.Offset != offset))
                {
                    // Hash hit — potential duplicate
                    yield return (existing, newEntry);
                }

                // Insert into hash table (regardless of hit/miss)
                hashTable.Insert(newEntry);
            }
        }

        if (!gotRange)
        {
            // Entirely sparse or couldn't query - fall back to sequential read

            for (var offset = 0; offset < fileSize; offset += clusterSize)
            {
                if (!FileHelper.ReadBlock(handle, buf, offset))
                    break;

                // Skip all-zero blocks
                if (IsAllZero(buf))
                    continue;

                var hash = XxHash64.HashToUInt64(buf);
                var newEntry = new HashEntry(hash, fileId, offset);

                // Check hash table for existing match
                var existing = hashTable.Lookup(hash);
                if (!existing.IsEmpty && (existing.FileId != fileId || existing.Offset != offset))
                {
                    // Hash hit — potential duplicate
                    yield return (existing, newEntry);
                }

                // Insert into hash table (regardless of hit/miss)
                hashTable.Insert(newEntry);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        return !data.ContainsAnyExcept((byte)0);
    }
}
