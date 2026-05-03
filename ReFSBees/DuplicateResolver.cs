namespace ReFSBees;

public sealed class DuplicateResolver : IDuplicateResolver
{
    private readonly IVolumeHandle _volume;
    private readonly IHashTable _hashTable;

    public DuplicateResolver(IVolumeHandle volume, IHashTable hashTable)
    {
        _volume = volume;
        _hashTable = hashTable;
    }

    public DedupRequest? Resolve(HashEntry existing, HashEntry candidate)
    {
        var clusterSize = _volume.ClusterSize;

        using var existingHandle = FileHelper.OpenById(_volume.Handle, existing.FileId);
        using var candidateHandle = FileHelper.OpenById(_volume.Handle, candidate.FileId);

        if (existingHandle is null || candidateHandle is null)
            return null;

        var existingSize = FileHelper.GetFileSize(existingHandle);
        var candidateSize = FileHelper.GetFileSize(candidateHandle);

        if (existingSize < 0 || candidateSize < 0)
            return null;

        // Verify the initial block match with content comparison
        var buf1 = new byte[clusterSize];
        var buf2 = new byte[clusterSize];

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
        _hashTable.Promote(existing.Hash, existing.FileId, existing.Offset);

        // Canonical order: source = lower FileId (for lock ordering in DedupAgent)
        if (existing.FileId.CompareTo(candidate.FileId) <= 0)
        {
            return new DedupRequest(existing.FileId, candidate.FileId, matchStart, matchStartCand, matchLength);
        }
        else
        {
            return new DedupRequest(candidate.FileId, existing.FileId, matchStartCand, matchStart, matchLength);
        }
    }
}
