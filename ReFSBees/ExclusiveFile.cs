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
    private readonly FILE_ID_128 _fileId;
    private readonly OwnChanges? _ownChanges;
    private long? _openedAt; // the last record of changes by others

    private ExclusiveFile(Oplock oplock, FILE_ID_128 fileId, OwnChanges? ownChanges)
    {
        _oplock = oplock;
        _fileId = fileId;
        _ownChanges = ownChanges;
        _openedAt = ownChanges is null ? null : FileHelper.WriteUsnCloseRecord(oplock.Handle);
    }

    /// <summary>Opened for overlapped I/O.</summary>
    public SafeFileHandle Handle => _oplock.Handle;

    /// <summary>Someone is waiting for the file.</summary>
    public bool IsWanted => _oplock.IsBroken;

    /// <summary>
    /// Returns null if the file is gone or inaccessible, open for writing, has a writable mapping, or is wanted.
    /// </summary>
    /// <param name="ownChanges">Receives the journal records of changes made until this is disposed.</param>
    public static ExclusiveFile? Open(
        SafeFileHandle volumeHandle, FILE_ID_128 fileId, bool write = false, OwnChanges? ownChanges = null)
    {
        var access = GENERIC_ACCESS_RIGHTS.GENERIC_READ;
        if (write)
            access |= GENERIC_ACCESS_RIGHTS.GENERIC_WRITE;
        var oplock = Oplock.Open(
            volumeHandle, fileId, access, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_DELETE, out _);
        return oplock is null ? null : new ExclusiveFile(oplock, fileId, write ? ownChanges : null);
    }

    public void Dispose()
    {
        // Nobody else can have written to the file in between.
        if (_openedAt is { } after && FileHelper.WriteUsnCloseRecord(Handle) is { } through)
            _ownChanges!.Add(_fileId, after, through);
        _openedAt = null;
        _oplock.Dispose();
    }
}
