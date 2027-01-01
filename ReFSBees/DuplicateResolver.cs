using System.Buffers;
using System.ComponentModel;

namespace ReFSBees;

/// <param name="blockSize">Size of the blocks that are looked up; the cluster size by default.</param>
public sealed class DuplicateResolver(IVolumeHandle volume, int? blockSize = null) : IDuplicateResolver
{
    /// <summary>
    /// Longest region per request. Writers are locked out of both files while a request is executed,
    /// so this bounds how long they may be kept waiting.
    /// </summary>
    public const long MaxRegionSize = 16 * 1024 * 1024;

    private const int MinCompareSize = 64 * 1024;
    private const int MaxCompareSize = 1024 * 1024;

    public DedupRequest? Resolve(HashEntry existing, HashEntry candidate, SharedFile candidateFile, long floor = 0)
    {
        var clusterSize = volume.ClusterSize;
        var candidateHandle = candidateFile.Handle;
        using var existingFile = SharedFile.Open(volume.Handle, existing.FileId, out var error);
        if (FileHelper.IsTemporary((int)error))
            throw new Win32Exception((int)error); // try again later rather than forget the block
        if (existingFile is null)
            return null;
        var existingHandle = existingFile.Handle;

        // The hash depends on this, but it may have changed, or a new file may have got the ID of a deleted one.
        if (FileHelper.GetChecksumAlgorithm(existingHandle) != FileHelper.GetChecksumAlgorithm(candidateHandle))
            return null;

        var existingEnd = RandomAccess.GetLength(existingHandle) / clusterSize * clusterSize;
        var candidateEnd = RandomAccess.GetLength(candidateHandle) / clusterSize * clusterSize;

        var maxLength = MaxRegionSize;
        if (existing.FileId == candidate.FileId)
            maxLength = Math.Min(maxLength, Math.Abs(existing.Offset - candidate.Offset)); // regions must not overlap

        var maxForward = Math.Min(maxLength, Math.Min(existingEnd - existing.Offset, candidateEnd - candidate.Offset));
        var block = Math.Min(blockSize ?? clusterSize, candidateEnd - candidate.Offset); // the last one may be shorter
        if (maxForward <= 0 || maxForward < block)
            return null;

        var alreadyShared = Ranges.SamePhysical(
            FileHelper.GetExtents(existingHandle, existing.Offset, maxForward, clusterSize), existing.Offset,
            FileHelper.GetExtents(candidateHandle, candidate.Offset, maxForward, clusterSize), candidate.Offset,
            maxForward, clusterSize);
        if (alreadyShared is [{ Start: 0 } shared, ..] && shared.Length >= block)
            return new DedupRequest(
                existing.FileId, candidate.FileId, existing.Offset, candidate.Offset, shared.Length, AlreadyShared: true);

        var buffer1 = ArrayPool<byte>.Shared.Rent(MaxCompareSize);
        var buffer2 = ArrayPool<byte>.Shared.Rent(MaxCompareSize);
        try
        {
            var forward = 0L;
            for (var size = MinCompareSize; forward < maxForward; size = Math.Min(size * 2, MaxCompareSize))
            {
                existingFile.ThrowIfWanted();
                var chunkSize = (int)Math.Min(size, maxForward - forward);
                var a = buffer1.AsSpan(0, chunkSize);
                var b = buffer2.AsSpan(0, chunkSize);
                if (!FileHelper.ReadExactly(existingHandle, a, existing.Offset + forward)
                    || !FileHelper.ReadExactly(candidateHandle, b, candidate.Offset + forward))
                    break;

                var matching = a.CommonPrefixLength(b) / clusterSize * clusterSize;
                forward += matching;
                if (matching < chunkSize)
                    break;
            }

            if (forward < block)
                return null; // hash collision, or the existing file has changed

            var backward = 0L;
            var maxBackward = Math.Min(maxLength - forward, Math.Min(existing.Offset, candidate.Offset - floor));
            for (var size = MinCompareSize; backward < maxBackward; size = Math.Min(size * 2, MaxCompareSize))
            {
                existingFile.ThrowIfWanted();
                var chunkSize = (int)Math.Min(size, maxBackward - backward);
                var a = buffer1.AsSpan(0, chunkSize);
                var b = buffer2.AsSpan(0, chunkSize);
                if (!FileHelper.ReadExactly(existingHandle, a, existing.Offset - backward - chunkSize)
                    || !FileHelper.ReadExactly(candidateHandle, b, candidate.Offset - backward - chunkSize))
                    break;

                var start = chunkSize;
                while (start > 0 && a.Slice(start - clusterSize, clusterSize).SequenceEqual(b.Slice(start - clusterSize, clusterSize)))
                    start -= clusterSize;
                backward += chunkSize - start;
                if (start > 0)
                    break;
            }

            // A large block may begin before the floor. That part has just been cloned from
            // elsewhere, so do not clone it again from here.
            backward -= Math.Max(floor - candidate.Offset, 0);

            // The existing block is always the source. The other way round, blocks that were
            // already pointed at it would keep its clusters alive and nothing would be freed.
            return new DedupRequest(
                existing.FileId, candidate.FileId,
                existing.Offset - backward, candidate.Offset - backward, forward + backward);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer1);
            ArrayPool<byte>.Shared.Return(buffer2);
        }
    }
}
