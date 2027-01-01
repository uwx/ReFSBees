using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public static class FileHelper
{
    [ThreadStatic]
    private static ManualResetEvent? _ioctlCompleted;

    /// <summary>
    /// An event for OVERLAPPED.hEvent. The low bit keeps the completion away from the I/O completion port that
    /// RandomAccess binds overlapped handles to, which would not know what to do with it.
    /// </summary>
    internal static nint EventForOverlapped(ManualResetEvent completed)
        => completed.SafeWaitHandle.DangerousGetHandle() | 1;

    /// <summary>DeviceIoControl that waits for completion, for both synchronous and overlapped handles.</summary>
    private static unsafe WIN32_ERROR Control(
        SafeFileHandle handle, uint code, void* input, int inputSize, void* output, int outputSize, out uint bytesReturned)
    {
        var overlapped = new NativeOverlapped { EventHandle = EventForOverlapped(_ioctlCompleted ??= new(false)) };
        bytesReturned = 0;

        if (!DeviceIoControl(
                (HANDLE)handle.DangerousGetHandle(), code, input, (uint)inputSize, output, (uint)outputSize,
                null, &overlapped))
        {
            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            if (error is not (WIN32_ERROR.ERROR_IO_PENDING or WIN32_ERROR.ERROR_MORE_DATA))
                return error;
        }

        uint transferred;
        var success = GetOverlappedResult((HANDLE)handle.DangerousGetHandle(), &overlapped, &transferred, true);
        bytesReturned = transferred;
        return success ? WIN32_ERROR.ERROR_SUCCESS : (WIN32_ERROR)Marshal.GetLastPInvokeError();
    }

    private static unsafe void ControlOrThrow(
        SafeFileHandle handle, uint code, void* input, int inputSize, void* output = null, int outputSize = 0)
    {
        var error = Control(handle, code, input, inputSize, output, outputSize, out _);
        if (error != WIN32_ERROR.ERROR_SUCCESS)
            throw new Win32Exception((int)error);
    }

    internal static SafeFileHandle? OpenById(
        SafeFileHandle volumeHandle, FILE_ID_128 fileId, uint access, FILE_SHARE_MODE share,
        FILE_FLAGS_AND_ATTRIBUTES flags = 0)
        => OpenById(volumeHandle, fileId, access, share, flags, out _);

    /// <summary>
    /// Open a file or directory by ID for reading. If that fails, <paramref name="error"/> tells why;
    /// it is ERROR_SUCCESS if the file does not exist anymore.
    /// </summary>
    public static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FILE_ID_128 fileId, out WIN32_ERROR error)
    {
        var handle = OpenById(
            volumeHandle, fileId, (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE, 0, out error);
        error = IgnoreMissing(error);
        return handle;
    }

    /// <summary>Turns the errors for a file that does not exist anymore into ERROR_SUCCESS.</summary>
    internal static WIN32_ERROR IgnoreMissing(WIN32_ERROR error)
        => error is WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND
            or WIN32_ERROR.ERROR_INVALID_PARAMETER or WIN32_ERROR.ERROR_DELETE_PENDING
            or WIN32_ERROR.ERROR_ACCESS_DENIED // what ReFS returns for the ID of a deleted file
            ? WIN32_ERROR.ERROR_SUCCESS
            : error;

    /// <summary>Whether an error means that the file is in use, so that trying again later may help.</summary>
    public static bool IsTemporary(int error)
        => (WIN32_ERROR)error is WIN32_ERROR.ERROR_SHARING_VIOLATION or WIN32_ERROR.ERROR_LOCK_VIOLATION
            or WIN32_ERROR.ERROR_CANNOT_BREAK_OPLOCK or WIN32_ERROR.ERROR_OPLOCK_NOT_GRANTED;

    internal static SafeFileHandle? OpenById(
        SafeFileHandle volumeHandle, FILE_ID_128 fileId, uint access, FILE_SHARE_MODE share,
        FILE_FLAGS_AND_ATTRIBUTES flags, out WIN32_ERROR error)
    {
        var descriptor = new FILE_ID_DESCRIPTOR
        {
            dwSize = (uint)Unsafe.SizeOf<FILE_ID_DESCRIPTOR>(),
            Type = FILE_ID_TYPE.ExtendedFileIdType, // ReFS rejects 64-bit FileIdType
            Anonymous = new FILE_ID_DESCRIPTOR._Anonymous_e__Union { ExtendedFileId = fileId },
        };

        var handle = OpenFileById(
            volumeHandle, in descriptor, access, share, null,
            flags | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);
        error = handle.IsInvalid ? (WIN32_ERROR)Marshal.GetLastPInvokeError() : WIN32_ERROR.ERROR_SUCCESS;
        if (!handle.IsInvalid)
            return handle;

        handle.Dispose();
        return null;
    }

    public static FILE_ID_128 GetFileId(SafeFileHandle handle) => GetFileIdInfo(handle).FileId;

    /// <summary>The ID of a file, and the serial number of its volume.</summary>
    internal static unsafe FILE_ID_INFO GetFileIdInfo(SafeFileHandle handle)
    {
        FILE_ID_INFO info;
        if (!GetFileInformationByHandleEx(
                (HANDLE)handle.DangerousGetHandle(), FILE_INFO_BY_HANDLE_CLASS.FileIdInfo,
                &info, (uint)sizeof(FILE_ID_INFO)))
            throw new Win32Exception();

        return info;
    }

    /// <summary>The path of an open file, relative to its volume, or a placeholder if it cannot be determined.</summary>
    public static string GetPath(SafeFileHandle handle)
    {
        for (var size = 512; ;)
        {
            var buffer = new char[size];
            var length = (int)GetFinalPathNameByHandle(handle, buffer, GETFINALPATHNAMEBYHANDLE_FLAGS.VOLUME_NAME_NONE);
            if (length == 0)
                return "(unknown path)";
            if (length < size)
                return new string(buffer, 0, length);
            size = length + 1;
        }
    }

    /// <summary>
    /// The allocated parts of a cluster-aligned region, relative to its start.
    /// </summary>
    public static unsafe List<ByteRange> QueryAllocatedRanges(
        SafeFileHandle handle, long offset, long length, int clusterSize)
    {
        const int maxRanges = 256;
        var buffer = stackalloc FILE_ALLOCATED_RANGE_BUFFER[maxRanges];
        var result = new List<ByteRange>();
        var end = offset + length;
        var position = offset;

        while (position < end)
        {
            var query = new FILE_ALLOCATED_RANGE_BUFFER { FileOffset = position, Length = end - position };
            var error = Control(
                handle, FSCTL_QUERY_ALLOCATED_RANGES,
                &query, sizeof(FILE_ALLOCATED_RANGE_BUFFER),
                buffer, maxRanges * sizeof(FILE_ALLOCATED_RANGE_BUFFER), out var bytesReturned);
            if (error is not (WIN32_ERROR.ERROR_SUCCESS or WIN32_ERROR.ERROR_MORE_DATA))
                throw new Win32Exception((int)error);

            var count = (int)(bytesReturned / sizeof(FILE_ALLOCATED_RANGE_BUFFER));
            for (var i = 0; i < count; i++)
            {
                var rangeEnd = buffer[i].FileOffset + buffer[i].Length;
                var alignedStart = buffer[i].FileOffset / clusterSize * clusterSize;
                var alignedEnd = (rangeEnd + clusterSize - 1) / clusterSize * clusterSize;
                AddMerged(result, new ByteRange(
                    Math.Max(alignedStart, offset) - offset,
                    Math.Min(alignedEnd, end) - offset));
                position = rangeEnd;
            }

            if (error == WIN32_ERROR.ERROR_SUCCESS || count == 0)
                break;
        }

        return result;
    }

    private static void AddMerged(List<ByteRange> ranges, ByteRange range)
    {
        if (ranges.Count > 0 && ranges[^1].End >= range.Start)
            ranges[^1] = ranges[^1] with { End = Math.Max(ranges[^1].End, range.End) };
        else
            ranges.Add(range);
    }

    /// <summary>
    /// The clusters backing a region. Extents may reach beyond the region; data that has not been
    /// flushed or is stored in metadata has no clusters.
    /// </summary>
    public static unsafe List<Extent> GetExtents(SafeFileHandle handle, long offset, long length, int clusterSize)
    {
        const int bufferSize = 4096;
        const int headerSize = 16; // ExtentCount, StartingVcn
        var buffer = stackalloc long[bufferSize / sizeof(long)];
        var result = new List<Extent>();
        var endVcn = (offset + length + clusterSize - 1) / clusterSize;
        var vcn = offset / clusterSize;

        while (vcn < endVcn)
        {
            var input = new STARTING_VCN_INPUT_BUFFER { StartingVcn = vcn };
            var error = Control(
                handle, FSCTL_GET_RETRIEVAL_POINTERS,
                &input, sizeof(STARTING_VCN_INPUT_BUFFER), buffer, bufferSize, out _);
            if (error == WIN32_ERROR.ERROR_HANDLE_EOF)
                break;
            if (error is not (WIN32_ERROR.ERROR_SUCCESS or WIN32_ERROR.ERROR_MORE_DATA))
                throw new Win32Exception((int)error);

            var count = *(uint*)buffer;
            if (count == 0)
                break;

            vcn = buffer[1];
            var pairs = buffer + headerSize / sizeof(long); // (NextVcn, Lcn)
            for (var i = 0; i < count && vcn < endVcn; i++)
            {
                var nextVcn = pairs[2 * i];
                result.Add(new Extent(vcn * clusterSize, nextVcn * clusterSize, pairs[2 * i + 1]));
                vcn = nextVcn;
            }
        }

        return result;
    }

    /// <summary>The file's integrity stream checksum algorithm; 0 if integrity streams are off.</summary>
    public static unsafe ushort GetChecksumAlgorithm(SafeFileHandle handle)
    {
        FSCTL_GET_INTEGRITY_INFORMATION_BUFFER info;
        ControlOrThrow(
            handle, FSCTL_GET_INTEGRITY_INFORMATION, null, 0, &info, sizeof(FSCTL_GET_INTEGRITY_INFORMATION_BUFFER));

        return info.ChecksumAlgorithm;
    }

    /// <summary>
    /// Have the USN journal record all changes since the file was opened first, as if it had been closed by everyone.
    /// Returns the record's USN, or null if there is no journal.
    /// </summary>
    internal static unsafe long? WriteUsnCloseRecord(SafeFileHandle handle)
    {
        long usn;
        var error = Control(handle, FSCTL_WRITE_USN_CLOSE_RECORD, null, 0, &usn, sizeof(long), out var bytesReturned);
        return error == WIN32_ERROR.ERROR_SUCCESS && bytesReturned == sizeof(long) ? usn : null;
    }

    /// <summary>Whether a volume's drive says that random access is slow. False if it does not tell.</summary>
    internal static unsafe bool HasSeekPenalty(SafeFileHandle volume)
    {
        var query = new STORAGE_PROPERTY_QUERY
        {
            PropertyId = STORAGE_PROPERTY_ID.StorageDeviceSeekPenaltyProperty,
            QueryType = STORAGE_QUERY_TYPE.PropertyStandardQuery,
        };
        DEVICE_SEEK_PENALTY_DESCRIPTOR descriptor;
        var error = Control(
            volume, IOCTL_STORAGE_QUERY_PROPERTY, &query, sizeof(STORAGE_PROPERTY_QUERY),
            &descriptor, sizeof(DEVICE_SEEK_PENALTY_DESCRIPTOR), out var bytesReturned);
        return error == WIN32_ERROR.ERROR_SUCCESS
               && bytesReturned >= sizeof(DEVICE_SEEK_PENALTY_DESCRIPTOR)
               && descriptor.IncursSeekPenalty;
    }

    public static unsafe void SetSparse(SafeFileHandle handle) => ControlOrThrow(handle, FSCTL_SET_SPARSE, null, 0);

    /// <summary>Zero a range. In a sparse file, this deallocates its clusters.</summary>
    public static unsafe void SetZeroData(SafeFileHandle handle, long offset, long length)
    {
        var info = new FILE_ZERO_DATA_INFORMATION { FileOffset = offset, BeyondFinalZero = offset + length };
        ControlOrThrow(handle, FSCTL_SET_ZERO_DATA, &info, sizeof(FILE_ZERO_DATA_INFORMATION));
    }

    /// <summary>Clone a cluster-aligned range.</summary>
    public static unsafe WIN32_ERROR CloneRange(
        SafeFileHandle source, long sourceOffset, SafeFileHandle dest, long destOffset, long length)
    {
        var data = new DUPLICATE_EXTENTS_DATA
        {
            FileHandle = (HANDLE)source.DangerousGetHandle(),
            SourceFileOffset = sourceOffset,
            TargetFileOffset = destOffset,
            ByteCount = length,
        };
        return Control(
            dest, FSCTL_DUPLICATE_EXTENTS_TO_FILE, &data, sizeof(DUPLICATE_EXTENTS_DATA), null, 0, out _);
    }

    /// <summary>Fill the buffer from the file. Returns false if the file ends first.</summary>
    public static bool ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        while (buffer.Length > 0)
        {
            var read = RandomAccess.Read(handle, buffer, offset);
            if (read == 0)
                return false;
            buffer = buffer[read..];
            offset += read;
        }
        return true;
    }
}
