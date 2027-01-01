using NUnitLite;
using Windows.Win32.System.Console;
using static Windows.Win32.PInvoke;

if (args is ["soak" or "control" or "power" or "check", ..])
    return ReFSBees.Test.Soak.Run(args);

// Needs a process of its own, as a process can only be attached to one console.
if (args is ["stop", var how, var processId])
    return Stop(how, uint.Parse(processId)) ? 0 : 1;

return new AutoRun().Execute(args);

// Stop another process the way a user or Windows would.
static bool Stop(string how, uint processId)
{
    if (how == "end-session")
        return PostMessage(FindWindow("ReFSBees shutdown", null), WM_ENDSESSION, 1, 0);

    FreeConsole();
    if (!AttachConsole(processId))
        return false;
    if (how == "close")
    {
        var window = GetConsoleWindow();
        FreeConsole(); // or this process would be ended, too
        return PostMessage(window, WM_CLOSE, 0, 0);
    }
    PHANDLER_ROUTINE ignore = static _ => true;
    SetConsoleCtrlHandler(ignore, true);
    var sent = GenerateConsoleCtrlEvent(how == "ctrl-c" ? CTRL_C_EVENT : CTRL_BREAK_EVENT, 0);
    Thread.Sleep(1000); // until this process has received it, too
    GC.KeepAlive(ignore);
    return sent;
}
