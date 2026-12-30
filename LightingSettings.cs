using System;
using System.Drawing;
using System.Security.AccessControl;
using Microsoft.Win32;

internal sealed class LightingSettings
{
    private const string KeyName = @"Software\MchoseDockLight";
    private const string ValueName = "Lighting";
    private const string PausedName = "Paused";
    private const int DefaultValue = 0xFFFFFF;

    internal readonly Color Color;
    internal readonly byte Brightness;
    internal readonly bool ByBattery;
    internal readonly byte Effect;

    internal LightingSettings(Color color, byte brightness, bool byBattery = false, byte effect = 0)
    {
        Color = color;
        Brightness = brightness;
        ByBattery = byBattery;
        Effect = effect;
    }

    internal int Packed
    {
        get { return (ByBattery ? 0x08000000 : 0) | (Brightness << 24) | (Color.ToArgb() & 0xFFFFFF); }
    }

    private static LightingSettings FromPacked(object value)
    {
        int packed = value is int ? (int)value : DefaultValue;
        int brightness = (packed >> 24) & 7;
        if (brightness < 0 || brightness > 4)
            return new LightingSettings(Color.White, 0);
        return new LightingSettings(Color.FromArgb((packed >> 16) & 255, (packed >> 8) & 255, packed & 255),
            (byte)brightness, (packed & 0x08000000) != 0);
    }

    internal static LightingSettings Load(bool forService = false)
    {
        using (var shared = Registry.LocalMachine.OpenSubKey(KeyName))
        {
            if (shared != null)
                return FromPacked(shared.GetValue(ValueName));
        }
        if (forService)
            return FromPacked(DefaultValue);
        using (var personal = Registry.CurrentUser.OpenSubKey(KeyName))
            return FromPacked(personal == null ? null : personal.GetValue(ValueName));
    }

    internal void Save()
    {
        using (var personal = Registry.CurrentUser.CreateSubKey(KeyName))
            personal.SetValue(ValueName, Packed, RegistryValueKind.DWord);
        using (var shared = OpenSharedForWriting())
            if (shared != null)
                shared.SetValue(ValueName, Packed, RegistryValueKind.DWord);
    }

    internal static bool IsPaused()
    {
        using (var shared = Registry.LocalMachine.OpenSubKey(KeyName))
            return shared != null && Equals(shared.GetValue(PausedName), 1);
    }

    internal static void Pause(bool paused)
    {
        using (var shared = OpenSharedForWriting())
            if (shared != null)
                shared.SetValue(PausedName, paused ? 1 : 0, RegistryValueKind.DWord);
    }

    private static RegistryKey OpenSharedForWriting()
    {
        return Registry.LocalMachine.OpenSubKey(KeyName, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.SetValue);
    }

    internal LightingSettings ForLevel(int? percent)
    {
        if (!ByBattery || !percent.HasValue)
            return this;

        const int low = 15;
        if (percent.Value < low)
            return new LightingSettings(Color.Red, Brightness, effect: 1); // The dock pulses red on its own.

        double charge = (percent.Value - low) / (100.0 - low);
        int red = (int)Math.Round(255 * Math.Min(1, 2 * (1 - charge)));
        int green = (int)Math.Round(255 * Math.Min(1, 2 * charge));
        return new LightingSettings(Color.FromArgb(red, green, 0), Brightness);
    }
}
