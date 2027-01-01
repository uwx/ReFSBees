using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Services;
using static Windows.Win32.PInvoke;

namespace ReFSBees.Configurator;

public enum ServiceState
{
    NotInstalled,
    Stopped,
    StartPending,
    StopPending,
    Running,
    Paused,
    Unknown,
}

/// <summary>Service settings as passed to ReFSBees on the command line.</summary>
internal sealed record ServiceSettings
{
    public long HashTableSize { get; init; } = 1L << 30;
    public int? BlockSize { get; init; }
    public int? Workers { get; init; }
    public bool Verify { get; init; }
    public int RescanDays { get; init; } = 30;
    public long MinDedupSize { get; init; } = 16 * 1024;
    public string? StateDirectory { get; init; }
    public string? LogFile { get; init; }
}

/// <summary>Installs, controls and inspects the ReFSBees services through ReFSBees.exe and the service control manager.</summary>
internal static class ServiceControl
{
    public static string ReFSBeesPath => Path.Combine(AppContext.BaseDirectory, "ReFSBees.exe");

    public static string LogDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReFSBees");

    /// <summary>The same name ReFSBees gives its service for a volume, e.g. ReFSBees-R.</summary>
    public static string ServiceName(string volume)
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

    public static string LogPathFor(string volume) => Path.Combine(LogDirectory, ServiceName(volume) + ".log");

    public static ServiceState GetState(string volume)
    {
        try
        {
            using var manager = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (manager.IsInvalid)
                return ServiceState.Unknown;
            using var service = OpenService(manager, ServiceName(volume), SERVICE_QUERY_STATUS);
            if (service.IsInvalid)
            {
                return Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST
                    ? ServiceState.NotInstalled
                    : ServiceState.Unknown;
            }
            return QueryServiceStatus(service, out var status) ? Map(status.dwCurrentState) : ServiceState.Unknown;
        }
        catch
        {
            return ServiceState.Unknown;
        }
    }

    private static ServiceState Map(SERVICE_STATUS_CURRENT_STATE state) => state switch
    {
        SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED => ServiceState.Stopped,
        SERVICE_STATUS_CURRENT_STATE.SERVICE_START_PENDING => ServiceState.StartPending,
        SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING => ServiceState.StopPending,
        SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING => ServiceState.Running,
        SERVICE_STATUS_CURRENT_STATE.SERVICE_PAUSED => ServiceState.Paused,
        _ => ServiceState.Unknown,
    };

    /// <summary>The binary path and arguments of an installed service, or null.</summary>
    public static unsafe string? GetCommandLine(string volume)
    {
        try
        {
            using var manager = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (manager.IsInvalid)
                return null;
            using var service = OpenService(manager, ServiceName(volume), SERVICE_QUERY_CONFIG);
            if (service.IsInvalid)
                return null;

            var raw = new SC_HANDLE(service.DangerousGetHandle());
            uint needed = 0;
            QueryServiceConfig(raw, null, 0, &needed);
            if (needed == 0)
                return null;
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!QueryServiceConfig(raw, (QUERY_SERVICE_CONFIGW*)buffer, needed, &needed))
                    return null;
                return ((QUERY_SERVICE_CONFIGW*)buffer)->lpBinaryPathName.ToString();
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
    }

    public static async Task StartAsync(string volume)
    {
        using var manager = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (manager.IsInvalid)
            throw new Win32Exception();
        using var service = OpenService(manager, ServiceName(volume), (SERVICE_START | SERVICE_QUERY_STATUS));
        if (service.IsInvalid)
            throw new Win32Exception();
        if (!StartService(service, default))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != (int)WIN32_ERROR.ERROR_SERVICE_ALREADY_RUNNING)
                throw new Win32Exception(error);
        }
        await WaitForAsync(service, SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING, TimeSpan.FromMinutes(1));
    }

    public static async Task StopAsync(string volume)
    {
        using var manager = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (manager.IsInvalid)
            throw new Win32Exception();
        using var service = OpenService(manager, ServiceName(volume), (SERVICE_STOP | SERVICE_QUERY_STATUS));
        if (service.IsInvalid)
            throw new Win32Exception();
        if (!ControlService(service, SERVICE_CONTROL_STOP, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is not ((int)WIN32_ERROR.ERROR_SERVICE_NOT_ACTIVE or (int)WIN32_ERROR.ERROR_SERVICE_CANNOT_ACCEPT_CTRL))
                throw new Win32Exception(error);
        }
        await WaitForAsync(service, SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED, TimeSpan.FromMinutes(5));
    }

    private static async Task WaitForAsync(SafeHandle service, SERVICE_STATUS_CURRENT_STATE wanted, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (!QueryServiceStatus(service, out var status))
                throw new Win32Exception();
            if (status.dwCurrentState == wanted)
                return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The service did not reach {wanted} in time.");
            await Task.Delay(250);
        }
    }

    /// <summary>Run ReFSBees.exe with the given arguments and collect its output.</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(string[] args)
    {
        var startInfo = new ProcessStartInfo(ReFSBeesPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start ReFSBees.exe.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var text = (await output + await error).Trim();
        return (process.ExitCode, text);
    }

    public static ServiceSettings ParseSettings(string? commandLine)
    {
        var settings = new ServiceSettings();
        if (string.IsNullOrWhiteSpace(commandLine))
            return settings;
        var args = SplitCommandLine(commandLine).Skip(1).ToArray();
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            switch (name)
            {
                case "--verify":
                    settings = settings with { Verify = true };
                    break;
                case "--hash-table-size" when i + 1 < args.Length && TryParseSize(args[++i], out var hash):
                    settings = settings with { HashTableSize = hash };
                    break;
                case "--min-dedup-size" when i + 1 < args.Length && TryParseSize(args[++i], out var min):
                    settings = settings with { MinDedupSize = min };
                    break;
                case "--block-size" when i + 1 < args.Length && TryParseSize(args[++i], out var block) && block is >= 4096 and <= 1024 * 1024:
                    settings = settings with { BlockSize = (int)block };
                    break;
                case "--workers" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var workers) && workers > 0:
                    settings = settings with { Workers = workers };
                    break;
                case "--rescan-days" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var days):
                    settings = settings with { RescanDays = days };
                    break;
                case "--state-directory" when i + 1 < args.Length:
                    settings = settings with { StateDirectory = args[++i] };
                    break;
                case "--log" when i + 1 < args.Length:
                    settings = settings with { LogFile = args[++i] };
                    break;
                case "--volume" when i + 1 < args.Length:
                    i++;
                    break;
            }
        }
        return settings;
    }

    public static string[] BuildArgs(string volume, ServiceSettings settings)
    {
        var args = new List<string>
        {
            "--volume", volume,
            "--hash-table-size", FormatSize(settings.HashTableSize),
            "--min-dedup-size", FormatSize(settings.MinDedupSize),
            "--rescan-days", settings.RescanDays.ToString(CultureInfo.InvariantCulture),
        };
        if (settings.BlockSize is int blockSize)
        {
            args.Add("--block-size");
            args.Add(FormatSize(blockSize));
        }
        if (settings.Workers is int workers)
        {
            args.Add("--workers");
            args.Add(workers.ToString(CultureInfo.InvariantCulture));
        }
        if (settings.Verify)
            args.Add("--verify");
        if (!string.IsNullOrWhiteSpace(settings.StateDirectory))
        {
            args.Add("--state-directory");
            args.Add(settings.StateDirectory.Trim());
        }
        if (!string.IsNullOrWhiteSpace(settings.LogFile))
        {
            args.Add("--log");
            args.Add(settings.LogFile.Trim());
        }
        return args.ToArray();
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30 && bytes % (1L << 30) == 0)
            return $"{bytes >> 30}GB";
        if (bytes >= 1L << 20 && bytes % (1L << 20) == 0)
            return $"{bytes >> 20}MB";
        if (bytes >= 1L << 10 && bytes % (1L << 10) == 0)
            return $"{bytes >> 10}KB";
        return bytes.ToString(CultureInfo.InvariantCulture);
    }

    public static bool TryParseSize(string text, out long bytes)
    {
        bytes = 0;
        var digits = text.AsSpan().TrimEnd("KMGTBkmgtb");
        var shift = text.AsSpan(digits.Length).ToString().ToUpperInvariant() switch
        {
            "" or "B" => 0,
            "K" or "KB" => 10,
            "M" or "MB" => 20,
            "G" or "GB" => 30,
            "T" or "TB" => 40,
            _ => -1,
        };
        if (shift < 0 || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number > long.MaxValue >> shift)
            return false;
        bytes = number << shift;
        return true;
    }

    /// <summary>Split a Windows command line into arguments, respecting quotes and backslash escapes.</summary>
    public static List<string> SplitCommandLine(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var backslashes = 1;
                while (i + 1 < commandLine.Length && commandLine[i + 1] == '\\')
                {
                    backslashes++;
                    i++;
                }
                if (i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 1)
                    {
                        current.Append('"');
                        i++;
                    }
                    hasToken = true;
                }
                else
                {
                    current.Append('\\', backslashes);
                    hasToken = true;
                }
            }
            else if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }
        if (hasToken)
            args.Add(current.ToString());
        return args;
    }

    /// <summary>Cluster size of a volume, or 0 if it could not be read.</summary>
    public static int GetClusterSize(string root)
    {
        if (GetDiskFreeSpace(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
            return (int)(sectorsPerCluster * bytesPerSector);
        return 0;
    }
}
