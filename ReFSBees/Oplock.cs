using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Wdk.Foundation;
using Windows.Wdk.Storage.FileSystem;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;
using static Windows.Wdk.PInvoke;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

/// <summary>
/// A file handle with a read-handle oplock: opens that conflict with any handle to the file wait until this one
/// is closed, instead of failing with a sharing violation.
/// </summary>
internal sealed unsafe class Oplock : IDisposable
{
    private const nint StatusPending = 0x103;

    /// <summary>What the kernel writes to while the oplock is held.</summary>
    private struct Request
    {
        public NativeOverlapped Overlapped;
        public REQUEST_OPLOCK_OUTPUT_BUFFER Output;
    }

    private readonly ManualResetEvent _completed = new(false);
    private Request* _request; // null if there is no oplock

    public SafeFileHandle Handle { get; }

    /// <summary>Someone is waiting for the handle to be closed, or the file was changed through another handle.</summary>
    public bool IsBroken => _request is not null && Volatile.Read(ref _request->Overlapped.InternalLow) != StatusPending;

    /// <summary>
    /// Someone is waiting for the handle to be closed. If the oplock was only lost because the file was changed
    /// through another handle, it is requested again.
    /// </summary>
    public bool IsWanted
    {
        get
        {
            if (!IsBroken)
                return false;
            if ((_request->Output.NewOplockLevel & OPLOCK_LEVEL_CACHE_READ) != 0)
                return true; // changes take away read caching too

            // The loss has to be acknowledged before a new oplock is granted.
            if (!Send(REQUEST_OPLOCK_INPUT_FLAG_ACK, level: 0))
                TryRequest();
            return false;
        }
    }

    /// <summary>
    /// Open a file with an oplock. Returns null if it cannot be opened, or if someone is waiting for it already.
    /// </summary>
    public static Oplock? Open(
        SafeFileHandle volumeHandle, FILE_ID_128 fileId, GENERIC_ACCESS_RIGHTS access, FILE_SHARE_MODE share,
        out WIN32_ERROR error)
    {
        // Opening the file can take long, as virus scanners read it before the call returns. Others may be locked
        // out by then, but there is no handle to request an oplock on yet. So hold one on a handle that only
        // accesses attributes, which does not conflict with anything.
        var guardHandle = FileHelper.OpenById(
            volumeHandle, fileId, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED, out error);
        if (guardHandle is null)
            return null;
        using var guard = new Oplock(guardHandle);

        var handle = OpenWithoutWaiting(volumeHandle, fileId, access, share, out error);
        if (handle is null)
            return null;

        // Anyone who comes from here on breaks both oplocks. The second one is needed because
        // our own writes break the first.
        var oplock = new Oplock(handle);
        if (!guard.IsWanted)
            return oplock;

        oplock.Dispose();
        error = WIN32_ERROR.ERROR_SHARING_VIOLATION;
        return null;
    }

    /// <summary>
    /// Open a file by ID, but fail instead of waiting for oplocks to be released. If someone has the file open for
    /// writing, OpenFileById would wait for our own guard forever, and it has no option to prevent that.
    /// </summary>
    private static unsafe SafeFileHandle? OpenWithoutWaiting(
        SafeFileHandle volumeHandle, FILE_ID_128 fileId, GENERIC_ACCESS_RIGHTS access, FILE_SHARE_MODE share, out WIN32_ERROR error)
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
        error = (WIN32_ERROR)RtlNtStatusToDosError(status);
        return status.SeverityCode == NTSTATUS.Severity.Success ? new SafeFileHandle(handle, ownsHandle: true) : null;
    }

    /// <param name="handle">Must be opened for overlapped I/O. Closed on dispose.</param>
    private Oplock(SafeFileHandle handle)
    {
        Handle = handle;

        _request = (Request*)NativeMemory.AllocZeroed((nuint)sizeof(Request));
        TryRequest();
    }

    /// <summary>Request the oplock. If it is not granted, others get sharing violations, but nothing else is lost.</summary>
    private void TryRequest()
    {
        // Handle caching is what makes others wait. Read caching has to come with it.
        if (Send(REQUEST_OPLOCK_INPUT_FLAG_REQUEST, OPLOCK_LEVEL_CACHE_READ | OPLOCK_LEVEL_CACHE_HANDLE))
            return;

        NativeMemory.Free(_request);
        _request = null;
    }

    /// <summary>
    /// Returns whether the request is pending. That means that an oplock is held; the request completes when it
    /// breaks or the handle is closed.
    /// </summary>
    private bool Send(uint flags, uint level)
    {
        var input = new REQUEST_OPLOCK_INPUT_BUFFER
        {
            StructureVersion = (ushort)REQUEST_OPLOCK_CURRENT_VERSION,
            StructureLength = (ushort)sizeof(REQUEST_OPLOCK_INPUT_BUFFER),
            RequestedOplockLevel = level,
            Flags = flags,
        };
        *_request = default;
        _request->Overlapped.EventHandle = FileHelper.EventForOverlapped(_completed);

        return !DeviceIoControl(
                   (HANDLE)Handle.DangerousGetHandle(), FSCTL_REQUEST_OPLOCK,
                   &input, (uint)sizeof(REQUEST_OPLOCK_INPUT_BUFFER),
                   &_request->Output, (uint)sizeof(REQUEST_OPLOCK_OUTPUT_BUFFER),
                   null, &_request->Overlapped)
               && Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_IO_PENDING;
    }

    public void Dispose()
    {
        // Closing acknowledges the break, which lets the others continue.
        Handle.Dispose();
        if (_request is not null)
        {
            _completed.WaitOne();
            NativeMemory.Free(_request);
            _request = null;
        }
        _completed.Dispose();
    }
}
