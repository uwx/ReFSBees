using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class VolumeHandle : IVolumeHandle
{
    private readonly string _name;

    public string RootPath { get; }
    public int ClusterSize { get; }
    public SafeFileHandle Handle { get; }
    public bool HasSeekPenalty { get; }
    public string StateDirectory { get; }
    public FILE_ID_128 StateDirectoryId { get; }

    /// <param name="volume">Drive letter ("R", "R:", "R:\") or mount point directory.</param>
    /// <param name="stateDirectory">Where to keep state instead of on the volume, in a subdirectory for this volume.</param>
    /// <exception cref="Win32Exception">The volume cannot be opened.</exception>
    /// <exception cref="NotSupportedException">The volume does not support block cloning.</exception>
    public VolumeHandle(string volume, string? stateDirectory = null)
    {
        var root = volume.Length == 1 ? volume + ":" : volume;
        RootPath = Path.EndsInDirectorySeparator(root) ? root : root + @"\";

        ClusterSize = CheckVolume(RootPath);

        var volumeName = _name = GetName(RootPath);
        Handle = CreateFile(
            volumeName,
            (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL);
        if (Handle.IsInvalid)
            throw new Win32Exception();

        try
        {
            HasSeekPenalty = FileHelper.HasSeekPenalty(Handle);

            var ownDirectory = Path.Combine(RootPath, ".refsbees");
            StateDirectory = stateDirectory is null
                ? ownDirectory
                : Path.Combine(stateDirectory, volumeName[volumeName.IndexOf('{')..]);
            Permissions.CreateProtectedDirectory(StateDirectory);

            var state = GetId(StateDirectory);
            if (state.VolumeSerialNumber == GetId(RootPath).VolumeSerialNumber)
                StateDirectoryId = state.FileId;
            else if (Directory.Exists(ownDirectory))
                StateDirectoryId = GetId(ownDirectory).FileId;
        }
        catch
        {
            Handle.Dispose();
            throw;
        }
    }

    private static string GetName(string root)
    {
        Span<char> name = stackalloc char[50]; // "\\?\Volume{GUID}\"
        if (!GetVolumeNameForVolumeMountPoint(root, name))
            throw new Win32Exception();
        return name[..name.IndexOf('\0')].TrimEnd('\\').ToString();
    }

    private static FILE_ID_INFO GetId(string directory)
    {
        using var handle = OpenDirectory(directory);
        return FileHelper.GetFileIdInfo(handle);
    }

    /// <summary>Make sure the volume supports block cloning and return its cluster size.</summary>
    private static int CheckVolume(string root)
    {
        Span<char> fileSystem = stackalloc char[261];
        if (!GetVolumeInformation(root, default, out _, out _, out var flags, fileSystem))
            throw new Win32Exception();
        if ((flags & FILE_SUPPORTS_BLOCK_REFCOUNTING) == 0)
            throw new NotSupportedException(
                $"{root} does not support block cloning (file system: {fileSystem[..fileSystem.IndexOf('\0')]}).");

        if (!GetDiskFreeSpace(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
            throw new Win32Exception();
        return (int)(sectorsPerCluster * bytesPerSector);
    }

    internal static SafeFileHandle OpenDirectory(string path)
    {
        var handle = CreateFile(
            path,
            (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);
        if (handle.IsInvalid)
            throw new Win32Exception();
        return handle;
    }

    /// <summary>Make sure that the volume has not gone away, without waking up the drive.</summary>
    /// <exception cref="Win32Exception">It has.</exception>
    public void EnsureMounted()
    {
        if (GetName(RootPath) != _name)
            throw new Win32Exception((int)WIN32_ERROR.ERROR_WRONG_DISK);
    }

    /// <summary>Make sure that the drive has not been unplugged.</summary>
    /// <exception cref="IOException">It has.</exception>
    public unsafe void EnsurePresent()
    {
        // ReFS still answers many requests from memory, but reading from the volume itself is never cached.
        const int size = 4096; // at least the sector size
        var buffer = NativeMemory.AlignedAlloc(size, size);
        try
        {
            RandomAccess.Read(Handle, new Span<byte>(buffer, size), 0);
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    public void Dispose() => Handle.Dispose();
}
