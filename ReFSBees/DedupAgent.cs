using System.Buffers;
using System.ComponentModel;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <param name="minDedupSize">Smallest number of bytes worth cloning, unless they make up a whole file.</param>
/// <param name="verify">Read regions back from disk after changing them.</param>
/// <param name="dryRun">Only count what would be done.</param>
/// <param name="log">Receives every change before it is made.</param>
/// <param name="ownChanges">Receives the journal records of the changes.</param>
/// <param name="tracker">Receives every clone.</param>
public sealed class DedupAgent(
    IVolumeHandle volume, long minDedupSize = 0, bool verify = false, bool dryRun = false, CloneLog? log = null,
    OwnChanges? ownChanges = null, CloneTracker? tracker = null) : IDedupAgent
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

    public DedupOutcome Deduplicate(DedupRequest request, SharedFile? destReader = null)
    {
        lock (_gate)
        {
            var operations = _operationsPerformed;
            var outcome = OpenAndDeduplicate(request, destReader);

            // Within the lock, so that the source cannot be cloned from elsewhere before this is known.
            var changed = _operationsPerformed != operations;
            if (changed || outcome == DedupOutcome.Shared)
                tracker?.Add(request, changed);
            return outcome;
        }
    }

    private DedupOutcome OpenAndDeduplicate(DedupRequest request, SharedFile? destReader)
    {
        // FSCTL_DUPLICATE_EXTENTS_TO_FILE does not compare, so nobody may write to either file between
        // the comparison and the clone. Byte-range locks do not stop writes through mapped views;
        // denying write sharing does, because opening fails while a writable view exists.
        using var dest = ExclusiveFile.Open(volume.Handle, request.DestFileId, write: !dryRun, ownChanges);
        if (dest is null)
            return DedupOutcome.InUse;

        if (request.SourceFileId == request.DestFileId)
            return Deduplicate(request, dest, dest, destReader, canPunchSource: true);

        using (var source = ExclusiveFile.Open(volume.Handle, request.SourceFileId))
        {
            if (source is null)
                return DedupOutcome.InUse;
            if (CompareLayout(source.Handle, dest.Handle, request).PunchSource.Count == 0)
                return Deduplicate(request, source, dest, destReader, canPunchSource: false);
        }

        // Opening for writing shuts out readers that do not share write access, so only do it when needed.
        using var writableSource = ExclusiveFile.Open(volume.Handle, request.SourceFileId, write: !dryRun, ownChanges);
        return writableSource is null
            ? DedupOutcome.InUse
            : Deduplicate(request, writableSource, dest, destReader, canPunchSource: true);
    }

    /// <summary>What to do to the parts of a region, relative to its start.</summary>
    private readonly record struct Layout(List<ByteRange> ToClone, List<ByteRange> PunchDest, List<ByteRange> PunchSource);

    private Layout CompareLayout(SafeFileHandle source, SafeFileHandle dest, DedupRequest request)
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

    private DedupOutcome Deduplicate(DedupRequest request, ExclusiveFile sourceFile, ExclusiveFile destFile, SharedFile? destReader, bool canPunchSource)
    {
        var (source, dest) = (sourceFile.Handle, destFile.Handle);
        var clusterSize = volume.ClusterSize;
        var layout = CompareLayout(source, dest, request);
        var punchSource = canPunchSource ? layout.PunchSource : [];

        var freed = layout.ToClone.Sum(static r => r.Length)
                    + layout.PunchDest.Sum(static r => r.Length)
                    + punchSource.Sum(static r => r.Length);
        if (freed == 0)
            return DedupOutcome.Shared;

        var coversFile = request.Length == RandomAccess.GetLength(dest) / clusterSize * clusterSize;
        if (freed < minDedupSize && !coversFile)
            return DedupOutcome.Skipped;

        var checksums = verify ? new List<UInt128>() : null;
        if (Compare(sourceFile, destFile, request, [.. layout.PunchDest, .. punchSource], checksums) is { } failure)
            return failure;

        try
        {
            return Apply(request, sourceFile, destFile, layout.ToClone, layout.PunchDest, punchSource);
        }
        finally
        {
            destReader?.RenewOplock();
            if (checksums is not null && !dryRun)
            {
                ReadBack(request.DestFileId, request.DestOffset, request.Length, checksums);
                if (punchSource.Count > 0)
                    ReadBack(request.SourceFileId, request.SourceOffset, request.Length, checksums);
            }
        }
    }

    private DedupOutcome Apply(
        DedupRequest request, ExclusiveFile sourceFile, ExclusiveFile destFile,
        List<ByteRange> toClone, List<ByteRange> punchDest, List<ByteRange> punchSource)
    {
        var (source, dest) = (sourceFile.Handle, destFile.Handle);
        try
        {
            // Where one file has a hole and the other has zeros, make both a hole.
            Punch(dest, request.DestOffset, punchDest);
            Punch(source, request.SourceOffset, punchSource);

            // ReFS cannot clone from a sparse file to a non-sparse one.
            if (!dryRun && toClone.Count > 0 && IsSparse(source) && !IsSparse(dest))
                FileHelper.SetSparse(dest);
        }
        catch (Win32Exception ex)
        {
            ReportError(request, ex.NativeErrorCode);
            return DedupOutcome.Skipped;
        }

        foreach (var range in toClone)
        {
            if (sourceFile.IsWanted || destFile.IsWanted)
                return DedupOutcome.InUse;

            log?.Write(
                dryRun ? "would clone" : "clone", range.Length,
                dest, request.DestOffset + range.Start, source, request.SourceOffset + range.Start);
            var error = dryRun ? WIN32_ERROR.ERROR_SUCCESS : FileHelper.CloneRange(
                source, request.SourceOffset + range.Start, dest, request.DestOffset + range.Start, range.Length);
            if (error != WIN32_ERROR.ERROR_SUCCESS)
                log?.Write($"failed ({error})", range.Length, dest, request.DestOffset + range.Start);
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

        if (!dryRun && !IsSparse(handle))
            FileHelper.SetSparse(handle);
        foreach (var range in ranges)
        {
            log?.Write(dryRun ? "would deallocate" : "deallocate", range.Length, handle, offset + range.Start);
            if (!dryRun)
                FileHelper.SetZeroData(handle, offset + range.Start, range.Length);
            Interlocked.Add(ref _bytesDeduplicated, range.Length);
        }
    }

    /// <summary>
    /// Compare the regions, and make sure that nothing but zeros is about to be punched out.
    /// Returns null if all is well, or else the outcome of the request.
    /// </summary>
    /// <param name="checksums">Receives a checksum for every <see cref="CompareSize"/> bytes.</param>
    private static DedupOutcome? Compare(
        ExclusiveFile source, ExclusiveFile dest, DedupRequest request, List<ByteRange> toPunch, List<UInt128>? checksums)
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

                foreach (var range in toPunch)
                {
                    var start = (int)Math.Clamp(range.Start - offset, 0, size);
                    var end = (int)Math.Clamp(range.End - offset, 0, size);
                    if (b[start..end].ContainsAnyExcept((byte)0))
                        return DedupOutcome.Skipped; // reported as a hole, but has data
                }

                checksums?.Add(XxHash128.HashToUInt128(b));
            }
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer1);
            ArrayPool<byte>.Shared.Return(buffer2);
        }
    }

    /// <summary>Make sure that a region on disk still has the content it had when it was compared.</summary>
    /// <exception cref="CorruptionException">It does not, or cannot be read.</exception>
    private unsafe void ReadBack(FILE_ID_128 fileId, long offset, long length, List<UInt128> checksums)
    {
        // Unbuffered, as the cache could hide a problem.
        using var handle = FileHelper.OpenById(
            volume.Handle, fileId, (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_NO_BUFFERING);
        if (handle is null)
            throw new CorruptionException($"File {fileId} cannot be opened to verify it after deduplication.");

        var buffer = NativeMemory.AlignedAlloc(CompareSize, 4096); // at least the sector size
        try
        {
            foreach (var expected in checksums)
            {
                var chunk = new Span<byte>(buffer, (int)Math.Min(CompareSize, length));
                if (!FileHelper.ReadExactly(handle, chunk, offset) || XxHash128.HashToUInt128(chunk) != expected)
                    throw new CorruptionException(
                        $"The content of file {fileId} ({FileHelper.GetPath(handle)}) has changed " +
                        $"between offsets {offset} and {offset + chunk.Length} while it was deduplicated.");
                offset += chunk.Length;
                length -= chunk.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CorruptionException(
                $"File {fileId} ({FileHelper.GetPath(handle)}) cannot be read after deduplication: {ex.Message}");
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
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
