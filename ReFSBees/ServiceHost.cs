using System.ComponentModel;
using System.Diagnostics;
using Windows.Win32.Foundation;
using Windows.Win32.System.Services;
using static Windows.Win32.PInvoke;

namespace ReFSBees;

/// <summary>Talks to the service control manager while running as a service.</summary>
public static unsafe class ServiceHost
{
    private static readonly CancellationTokenSource Stop = new();
    private static readonly Lock StatusLock = new();

    // Referenced here, as the garbage collector does not know that Windows uses them.
    private static readonly LPSERVICE_MAIN_FUNCTIONW MainFunction = ServiceMain;
    private static readonly LPHANDLER_FUNCTION_EX HandlerFunction = OnControl;

    private static Func<CancellationToken, int> _work = null!;
    private static SERVICE_STATUS_HANDLE _handle;
    private static SERVICE_STATUS_CURRENT_STATE _state = SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING;
    private static uint _checkPoint;
    private static Timer? _stillStopping;

    /// <summary>Returns when the service has stopped.</summary>
    /// <param name="work">Returns the exit code.</param>
    /// <exception cref="Win32Exception">The process was not started by the service control manager.</exception>
    public static void Run(Func<CancellationToken, int> work)
    {
        _work = work;
        fixed (char* name = "") // ignored, as the process has only one service
        {
            var service = new SERVICE_TABLE_ENTRYW { lpServiceName = name, lpServiceProc = MainFunction };
            if (!StartServiceCtrlDispatcher([service, default])) // ends with an empty entry
                throw new Win32Exception();
        }
    }

    private static void ServiceMain(uint argumentCount, PWSTR* arguments)
    {
        _handle = RegisterServiceCtrlHandlerEx("", HandlerFunction, null);
        if (_handle.IsNull)
            throw new Win32Exception();
        SetStatus(SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING);
        var exitCode = _work(Stop.Token);
        SetStatus(SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED, exitCode);
    }

    private static uint OnControl(uint control, uint eventType, void* eventData, void* context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP or SERVICE_CONTROL_PRESHUTDOWN:
                SetStatus(SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING);
                _stillStopping ??= new Timer(
                    static _ => SetStatus(SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING), null, 2000, 2000);
                Stop.Cancel();
                return 0;
            case SERVICE_CONTROL_INTERROGATE:
                return 0;
            default:
                return (uint)WIN32_ERROR.ERROR_CALL_NOT_IMPLEMENTED;
        }
    }

    private static void SetStatus(SERVICE_STATUS_CURRENT_STATE state, int exitCode = 0)
    {
        lock (StatusLock)
        {
            if (_state == SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED)
                return; // the timer was late
            _state = state;
            var pending = state == SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING;
            var status = new SERVICE_STATUS
            {
                dwServiceType = ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = state,
                dwControlsAccepted = state == SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING
                    ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_PRESHUTDOWN
                    : 0,
                dwWin32ExitCode = exitCode == 0 ? 0 : (uint)WIN32_ERROR.ERROR_SERVICE_SPECIFIC_ERROR,
                dwServiceSpecificExitCode = (uint)exitCode,
                dwCheckPoint = pending ? ++_checkPoint : 0, // shows that it is not stuck
                dwWaitHint = pending ? 30_000u : 0,
            };
            SetServiceStatus(_handle, in status);
        }
    }

    /// <summary>
    /// Keep running <paramref name="work"/> until it is told to stop, whatever happens to the volume: it may be on an
    /// external drive. Returns the exit code.
    /// </summary>
    /// <param name="work">Returns only when it is told to stop.</param>
    /// <param name="report">Receives problems, but not the same one over and over.</param>
    public static int KeepRunning(
        Action<CancellationToken> work, TimeSpan retryDelay, Action<string> report, CancellationToken stop)
    {
        string? lastProblem = null;
        while (true)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                work(stop);
                return 0;
            }
            catch (CorruptionException ex)
            {
                report($"DATA CORRUPTION: {ex.Message} {CorruptionException.Advice}");
                return CorruptionException.ExitCode; // the service is only restarted after crashes
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (ex.Message != lastProblem || Stopwatch.GetElapsedTime(start) > retryDelay)
                    report($"{ex.Message} Trying again until it works.");
                lastProblem = ex.Message;
                if (stop.IsCancellationRequested)
                    return 1;
            }
            if (stop.WaitHandle.WaitOne(retryDelay))
                return 0;
        }
    }
}
