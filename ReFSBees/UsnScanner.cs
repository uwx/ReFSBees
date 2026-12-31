using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class UsnScanner(IVolumeHandle volume) : IUsnScanner
{
    private const uint DataChangeReasons =
        USN_REASON_DATA_OVERWRITE | USN_REASON_DATA_EXTEND | USN_REASON_DATA_TRUNCATION | USN_REASON_FILE_CREATE;

    // For volumes without a journal. If it wraps while the daemon is not running, the volume is scanned anew.
    private const ulong NewJournalSize = 64 * 1024 * 1024;
    private const ulong NewJournalAllocationDelta = 8 * 1024 * 1024;

    private readonly byte[] _buffer = GC.AllocateUninitializedArray<byte>(64 * 1024, pinned: true);

    private HANDLE Handle => (HANDLE)volume.Handle.DangerousGetHandle();

    public (ulong JournalId, long FirstUsn, long NextUsn) QueryJournal()
    {
        if (!TryQueryJournal(out var journal))
        {
            if (Marshal.GetLastPInvokeError() != (int)WIN32_ERROR.ERROR_JOURNAL_NOT_ACTIVE)
                throw new Win32Exception();
            CreateJournal();
            if (!TryQueryJournal(out journal))
                throw new Win32Exception();
        }
        return (journal.UsnJournalID, journal.FirstUsn, journal.NextUsn);
    }

    private unsafe bool TryQueryJournal(out USN_JOURNAL_DATA_V2 journal)
    {
        uint bytesReturned;
        fixed (USN_JOURNAL_DATA_V2* output = &journal)
            return DeviceIoControl(
                Handle, FSCTL_QUERY_USN_JOURNAL, null, 0,
                output, (uint)sizeof(USN_JOURNAL_DATA_V2), &bytesReturned, null);
    }

    private unsafe void CreateJournal()
    {
        var input = new CREATE_USN_JOURNAL_DATA { MaximumSize = NewJournalSize, AllocationDelta = NewJournalAllocationDelta };
        uint bytesReturned;
        if (!DeviceIoControl(
                Handle, FSCTL_CREATE_USN_JOURNAL, &input, (uint)sizeof(CREATE_USN_JOURNAL_DATA),
                null, 0, &bytesReturned, null))
            throw new Win32Exception();
    }

    public unsafe JournalChanges? ReadChanges(ulong journalId, long startUsn)
    {
        var journal = QueryJournal();
        if (journal.JournalId != journalId || startUsn < journal.FirstUsn || startUsn > journal.NextUsn)
            return null;

        var input = new READ_USN_JOURNAL_DATA_V1
        {
            StartUsn = startUsn,
            ReasonMask = DataChangeReasons,
            // Files that are open for writing cannot be deduplicated. Their final record has all the reasons
            // since they were opened.
            ReturnOnlyOnClose = 1,
            UsnJournalID = journalId,
            MinMajorVersion = 3, // the first with 128-bit file IDs
            MaxMajorVersion = 3,
        };

        fixed (byte* buffer = _buffer)
        {
            uint bytesReturned;
            if (!DeviceIoControl(
                    Handle, FSCTL_READ_USN_JOURNAL, &input, (uint)sizeof(READ_USN_JOURNAL_DATA_V1),
                    buffer, (uint)_buffer.Length, &bytesReturned, null))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == (int)WIN32_ERROR.ERROR_JOURNAL_ENTRY_DELETED)
                    return null; // wrapped since the query
                throw new Win32Exception(error);
            }

            var files = new HashSet<FILE_ID_128>();
            for (var offset = (uint)sizeof(long); offset < bytesReturned;)
            {
                var record = (USN_RECORD_V3*)(buffer + offset);
                if (((FileAttributes)record->FileAttributes & BlockHasher.SkippedAttributes) == 0
                    && record->ParentFileReferenceNumber != volume.StateDirectoryId)
                    files.Add(record->FileReferenceNumber);
                offset += record->RecordLength;
            }
            return new JournalChanges(files, *(long*)buffer);
        }
    }
}
