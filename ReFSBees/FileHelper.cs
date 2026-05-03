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

    public static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FileId128 fileId)
        => OpenById(volumeHandle, fileId, (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ, AllShare);

    public static SafeFileHandle? OpenById(SafeFileHandle volumeHandle, FileId128 fileId,
        uint access, FILE_SHARE_MODE share)
    {
        Span<byte> idBytes = stackalloc byte[16];
        fileId.WriteTo(idBytes);

        unsafe
        {
            Span<byte> descriptor = stackalloc byte[24];
            BitConverter.TryWriteBytes(descriptor, 24u);
            BitConverter.TryWriteBytes(descriptor[4..], 2u); // ExtendedFileIdType
            idBytes.CopyTo(descriptor[8..]);

            fixed (byte* pDesc = descriptor)
            {
                var handle = OpenFileById(
                    volumeHandle,
                    in *(FILE_ID_DESCRIPTOR*)pDesc,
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

    public static FileId128? GetFileId(SafeFileHandle handle)
    {
        unsafe
        {
            Span<byte> buf = stackalloc byte[24];
            fixed (byte* pBuf = buf)
            {
                if (!GetFileInformationByHandleEx(
                    (HANDLE)handle.DangerousGetHandle(),
                    FILE_INFO_BY_HANDLE_CLASS.FileIdInfo,
                    pBuf, (uint)buf.Length))
                    return null;

                return new FileId128(buf[8..24]);
            }
        }
    }

    public static long GetFileSize(SafeFileHandle handle)
    {
        unsafe
        {
            Span<byte> buf = stackalloc byte[24];
            fixed (byte* pBuf = buf)
            {
                if (!GetFileInformationByHandleEx(
                    (HANDLE)handle.DangerousGetHandle(),
                    FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo,
                    pBuf, (uint)buf.Length))
                    return -1;

                return *(long*)(pBuf + 8); // EndOfFile
            }
        }
    }

    public static List<(long Offset, long Length)> QueryAllocatedRanges(SafeFileHandle handle, long offset, long length)
    {
        var result = new List<(long, long)>();

        unsafe
        {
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
                var success = Windows.Win32.PInvoke.DeviceIoControl(
                    (HANDLE)handle.DangerousGetHandle(),
                    FSCTL_QUERY_ALLOCATED_RANGES,
                    &inputRange, (uint)sizeof(FILE_ALLOCATED_RANGE_BUFFER),
                    pOut, (uint)(maxRanges * sizeof(FILE_ALLOCATED_RANGE_BUFFER)),
                    &bytesReturned,
                    null);

                if (!success)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err != ERROR_MORE_DATA)
                        return result;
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

    public static bool SetSparse(SafeFileHandle handle)
    {
        unsafe
        {
            int setSparse = 1;
            uint bytesReturned;
            return Windows.Win32.PInvoke.DeviceIoControl(
                (HANDLE)handle.DangerousGetHandle(),
                FSCTL_SET_SPARSE,
                &setSparse, sizeof(int),
                null, 0,
                &bytesReturned,
                null);
        }
    }

    public static bool SetZeroData(SafeFileHandle handle, long offset, long length)
    {
        unsafe
        {
            Span<byte> buf = stackalloc byte[16];
            fixed (byte* pBuf = buf)
            {
                *(long*)pBuf = offset;
                *(long*)(pBuf + 8) = offset + length;

                uint bytesReturned;
                return Windows.Win32.PInvoke.DeviceIoControl(
                    (HANDLE)handle.DangerousGetHandle(),
                    FSCTL_SET_ZERO_DATA,
                    pBuf, 16u,
                    null, 0,
                    &bytesReturned,
                    null);
            }
        }
    }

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
                (HANDLE)handle.DangerousGetHandle(),
                LOCK_FILE_FLAGS.LOCKFILE_EXCLUSIVE_LOCK | LOCK_FILE_FLAGS.LOCKFILE_FAIL_IMMEDIATELY,
                0,
                (uint)(length & 0xFFFFFFFF),
                (uint)(length >> 32),
                &overlapped);
        }
    }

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
                (HANDLE)handle.DangerousGetHandle(),
                0,
                (uint)(length & 0xFFFFFFFF),
                (uint)(length >> 32),
                &overlapped);
        }
    }

    public static bool ReadBlock(SafeFileHandle handle, byte[] buffer, long offset)
    {
        var overlapped = new System.Threading.NativeOverlapped
        {
            OffsetLow = (int)(offset & 0xFFFFFFFF),
            OffsetHigh = (int)(offset >> 32),
        };

        if (!ReadFile(handle, buffer.AsSpan(), out var bytesRead, ref overlapped))
            return false;

        return bytesRead == buffer.Length;
    }
}
