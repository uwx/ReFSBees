using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.EventLog;
using Windows.Win32.System.Services;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

/// <summary>Installs and removes Windows services that run ReFSBees, one per volume.</summary>
public static unsafe class ServiceInstaller
{
    /// <summary>Windows waits this long for the state to be saved before it shuts down.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromMinutes(5);

    private const string EventSourceKey = @"SYSTEM\CurrentControlSet\Services\EventLog\Application\ReFSBees";

    /// <summary>The name of the service for a volume, e.g. ReFSBees-R.</summary>
    public static string NameFor(string volume)
    {
        var name = new StringBuilder("ReFSBees");
        var separate = true;
        foreach (var c in volume)
        {
            if (!char.IsLetterOrDigit(c))
            {
                separate = true;
                continue;
            }
            if (separate)
                name.Append('-');
            name.Append(char.ToUpperInvariant(c));
            separate = false;
        }
        return name.ToString();
    }

    public static string LogDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReFSBees");

    public static string LogPathFor(string volume) => Path.Combine(LogDirectory, NameFor(volume) + ".log");

    /// <summary>The command line for the service. It runs in another directory, so paths are made absolute.</summary>
    /// <param name="args">Valid arguments for ReFSBees.</param>
    public static string CommandLine(string program, ReadOnlySpan<string> args)
    {
        var line = new StringBuilder(Quote(program)).Append(" --service");
        for (var i = 0; i < args.Length; i++)
        {
            var isPath = i > 0 && (args[i - 1] is "--log" or "--state-directory"
                                   || (args[i - 1] is "--volume" && args[i].Length > 3)); // or else a drive
            line.Append(' ').Append(Quote(isPath ? Path.GetFullPath(args[i]) : args[i]));
        }
        return line.ToString();
    }

    private static string Quote(string argument)
    {
        if (argument.Contains('"'))
            throw new FormatException($"Invalid character in '{argument}'.");
        if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace))
            return argument;

        var backslashes = argument.Length - argument.AsSpan().TrimEnd('\\').Length; // would escape the quote
        return $"\"{argument}{new string('\\', backslashes)}\"";
    }

    /// <summary>Install the service and start it.</summary>
    /// <exception cref="Win32Exception">It could not be installed or started.</exception>
    public static void Install(string volume, string commandLine)
    {
        // Lets the event viewer show our messages. The file comes with Windows.
        using (var key = Registry.LocalMachine.CreateSubKey(EventSourceKey))
        {
            key.SetValue("EventMessageFile", @"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll", RegistryValueKind.ExpandString);
            key.SetValue("TypesSupported", 7);
        }

        using var manager = OpenManager(SC_MANAGER_CREATE_SERVICE);
        using var service = CreateService(
            manager, NameFor(volume), $"ReFSBees ({volume})", SERVICE_ALL_ACCESS, ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
            SERVICE_START_TYPE.SERVICE_AUTO_START, SERVICE_ERROR.SERVICE_ERROR_NORMAL, commandLine, null, null, null, null);
        if (service.IsInvalid)
            throw new Win32Exception();

        try
        {
            Configure(service, volume);
            if (!StartService(service, default))
                throw new Win32Exception();
        }
        catch
        {
            DeleteService(service);
            throw;
        }
    }

    private static void Configure(SafeHandle service, string volume)
    {
        fixed (char* text = $"Deduplicates files on {volume} using block cloning.")
        {
            var description = new SERVICE_DESCRIPTIONW { lpDescription = text };
            Change(SERVICE_CONFIG.SERVICE_CONFIG_DESCRIPTION, &description);
        }

        var delayed = new SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = true };
        Change(SERVICE_CONFIG.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, &delayed);

        // Without this, it would only get the few seconds that all services have together.
        var preshutdown = new SERVICE_PRESHUTDOWN_INFO { dwPreshutdownTimeout = (uint)StopTimeout.TotalMilliseconds };
        Change(SERVICE_CONFIG.SERVICE_CONFIG_PRESHUTDOWN_INFO, &preshutdown);

        // Only applies to crashes, e.g. if the drive with the memory-mapped hash table is unplugged.
        var restart = new SC_ACTION { Type = SC_ACTION_TYPE.SC_ACTION_RESTART, Delay = 60_000 };
        var failure = new SERVICE_FAILURE_ACTIONSW { dwResetPeriod = 24 * 60 * 60, cActions = 1, lpsaActions = &restart };
        Change(SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS, &failure);

        void Change(SERVICE_CONFIG what, void* info)
        {
            if (!ChangeServiceConfig2W(service, what, info))
                throw new Win32Exception();
        }
    }

    /// <summary>Stop the service, which saves its state, and remove it. Its state is kept.</summary>
    /// <exception cref="Win32Exception">There is no such service, or it does not stop.</exception>
    public static void Uninstall(string volume) => UninstallByName(NameFor(volume));

    /// <summary>Stop and remove every service that runs ReFSBees, for all volumes. Their state is kept.</summary>
    /// <exception cref="Win32Exception">One of the services could not be removed.</exception>
    public static IReadOnlyList<string> UninstallAll()
    {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (services is null)
            return [];

        var removed = new List<string>();
        Win32Exception? firstError = null;
        foreach (var name in services.GetSubKeyNames()
                     .Where(static name => name.StartsWith("ReFSBees-", StringComparison.OrdinalIgnoreCase))
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                UninstallByName(name);
                removed.Add(name);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is (int)WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST
                                                or (int)WIN32_ERROR.ERROR_SERVICE_MARKED_FOR_DELETE)
            {
                // Already gone, or another process is finishing the removal.
            }
            catch (Win32Exception ex)
            {
                firstError ??= ex;
            }
        }

        if (firstError is not null)
            throw firstError;
        return removed;
    }

    private static void UninstallByName(string name)
    {
        using var manager = OpenManager(SC_MANAGER_CONNECT);
        using var service = OpenService(manager, name, SERVICE_ALL_ACCESS);
        if (service.IsInvalid)
            throw new Win32Exception();

        StopAndWait(service);
        if (!DeleteService(service) && Marshal.GetLastPInvokeError() != (int)WIN32_ERROR.ERROR_SERVICE_MARKED_FOR_DELETE)
            throw new Win32Exception();
    }

    private static void StopAndWait(SafeHandle service)
    {
        if (!ControlService(service, SERVICE_CONTROL_STOP, out _)
            && Marshal.GetLastPInvokeError() is not ((int)WIN32_ERROR.ERROR_SERVICE_NOT_ACTIVE
                or (int)WIN32_ERROR.ERROR_SERVICE_CANNOT_ACCEPT_CTRL)) // it is stopping already
            throw new Win32Exception();

        for (var deadline = DateTime.UtcNow + StopTimeout; ; Thread.Sleep(200))
        {
            if (!QueryServiceStatus(service, out var status))
                throw new Win32Exception();
            if (status.dwCurrentState == SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED)
                return;
            if (DateTime.UtcNow > deadline)
                throw new Win32Exception((int)WIN32_ERROR.ERROR_SERVICE_REQUEST_TIMEOUT);
        }
    }

    private static CloseServiceHandleSafeHandle OpenManager(uint access)
    {
        var manager = OpenSCManager(null, null, access);
        return manager.IsInvalid ? throw new Win32Exception() : manager;
    }

    /// <summary>Write an error to the Windows event log.</summary>
    internal static void ReportEvent(string message)
    {
        using var log = RegisterEventSource(null, "ReFSBees");
        if (!log.IsInvalid)
            PInvoke.ReportEvent(log, REPORT_EVENT_TYPE.EVENTLOG_ERROR_TYPE, 0, 1, default, [message], default);
    }
}
