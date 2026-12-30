using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class MouseBattery
{
    internal const int PollIntervalMs = 60000;
    private const byte ReportId = 0x11;
    private const byte ReadStatus = 0xF9; // 0x06 with the protocol's byte inversion.
    private static readonly string[] DeviceIds = { "vid_3837&pid_4150", "vid_3837&pid_1001", "vid_5253&pid_1020" };

    internal static int? ReadPercent()
    {
        foreach (string path in Dock.HidPaths())
        {
            if (!Array.Exists(DeviceIds, id => path.IndexOf(id + "&mi_02", StringComparison.OrdinalIgnoreCase) >= 0))
                continue;

            using (var handle = Dock.OpenHid(path, 0))
            {
                if (handle.IsInvalid)
                    continue;

                try
                {
                    var caps = Dock.GetCaps(handle);
                    if (caps.UsagePage != 0xFF01 || caps.Usage != 1 ||
                        (caps.FeatureLength != 65 && caps.FeatureLength != 21))
                        continue;

                    int? level = ReadPercent(handle, 21);
                    if (!level.HasValue && caps.FeatureLength == 65)
                        level = ReadPercent(handle, caps.FeatureLength);
                    if (level.HasValue)
                        return level;
                }
                catch (Win32Exception)
                {
                    // The receiver may have been unplugged between enumeration and opening.
                }
                catch (IOException)
                {
                    // A disappearing HID descriptor is equivalent to an unavailable reading.
                }
            }
        }
        return null;
    }

    private static int? ReadPercent(SafeFileHandle handle, int length)
    {
        var request = new byte[length];
        for (int i = 0; i < request.Length; i++)
            request[i] = 0xFF;
        request[0] = ReportId;
        request[1] = ReadStatus;
        var reply = new byte[length];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!HidD_SetFeature(handle, request, request.Length))
                return null;
            Thread.Sleep(100);
            Array.Clear(reply, 0, reply.Length);
            reply[0] = ReportId;
            if (!HidD_GetFeature(handle, reply, reply.Length) || reply[0] != ReportId || reply[1] != ReadStatus)
                continue;

            int vendor = (reply[2] ^ 255) | ((reply[3] ^ 255) << 8);
            int product = (reply[4] ^ 255) | ((reply[5] ^ 255) << 8);
            int flags = reply[10] ^ 255;
            int level = reply[11] ^ 255;
            if ((vendor == 0x3837 || vendor == 0x5253) && product == 0x4150 && (flags & 8) != 0 && level <= 100)
                return level;
        }
        return null;
    }

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] buffer, int length);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] buffer, int length);
}
