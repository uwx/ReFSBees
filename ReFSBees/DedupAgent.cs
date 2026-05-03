using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class DedupAgent : IDedupAgent
{
    private readonly IVolumeHandle _volume;
    private long _bytesDeduplicated;
    private int _operationsPerformed;
    private int _errorsEncountered;

    public long BytesDeduplicated => _bytesDeduplicated;
    public int OperationsPerformed => _operationsPerformed;
    public int ErrorsEncountered => _errorsEncountered;

    // 4 GB max per block clone operation
    private const long MaxCloneSize = 4L * 1024 * 1024 * 1024 - 4096;

    public DedupAgent(IVolumeHandle volume)
    {
        _volume = volume;
    }

    public bool Deduplicate(DedupRequest request)
    {
        var clusterSize = _volume.ClusterSize;

        // Open both files for reading + writing
        // Source file needs read access, dest needs read+write
        using var sourceHandle = FileHelper.OpenById(
            _volume.Handle, request.SourceFileId,
            (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE);

        using var destHandle = FileHelper.OpenById(
            _volume.Handle, request.DestFileId,
            (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE);

        if (sourceHandle is null || destHandle is null)
        {
            _errorsEncountered++;
            return false;
        }

        // Canonical lock ordering: source FileId < dest FileId (guaranteed by resolver)
        // Lock both regions exclusively
        if (!FileHelper.LockRange(sourceHandle, request.SourceOffset, request.Length))
        {
            _errorsEncountered++;
            return false;
        }

        try
        {
            if (!FileHelper.LockRange(destHandle, request.DestOffset, request.Length))
            {
                _errorsEncountered++;
                return false;
            }

            try
            {
                // Final content verification under locks
                if (!VerifyContentMatch(sourceHandle, destHandle, request))
                {
                    _errorsEncountered++;
                    return false;
                }

                // Reconcile sparse layouts before cloning
                ReconcileSparse(sourceHandle, destHandle, request);

                // Execute block clone(s) — split if larger than 4 GB
                var remaining = request.Length;
                var srcOffset = request.SourceOffset;
                var dstOffset = request.DestOffset;

                while (remaining > 0)
                {
                    var chunkSize = Math.Min(remaining, MaxCloneSize);
                    // Round down to cluster alignment
                    chunkSize = (chunkSize / clusterSize) * clusterSize;
                    if (chunkSize == 0) break;

                    if (!ExecuteClone(sourceHandle, destHandle, srcOffset, dstOffset, chunkSize))
                    {
                        _errorsEncountered++;
                        return false;
                    }

                    srcOffset += chunkSize;
                    dstOffset += chunkSize;
                    remaining -= chunkSize;
                    _bytesDeduplicated += chunkSize;
                    _operationsPerformed++;
                }

                return true;
            }
            finally
            {
                FileHelper.UnlockRange(destHandle, request.DestOffset, request.Length);
            }
        }
        finally
        {
            FileHelper.UnlockRange(sourceHandle, request.SourceOffset, request.Length);
        }
    }

    private bool VerifyContentMatch(
        Microsoft.Win32.SafeHandles.SafeFileHandle source,
        Microsoft.Win32.SafeHandles.SafeFileHandle dest,
        DedupRequest request)
    {
        var clusterSize = _volume.ClusterSize;
        var buf1 = new byte[clusterSize];
        var buf2 = new byte[clusterSize];

        for (long off = 0; off < request.Length; off += clusterSize)
        {
            if (!ReadBlock(source, buf1, request.SourceOffset + off) ||
                !ReadBlock(dest, buf2, request.DestOffset + off))
                return false;

            if (!buf1.AsSpan().SequenceEqual(buf2.AsSpan()))
                return false;
        }

        return true;
    }

    private void ReconcileSparse(
        Microsoft.Win32.SafeHandles.SafeFileHandle source,
        Microsoft.Win32.SafeHandles.SafeFileHandle dest,
        DedupRequest request)
    {
        var clusterSize = _volume.ClusterSize;
        var srcRanges = FileHelper.QueryAllocatedRanges(source, request.SourceOffset, request.Length);
        var destRanges = FileHelper.QueryAllocatedRanges(dest, request.DestOffset, request.Length);

        // Find ranges that are sparse in source but allocated in dest, and vice versa
        // We compute the union of all sparse holes and punch them in both files

        var srcHoles = ComputeHoles(srcRanges, request.SourceOffset, request.Length);
        var destHoles = ComputeHoles(destRanges, request.DestOffset, request.Length);

        // We need to map holes from source-space and dest-space into the match region
        // and punch holes in both files where either has a hole.

        // Convert source holes to relative offsets from match start
        foreach (var (holeOffset, holeLength) in srcHoles)
        {
            var relStart = holeOffset - request.SourceOffset;
            var alignedStart = ((relStart + clusterSize - 1) / clusterSize) * clusterSize;
            var alignedEnd = ((relStart + holeLength) / clusterSize) * clusterSize;
            if (alignedEnd <= alignedStart) continue;

            var alignedLength = alignedEnd - alignedStart;

            // Punch in dest if this region is allocated there
            var destAbsOffset = request.DestOffset + alignedStart;
            FileHelper.SetSparse(dest);
            FileHelper.SetZeroData(dest, destAbsOffset, alignedLength);
        }

        foreach (var (holeOffset, holeLength) in destHoles)
        {
            var relStart = holeOffset - request.DestOffset;
            var alignedStart = ((relStart + clusterSize - 1) / clusterSize) * clusterSize;
            var alignedEnd = ((relStart + holeLength) / clusterSize) * clusterSize;
            if (alignedEnd <= alignedStart) continue;

            var alignedLength = alignedEnd - alignedStart;

            // Punch in source if this region is allocated there
            var srcAbsOffset = request.SourceOffset + alignedStart;
            FileHelper.SetSparse(source);
            FileHelper.SetZeroData(source, srcAbsOffset, alignedLength);
        }
    }

    private static List<(long Offset, long Length)> ComputeHoles(
        List<(long Offset, long Length)> allocatedRanges,
        long regionStart, long regionLength)
    {
        var holes = new List<(long, long)>();
        var current = regionStart;
        var regionEnd = regionStart + regionLength;

        foreach (var (offset, length) in allocatedRanges.OrderBy(r => r.Offset))
        {
            if (offset > current)
            {
                holes.Add((current, Math.Min(offset, regionEnd) - current));
            }
            current = Math.Max(current, offset + length);
        }

        if (current < regionEnd)
        {
            holes.Add((current, regionEnd - current));
        }

        return holes;
    }

    private bool ExecuteClone(
        Microsoft.Win32.SafeHandles.SafeFileHandle source,
        Microsoft.Win32.SafeHandles.SafeFileHandle dest,
        long srcOffset, long dstOffset, long length)
    {
        unsafe
        {
            // DUPLICATE_EXTENTS_DATA: FileHandle(8) + SourceFileOffset(8) + TargetFileOffset(8) + ByteCount(8) = 32
            var dupData = new DUPLICATE_EXTENTS_DATA
            {
                FileHandle = (HANDLE)source.DangerousGetHandle(),
                SourceFileOffset = srcOffset,
                TargetFileOffset = dstOffset,
                ByteCount = length,
            };

            uint bytesReturned;
            if (!DeviceIoControl(
                dest,
                FSCTL_DUPLICATE_EXTENTS_TO_FILE,
                &dupData, (uint)sizeof(DUPLICATE_EXTENTS_DATA),
                null, 0,
                &bytesReturned,
                null))
            {
                var err = Marshal.GetLastPInvokeError();
                Console.Error.WriteLine($"  FSCTL_DUPLICATE_EXTENTS_TO_FILE failed: {err}");
                return false;
            }

            return true;
        }
    }

    private static bool ReadBlock(Microsoft.Win32.SafeHandles.SafeFileHandle handle, byte[] buffer, long offset)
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
                return false;

            return bytesRead == buffer.Length;
        }
    }
}
