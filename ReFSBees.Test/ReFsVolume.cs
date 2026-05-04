using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.Storage.Vhd;
using Windows.Win32.System.Ioctl;
using static Windows.Win32.PInvoke;

namespace ReFSBees.Test;

/// <summary>
/// Creates and manages a temporary ReFS volume on a VHDX for testing.
/// Handles: VHDX creation → attach → GPT init → partition → ReFS format → mount.
/// Cleanup: unmount → detach → delete VHDX.
/// </summary>
public sealed partial class ReFsVolume : IDisposable
{
    private SafeFileHandle? _vhdHandle;
    private string? _vhdxPath;
    private string? _physicalPath;
    private string? _driveLetter;
    private string? _volumeGuid;
    private bool _disposed;

    public string DriveLetter => _driveLetter ?? throw new InvalidOperationException("Volume not mounted");
    public string VolumePath => $@"\\.\{_driveLetter}";
    public string RootPath => $@"{_driveLetter}\";

    /// <summary>
    /// FormatEx callback delegate from fmifs.dll.
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool FormatExCallback(
        FormatCommand command,
        uint subAction,
        nint pData);

    private enum FormatCommand
    {
        Progress = 0,
        DoneWithStructure = 1,
        Unknown2 = 2,
        Unknown3 = 3,
        Unknown4 = 4,
        Unknown5 = 5,
        InsufficientRights = 6,
        Unknown7 = 7,
        Unknown8 = 8,
        Unknown9 = 9,
        Unknown10 = 10,
        Done = 11,
        Unknown12 = 12,
        StructureProgress = 13,
    }

    [LibraryImport("fmifs.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void FormatEx(
        string driveLetter,
        MEDIA_TYPE mediaType,
        string fileSystem,
        string label,
        [MarshalAs(UnmanagedType.Bool)] bool quickFormat,
        uint clusterSize,
        FormatExCallback callback);

    // MEDIA_TYPE enum — we only need FixedMedia
    private enum MEDIA_TYPE
    {
        FixedMedia = 12,
    }

    public static ReFsVolume Create(ulong sizeBytes = 512UL * 1024 * 1024, uint clusterSize = 4096)
    {
        var vol = new ReFsVolume();
        try
        {
            vol.CreateAndMount(sizeBytes, clusterSize);
            return vol;
        }
        catch
        {
            vol.Dispose();
            throw;
        }
    }

    private void CreateAndMount(ulong sizeBytes, uint clusterSize)
    {
        // 1. Create VHDX
        _vhdxPath = Path.Combine(Path.GetTempPath(), $"refsbees-test-{Guid.NewGuid():N}.vhdx");
        CreateDynamicVhd(_vhdxPath, sizeBytes);

        // 2. Attach (open + attach)
        var storageType = new VIRTUAL_STORAGE_TYPE
        {
            DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHDX,
            VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT,
        };

        var err = OpenVirtualDisk(
            storageType, _vhdxPath,
            VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_ALL,
            OPEN_VIRTUAL_DISK_FLAG.OPEN_VIRTUAL_DISK_FLAG_NONE,
            null, out _vhdHandle);
        if (err != WIN32_ERROR.ERROR_SUCCESS)
            throw new InvalidOperationException($"OpenVirtualDisk failed: {err}");

        unsafe
        {
            err = AttachVirtualDisk(
                _vhdHandle, default,
                ATTACH_VIRTUAL_DISK_FLAG.ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER,
                0, null, null);
        }
        if (err != WIN32_ERROR.ERROR_SUCCESS)
            throw new InvalidOperationException($"AttachVirtualDisk failed: {err}");

        // 3. Get physical path (\\.\PhysicalDriveN)
        _physicalPath = GetPhysicalPath(_vhdHandle);

        // 4. Initialize disk as GPT + create partition via IOCTLs
        //    Safeguard: re-derive physical path from VHD handle and verify it matches
        VerifyDiskIsOurVhd(_vhdHandle, _physicalPath);
        InitializeDiskGpt(_physicalPath);
        CreatePrimaryPartition(_physicalPath);

        // 5. Wait for volume to appear, then find its GUID path
        _volumeGuid = WaitForVolume(_physicalPath);

        // 6. Assign a temporary drive letter
        _driveLetter = FindFreeDriveLetter();
        if (!SetVolumeMountPoint($@"{_driveLetter}\", _volumeGuid))
            throw new InvalidOperationException("SetVolumeMountPoint failed", Marshal.GetExceptionForHR(Marshal.GetLastPInvokeError()));

        // 7. Safeguard: verify the volume we're about to format is on our VHD
        var diskNumber = ExtractDiskNumber(_physicalPath);
        if (!IsVolumeOnDisk(_volumeGuid, diskNumber))
            throw new InvalidOperationException($"SAFETY: Volume {_volumeGuid} is NOT on our VHD disk {_physicalPath}. Aborting format.");

        // 8. Format as ReFS using FormatEx
        FormatAsReFs($@"{_driveLetter}:\", clusterSize);
    }

    private static unsafe void CreateDynamicVhd(string path, ulong maxInternalSize)
    {
        var storageType = new VIRTUAL_STORAGE_TYPE
        {
            DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHDX,
            VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT,
        };

        var parameters = new CREATE_VIRTUAL_DISK_PARAMETERS
        {
            Version = CREATE_VIRTUAL_DISK_VERSION.CREATE_VIRTUAL_DISK_VERSION_2,
            Anonymous = new CREATE_VIRTUAL_DISK_PARAMETERS._Anonymous_e__Union
            {
                Version2 = new CREATE_VIRTUAL_DISK_PARAMETERS._Anonymous_e__Union._Version2_e__Struct
                {
                    MaximumSize = maxInternalSize,
                }
            }
        };

        SafeFileHandle handle;
        var err = CreateVirtualDisk(
            storageType,
            path,
            VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_NONE,
            default,
            CREATE_VIRTUAL_DISK_FLAG.CREATE_VIRTUAL_DISK_FLAG_NONE,
            0,
            parameters,
            null,
            out handle);

        if (err != WIN32_ERROR.ERROR_SUCCESS)
            throw new InvalidOperationException($"CreateVirtualDisk failed for {path}: {err}");

        handle.Dispose();
    }

    private static string GetPhysicalPath(SafeFileHandle handle)
    {
        var bufferSize = 512u;
        Span<char> buffer = stackalloc char[(int)bufferSize / sizeof(char)];
        var err = GetVirtualDiskPhysicalPath(handle, ref bufferSize, buffer);
        if (err != WIN32_ERROR.ERROR_SUCCESS)
            throw new InvalidOperationException($"GetVirtualDiskPhysicalPath failed: {err}");
        var len = buffer.IndexOf('\0');
        return len >= 0 ? new string(buffer[..len]) : new string(buffer);
    }

    private static SafeFileHandle OpenDisk(string physPath)
    {
        var handle = CreateFile(
            physPath,
            (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL);
        if (handle.IsInvalid)
            throw new InvalidOperationException($"Failed to open disk {physPath}: {Marshal.GetLastPInvokeError()}");
        return handle;
    }

    /// <summary>
    /// Verify that the given physical path actually belongs to our VHD handle.
    /// Prevents accidental operations on real disks if something goes wrong.
    /// </summary>
    private static void VerifyDiskIsOurVhd(SafeFileHandle vhdHandle, string expectedPhysPath)
    {
        var actualPhysPath = GetPhysicalPath(vhdHandle);
        if (!string.Equals(actualPhysPath, expectedPhysPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"SAFETY: Physical path mismatch. Expected '{expectedPhysPath}' but VHD reports '{actualPhysPath}'. Aborting.");
    }

    /// <summary>
    /// Verify that a disk has no existing volumes with data on it.
    /// Prevents accidentally wiping a disk that has partitions in use.
    /// </summary>
    private static void VerifyDiskHasNoExistingVolumes(string physPath)
    {
        var diskNumber = ExtractDiskNumber(physPath);

        Span<char> volBuf = stackalloc char[260];
        var findHandle = FindFirstVolume(volBuf);
        if (findHandle.IsInvalid) return; // no volumes at all — safe

        try
        {
            do
            {
                var nullIdx = volBuf.IndexOf('\0');
                var volumeGuid = nullIdx >= 0 ? new string(volBuf[..nullIdx]) : new string(volBuf);
                if (IsVolumeOnDisk(volumeGuid, diskNumber))
                {
                    // Check if this volume has a mount point (drive letter) — that means it's in active use
                    var mountRoot = $@"{volumeGuid}";
                    if (Directory.Exists(mountRoot))
                    {
                        try
                        {
                            var entries = Directory.GetFileSystemEntries(mountRoot);
                            if (entries.Length > 0)
                                throw new InvalidOperationException(
                                    $"SAFETY: Disk {physPath} has an existing volume {volumeGuid} with {entries.Length} files/dirs. Aborting.");
                        }
                        catch (IOException)
                        {
                            // Volume exists but can't be read — likely unformatted, which is fine
                        }
                    }
                }
            } while (FindNextVolume((HANDLE)findHandle.DangerousGetHandle(), volBuf));
        }
        finally
        {
            findHandle.Dispose();
        }
    }

    private static unsafe void InitializeDiskGpt(string physPath)
    {
        // Safeguard: verify no existing volumes with data
        VerifyDiskHasNoExistingVolumes(physPath);

        using var disk = OpenDisk(physPath);
        var h = (HANDLE)disk.DangerousGetHandle();

        // 1. Delete any existing drive layout
        uint bytesReturned;
        DeviceIoControl(h, IOCTL_DISK_DELETE_DRIVE_LAYOUT,
            null, 0, null, 0, &bytesReturned, null);
        // Ignore failure — disk may not have a layout yet

        // 2. Initialize as GPT
        var createDisk = new CREATE_DISK
        {
            PartitionStyle = PARTITION_STYLE.PARTITION_STYLE_GPT,
            Anonymous = new CREATE_DISK._Anonymous_e__Union
            {
                Gpt = new CREATE_DISK_GPT
                {
                    DiskId = Guid.NewGuid(),
                    MaxPartitionCount = 128,
                }
            }
        };

        if (!DeviceIoControl(h, IOCTL_DISK_CREATE_DISK,
            &createDisk, (uint)sizeof(CREATE_DISK),
            null, 0, &bytesReturned, null))
            throw new InvalidOperationException($"IOCTL_DISK_CREATE_DISK failed: {Marshal.GetLastPInvokeError()}");

        // 3. Tell the driver to re-read the partition table
        if (!DeviceIoControl(h, IOCTL_DISK_UPDATE_PROPERTIES,
            null, 0, null, 0, &bytesReturned, null))
            throw new InvalidOperationException($"IOCTL_DISK_UPDATE_PROPERTIES failed: {Marshal.GetLastPInvokeError()}");
    }

    private static unsafe void CreatePrimaryPartition(string physPath)
    {
        using var disk = OpenDisk(physPath);
        var h = (HANDLE)disk.DangerousGetHandle();

        // Read current layout to determine usable space
        var bufSize = DRIVE_LAYOUT_INFORMATION_EX.SizeOf(128);
        var buf = new byte[bufSize];

        fixed (byte* pBuf = buf)
        {
            uint bytesReturned;
            if (!DeviceIoControl(h, IOCTL_DISK_GET_DRIVE_LAYOUT_EX,
                    null, 0,
                    pBuf, (uint)bufSize,
                    &bytesReturned, null))
                throw new InvalidOperationException($"IOCTL_DISK_GET_DRIVE_LAYOUT_EX failed: {Marshal.GetLastPInvokeError()}");

            // Parse GPT info from the current layout
            // Gpt union at offset 8: DiskId(16) + StartingUsableOffset(8) + UsableLength(8) + MaxPartitionCount(4)
            var diskId = *(Guid*)(pBuf + 8);
            var startingUsableOffset = *(long*)(pBuf + 24);
            var usableLength = *(long*)(pBuf + 32);
        
            // Build a new layout with one primary partition
            var newBufSize = DRIVE_LAYOUT_INFORMATION_EX.SizeOf(1);
            var newBuf = new byte[newBufSize];
            fixed (byte* pNew = newBuf)
            {
                var pNewLayout = (DRIVE_LAYOUT_INFORMATION_EX*)pNew;
                
                // Header
                pNewLayout->PartitionStyle = (uint)PARTITION_STYLE.PARTITION_STYLE_GPT;
                pNewLayout->Anonymous.Gpt.DiskId = diskId;
                pNewLayout->Anonymous.Gpt.StartingUsableOffset = startingUsableOffset;
                pNewLayout->Anonymous.Gpt.UsableLength = usableLength;
                pNewLayout->Anonymous.Gpt.MaxPartitionCount = 128;
                pNewLayout->PartitionCount = 1;

                var entries = pNewLayout->PartitionEntry.AsSpan(1);
                ref var entry = ref entries[0];

                // First partition entry at offset 56
                entry.PartitionStyle = PARTITION_STYLE.PARTITION_STYLE_GPT;
                entry.StartingOffset = startingUsableOffset;
                entry.PartitionLength = usableLength;
                entry.PartitionNumber = 0; // auto-assign
                entry.Anonymous.Gpt.PartitionType = new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"); // PartitionType = BASIC_DATA
                entry.Anonymous.Gpt.PartitionId = Guid.NewGuid();

                if (!DeviceIoControl(h, IOCTL_DISK_SET_DRIVE_LAYOUT_EX,
                    pNew, (uint)newBufSize,
                    null, 0,
                    &bytesReturned, null))
                    throw new InvalidOperationException($"IOCTL_DISK_SET_DRIVE_LAYOUT_EX failed: {Marshal.GetLastPInvokeError()}");
            }
        }

        // Update the driver's view
        uint br;
        DeviceIoControl(h, IOCTL_DISK_UPDATE_PROPERTIES,
            null, 0, null, 0, &br, null);
    }

    private static string WaitForVolume(string physPath)
    {
        var diskNumber = ExtractDiskNumber(physPath);

        Span<char> volBuf = stackalloc char[260];
        for (int attempt = 0; attempt < 30; attempt++)
        {
            Thread.Sleep(500);

            var findHandle = FindFirstVolume(volBuf);
            if (findHandle.IsInvalid) continue;

            try
            {
                do
                {
                    var nullIdx = volBuf.IndexOf('\0');
                    var volumeGuid = nullIdx >= 0 ? new string(volBuf[..nullIdx]) : new string(volBuf);
                    if (IsVolumeOnDisk(volumeGuid, diskNumber))
                        return volumeGuid;
                } while (FindNextVolume((HANDLE)findHandle.DangerousGetHandle(), volBuf));
            }
            finally
            {
                findHandle.Dispose();
            }
        }

        throw new TimeoutException($"Volume on {physPath} did not appear within 15 seconds");
    }

    private static int ExtractDiskNumber(string physPath)
    {
        var idx = physPath.LastIndexOf("PhysicalDrive", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) throw new InvalidOperationException($"Unexpected physical path: {physPath}");
        return int.Parse(physPath[(idx + "PhysicalDrive".Length)..]);
    }

    private static unsafe bool IsVolumeOnDisk(string volumeGuid, int diskNumber)
    {
        // Open the volume (strip trailing backslash for CreateFile)
        var volumePath = volumeGuid.TrimEnd('\\');
        using var handle = CreateFile(
            volumePath,
            0, // no access needed for the IOCTL
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL);

        if (handle.IsInvalid) return false;

        var outBuf = new byte[VOLUME_DISK_EXTENTS.SizeOf(8)]; // space for up to 8 extents, which should be enough for our single-partition VHD
        fixed (byte* pOut = outBuf)
        {
            uint bytesReturned;
            if (!DeviceIoControl(
                (HANDLE)handle.DangerousGetHandle(),
                IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                null, 0,
                pOut, (uint)outBuf.Length,
                &bytesReturned,
                null))
                return false;

            var pOutDiskExtents = (VOLUME_DISK_EXTENTS*)pOut;
            var numExtents = pOutDiskExtents->NumberOfDiskExtents;
            if (numExtents < 1) return false;
            var extentDiskNumber = pOutDiskExtents->Extents.AsSpan((int)numExtents)[0].DiskNumber;
            return extentDiskNumber == diskNumber;
        }
    }

    private static string FindFreeDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(static d => d.Name[0]).ToHashSet();
        // Try T-Z first, then others
        foreach (var c in "ZYXWVUTSRQPONMLKJIHGFED")
        {
            if (!used.Contains(c))
                return $"{c}:";
        }
        throw new InvalidOperationException("No free drive letters available");
    }

    private static void FormatAsReFs(string rootPath, uint clusterSize)
    {
        uint formatError = 0;

        FormatEx(
            rootPath,
            MEDIA_TYPE.FixedMedia,
            "ReFS",
            "ReFSBeesTest",
            true, // quick format
            clusterSize,
            (command, subAction, pData) =>
            {
                if (command == FormatCommand.Done && subAction != 0)
                    formatError = subAction;
                return true;
            });

        if (formatError != 0)
            throw new InvalidOperationException($"FormatEx failed to format {rootPath} as ReFS", Marshal.GetExceptionForHR((int)formatError));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 1. Remove mount point
        if (_driveLetter != null && _volumeGuid != null)
        {
            try
            {
                DeleteVolumeMountPoint($@"{_driveLetter}\");
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to delete volume mount point: {0}", ex);
                
                /* best effort */
            }
        }

        // 2. Detach VHD
        if (_vhdHandle != null && !_vhdHandle.IsInvalid)
        {
            DetachVirtualDisk(_vhdHandle, DETACH_VIRTUAL_DISK_FLAG.DETACH_VIRTUAL_DISK_FLAG_NONE, 0);
            _vhdHandle.Dispose();
            _vhdHandle = null;
        }

        // 3. Delete VHDX file
        if (_vhdxPath != null)
        {
            try
            {
                File.Delete(_vhdxPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to delete VHDX file: {0}", ex);
                
                /* best effort */
            }
        }
    }
}
