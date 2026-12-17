using Microsoft.Win32;
using System.Runtime.InteropServices;
using Windows.UI;

namespace DeskBox.Platform;

/// <summary>
/// Reads Windows' wallpaper configuration without capturing the desktop.
/// </summary>
public static class DesktopWallpaperReadOps
{
    internal readonly record struct Wallpaper(string? FileName, Color? Background, Win32Helper.RECT? Span = null);

    // Run on a worker: querying Explorer and resolving a file can both block.
    internal static Wallpaper ForMonitor(Win32Helper.RECT monitor)
    {
        try
        {
            if (ReadShellWallpaper(monitor) is { } source)
                return source;
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Explorer may be restarting. The shared wallpaper can still be read.
        }
        return new(TryResolveCurrentWallpaperImagePath(), null);
    }

    private static unsafe Wallpaper? ReadShellWallpaper(Win32Helper.RECT monitor)
    {
        // IDesktopWallpaper, ShObjIdl_core.h. Use the native interface for both JIT and NativeAOT.
        Guid clsid = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
        Guid iid = new("B92B56A9-8B55-4E14-9A89-0199BBB6F93B");
        const uint inProcOrLocalServer = 0x5;
        int initialized = Ole32NativeMethods.CoInitializeEx(0, 0);
        nint shell = 0;
        try
        {
            if (Ole32NativeMethods.CoCreateInstance(in clsid, 0, inProcOrLocalServer, in iid, out shell) < 0 ||
                shell == 0) return null;

            var getWallpaper = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)ComVtable.SlotPointer(shell, 4);
            var getPath = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)ComVtable.SlotPointer(shell, 5);
            var getCount = (delegate* unmanaged[Stdcall]<nint, uint*, int>)ComVtable.SlotPointer(shell, 6);
            var getRect = (delegate* unmanaged[Stdcall]<nint, nint, Win32Helper.RECT*, int>)ComVtable.SlotPointer(shell, 7);
            var getColor = (delegate* unmanaged[Stdcall]<nint, uint*, int>)ComVtable.SlotPointer(shell, 9);
            var getPosition = (delegate* unmanaged[Stdcall]<nint, int*, int>)ComVtable.SlotPointer(shell, 11);
            uint rgb = 0;
            Color? background = getColor(shell, &rgb) == 0
                ? Color.FromArgb(255, (byte)(rgb & 255), (byte)((rgb >> 8) & 255), (byte)((rgb >> 16) & 255))
                : null;
            int position = 0;
            const int spanPosition = 5;
            bool span = getPosition(shell, &position) == 0 && position == spanPosition;
            uint count = 0;
            if (getCount(shell, &count) < 0 || count > 128) return null;

            // IDesktopWallpaper enumeration includes detached devices and is
            // independent of the monitor numbers displayed in DeskBox.
            Win32Helper.RECT? union = null;
            string? file = null;
            for (uint i = 0; i < count; i++)
            {
                nint id = 0, path = 0;
                try
                {
                    if (getPath(shell, i, &id) != 0 || id == 0) continue;
                    Win32Helper.RECT bounds;
                    if (getRect(shell, id, &bounds) != 0 ||
                        bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom) continue;
                    if (span)
                    {
                        union = union is { } current ? new Win32Helper.RECT
                        {
                            Left = Math.Min(bounds.Left, current.Left), Top = Math.Min(bounds.Top, current.Top),
                            Right = Math.Max(bounds.Right, current.Right), Bottom = Math.Max(bounds.Bottom, current.Bottom)
                        } : bounds;
                    }
                    if (!bounds.Equals(monitor) || getWallpaper(shell, id, &path) != 0) continue;
                    // A successful empty result means a solid desktop. Never
                    // resurrect a stale TranscodedWallpaper in that case.
                    file = Marshal.PtrToStringUni(path) ?? string.Empty;
                    if (!span) break;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(path);
                    Marshal.FreeCoTaskMem(id);
                }
            }

            return file is null ? null : new Wallpaper(file, background, union);
        }
        finally
        {
            if (shell != 0) Marshal.Release(shell);
            if (initialized >= 0) Ole32NativeMethods.CoUninitialize();
        }
    }

    public static string? TryResolveCurrentWallpaperImagePath()
    {
        try
        {
            using RegistryKey? desktopKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: false);
            if (desktopKey?.GetValue("WallPaper") is string regPath &&
                !string.IsNullOrWhiteSpace(regPath) &&
                File.Exists(regPath))
            {
                return regPath;
            }
        }
        catch
        {
        }

        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                string transcoded = Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                if (File.Exists(transcoded))
                {
                    return transcoded;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    public static FileStream? TryOpenSharedReadStream(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            return new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch
        {
            return null;
        }
    }
}
