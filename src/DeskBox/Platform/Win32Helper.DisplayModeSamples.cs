using DeskBox.Services.Display;

namespace DeskBox.Platform;

public static partial class Win32Helper
{
    private const int EnumRegistrySettings = -2;

    /// <summary>
    /// Samples every attached monitor's current mode against its persisted
    /// registry mode. Monitors whose modes cannot be read are skipped, so an
    /// unreadable display can never report a transient downgrade.
    /// </summary>
    internal static IReadOnlyList<DisplayModeSample> GetDisplayModeSamples()
    {
        var deviceNames = new List<string>(4);
        try
        {
            EnumDisplayMonitors(
                IntPtr.Zero,
                IntPtr.Zero,
                (IntPtr hMonitor, IntPtr _, ref RECT _, IntPtr _) =>
                {
                    var info = new MONITORINFOEX
                    {
                        cbSize = MONITORINFOEX.SizeInBytes
                    };
                    if (GetMonitorInfoEx(hMonitor, ref info))
                    {
                        string deviceName = info.GetDeviceName();
                        if (!string.IsNullOrWhiteSpace(deviceName))
                        {
                            deviceNames.Add(deviceName);
                        }
                    }

                    return true;
                },
                IntPtr.Zero);

            var samples = new List<DisplayModeSample>(deviceNames.Count);
            foreach (string deviceName in deviceNames)
            {
                var current = new DEVMODE { dmSize = DEVMODE.SizeInBytes };
                var registry = new DEVMODE { dmSize = DEVMODE.SizeInBytes };
                if (!EnumDisplaySettings(deviceName, EnumCurrentSettings, ref current) ||
                    !EnumDisplaySettings(deviceName, EnumRegistrySettings, ref registry))
                {
                    continue;
                }

                samples.Add(new DisplayModeSample(
                    deviceName,
                    (int)current.dmPelsWidth,
                    (int)current.dmPelsHeight,
                    (int)registry.dmPelsWidth,
                    (int)registry.dmPelsHeight));
            }

            return samples;
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return [];
        }
    }
}
