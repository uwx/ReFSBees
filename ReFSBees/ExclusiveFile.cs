using Microsoft.Win32.SafeHandles;
using Windows.Wdk.Foundation;
using Windows.Wdk.Storage.FileSystem;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Wdk.PInvoke;

namespace ReFSBees;

/// <summary>
/// A file nobody else can write to until it is disposed. Others whose open conflicts with that are kept
/// waiting instead of failing, so dispose this soon once <see cref="IsWanted"/> is set.
/// </summary>
public sealed class ExclusiveFile : IDisposable
{
    private readonly Oplock _oplock;

    private ExclusiveFile(Oplock oplock) => _oplock = oplock;

    /// <summary>Opened for overlapped I/O.</summary>
    public SafeFileHandle Handle => _oplock.Handle;

    /// <summary>Someone is waiting for the file.</summary>
    public bool IsWanted => _oplock.IsBroken;

    /// <summary>
    /// Returns null if the file is gone or inaccessible, open for writing, has a writable mapping, or is wanted.
    /// </summary>
    public static ExclusiveFile? Open(SafeFileHandle volumeHandle, FILE_ID_128 fileId, bool write = false)
    {
        const FILE_SHARE_MODE shareRead = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_DELETE;

        // Opening the file can take long, as virus scanners read it before the call returns. Others are locked
        // out by then, but there is no handle to request an oplock on yet. So hold one on a handle that only
        // accesses attributes, which does not conflict with anything.
        var guardHandle = FileHelper.OpenById(
            volumeHandle, fileId, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
            shareRead | FILE_SHARE_MODE.FILE_SHARE_WRITE, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED);
        if (guardHandle is null)
            return null;
        using var guard = new Oplock(guardHandle);

        var access = GENERIC_ACCESS_RIGHTS.GENERIC_READ;
        if (write)
            access |= GENERIC_ACCESS_RIGHTS.GENERIC_WRITE;

        var handle = OpenWithoutWaiting(volumeHandle, fileId, access, shareRead);
        if (handle is null)
            return null;

        // Anyone who comes from here on breaks both oplocks. The second one is needed because
        // our own writes break the first.
        var file = new ExclusiveFile(new Oplock(handle));
        if (!guard.IsBroken)
            return file;

        file.Dispose();
        return null;
    }

    /// <summary>
    /// Open a file by ID, but fail instead of waiting for oplocks to be released. If someone has the file open for
    /// writing, OpenFileById would wait for our own guard forever, and it has no option to prevent that.
    /// </summary>
    private static unsafe SafeFileHandle? OpenWithoutWaiting(
        SafeFileHandle volumeHandle, FILE_ID_128 fileId, GENERIC_ACCESS_RIGHTS access, FILE_SHARE_MODE share)
    {
        var name = new UNICODE_STRING
        {
            Length = (ushort)sizeof(FILE_ID_128),
            MaximumLength = (ushort)sizeof(FILE_ID_128),
            Buffer = (char*)&fileId,
        };
        var attributes = new OBJECT_ATTRIBUTES
        {
            Length = (uint)sizeof(OBJECT_ATTRIBUTES),
            RootDirectory = (HANDLE)volumeHandle.DangerousGetHandle(),
            ObjectName = &name,
        };

        // Neither FILE_SYNCHRONOUS_IO option, so the handle is overlapped.
        var status = NtCreateFile(
            out var handle, (FILE_ACCESS_RIGHTS)(uint)access | FILE_ACCESS_RIGHTS.SYNCHRONIZE, in attributes, out _,
            null, 0, share, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN,
            NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_BY_FILE_ID
            | NTCREATEFILE_CREATE_OPTIONS.FILE_NON_DIRECTORY_FILE
            | NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REPARSE_POINT
            | NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_FOR_BACKUP_INTENT
            | NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REQUIRING_OPLOCK,
            default);
        return status.SeverityCode == NTSTATUS.Severity.Success ? new SafeFileHandle(handle, ownsHandle: true) : null;
    }

    public void Dispose() => _oplock.Dispose();
}
