using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal sealed class Dock : IDisposable
{
    // MagDock 3837:1012, vendor collection FF00:0001. See OpenMouse's dock.js.
    private const byte ReadLighting = 0x07;
    private const byte WriteLighting = 0x27;
    private const int Payload = 7; // Includes Windows' zero report ID at offset 0.
    private const int ReportLength = 65; // A 64-byte HID report plus the zero report ID.
    private const int IoTimeout = 500;
    private readonly SafeFileHandle handle;

    internal sealed class Lighting
    {
        // The reply stores direction separately; the write packs it after RGB.
        internal readonly byte[] Values = new byte[10];

        internal bool Enabled { get { return Values[0] == 1; } }

        internal void SetColor(LightingSettings settings)
        {
            Values[0] = 1;
            Values[1] = settings.Effect;
            Values[4] = settings.Brightness;
            Values[5] = 0; // Music sync off.
            Values[6] = settings.Color.R;
            Values[7] = settings.Color.G;
            Values[8] = settings.Color.B;
        }

        internal bool Matches(LightingSettings settings)
        {
            return Enabled && Values[1] == settings.Effect && Values[4] == settings.Brightness && Values[5] == 0 &&
                Values[6] == settings.Color.R && Values[7] == settings.Color.G && Values[8] == settings.Color.B;
        }

        public override string ToString()
        {
            return String.Format("{0}; effect {1}; brightness {2}/4; RGB #{3:X2}{4:X2}{5:X2}",
                Enabled ? "On" : "Off", Values[1], Values[4], Values[6], Values[7], Values[8]);
        }
    }

    private Dock(SafeFileHandle handle)
    {
        this.handle = handle;
    }

    internal static T WithAccess<T>(Func<Dock, T> action)
    {
        // The window and the service run in different Windows sessions.
        var permissions = new MutexSecurity();
        var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        permissions.AddAccessRule(new MutexAccessRule(users, MutexRights.FullControl, AccessControlType.Allow));
        var service = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        permissions.AddAccessRule(new MutexAccessRule(service, MutexRights.FullControl, AccessControlType.Allow));
        bool created;
        using (var access = new Mutex(false, @"Global\MchoseDockLight-3837-1012", out created, permissions))
        {
            try
            {
                if (!access.WaitOne(2000))
                    throw new IOException("Another operation is using the dock.");
            }
            catch (AbandonedMutexException)
            {
                // This thread now owns the mutex; read the actual dock state again.
            }

            try
            {
                using (var dock = Open())
                    return action(dock);
            }
            finally
            {
                access.ReleaseMutex();
            }
        }
    }

    private static Dock Open()
    {
        foreach (string path in HidPaths())
        {
            if (path.IndexOf("vid_3837&pid_1012", StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            SafeFileHandle handle = OpenHid(path, 0x40000000); // FILE_FLAG_OVERLAPPED
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try
            {
                HidCaps caps = GetCaps(handle);
                if (caps.UsagePage == 0xFF00 && caps.Usage == 1 &&
                    caps.InputLength == ReportLength && caps.OutputLength == ReportLength)
                    return new Dock(handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            handle.Dispose();
        }
        throw new IOException("Док-станция MCHOSE MagDock не найдена.");
    }

    internal static SafeFileHandle OpenHid(string path, uint flags)
    {
        return CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, flags, IntPtr.Zero);
    }

    internal static IEnumerable<string> HidPaths()
    {
        Guid hid;
        HidD_GetHidGuid(out hid);
        IntPtr devices = SetupDiGetClassDevs(ref hid, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (devices == new IntPtr(-1))
            throw new Win32Exception();

        try
        {
            for (uint index = 0; ; index++)
            {
                var entry = new DeviceInterface { Size = Marshal.SizeOf(typeof(DeviceInterface)) };
                if (!SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref hid, index, ref entry))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 259) // ERROR_NO_MORE_ITEMS
                        yield break;
                    throw new Win32Exception(error);
                }
                yield return GetPath(devices, ref entry);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devices);
        }
    }

    internal Lighting Read()
    {
        Send(ReadLighting, new byte[0]);
        var reply = new byte[ReportLength];
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < IoTimeout)
        {
            int count = Transfer(reply, false, Math.Max(0, IoTimeout - (int)deadline.ElapsedMilliseconds));
            if (count < Payload + 30 || reply[0] != 0 || reply[1] != 0xAA ||
                reply[2] != ReadLighting || (reply[3] != 0 && reply[3] != 2))
                continue;

            var lighting = new Lighting();
            Array.Copy(reply, Payload, lighting.Values, 0, 9);
            lighting.Values[9] = reply[Payload + 29];
            return lighting;
        }
        throw new IOException("The dock did not return its lighting state.");
    }

    internal Lighting Set(LightingSettings settings, bool keepCurrentColor = false)
    {
        Lighting lighting = Read();
        if (keepCurrentColor && lighting.Enabled)
            return lighting;
        if (settings == null ? !lighting.Enabled : lighting.Matches(settings))
            return lighting;

        if (settings == null)
            lighting.Values[0] = 0;
        else
            lighting.SetColor(settings);

        Send(WriteLighting, lighting.Values);
        Thread.Sleep(400);
        Lighting actual = Read();
        if (settings == null ? actual.Enabled : !actual.Matches(settings))
            throw new IOException("The dock did not confirm the requested lighting state: " + actual);
        return actual;
    }

    private void Send(byte command, byte[] values)
    {
        var report = new byte[ReportLength];
        report[1] = 0xAA;
        report[2] = command;
        report[6] = (byte)values.Length;
        Array.Copy(values, 0, report, Payload, values.Length);
        if (Transfer(report, true, IoTimeout) != report.Length)
            throw new IOException("Windows sent an incomplete HID report.");
    }

    private unsafe int Transfer(byte[] report, bool write, int timeout)
    {
        using (var completed = new EventWaitHandle(false, EventResetMode.ManualReset))
        fixed (byte* buffer = report)
        {
            var operation = new NativeOverlapped { EventHandle = completed.SafeWaitHandle.DangerousGetHandle() };
            int count;
            bool done = write ? WriteFile(handle, buffer, report.Length, IntPtr.Zero, &operation) :
                ReadFile(handle, buffer, report.Length, IntPtr.Zero, &operation);
            if (!done)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 997) // ERROR_IO_PENDING
                    throw new Win32Exception(error);
            }
            if (!done && !completed.WaitOne(timeout))
            {
                CancelIoEx(handle, &operation);
                // Keep the report and OVERLAPPED alive until cancellation completes.
                GetOverlappedResult(handle, &operation, out count, true);
                throw new IOException("Timed out waiting for the dock over USB.");
            }
            if (!GetOverlappedResult(handle, &operation, out count, false))
                throw new Win32Exception();
            return count;
        }
    }

    public void Dispose()
    {
        handle.Dispose();
    }

    internal static HidCaps GetCaps(SafeFileHandle handle)
    {
        IntPtr data;
        if (!HidD_GetPreparsedData(handle, out data))
            throw new Win32Exception();
        try
        {
            var caps = new HidCaps();
            if (HidP_GetCaps(data, ref caps) != 0x110000)
                throw new IOException("Could not read the HID descriptor.");
            return caps;
        }
        finally
        {
            HidD_FreePreparsedData(data);
        }
    }

    private static string GetPath(IntPtr devices, ref DeviceInterface entry)
    {
        uint length;
        SetupDiGetDeviceInterfaceDetail(devices, ref entry, IntPtr.Zero, 0, out length, IntPtr.Zero);
        if (length == 0)
            throw new Win32Exception();

        IntPtr detail = Marshal.AllocHGlobal((int)length);
        try
        {
            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetail(devices, ref entry, detail, length, out length, IntPtr.Zero))
                throw new Win32Exception();
            return Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterface
    {
        public int Size;
        public Guid ClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    internal struct HidCaps
    {
        public ushort Usage, UsagePage, InputLength, OutputLength, FeatureLength;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, ref HidCaps caps);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr devices, IntPtr info, ref Guid guid,
        uint index, ref DeviceInterface entry);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr devices, ref DeviceInterface entry,
        IntPtr detail, uint size, out uint required, IntPtr info);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadFile(SafeFileHandle file, byte* buffer, int size,
        IntPtr count, NativeOverlapped* operation);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool WriteFile(SafeFileHandle file, byte* buffer, int size,
        IntPtr count, NativeOverlapped* operation);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool CancelIoEx(SafeFileHandle file, NativeOverlapped* operation);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool GetOverlappedResult(SafeFileHandle file, NativeOverlapped* operation,
        out int count, bool wait);
}
