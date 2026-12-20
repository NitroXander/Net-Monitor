using System.Runtime.InteropServices;

namespace NetMonitor.Service;

/// <summary>Minimal Service Control Manager integration (no reflection, NativeAOT-safe).</summary>
internal static unsafe partial class WindowsService
{
    public const string Name = "NetMonitor";

    private const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_START_PENDING = 2;
    private const uint SERVICE_STOP_PENDING = 3;
    private const uint SERVICE_RUNNING = 4;
    private const uint SERVICE_ACCEPT_STOP = 0x1;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x4;
    private const uint SERVICE_CONTROL_STOP = 1;
    private const uint SERVICE_CONTROL_SHUTDOWN = 5;
    private const int ERROR_FAILED_SERVICE_CONTROLLER_CONNECT = 1063;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_TABLE_ENTRY
    {
        public IntPtr ServiceName;
        public IntPtr ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcher(SERVICE_TABLE_ENTRY* table);

    [LibraryImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr RegisterServiceCtrlHandlerEx(string name, delegate* unmanaged<uint, uint, IntPtr, IntPtr, uint> handler, IntPtr context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(IntPtr handle, SERVICE_STATUS* status);

    private static IntPtr s_statusHandle;
    private static readonly ManualResetEventSlim StopRequested = new();

    /// <summary>Runs under the SCM. Returns false when the process was not started as a service.</summary>
    public static bool TryRun()
    {
        var name = Marshal.StringToHGlobalUni(Name);
        try
        {
            var table = stackalloc SERVICE_TABLE_ENTRY[2];
            table[0] = new SERVICE_TABLE_ENTRY
            {
                ServiceName = name,
                ServiceProc = (IntPtr)(delegate* unmanaged<uint, IntPtr, void>)&ServiceMain,
            };
            table[1] = default;
            if (StartServiceCtrlDispatcher(table))
                return true;
            var error = Marshal.GetLastPInvokeError();
            if (error != ERROR_FAILED_SERVICE_CONTROLLER_CONNECT)
                Log.Error($"StartServiceCtrlDispatcher failed with error {error}");
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }

    [UnmanagedCallersOnly]
    private static void ServiceMain(uint argc, IntPtr argv)
    {
        s_statusHandle = RegisterServiceCtrlHandlerEx(Name, &Handler, IntPtr.Zero);
        if (s_statusHandle == IntPtr.Zero)
            return;

        Report(SERVICE_START_PENDING, 10_000);
        ServiceRuntime? runtime = null;
        try
        {
            Log.Init(ServiceRuntime.DataDirectory);
            runtime = new ServiceRuntime();
            runtime.Start();
            Report(SERVICE_RUNNING);
            StopRequested.Wait();
            Report(SERVICE_STOP_PENDING, 10_000);
        }
        catch (Exception ex)
        {
            Log.Error("Service failed", ex);
        }
        finally
        {
            runtime?.Dispose();
            Report(SERVICE_STOPPED);
        }
    }

    [UnmanagedCallersOnly]
    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control is SERVICE_CONTROL_STOP or SERVICE_CONTROL_SHUTDOWN)
        {
            Report(SERVICE_STOP_PENDING, 10_000);
            StopRequested.Set();
        }
        return 0;
    }

    private static uint s_checkPoint;

    private static void Report(uint state, uint waitHint = 0)
    {
        var status = new SERVICE_STATUS
        {
            ServiceType = SERVICE_WIN32_OWN_PROCESS,
            CurrentState = state,
            ControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0,
            WaitHint = waitHint,
            CheckPoint = state is SERVICE_RUNNING or SERVICE_STOPPED ? 0 : ++s_checkPoint,
        };
        SetServiceStatus(s_statusHandle, &status);
    }
}
