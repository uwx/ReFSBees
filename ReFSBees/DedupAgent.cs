using System.Buffers;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;

namespace ReFSBees;

/// <param name="minDedupSize">Smallest number of bytes worth cloning, unless they make up a whole file.</param>
public sealed class DedupAgent(IVolumeHandle volume, long minDedupSize = 0) : IDedupAgent
{
    private const int CompareSize = 1024 * 1024;

    // Requests run one at a time: two at once could lock each other out of a shared file.
    private readonly Lock _gate = new();
    private long _bytesDeduplicated;
    private long _operationsPerformed;
    private long _errorsEncountered;

    public long BytesDeduplicated => Interlocked.Read(ref _bytesDeduplicated);
    public long OperationsPerformed => Interlocked.Read(ref _operationsPerformed);
    public long ErrorsEncountered => Interlocked.Read(ref _errorsEncountered);

    public DedupOutcome Deduplicate(DedupRequest request)
    {
        lock (_gate)
        {
            // FSCTL_DUPLICATE_EXTENTS_TO_FILE does not compare, so nobody may write to either file between
            // the comparison and the clone. Byte-range locks do not stop writes through mapped views;
            // denying write sharing does, because opening fails while a writable view exists.
            using var dest = ExclusiveFile.Open(volume.Handle, request.DestFileId, write: true);
            if (dest is null)
                return DedupOutcome.InUse;

            if (request.SourceFileId == request.DestFileId)
                return Deduplicate(request, dest, dest, canPunchSource: true);

            using (var source = ExclusiveFile.Open(volume.Handle, request.SourceFileId))
            {
                if (source is null)
                    return DedupOutcome.InUse;
                if (Compare(source.Handle, dest.Handle, request).PunchSource.Count == 0)
                    return Deduplicate(request, source, dest, canPunchSource: false);
            }

            // Opening for writing shuts out readers that do not share write access, so only do it when needed.
            using var writableSource = ExclusiveFile.Open(volume.Handle, request.SourceFileId, write: true);
            return writableSource is null
                ? DedupOutcome.InUse
                : Deduplicate(request, writableSource, dest, canPunchSource: true);
        }
    }

    /// <summary>What to do to the parts of a region, relative to its start.</summary>
    private readonly record struct Layout(List<ByteRange> ToClone, List<ByteRange> PunchDest, List<ByteRange> PunchSource);

    private Layout Compare(SafeFileHandle source, SafeFileHandle dest, DedupRequest request)
    {
        var clusterSize = volume.ClusterSize;
        var length = request.Length;
        var sourceData = FileHelper.QueryAllocatedRanges(source, request.SourceOffset, length, clusterSize);
        var destData = FileHelper.QueryAllocatedRanges(dest, request.DestOffset, length, clusterSize);
        var shared = Ranges.SamePhysical(
            FileHelper.GetExtents(source, request.SourceOffset, length, clusterSize), request.SourceOffset,
            FileHelper.GetExtents(dest, request.DestOffset, length, clusterSize), request.DestOffset,
            length, clusterSize);

        return new Layout(
            ToClone: Ranges.Intersect(Ranges.Intersect(sourceData, destData), Ranges.Complement(shared, length)),
            PunchDest: Ranges.Intersect(destData, Ranges.Complement(sourceData, length)),
            PunchSource: Ranges.Intersect(sourceData, Ranges.Complement(destData, length)));
    }

    private DedupOutcome Deduplicate(DedupRequest request, ExclusiveFile sourceFile, ExclusiveFile destFile, bool canPunchSource)
    {
        var (source, dest) = (sourceFile.Handle, destFile.Handle);
        var clusterSize = volume.ClusterSize;
        var layout = Compare(source, dest, request);
        var punchSource = canPunchSource ? layout.PunchSource : [];

        var freed = layout.ToClone.Sum(static r => r.Length)
                    + layout.PunchDest.Sum(static r => r.Length)
                    + punchSource.Sum(static r => r.Length);
        if (freed == 0)
            return DedupOutcome.Shared;

        var coversFile = request.Length == RandomAccess.GetLength(dest) / clusterSize * clusterSize;
        if (freed < minDedupSize && !coversFile)
            return DedupOutcome.Skipped;

        if (Verify(sourceFile, destFile, request) is { } failure)
            return failure;

        try
        {
            // Where one file has a hole and the other has zeros, make both a hole.
            Punch(dest, request.DestOffset, layout.PunchDest);
            Punch(source, request.SourceOffset, punchSource);

            // ReFS cannot clone from a sparse file to a non-sparse one.
            if (layout.ToClone.Count > 0 && IsSparse(source) && !IsSparse(dest))
                FileHelper.SetSparse(dest);
        }
        catch (Win32Exception ex)
        {
            ReportError(request, ex.NativeErrorCode);
            return DedupOutcome.Skipped;
        }

        foreach (var range in layout.ToClone)
        {
            if (sourceFile.IsWanted || destFile.IsWanted)
                return DedupOutcome.InUse;

            var error = FileHelper.CloneRange(
                source, request.SourceOffset + range.Start, dest, request.DestOffset + range.Start, range.Length);
            if (error == WIN32_ERROR.ERROR_BLOCK_TOO_MANY_REFERENCES)
                return DedupOutcome.SourceFull;
            if (error != WIN32_ERROR.ERROR_SUCCESS)
            {
                ReportError(request, (int)error);
                return DedupOutcome.Skipped;
            }

            Interlocked.Increment(ref _operationsPerformed);
            Interlocked.Add(ref _bytesDeduplicated, range.Length);
        }

        return DedupOutcome.Shared;
    }

    private static bool IsSparse(SafeFileHandle handle) => (File.GetAttributes(handle) & FileAttributes.SparseFile) != 0;

    private void Punch(SafeFileHandle handle, long offset, List<ByteRange> ranges)
    {
        if (ranges.Count == 0)
            return;

        if (!IsSparse(handle))
            FileHelper.SetSparse(handle);
        foreach (var range in ranges)
        {
            FileHelper.SetZeroData(handle, offset + range.Start, range.Length);
            Interlocked.Add(ref _bytesDeduplicated, range.Length);
        }
    }

    /// <summary>Compare the regions. Returns null if they match, or else the outcome of the request.</summary>
    private static DedupOutcome? Verify(ExclusiveFile source, ExclusiveFile dest, DedupRequest request)
    {
        var buffer1 = ArrayPool<byte>.Shared.Rent(CompareSize);
        var buffer2 = ArrayPool<byte>.Shared.Rent(CompareSize);
        try
        {
            for (long offset = 0; offset < request.Length; offset += CompareSize)
            {
                if (source.IsWanted || dest.IsWanted)
                    return DedupOutcome.InUse;

                var size = (int)Math.Min(CompareSize, request.Length - offset);
                var a = buffer1.AsSpan(0, size);
                var b = buffer2.AsSpan(0, size);
                if (!FileHelper.ReadExactly(source.Handle, a, request.SourceOffset + offset)
                    || !FileHelper.ReadExactly(dest.Handle, b, request.DestOffset + offset)
                    || !a.SequenceEqual(b))
                    return DedupOutcome.Skipped;
            }
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer1);
            ArrayPool<byte>.Shared.Return(buffer2);
        }
    }

    private void ReportError(DedupRequest request, int error)
    {
        Interlocked.Increment(ref _errorsEncountered);
        Console.Error.WriteLine(
            $"Cannot clone {request.Length} bytes from {request.SourceFileId}+{request.SourceOffset} " +
            $"to {request.DestFileId}+{request.DestOffset}: {new Win32Exception(error).Message}");
    }
}
