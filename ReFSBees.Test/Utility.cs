using System.Management;

namespace ReFSBees.Test;

public static class Utility
{
    private static class JobState
    {
        public const ushort New = 2;
        public const ushort Starting = 3;
        public const ushort Running = 4;
        public const ushort Suspended = 5;
        public const ushort ShuttingDown = 6;
        public const ushort Completed = 7;
        public const ushort Terminated = 8;
        public const ushort Killed = 9;
        public const ushort Exception = 10;
        public const ushort Service = 11;
    }

    /// <summary>
    /// Common utility function to get a service object
    /// </summary>
    /// <param name="scope"></param>
    /// <param name="serviceName"></param>
    /// <returns></returns>
    public static ManagementObject? GetServiceObject(ManagementScope scope, string serviceName)
    {
        scope.Connect();
        var wmiPath = new ManagementPath(serviceName);
        var serviceClass = new ManagementClass(scope, wmiPath, null);
        var services = serviceClass.GetInstances();

        ManagementObject? serviceObject = null;

        foreach (var o in services)
        {
            var service = (ManagementObject)o;
            serviceObject = service;
        }

        return serviceObject;
    }

    public static ManagementObject GetHostSystemDevice(string deviceClassName, string deviceObjectElementName,
        ManagementScope scope)
    {
        var hostName = Environment.MachineName;
        var systemDevice = GetSystemDevice(deviceClassName, deviceObjectElementName, hostName, scope);
        return systemDevice;
    }


    public static ManagementObject GetSystemDevice
    (
        string deviceClassName,
        string deviceObjectElementName,
        string vmName,
        ManagementScope scope)
    {
        ManagementObject? systemDevice = null;
        var computerSystem = GetTargetComputer(vmName, scope);

        var systemDevices = computerSystem.GetRelated
        (
            deviceClassName,
            "Msvm_SystemDevice",
            null,
            null,
            "PartComponent",
            "GroupComponent",
            false,
            null
        );

        foreach (var o in systemDevices)
        {
            var device = (ManagementObject)o;
            if (string.Equals(device["ElementName"].ToString(), deviceObjectElementName, StringComparison.CurrentCultureIgnoreCase))
            {
                systemDevice = device;
                break;
            }
        }

        return systemDevice;
    }


    public static bool JobCompleted(ManagementBaseObject outParams, ManagementScope scope)
    {
        var jobCompleted = true;

        //Retrieve msvc_StorageJob path. This is a full wmi path
        var jobPath = (string)outParams["Job"];
        var job = new ManagementObject(scope, new ManagementPath(jobPath), null);
        //Try to get storage job information
        job.Get();
        while ((ushort)job["JobState"] == JobState.Starting
               || (ushort)job["JobState"] == JobState.Running)
        {
            Console.WriteLine("In progress... {0}% completed.", job["PercentComplete"]);
            Thread.Sleep(1000);
            job.Get();
        }

        //Figure out if job failed
        var jobState = (ushort)job["JobState"];
        if (jobState != JobState.Completed)
        {
            var jobErrorCode = (ushort)job["ErrorCode"];
            Console.WriteLine("Error Code:{0}", jobErrorCode);
            Console.WriteLine("ErrorDescription: {0}", (string)job["ErrorDescription"]);
            jobCompleted = false;
        }

        return jobCompleted;
    }


    public static ManagementObject? GetTargetComputer(string vmElementName, ManagementScope scope)
    {
        var query = $"select * from Msvm_ComputerSystem Where ElementName = '{vmElementName}'";

        var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query));

        var computers = searcher.Get();

        ManagementObject? computer = null;

        foreach (var o in computers)
        {
            var instance = (ManagementObject)o;
            computer = instance;
            break;
        }

        return computer;
    }

    public static ManagementObject? GetVirtualSystemSettingData(ManagementObject vm)
    {
        ManagementObject? vmSetting = null;
        var vmSettings = vm.GetRelated
        (
            "Msvm_VirtualSystemSettingData",
            "Msvm_SettingsDefineState",
            null,
            null,
            "SettingData",
            "ManagedElement",
            false,
            null
        );

        if (vmSettings.Count != 1)
        {
            throw new InvalidOperationException($"{vmSettings.Count} instance of Msvm_VirtualSystemSettingData was found");
        }

        foreach (var o in vmSettings)
        {
            var instance = (ManagementObject)o;
            vmSetting = instance;
            break;
        }

        return vmSetting;
    }


    enum ValueRole
    {
        Default = 0,
        Minimum = 1,
        Maximum = 2,
        Increment = 3
    }

    enum ValueRange
    {
        Default = 0,
        Minimum = 1,
        Maximum = 2,
        Increment = 3
    }


    //
    // Get RASD definitions
    //
    public static ManagementObject? GetResourceAllocationsettingDataDefault
    (
        ManagementScope scope,
        ushort resourceType,
        string resourceSubType,
        string otherResourceType
    )
    {
        ManagementObject? rasd = null;

        var query = resourceType == ResourceType.Other
            ? $"select * from Msvm_ResourcePool where ResourceType = '{resourceType}' and ResourceSubType = null and OtherResourceType = {otherResourceType}"
            : $"select * from Msvm_ResourcePool where ResourceType = '{resourceType}' and ResourceSubType ='{resourceSubType}' and OtherResourceType = null";

        var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query));

        var poolResources = searcher.Get();

        //Get pool resource allocation ability
        if (poolResources.Count == 1)
        {
            foreach (var o in poolResources)
            {
                var poolResource = (ManagementObject)o;
                var allocationCapabilities =
                    poolResource.GetRelated("Msvm_AllocationCapabilities");
                foreach (var o1 in allocationCapabilities)
                {
                    var allocationCapability = (ManagementObject)o1;
                    var settingDatas =
                        allocationCapability.GetRelationships("Msvm_SettingsDefineCapabilities");
                    foreach (var o2 in settingDatas)
                    {
                        var settingData = (ManagementObject)o2;
                        if (Convert.ToInt16(settingData["ValueRole"]) == (ushort)ValueRole.Default)
                        {
                            rasd = new ManagementObject(settingData["PartComponent"].ToString());
                            break;
                        }
                    }
                }
            }
        }

        return rasd;
    }


    public static ManagementObject? GetResourceAllocationsettingData
    (
        ManagementObject vm,
        ushort resourceType,
        string resourceSubType,
        string otherResourceType
    )
    {
        //vm->vmsettings->RASD for IDE controller
        ManagementObject? rasd = null;
        var settingDatas = vm.GetRelated("Msvm_VirtualSystemsettingData");
        foreach (var o in settingDatas)
        {
            var settingData = (ManagementObject)o;
            //retrieve the rasd
            var rasds = settingData.GetRelated("Msvm_ResourceAllocationsettingData");
            foreach (var o1 in rasds)
            {
                var rasdInstance = (ManagementObject)o1;
                if (Convert.ToUInt16(rasdInstance["ResourceType"]) == resourceType)
                {
                    //found the matching type
                    if (resourceType == ResourceType.Other)
                    {
                        if (rasdInstance["OtherResourceType"].ToString() == otherResourceType)
                        {
                            rasd = rasdInstance;
                            break;
                        }
                    }
                    else
                    {
                        if (rasdInstance["ResourceSubType"].ToString() == resourceSubType)
                        {
                            rasd = rasdInstance;
                            break;
                        }
                    }
                }
            }
        }

        return rasd;
    }
}