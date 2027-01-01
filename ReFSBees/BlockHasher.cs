using System.Buffers;
using System.ComponentModel;
using System.IO.Hashing;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <param name="blockSize">Power of two from the cluster size, which is the default, to <see cref="MaxBlockSize"/>.</param>
public sealed class BlockHasher(IVolumeHandle volume, IHashTable hashTable, int? blockSize = null) : IBlockHasher
{
    public const int MaxBlockSize = 1024 * 1024;
    private const int ReadSize = MaxBlockSize;

    /// <summary>
    /// Files whose data is not plainly on this volume. Reading some of them would even recall it from remote storage.
    /// </summary>
    internal const FileAttributes SkippedAttributes =
        FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Encrypted
        | (FileAttributes)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_RECALL_ON_OPEN
        | (FileAttributes)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;

    private readonly int _blockSize = blockSize ?? volume.ClusterSize;
    private long _bytesRead;

    public long BytesRead => Interlocked.Read(ref _bytesRead);

    public long? HashFile(FILE_ID_128 fileId, long start, DuplicateHandler onDuplicate, CancellationToken pause = default)
    {
        using var file = SharedFile.Open(volume.Handle, fileId, out var error);
        if (error != WIN32_ERROR.ERROR_SUCCESS)
            throw new Win32Exception((int)error);
        if (file is null)
            return null;
        var handle = file.Handle;
        if ((File.GetAttributes(handle) & SkippedAttributes) != 0)
            return null;

        // ReFS never shares a partly used last cluster: cloning one gives the target a private copy.
        var clusterSize = volume.ClusterSize;
        var length = RandomAccess.GetLength(handle) / clusterSize * clusterSize;
        if (length == 0)
            return null;

        // Cloning requires equal integrity settings, so keep files that differ from ever matching.
        var seed = (long)FileHelper.GetChecksumAlgorithm(handle);

        var buffer = ArrayPool<byte>.Shared.Rent(ReadSize);
        try
        {
            // Blocks start at multiples of the block size in every file, wherever its holes are, or equal data would
            // be cut differently. Only the last one may be shorter.
            var position = AlignDown(start);
            foreach (var range in FileHelper.QueryAllocatedRanges(handle, 0, length, clusterSize))
            {
                position = Math.Max(position, AlignDown(range.Start));
                var end = Math.Min(AlignDown(range.End + _blockSize - 1), length);
                while (position < end)
                {
                    file.ThrowIfWanted();

                    var chunkStart = position;
                    var chunk = buffer.AsSpan(0, (int)Math.Min(ReadSize, end - chunkStart));
                    if (!FileHelper.ReadExactly(handle, chunk, chunkStart))
                        return null; // truncated meanwhile
                    Interlocked.Add(ref _bytesRead, chunk.Length);

                    // A match may reach beyond the chunk, in which case reading continues after the match.
                    while (position < chunkStart + chunk.Length)
                    {
                        var block = chunk[(int)(position - chunkStart)..];
                        block = block[..Math.Min(_blockSize, block.Length)];
                        var next = position + block.Length;

                        if (block.ContainsAnyExcept((byte)0))
                        {
                            var candidate = new HashEntry(XxHash64.HashToUInt64(block, seed), fileId, position);
                            var existing = hashTable.LookupOrInsert(candidate);
                            if (!existing.IsEmpty && existing != candidate)
                            {
                                var matchEnd = onDuplicate(existing, candidate, file);
                                next = Math.Max(next, matchEnd >= length ? length : AlignDown(matchEnd));
                            }
                        }

                        position = next;
                    }

                    // Only checked here, so that every call makes some progress.
                    if (pause.IsCancellationRequested && position < length)
                        return position;
                }
            }
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private long AlignDown(long offset) => offset - offset % _blockSize;
}
