using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string command = args.Length == 0 ? "" : args[0].ToLowerInvariant();
        if (command != "" && command != "service")
            AttachConsole(uint.MaxValue); // Keep the existing command-line modes in a GUI executable.

        try
        {
            switch (command)
            {
                case "":
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new LightingWindow());
                    return 0;
                case "service":
                    new LightingService().Run();
                    return 0;
                case "battery":
                    int? level = MouseBattery.ReadPercent();
                    Console.WriteLine(level.HasValue ? level.Value + "%" : "Mouse battery unavailable.");
                    return level.HasValue ? 0 : 1;
                case "on":
                case "off":
                case "status":
                    Console.WriteLine(command == "status" ? Dock.WithAccess(dock => dock.Read()) :
                        SetManual(command == "on" ? LightingSettings.Load() : null));
                    return 0;
                default:
                    Console.WriteLine("Usage: MchoseDockLight.exe on | off | status | battery");
                    return 2;
            }
        }
        catch (Exception error)
        {
            if (command == "service")
                LogError(error.Message);
            else if (command == "")
                MessageBox.Show(error.Message, "MCHOSE Dock Light", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static Dock.Lighting SetManual(LightingSettings settings)
    {
        int? charge = settings != null && settings.ByBattery ? MouseBattery.ReadPercent() : null;
        return Dock.WithAccess(dock =>
        {
            LightingSettings.Pause(settings == null);
            return dock.Set(settings == null ? null : settings.ForLevel(charge),
                keepCurrentColor: settings != null && settings.ByBattery && !charge.HasValue);
        });
    }

    internal static bool ApplyLighting(bool on, bool startup = false, bool resetPause = false)
    {
        try
        {
            if (!on)
                Dock.WithAccess(dock => dock.Set(null));
            else
            {
                if (resetPause && LightingSettings.IsPaused())
                    LightingSettings.Pause(false);
                var previous = LightingSettings.Load(forService: true);
                if (LightingSettings.IsPaused() || (!startup && !previous.ByBattery))
                    return true;

                int? level = previous.ByBattery ? MouseBattery.ReadPercent() : null;
                Dock.WithAccess(dock =>
                {
                    var current = LightingSettings.Load(forService: true);
                    if (LightingSettings.IsPaused() || (!startup && !current.ByBattery))
                        return null;
                    bool unavailable = current.ByBattery && !level.HasValue;
                    if (!startup && unavailable)
                        return null;
                    return dock.Set(current.ForLevel(level), keepCurrentColor: unavailable);
                });
            }
            return true;
        }
        catch (IOException error)
        {
            LogError(error.Message);
        }
        catch (Win32Exception error)
        {
            LogError(error.Message);
        }
        catch (UnauthorizedAccessException error)
        {
            LogError(error.Message);
        }
        return false;
    }

    internal static void LogError(string message)
    {
        try
        {
            EventLog.WriteEntry(LightingService.Name, message, EventLogEntryType.Warning);
        }
        catch (SystemException)
        {
            // An unavailable event log must not interrupt a power transition.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);
}
