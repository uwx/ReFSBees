using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace ReFSBees;

/// <summary>
/// A file opened for reading, without keeping others from doing anything with it. Those who want it for themselves
/// are kept waiting instead of failing, so dispose this soon once <see cref="IsWanted"/> is set.
/// </summary>
public sealed class SharedFile : IDisposable
{
    private readonly Oplock _oplock;

    private SharedFile(Oplock oplock) => _oplock = oplock;

    /// <summary>Opened for overlapped I/O.</summary>
    public SafeFileHandle Handle => _oplock.Handle;

    /// <summary>Someone is waiting for the file.</summary>
    public bool IsWanted => _oplock.IsWanted;

    /// <summary>
    /// Returns null if the file cannot be opened. <paramref name="error"/> tells why; it is ERROR_SUCCESS if the
    /// file does not exist anymore.
    /// </summary>
    public static SharedFile? Open(SafeFileHandle volumeHandle, FILE_ID_128 fileId, out WIN32_ERROR error)
    {
        var oplock = Oplock.Open(
            volumeHandle, fileId, GENERIC_ACCESS_RIGHTS.GENERIC_READ,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE, out error);
        error = FileHelper.IgnoreMissing(error);
        return oplock is null ? null : new SharedFile(oplock);
    }

    /// <summary>
    /// Call after changing the file through another handle, and before closing that. Until then, others who want
    /// the file for themselves get sharing violations.
    /// </summary>
    public void RenewOplock() => _ = _oplock.IsWanted;

    /// <exception cref="IOException">Someone is waiting for the file.</exception>
    public void ThrowIfWanted()
    {
        if (IsWanted)
            throw new IOException("Another program wants to use the file.", unchecked((int)0x80070020)); // ERROR_SHARING_VIOLATION
    }

    public void Dispose() => _oplock.Dispose();
}
