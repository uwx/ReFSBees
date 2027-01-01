using System.Security.AccessControl;
using System.Security.Principal;

namespace ReFSBees;

/// <summary>Keeps users without administrator rights from making a service do things for them.</summary>
public static class Permissions
{
    // They can do anything anyway.
    private static readonly SecurityIdentifier[] Trusted =
    [
        new(WellKnownSidType.LocalSystemSid, null),
        new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // TrustedInstaller
    ];

    private const FileSystemRights Replace =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private const FileSystemRights Modify = Replace | FileSystemRights.WriteData | FileSystemRights.AppendData;

    /// <summary>
    /// Look for a file or directory that lets others than administrators change a program, by replacing it or by adding
    /// to or changing what is next to it. Returns null if there is none.
    /// </summary>
    public static string? FindUnprotected(string program)
    {
        var directory = new FileInfo(program).Directory!;
        if (IsUnprotected(directory, Modify))
            return directory.FullName;
        for (var parent = directory.Parent; parent is not null; parent = parent.Parent)
        {
            if (IsUnprotected(parent, Replace))
                return parent.FullName;
        }
        return directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .FirstOrDefault(static entry => IsUnprotected(entry, Modify))?.FullName;
    }

    private static bool IsUnprotected(FileSystemInfo entry, FileSystemRights rights)
    {
        const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner;
        FileSystemSecurity security = entry is DirectoryInfo directory
            ? directory.GetAccessControl(sections)
            : ((FileInfo)entry).GetAccessControl(sections);

        // Owners can change permissions.
        return !Trusted.Contains(security.GetOwner(typeof(SecurityIdentifier)))
               || security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                   .Cast<FileSystemAccessRule>()
                   .Any(rule => rule.AccessControlType == AccessControlType.Allow
                                && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                                && (rule.FileSystemRights & rights) != 0
                                && !Trusted.Contains(rule.IdentityReference));
    }

    /// <summary>Create a directory that only administrators can write to, unless it exists.</summary>
    public static void CreateProtectedDirectory(string path, bool readable = false)
    {
        if (Directory.Exists(path))
            return;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in Trusted[..2])
            Allow(sid, FileSystemRights.FullControl);
        if (readable)
            Allow(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
        security.CreateDirectory(path);

        void Allow(SecurityIdentifier sid, FileSystemRights rights)
            => security.AddAccessRule(new FileSystemAccessRule(
                sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
    }
}
