using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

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
        var access = GENERIC_ACCESS_RIGHTS.GENERIC_READ;
        if (write)
            access |= GENERIC_ACCESS_RIGHTS.GENERIC_WRITE;
        var oplock = Oplock.Open(
            volumeHandle, fileId, access, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_DELETE, out _);
        return oplock is null ? null : new ExclusiveFile(oplock);
    }

    public void Dispose() => _oplock.Dispose();
}
