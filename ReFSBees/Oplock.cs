using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.System.Ioctl;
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

    /// <summary>Someone is waiting for the handle to be closed.</summary>
    public bool IsBroken => _request is not null && Volatile.Read(ref _request->Overlapped.InternalLow) != StatusPending;

    /// <param name="handle">Must be opened for overlapped I/O. Closed on dispose.</param>
    public Oplock(SafeFileHandle handle)
    {
        Handle = handle;

        // Handle caching is what makes others wait. Read caching has to come with it.
        var input = new REQUEST_OPLOCK_INPUT_BUFFER
        {
            StructureVersion = (ushort)REQUEST_OPLOCK_CURRENT_VERSION,
            StructureLength = (ushort)sizeof(REQUEST_OPLOCK_INPUT_BUFFER),
            RequestedOplockLevel = OPLOCK_LEVEL_CACHE_READ | OPLOCK_LEVEL_CACHE_HANDLE,
            Flags = REQUEST_OPLOCK_INPUT_FLAG_REQUEST,
        };
        _request = (Request*)NativeMemory.AllocZeroed((nuint)sizeof(Request));
        _request->Overlapped.EventHandle = FileHelper.EventForOverlapped(_completed);

        // Pending means granted; the request completes when the oplock breaks or the handle is closed.
        if (!DeviceIoControl(
                (HANDLE)handle.DangerousGetHandle(), FSCTL_REQUEST_OPLOCK,
                &input, (uint)sizeof(REQUEST_OPLOCK_INPUT_BUFFER),
                &_request->Output, (uint)sizeof(REQUEST_OPLOCK_OUTPUT_BUFFER),
                null, &_request->Overlapped)
            && Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_IO_PENDING)
            return;

        // Not granted. This only means that others get sharing violations.
        NativeMemory.Free(_request);
        _request = null;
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
