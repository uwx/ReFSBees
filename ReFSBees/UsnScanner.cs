using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class UsnScanner : IUsnScanner
{
    private readonly IVolumeHandle _volume;

    private const uint DataChangeReasons =
        0x00000001 | // USN_REASON_DATA_OVERWRITE
        0x00000002 | // USN_REASON_DATA_EXTEND
        0x00000004 | // USN_REASON_DATA_TRUNCATION
        0x00000100;  // USN_REASON_FILE_CREATE

    private const int ERROR_HANDLE_EOF = 38;

    public UsnScanner(IVolumeHandle volume)
    {
        _volume = volume;
    }

    public (ulong JournalId, long FirstUsn, long NextUsn) QueryJournal()
    {
        var outBuf = new byte[128];
        unsafe
        {
            if (!DeviceIoControl(_volume.Handle, FSCTL_QUERY_USN_JOURNAL,
                ReadOnlySpan<byte>.Empty, outBuf.AsSpan(), out var bytesReturned, null))
            {
                throw new InvalidOperationException(
                    $"FSCTL_QUERY_USN_JOURNAL failed: {Marshal.GetLastPInvokeError()}");
            }
        }

        var journalId = BitConverter.ToUInt64(outBuf, 0);
        var firstUsn = BitConverter.ToInt64(outBuf, 8);
        var nextUsn = BitConverter.ToInt64(outBuf, 16);
        return (journalId, firstUsn, nextUsn);
    }

    public IEnumerable<FileReference> EnumerateAllFiles(long startCursor = 0)
    {
        var enumData = new MFT_ENUM_DATA_V1
        {
            StartFileReferenceNumber = (ulong)startCursor,
            LowUsn = 0,
            HighUsn = long.MaxValue,
            MinMajorVersion = 2,
            MaxMajorVersion = 3,
        };

        var outBuf = new byte[64 * 1024];

        while (true)
        {
            var batch = EnumerateBatch(ref enumData, outBuf, out var done);
            foreach (var fileRef in batch)
                yield return fileRef;
            if (done)
                yield break;
        }
    }

    private unsafe List<FileReference> EnumerateBatch(ref MFT_ENUM_DATA_V1 enumData, byte[] outBuf, out bool done)
    {
        done = false;
        var results = new List<FileReference>();

        fixed (MFT_ENUM_DATA_V1* pInput = &enumData)
        fixed (byte* pOut = outBuf)
        {
            uint bytesReturned;
            if (!Windows.Win32.PInvoke.DeviceIoControl(
                (HANDLE)_volume.Handle.DangerousGetHandle(),
                FSCTL_ENUM_USN_DATA,
                pInput, (uint)sizeof(MFT_ENUM_DATA_V1),
                pOut, (uint)outBuf.Length,
                &bytesReturned,
                null))
            {
                var err = Marshal.GetLastPInvokeError();
                if (err == ERROR_HANDLE_EOF)
                {
                    done = true;
                    return results;
                }
                throw new InvalidOperationException($"FSCTL_ENUM_USN_DATA failed: {err}");
            }

            if (bytesReturned <= sizeof(long))
            {
                done = true;
                return results;
            }

            enumData.StartFileReferenceNumber = *(ulong*)pOut;

            var offset = sizeof(long);
            while (offset < bytesReturned)
            {
                var recordSize = *(uint*)(pOut + offset);
                if (recordSize == 0) break;

                var fileRef = ParseUsnRecord(pOut, offset);
                if (fileRef.HasValue)
                    results.Add(fileRef.Value);

                offset += (int)recordSize;
            }
        }

        return results;
    }

    public IEnumerable<FileReference> ReadJournalChanges(long startUsn, out long nextUsn)
    {
        var (journalId, _, _) = QueryJournal();
        var results = new List<FileReference>();

        var readData = new READ_USN_JOURNAL_DATA_V1
        {
            StartUsn = startUsn,
            ReasonMask = DataChangeReasons,
            ReturnOnlyOnClose = 0,
            Timeout = 0,
            BytesToWaitFor = 0,
            UsnJournalID = journalId,
            MinMajorVersion = 2,
            MaxMajorVersion = 3,
        };

        var outBuf = new byte[64 * 1024];
        long currentNextUsn = startUsn;

        unsafe
        {
            fixed (byte* pOut = outBuf)
            {
                uint bytesReturned;
                READ_USN_JOURNAL_DATA_V1* pInput = &readData;
                if (!Windows.Win32.PInvoke.DeviceIoControl(
                    (HANDLE)_volume.Handle.DangerousGetHandle(),
                    FSCTL_READ_USN_JOURNAL,
                    pInput, (uint)sizeof(READ_USN_JOURNAL_DATA_V1),
                    pOut, (uint)outBuf.Length,
                    &bytesReturned,
                    null))
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == ERROR_HANDLE_EOF)
                    {
                        nextUsn = currentNextUsn;
                        return results;
                    }
                    throw new InvalidOperationException($"FSCTL_READ_USN_JOURNAL failed: {err}");
                }

                currentNextUsn = *(long*)pOut;

                var offset = sizeof(long);
                while (offset < bytesReturned)
                {
                    var recordSize = *(uint*)(pOut + offset);
                    if (recordSize == 0) break;

                    var reason = *(uint*)(pOut + offset + 40);
                    if ((reason & DataChangeReasons) != 0)
                    {
                        var fileRef = ParseUsnRecord(pOut, offset);
                        if (fileRef.HasValue)
                            results.Add(fileRef.Value);
                    }

                    offset += (int)recordSize;
                }
            }
        }

        nextUsn = currentNextUsn;
        return results;
    }

    private static unsafe FileReference? ParseUsnRecord(byte* pBuf, int offset)
    {
        var majorVersion = *(ushort*)(pBuf + offset + 4);
        uint attrs;
        FILE_ID_128 fileId;
        long frn = 0;

        if (majorVersion == 3)
        {
            var fileIdSpan = new ReadOnlySpan<byte>(pBuf + offset + 8, 16);
            fileId = new FILE_ID_128(fileIdSpan);
            attrs = *(uint*)(pBuf + offset + 52);
        }
        else if (majorVersion == 2)
        {
            frn = *(long*)(pBuf + offset + 8);
            fileId = new FILE_ID_128(frn, 0);
            attrs = *(uint*)(pBuf + offset + 52);
        }
        else
        {
            return null;
        }

        if ((attrs & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0)
            return null;

        var nameLength = *(ushort*)(pBuf + offset + 56);
        var nameOffset = *(ushort*)(pBuf + offset + 58);
        var name = new string((char*)(pBuf + offset + nameOffset), 0, nameLength / 2);
        if (name.Equals(".refsbees", StringComparison.OrdinalIgnoreCase))
            return null;

        return new FileReference(frn, fileId);
    }
}
