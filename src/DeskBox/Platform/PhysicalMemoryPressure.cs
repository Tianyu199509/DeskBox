using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

/// <summary>
/// Sample Windows' system-wide low-memory signal only when maintenance is
/// already due. No polling thread or subscription that spins while signaled.
/// </summary>
internal static partial class PhysicalMemoryPressure
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeWaitHandle CreateMemoryResourceNotification(int notificationType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryMemoryResourceNotification(SafeWaitHandle resource,
        [MarshalAs(UnmanagedType.Bool)] out bool signaled);

    internal static bool IsLow()
    {
        try
        {
            const int LowMemoryResourceNotification = 0;
            using var resource = CreateMemoryResourceNotification(LowMemoryResourceNotification);
            return !resource.IsInvalid && QueryMemoryResourceNotification(resource, out bool low) && low;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
