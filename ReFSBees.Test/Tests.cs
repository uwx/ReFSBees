using System.Management;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Vhd;
using Microsoft.Win32.SafeHandles;
using static Windows.Win32.PInvoke;

namespace ReFSBees.Test;

public class Tests
{
    private static void CreateDynamicVirtualHardDisk(string path, ulong maxInternalSize)
    {
        var scope = new ManagementScope(@"root\virtualization", null);
        var imageService = Utility.GetServiceObject(scope, "Msvm_ImageManagementService")!;

        var inParams = imageService.GetMethodParameters("CreateDynamicVirtualHardDisk");
        inParams["Path"] = path;
        inParams["MaxInternalSize"] = maxInternalSize;
        var outParams = imageService.InvokeMethod("CreateDynamicVirtualHardDisk", inParams, null);
        if ((uint)outParams["ReturnValue"] == ReturnCode.Started)
        {
            if (Utility.JobCompleted(outParams, scope))
            {
                Console.WriteLine("{0} was created successfully.", inParams["Path"]);
            }
            else
            {
                Console.WriteLine("Unable to create {0}", inParams["Path"]);
            }
        }

        inParams.Dispose();
        outParams.Dispose();
        imageService.Dispose();
    }

    private SafeFileHandle? _handle;

    [SetUp]
    public unsafe void Setup()
    {
        const ulong vdiskSize = 100UL * 1024 * 1024; // 100mb
        var testVhdx = Path.GetFullPath("test.vhdx");
        CreateDynamicVirtualHardDisk(testVhdx, vdiskSize);
        var virtualStorageType = new VIRTUAL_STORAGE_TYPE()
        {
            DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHDX,
            VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT,
        };
        var error = OpenVirtualDisk(virtualStorageType, testVhdx, VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_ALL, OPEN_VIRTUAL_DISK_FLAG.OPEN_VIRTUAL_DISK_FLAG_NONE, null, out _handle);
        if (error != WIN32_ERROR.ERROR_SUCCESS)
        {
            Assert.Fail($"OpenVirtualDisk({testVhdx}) returned an error: {error}");
        }

        error = AttachVirtualDisk(_handle, default, ATTACH_VIRTUAL_DISK_FLAG.ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER, 0, null, null);
        if (error != WIN32_ERROR.ERROR_SUCCESS)
        {
            Assert.Fail($"AttachVirtualDisk({_handle}) returned an error: {error}");
        }
    }

    [TearDown]
    public void TearDown()
    {
        if (_handle != null)
        {
            DetachVirtualDisk(_handle, DETACH_VIRTUAL_DISK_FLAG.DETACH_VIRTUAL_DISK_FLAG_NONE, 0);
                
            _handle.Dispose();
            _handle = null;
        }
    }

    [Test]
    public void Test1()
    {
        Assert.Pass();
    }
}