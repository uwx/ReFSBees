using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

public static class Privileges
{
    /// <summary>
    /// Let the process open files regardless of their access control lists.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">The process is not elevated.</exception>
    public static void EnableBackupAndRestore()
    {
        Enable("SeBackupPrivilege");
        Enable("SeRestorePrivilege");
    }

    private static unsafe void Enable(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess_SafeHandle(), TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES, out var token))
            throw new Win32Exception();
        using (token)
        {
            if (!LookupPrivilegeValue(null, name, out var luid))
                throw new Win32Exception();

            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1 };
            privileges.Privileges[0] = new LUID_AND_ATTRIBUTES
            {
                Luid = luid,
                Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED,
            };

            // Succeeds with ERROR_NOT_ALL_ASSIGNED if the token lacks the privilege.
            if (!AdjustTokenPrivileges((HANDLE)token.DangerousGetHandle(), false, &privileges, 0, null, null))
                throw new Win32Exception();
            if (Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_NOT_ALL_ASSIGNED)
                throw new UnauthorizedAccessException("ReFSBees must be run as administrator.");
        }
    }
}
