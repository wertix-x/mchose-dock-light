using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class LightingService
{
    internal const string Name = "MchoseDockLight";
    private const int Stopped = 1, StopPending = 3, Running = 4;
    private const int AcceptStop = 0x01, AcceptPowerEvent = 0x40, AcceptPreshutdown = 0x100;
    private const int ControlStop = 1, ControlInterrogate = 4, ControlPowerEvent = 13, ControlPreshutdown = 15;
    private const int Suspend = 4, ResumeSuspend = 7, ResumeAutomatic = 18;

    private readonly object stateLock = new object();
    private readonly AutoResetEvent changed = new AutoResetEvent(false);
    private bool suspended;
    private bool stopping;
    private IntPtr statusHandle;
    private ServiceStatus status;

    internal void Run()
    {
        var table = new[] { new TableEntry { Name = Name, Main = ServiceMain }, new TableEntry() };
        if (!StartServiceCtrlDispatcher(table))
            throw new Win32Exception();
    }

    private void ServiceMain(int argumentCount, IntPtr arguments)
    {
        ControlHandler handler = HandleControl;
        statusHandle = RegisterServiceCtrlHandlerEx(Name, handler, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero)
        {
            Program.LogError(new Win32Exception().Message);
            return;
        }

        try
        {
            lock (stateLock)
                SetStatus(Running);

            // USB can enumerate after the service starts, or come back late after resume.
            bool startup = true;
            bool resetPause = true;
            int attempts = 0;
            while (true)
            {
                int delay = Timeout.Infinite;
                lock (stateLock)
                {
                    if (stopping)
                    {
                        Program.ApplyLighting(false);
                        return;
                    }
                    if (!suspended)
                    {
                        if (Program.ApplyLighting(true, startup, resetPause))
                        {
                            startup = false;
                            attempts = 0;
                        }
                        else
                            attempts++;

                        resetPause = false;
                        delay = startup ? (attempts < 15 ? 2000 : 15000) : MouseBattery.PollIntervalMs;
                    }
                }

                if (changed.WaitOne(delay))
                {
                    attempts = 0;
                    resetPause = startup = true;
                }
            }
        }
        catch (Exception error)
        {
            Program.LogError(error.Message);
            status.ExitCode = 1064; // ERROR_EXCEPTION_IN_SERVICE
        }
        finally
        {
            lock (stateLock)
                SetStatus(Stopped);
            GC.KeepAlive(handler);
        }
    }

    private int HandleControl(int control, int eventType, IntPtr data, IntPtr context)
    {
        lock (stateLock)
        {
            if (control == ControlInterrogate)
                return 0;
            if (stopping)
                return 1061; // ERROR_SERVICE_CANNOT_ACCEPT_CTRL

            if (control == ControlStop || control == ControlPreshutdown)
            {
                stopping = true;
                SetStatus(StopPending);
                changed.Set();
                return 0;
            }

            if (control == ControlPowerEvent)
            {
                // Fast Startup can suspend the service instead of stopping it.
                if (eventType == Suspend)
                {
                    suspended = true;
                    Program.ApplyLighting(false);
                    changed.Set();
                }
                else if (suspended && (eventType == ResumeAutomatic || eventType == ResumeSuspend))
                {
                    suspended = false;
                    changed.Set();
                }
                return 0;
            }
            return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private void SetStatus(int state)
    {
        status.Type = 0x10; // SERVICE_WIN32_OWN_PROCESS
        status.State = state;
        status.Accepted = state == Running ? AcceptStop | AcceptPreshutdown | AcceptPowerEvent : 0;
        status.CheckPoint = state == StopPending ? 1 : 0;
        status.WaitHint = state == StopPending ? 3500 : 0;
        SetServiceStatus(statusHandle, ref status);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void MainCallback(int argumentCount, IntPtr arguments);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int ControlHandler(int control, int eventType, IntPtr data, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TableEntry
    {
        public string Name;
        public MainCallback Main;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type, State, Accepted, ExitCode, SpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcher([In] TableEntry[] table);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, ControlHandler handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}
