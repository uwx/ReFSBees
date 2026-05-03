namespace ReFSBees;

public sealed class DuplicateResolver(IVolumeHandle volume, IHashTable hashTable) : IDuplicateResolver
{
    private static readonly ThreadLocal<(byte[], byte[])> _4kClusterBuf = new(static () => (new byte[4096], new byte[4096]));
    private static readonly ThreadLocal<(byte[], byte[])> _64kClusterBuf = new(static () => (new byte[65536], new byte[65536]));
    public DedupRequest? Resolve(HashEntry existing, HashEntry candidate)
    {
        var clusterSize = volume.ClusterSize;

        using var existingHandle = FileHelper.OpenById(volume.Handle, existing.FileId);
        using var candidateHandle = FileHelper.OpenById(volume.Handle, candidate.FileId);

        if (existingHandle is null || candidateHandle is null)
            return null;

        var existingSize = FileHelper.GetFileSize(existingHandle);
        var candidateSize = FileHelper.GetFileSize(candidateHandle);

        if (existingSize < 0 || candidateSize < 0)
            return null;

        // Verify the initial block match with content comparison
        var (buf1, buf2) = clusterSize switch
        {
            4096 => _4kClusterBuf.Value!,
            65536 => _64kClusterBuf.Value!,
            _ => (new byte[clusterSize], new byte[clusterSize])
        };

        if (!FileHelper.ReadBlock(existingHandle, buf1, existing.Offset) ||
            !FileHelper.ReadBlock(candidateHandle, buf2, candidate.Offset))
            return null;

        if (!buf1.AsSpan().SequenceEqual(buf2.AsSpan()))
            return null; // Hash collision, not a real match

        // Extend forward
        var matchStart = existing.Offset;
        var matchStartCand = candidate.Offset;
        var matchLength = (long)clusterSize;

        while (true)
        {
            var nextExisting = existing.Offset + matchLength;
            var nextCandidate = candidate.Offset + matchLength;

            if (nextExisting + clusterSize > existingSize || nextCandidate + clusterSize > candidateSize)
                break;

            if (!FileHelper.ReadBlock(existingHandle, buf1, nextExisting) ||
                !FileHelper.ReadBlock(candidateHandle, buf2, nextCandidate))
                break;

            if (!buf1.AsSpan().SequenceEqual(buf2.AsSpan()))
                break;

            matchLength += clusterSize;
        }

        // Extend backward
        while (matchStart > 0 && matchStartCand > 0)
        {
            var prevExisting = matchStart - clusterSize;
            var prevCandidate = matchStartCand - clusterSize;

            if (prevExisting < 0 || prevCandidate < 0)
                break;

            if (!FileHelper.ReadBlock(existingHandle, buf1, prevExisting) ||
                !FileHelper.ReadBlock(candidateHandle, buf2, prevCandidate))
                break;

            if (!buf1.AsSpan().SequenceEqual(buf2.AsSpan()))
                break;

            matchStart = prevExisting;
            matchStartCand = prevCandidate;
            matchLength += clusterSize;
        }

        // Promote the existing entry in the hash table (it produced a real match)
        hashTable.Promote(existing.Hash, existing.FileId, existing.Offset);

        // Canonical order: source = lower FileId (for lock ordering in DedupAgent)
        return existing.FileId.CompareTo(candidate.FileId) <= 0
            ? new DedupRequest(existing.FileId, candidate.FileId, matchStart, matchStartCand, matchLength)
            : new DedupRequest(candidate.FileId, existing.FileId, matchStartCand, matchStart, matchLength);
    }
}
