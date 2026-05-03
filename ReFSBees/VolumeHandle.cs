using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public sealed class VolumeHandle : IVolumeHandle
{
    public string VolumePath { get; }
    public int ClusterSize { get; }
    public SafeFileHandle Handle { get; }
    public string StateDirectory { get; }

    public VolumeHandle(ReadOnlySpan<char> driveLetter, string? stateDirectory = null)
    {
        // Normalize to \\.\X: form
        driveLetter = driveLetter.TrimEnd(['\\', '/']);
        if (driveLetter.Length == 1 || (driveLetter.Length == 2 && driveLetter[1] == ':'))
        {
            VolumePath = $@"\\.\{driveLetter.TrimEnd(':')}:";
        }
        else if (driveLetter.StartsWith(@"\\.\"))
        {
            VolumePath = driveLetter.ToString();
        }
        else
        {
            VolumePath = $@"\\.\{driveLetter}";
        }

        var letter = VolumePath[4..]; // e.g. "Z:"

        Handle = CreateFile(
            VolumePath,
            (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL);

        if (Handle.IsInvalid)
            throw new InvalidOperationException($"Failed to open volume {VolumePath}", Marshal.GetExceptionForHR(Marshal.GetLastPInvokeError()));

        ClusterSize = DetectClusterSize(letter);

        // Create state directory
        StateDirectory = stateDirectory ?? Path.Combine($@"{letter}\", ".refsbees");
        Directory.CreateDirectory(StateDirectory);
    }

    private static int DetectClusterSize(string rootPath)
    {
        var root = rootPath.EndsWith('\\') ? rootPath : rootPath + "\\";
        if (!GetDiskFreeSpace(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
            throw new InvalidOperationException("GetDiskFreeSpace failed", Marshal.GetExceptionForHR(Marshal.GetLastPInvokeError()));
        return (int)(sectorsPerCluster * bytesPerSector);
    }

    public void Dispose() => Handle.Dispose();
}
