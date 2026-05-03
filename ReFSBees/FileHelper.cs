using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

/// <summary>
/// Helper for opening files by FILE_ID_128 and reading file metadata.
/// </summary>
public static class FileHelper
{
    private const FILE_SHARE_MODE DefaultShare =
        FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE;

    /// <summary>
    /// Open a file by its 128-bit file ID on the given volume (read-only, full sharing).
    /// </summary>
    public static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FileId128 fileId)
        => OpenById(volumeHandle, fileId, (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ, DefaultShare);

    /// <summary>
    /// Open a file by its 128-bit file ID on the given volume.
    /// </summary>
    internal static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FileId128 fileId,
        uint access, FILE_SHARE_MODE share)
    {
        Span<byte> idBytes = stackalloc byte[16];
        fileId.WriteTo(idBytes);

        unsafe
        {
            // FILE_ID_DESCRIPTOR: Size(4) + Type(4) + ExtendedFileId(16) = 24 bytes
            Span<byte> descriptor = stackalloc byte[24];
            // Size
            BitConverter.TryWriteBytes(descriptor, 24u);
            // Type = ExtendedFileIdType = 2
            BitConverter.TryWriteBytes(descriptor[4..], 2u);
            // FILE_ID_128
            idBytes.CopyTo(descriptor[8..]);

            fixed (byte* pDesc = descriptor)
            {
                var handle = OpenFileById(
                    volumeHandle,
                    *(FILE_ID_DESCRIPTOR*)pDesc,
                    access,
                    share,
                    null,
                    FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);

                if (handle.IsInvalid)
                    return null;

                return handle;
            }
        }
    }

    /// <summary>
    /// Get the FILE_ID_128 for an already-open file handle.
    /// </summary>
    public static FileId128? GetFileId(SafeFileHandle handle)
    {
        unsafe
        {
            // FILE_ID_INFO: VolumeSerialNumber(8) + FileId(16) = 24 bytes
            Span<byte> buf = stackalloc byte[24];
            fixed (byte* pBuf = buf)
            {
                if (!GetFileInformationByHandleEx(handle,
                    FILE_INFO_BY_HANDLE_CLASS.FileIdInfo,
                    pBuf, (uint)buf.Length))
                    return null;

                return new FileId128(buf[8..24]);
            }
        }
    }

    /// <summary>
    /// Get file size from a handle.
    /// </summary>
    public static long GetFileSize(SafeFileHandle handle)
    {
        unsafe
        {
            // FILE_STANDARD_INFO: AllocationSize(8) + EndOfFile(8) + NumberOfLinks(4) + DeletePending(1) + Directory(1)
            Span<byte> buf = stackalloc byte[24];
            fixed (byte* pBuf = buf)
            {
                if (!GetFileInformationByHandleEx(handle,
                    FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo,
                    pBuf, (uint)buf.Length))
                    return -1;

                return *(long*)(pBuf + 8); // EndOfFile
            }
        }
    }

    /// <summary>
    /// Query allocated ranges in a file (non-sparse regions).
    /// </summary>
    public static List<(long Offset, long Length)> QueryAllocatedRanges(SafeFileHandle handle, long offset, long length)
    {
        var result = new List<(long, long)>();

        unsafe
        {
            // FILE_ALLOCATED_RANGE_BUFFER input
            var inputRange = new FILE_ALLOCATED_RANGE_BUFFER
            {
                FileOffset = offset,
                Length = length
            };

            const int maxRanges = 1024;
            var outBuf = new FILE_ALLOCATED_RANGE_BUFFER[maxRanges];

            fixed (FILE_ALLOCATED_RANGE_BUFFER* pOut = outBuf)
            {
                uint bytesReturned;
                var success = DeviceIoControl(
                    handle,
                    FSCTL_QUERY_ALLOCATED_RANGES,
                    &inputRange, (uint)sizeof(FILE_ALLOCATED_RANGE_BUFFER),
                    pOut, (uint)(maxRanges * sizeof(FILE_ALLOCATED_RANGE_BUFFER)),
                    &bytesReturned,
                    null);

                if (!success)
                {
                    var err = Marshal.GetLastPInvokeError();
                    // ERROR_MORE_DATA means buffer was too small, but we still got partial results
                    if (err != (int)WIN32_ERROR.ERROR_MORE_DATA)
                        return result; // Empty list on error
                }

                var count = bytesReturned / sizeof(FILE_ALLOCATED_RANGE_BUFFER);
                for (int i = 0; i < count; i++)
                {
                    result.Add((pOut[i].FileOffset, pOut[i].Length));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Set a file as sparse.
    /// </summary>
    public static bool SetSparse(SafeFileHandle handle)
    {
        unsafe
        {
            // FILE_SET_SPARSE_BUFFER
            int setSparse = 1; // TRUE
            uint bytesReturned;
            return DeviceIoControl(
                handle,
                FSCTL_SET_SPARSE,
                &setSparse, sizeof(int),
                null, 0,
                &bytesReturned,
                null);
        }
    }

    /// <summary>
    /// Zero out (deallocate) a range of a sparse file.
    /// </summary>
    public static bool SetZeroData(SafeFileHandle handle, long offset, long length)
    {
        unsafe
        {
            // FILE_ZERO_DATA_INFORMATION: FileOffset(8) + BeyondFinalZero(8) = 16 bytes
            Span<byte> buf = stackalloc byte[16];
            fixed (byte* pBuf = buf)
            {
                *(long*)pBuf = offset;
                *(long*)(pBuf + 8) = offset + length;

                uint bytesReturned;
                return DeviceIoControl(
                    handle,
                    FSCTL_SET_ZERO_DATA,
                    pBuf, 16u,
                    null, 0,
                    &bytesReturned,
                    null);
            }
        }
    }

    /// <summary>
    /// Lock a byte range exclusively (mandatory on Windows).
    /// Non-blocking: returns false immediately if the range is already locked.
    /// </summary>
    public static bool LockRange(SafeFileHandle handle, long offset, long length)
    {
        unsafe
        {
            var overlapped = new System.Threading.NativeOverlapped
            {
                OffsetLow = (int)(offset & 0xFFFFFFFF),
                OffsetHigh = (int)(offset >> 32),
            };

            return LockFileEx(
                handle,
                LOCK_FILE_FLAGS.LOCKFILE_EXCLUSIVE_LOCK | LOCK_FILE_FLAGS.LOCKFILE_FAIL_IMMEDIATELY,
                0,
                (uint)(length & 0xFFFFFFFF),
                (uint)(length >> 32),
                &overlapped);
        }
    }

    /// <summary>
    /// Unlock a previously locked byte range.
    /// </summary>
    public static bool UnlockRange(SafeFileHandle handle, long offset, long length)
    {
        unsafe
        {
            var overlapped = new System.Threading.NativeOverlapped
            {
                OffsetLow = (int)(offset & 0xFFFFFFFF),
                OffsetHigh = (int)(offset >> 32),
            };

            return UnlockFileEx(
                handle,
                0,
                (uint)(length & 0xFFFFFFFF),
                (uint)(length >> 32),
                &overlapped);
        }
    }
}
