using System.ComponentModel;
using ReFSBees;

if (args.Contains("--help"))
{
    Console.WriteLine(Options.Usage);
    return 0;
}

var command = args is ["--service" or "--install-service" or "--uninstall-service" or "--uninstall-all-services", ..] ? args[0] : null;
if (command is not null)
    args = args[1..];

if (command == "--uninstall-all-services")
{
    if (args.Length > 0)
    {
        Console.Error.WriteLine("--uninstall-all-services takes no arguments.");
        return 2;
    }

    try
    {
        var removed = ServiceInstaller.UninstallAll();
        foreach (var name in removed)
            Console.WriteLine($"{name} was stopped and removed. Its hash table and scan position were kept.");
        return 0;
    }
    catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        return 1;
    }
}

Options options;
try
{
    options = Options.Parse(args);
    if (command is not null && (options.Once || options.DryRun))
        throw new FormatException("A service cannot be used with --once or --dry-run.");
}
catch (FormatException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Options.Usage);
    return 2;
}

try
{
    switch (command)
    {
        case "--install-service":
            return Install();
        case "--uninstall-service":
            ServiceInstaller.Uninstall(options.Volume);
            Console.WriteLine($"{ServiceInstaller.NameFor(options.Volume)} was stopped and removed. Its hash table and scan position were kept.");
            return 0;
        case "--service":
            ServiceHost.Run(RunService);
            return 0;
    }

    var shutdown = ShutdownSignal.Register();
    Run(shutdown);
    if (shutdown.IsCancellationRequested)
        Console.WriteLine("Stopped");
    return 0;
}
catch (CorruptionException ex)
{
    Console.Error.WriteLine($"DATA CORRUPTION: {ex.Message}");
    Console.Error.WriteLine(CorruptionException.Advice);
    return CorruptionException.ExitCode;
}
catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

void Run(CancellationToken stop)
{
    Privileges.EnableBackupAndRestore();
    using var daemon = new Daemon(options);
    daemon.Run(stop);
}

int RunService(CancellationToken stop)
{
    using var log = new ServiceLog(ServiceInstaller.LogPathFor(options.Volume));
    Console.SetOut(log.CreateWriter());
    Console.SetError(log.CreateWriter());
    Console.WriteLine("Started");
    using var onStop = stop.Register(static () => Console.WriteLine("Stopping"));
    var exitCode = ServiceHost.KeepRunning(Run, TimeSpan.FromMinutes(1), Report, stop);
    Console.WriteLine("Stopped");
    return exitCode;

    void Report(string problem)
    {
        Console.Error.WriteLine(problem);
        ServiceInstaller.ReportEvent($"{ServiceInstaller.NameFor(options.Volume)}: {problem}");
    }
}

int Install()
{
    Privileges.EnableBackupAndRestore(); // fails if not elevated
    var program = Environment.ProcessPath!;
    if (Permissions.FindUnprotected(program) is { } unprotected)
    {
        Console.Error.WriteLine($"Error: Users without administrator rights can change {unprotected}. The service runs with full " +
                                "access to this computer, so they could use it to take over. Move ReFSBees to a directory in " +
                                $"{Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)}, and install it from there.");
        return 1;
    }

    new VolumeHandle(options.Volume, options.StateDirectory).Dispose(); // the service would just wait for a wrong one
    Permissions.CreateProtectedDirectory(ServiceInstaller.LogDirectory, readable: true);
    ServiceInstaller.Install(options.Volume, ServiceInstaller.CommandLine(program, args));
    Console.WriteLine($"{ServiceInstaller.NameFor(options.Volume)} was installed and started. It writes to {ServiceInstaller.LogPathFor(options.Volume)}.");
    return 0;
}
