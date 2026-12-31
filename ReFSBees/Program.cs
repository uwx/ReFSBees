using System.ComponentModel;
using ReFSBees;

if (args.Contains("--help"))
{
    Console.WriteLine(Options.Usage);
    return 0;
}

Options options;
try
{
    options = Options.Parse(args);
}
catch (FormatException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Options.Usage);
    return 2;
}

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

try
{
    Privileges.EnableBackupAndRestore();
    using var daemon = new Daemon(options);
    daemon.Run(shutdown.Token);
    return 0;
}
catch (CorruptionException ex)
{
    Console.Error.WriteLine($"DATA CORRUPTION: {ex.Message}");
    Console.Error.WriteLine("Stopped to prevent further damage. Restore the file from a backup and check the disk before running ReFSBees again.");
    return 3;
}
catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}
