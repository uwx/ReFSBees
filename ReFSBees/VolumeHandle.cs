using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class VolumeHandle : IVolumeHandle
{
    public string RootPath { get; }
    public int ClusterSize { get; }
    public SafeFileHandle Handle { get; }
    public string StateDirectory { get; }
    public FILE_ID_128 StateDirectoryId { get; }

    /// <param name="volume">Drive letter ("R", "R:", "R:\") or mount point directory.</param>
    /// <param name="stateDirectory">Where to keep state instead of on the volume.</param>
    /// <exception cref="Win32Exception">The volume cannot be opened.</exception>
    /// <exception cref="NotSupportedException">The volume does not support block cloning.</exception>
    public VolumeHandle(string volume, string? stateDirectory = null)
    {
        var root = volume.Length == 1 ? volume + ":" : volume;
        RootPath = Path.EndsInDirectorySeparator(root) ? root : root + @"\";

        ClusterSize = CheckVolume(RootPath);

        Span<char> name = stackalloc char[50]; // "\\?\Volume{GUID}\"
        if (!GetVolumeNameForVolumeMountPoint(RootPath, name))
            throw new Win32Exception();

        Handle = CreateFile(
            name[..name.IndexOf('\0')].TrimEnd('\\').ToString(),
            (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL);
        if (Handle.IsInvalid)
            throw new Win32Exception();

        try
        {
            var ownDirectory = Path.Combine(RootPath, ".refsbees");
            StateDirectory = stateDirectory ?? ownDirectory;
            Directory.CreateDirectory(StateDirectory);
            if (Directory.Exists(ownDirectory))
            {
                using var directory = OpenDirectory(ownDirectory);
                StateDirectoryId = FileHelper.GetFileId(directory);
            }
        }
        catch
        {
            Handle.Dispose();
            throw;
        }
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

    public void Dispose() => Handle.Dispose();
}
