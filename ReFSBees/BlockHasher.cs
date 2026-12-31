using System.Buffers;
using System.ComponentModel;
using System.IO.Hashing;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

public sealed class BlockHasher(IVolumeHandle volume, IHashTable hashTable) : IBlockHasher
{
    private const int ReadSize = 1024 * 1024;

    /// <summary>
    /// Files whose data is not plainly on this volume. Reading some of them would even recall it from remote storage.
    /// </summary>
    internal const FileAttributes SkippedAttributes =
        FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Encrypted
        | (FileAttributes)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_RECALL_ON_OPEN
        | (FileAttributes)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;

    public void HashFile(FILE_ID_128 fileId, DuplicateHandler onDuplicate, CancellationToken cancellationToken = default)
    {
        using var file = SharedFile.Open(volume.Handle, fileId, out var error);
        if (error != WIN32_ERROR.ERROR_SUCCESS)
            throw new Win32Exception((int)error);
        if (file is null)
            return;
        var handle = file.Handle;
        if ((File.GetAttributes(handle) & SkippedAttributes) != 0)
            return;

        // ReFS never shares a partly used last cluster: cloning one gives the target a private copy.
        var clusterSize = volume.ClusterSize;
        var length = RandomAccess.GetLength(handle) / clusterSize * clusterSize;
        if (length == 0)
            return;

        // Cloning requires equal integrity settings, so keep files that differ from ever matching.
        var seed = (long)FileHelper.GetChecksumAlgorithm(handle);

        var buffer = ArrayPool<byte>.Shared.Rent(ReadSize);
        try
        {
            var resumeAt = 0L;
            foreach (var range in FileHelper.QueryAllocatedRanges(handle, 0, length, clusterSize))
            {
                var offset = Math.Max(range.Start, resumeAt);
                while (offset < range.End)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    file.ThrowIfWanted();

                    var chunk = buffer.AsSpan(0, (int)Math.Min(ReadSize, range.End - offset));
                    if (!FileHelper.ReadExactly(handle, chunk, offset))
                        return; // truncated meanwhile

                    // A match may reach beyond the chunk, in which case reading continues after the match.
                    var chunkEnd = offset + chunk.Length;
                    var position = offset;
                    while (position < chunkEnd)
                    {
                        var block = chunk.Slice((int)(position - offset), clusterSize);
                        var next = position + clusterSize;

                        if (block.ContainsAnyExcept((byte)0))
                        {
                            var candidate = new HashEntry(XxHash64.HashToUInt64(block, seed), fileId, position);
                            var existing = hashTable.LookupOrInsert(candidate);
                            if (!existing.IsEmpty && existing != candidate)
                            {
                                resumeAt = onDuplicate(existing, candidate, file);
                                next = Math.Max(next, resumeAt);
                            }
                        }

                        position = next;
                    }
                    offset = position;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
