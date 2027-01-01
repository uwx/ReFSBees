using Windows.Win32.Foundation;
using Windows.Win32.System.Console;
using Windows.Win32.UI.WindowsAndMessaging;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

/// <summary>
/// Stops ReFSBees on Ctrl+C and Ctrl+Break, and when its console is closed, the user logs off, or Windows shuts down.
/// </summary>
internal static unsafe class ShutdownSignal
{
    private static readonly CancellationTokenSource Source = new();

    // Referenced here, as the garbage collector does not know that Windows uses them.
    private static readonly PHANDLER_ROUTINE ConsoleHandler = OnConsoleEvent;
    private static readonly WNDPROC WindowHandler = OnWindowMessage;

    public static CancellationToken Register()
    {
        SetConsoleCtrlHandler(ConsoleHandler, true);

        // Console events for logging off and shutting down are not sent to processes that have
        // loaded user32.dll, which .NET does. Those have to have a window to be told.
        new Thread(RunWindow) { IsBackground = true, Name = "Shutdown window" }.Start();
        return Source.Token;
    }

    /// <summary>Called on a thread of its own.</summary>
    private static BOOL OnConsoleEvent(uint type)
    {
        Source.Cancel();
        if (type is not (CTRL_C_EVENT or CTRL_BREAK_EVENT))
            WaitForExit();
        return true;
    }

    private static void RunWindow()
    {
        fixed (char* name = "ReFSBees shutdown")
        {
            var windowClass = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = WindowHandler, lpszClassName = name,
            };
            RegisterClassEx(in windowClass);

            // Never shown. It must not be a message-only window, as those are not told either.
            CreateWindowEx(0, name, name, WINDOW_STYLE.WS_OVERLAPPED, 0, 0, 0, 0, default, default, default, null);
        }
        while (GetMessage(out var message, default, 0, 0) > 0)
            DispatchMessage(in message);
    }

    private static LRESULT OnWindowMessage(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        // wParam is 0 if another program has prevented it.
        if (message != WM_ENDSESSION || wParam == 0)
            return DefWindowProc(window, message, wParam, lParam);

        Source.Cancel();
        WaitForExit();
        return default;
    }

    /// <summary>
    /// Windows ends the process as soon as a handler returns, or after a few seconds. So do not return,
    /// but let the main thread finish, which ends the process, too.
    /// </summary>
    private static void WaitForExit() => Thread.Sleep(Timeout.Infinite);
}
