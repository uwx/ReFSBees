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
    private const FILE_SHARE_MODE AllShare =
        FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE;

    private const int ERROR_MORE_DATA = 234;

    public static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FILE_ID_128 fileId)
        => OpenById(volumeHandle, fileId, (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ, AllShare);

    public static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FILE_ID_128 fileId,
        uint access, FILE_SHARE_MODE share)
    {
        var descriptor = new FILE_ID_DESCRIPTOR
        {
            dwSize = 24,
            Type = FILE_ID_TYPE.FileIdType,
            Anonymous = new FILE_ID_DESCRIPTOR._Anonymous_e__Union()
            {
                ExtendedFileId = fileId
            }
        };

        var handle = OpenFileById(
            volumeHandle,
            in descriptor,
            access,
            share,
            null,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);

        if (handle.IsInvalid)
            return null;

        return handle;
    }

    public static unsafe FILE_ID_128? GetFileId(SafeFileHandle handle)
    {
        FILE_ID_INFO buf;
        if (!GetFileInformationByHandleEx(
            (HANDLE)handle.DangerousGetHandle(),
            FILE_INFO_BY_HANDLE_CLASS.FileIdInfo,
            &buf, (uint)sizeof(FILE_ID_INFO)))
            return null;

        return buf.FileId;
    }

    public static unsafe long GetFileSize(SafeFileHandle handle)
    {
        FILE_STANDARD_INFO buf;
        if (!GetFileInformationByHandleEx(
                (HANDLE)handle.DangerousGetHandle(),
                FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo,
                &buf, (uint)sizeof(FILE_STANDARD_INFO)))
            return -1;

        return buf.EndOfFile;
    }

    private const int MaxRanges = 1024;

    private static readonly ThreadLocal<FILE_ALLOCATED_RANGE_BUFFER[]> QueryAllocatedRangesOutBuf =
        new(static () => new FILE_ALLOCATED_RANGE_BUFFER[MaxRanges]);
    public static IEnumerable<(long Offset, long Length)> QueryAllocatedRanges(SafeFileHandle handle, long offset, long length)
    {
        var outBuf = QueryImpl(handle, offset, length, out var success, out var bytesReturned);

        if (!success)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err != ERROR_MORE_DATA)
                yield break;
        }

        var count = bytesReturned / Unsafe.SizeOf<FILE_ALLOCATED_RANGE_BUFFER>();
        for (var i = 0; i < count; i++)
        {
            yield return (outBuf[i].FileOffset, outBuf[i].Length);
        }

        yield break;

        // The unsafe pointer logic can't live inside the iterator
        static unsafe FILE_ALLOCATED_RANGE_BUFFER[] QueryImpl(SafeFileHandle handle, long offset, long length, out BOOL success, out uint bytesReturned)
        {
            var inputRange = new FILE_ALLOCATED_RANGE_BUFFER
            {
                FileOffset = offset,
                Length = length
            };

            var fileAllocatedRangeBuffers = QueryAllocatedRangesOutBuf.Value!;

            fixed (FILE_ALLOCATED_RANGE_BUFFER* pOut = fileAllocatedRangeBuffers)
            fixed (uint* pBytesReturned = &bytesReturned)
            {
                success = DeviceIoControl(
                    (HANDLE)handle.DangerousGetHandle(),
                    FSCTL_QUERY_ALLOCATED_RANGES,
                    &inputRange, (uint)sizeof(FILE_ALLOCATED_RANGE_BUFFER), // in
                    pOut, (uint)(MaxRanges * sizeof(FILE_ALLOCATED_RANGE_BUFFER)), // out
                    pBytesReturned,
                    null);
            }

            return fileAllocatedRangeBuffers;
        }
    }

    public static bool SetSparse(SafeFileHandle handle)
    {
        unsafe
        {
            int setSparse = 1;
            uint bytesReturned;
            return DeviceIoControl(
                (HANDLE)handle.DangerousGetHandle(),
                FSCTL_SET_SPARSE,
                &setSparse, sizeof(int),
                null, 0,
                &bytesReturned,
                null);
        }
    }

    public static unsafe bool SetZeroData(SafeFileHandle handle, long offset, long length)
    {
        var buf = new FILE_ZERO_DATA_INFORMATION()
        {
            FileOffset = offset,
            BeyondFinalZero = offset + length
        };
            
        uint bytesReturned;
        return DeviceIoControl(
            (HANDLE)handle.DangerousGetHandle(),
            FSCTL_SET_ZERO_DATA,
            &buf, (uint)sizeof(FILE_ZERO_DATA_INFORMATION),
            null, 0,
            &bytesReturned,
            null);
    }

    public static unsafe bool LockRange(SafeFileHandle handle, long offset, long length)
    {
        var overlapped = new NativeOverlapped
        {
            OffsetLow = (int)(offset & 0xFFFFFFFF),
            OffsetHigh = (int)(offset >> 32),
        };

        return LockFileEx(
            (HANDLE)handle.DangerousGetHandle(),
            LOCK_FILE_FLAGS.LOCKFILE_EXCLUSIVE_LOCK | LOCK_FILE_FLAGS.LOCKFILE_FAIL_IMMEDIATELY,
            0,
            (uint)(length & 0xFFFFFFFF),
            (uint)(length >> 32),
            &overlapped);
    }

    public static unsafe bool UnlockRange(SafeFileHandle handle, long offset, long length)
    {
        var overlapped = new NativeOverlapped
        {
            OffsetLow = (int)(offset & 0xFFFFFFFF),
            OffsetHigh = (int)(offset >> 32),
        };

        return UnlockFileEx(
            (HANDLE)handle.DangerousGetHandle(),
            0,
            (uint)(length & 0xFFFFFFFF),
            (uint)(length >> 32),
            &overlapped);
    }

    public static bool ReadBlock(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        var overlapped = new NativeOverlapped
        {
            OffsetLow = (int)(offset & 0xFFFFFFFF),
            OffsetHigh = (int)(offset >> 32),
        };

        if (!ReadFile(handle, buffer, out var bytesRead, ref overlapped))
            return false;

        return bytesRead == buffer.Length;
    }
}
