using System.Runtime.InteropServices;
using DeskBox.Helpers;
using static DeskBox.Platform.MonitorAndBackdropInterop;

namespace DeskBox.Platform;

public static partial class Win32Helper
{
    public const int WM_MOUSEHWHEEL = 0x020E;
    private const uint GwChild = 5;
    private const uint GwHwndNext = 2;

    private const uint SPI_GETWHEELSCROLLLINES = 0x0068;
    private const uint SPI_GETWHEELSCROLLCHARS = 0x006C;
    private const uint SPI_GETMOUSEWHEELROUTING = 0x201C;

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial IntPtr SendMessage(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam);

    [LibraryImport("user32.dll")]
    public static partial int GetMessageTime();

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoInt(
        uint uiAction,
        uint uiParam,
        out int pvParam,
        uint fWinIni);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoUInt(
        uint uiAction,
        uint uiParam,
        out uint pvParam,
        uint fWinIni);

    public static void AllowMouseWheelMessages(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        AllowWindowMessage(hWnd, (uint)WM_MOUSEWHEEL, "WM_MOUSEWHEEL");
        AllowWindowMessage(hWnd, (uint)WM_MOUSEHWHEEL, "WM_MOUSEHWHEEL");
    }

    public static void AllowMouseWheelMessagesForWindowTree(IntPtr rootHwnd)
    {
        if (rootHwnd == IntPtr.Zero || !IsWindow(rootHwnd))
        {
            return;
        }

        AllowMouseWheelMessages(rootHwnd);

        Span<char> classBuf = stackalloc char[96];
        Span<char> nestedBuf = stackalloc char[96];
        for (IntPtr child = GetWindow(rootHwnd, GwChild);
             child != IntPtr.Zero;
             child = GetWindow(child, GwHwndNext))
        {
            int len = GetClassName(child, classBuf);
            ReadOnlySpan<char> className = len > 0 ? classBuf[..len] : ReadOnlySpan<char>.Empty;
            if (!TransientInputFocusGuard.IsPreferredContentIslandClass(className))
            {
                continue;
            }

            AllowMouseWheelMessages(child);
            for (IntPtr nested = GetWindow(child, GwChild);
                 nested != IntPtr.Zero;
                 nested = GetWindow(nested, GwHwndNext))
            {
                int nestedLen = GetClassName(nested, nestedBuf);
                ReadOnlySpan<char> nestedClass = nestedLen > 0 ? nestedBuf[..nestedLen] : ReadOnlySpan<char>.Empty;
                if (TransientInputFocusGuard.IsInputSiteWindowClass(nestedClass))
                {
                    AllowMouseWheelMessages(nested);
                }
            }
        }
    }

    public static bool TryGetWheelScrollLines(out uint lines) =>
        SystemParametersInfoUInt(SPI_GETWHEELSCROLLLINES, 0, out lines, 0);

    public static bool TryGetWheelScrollChars(out uint chars) =>
        SystemParametersInfoUInt(SPI_GETWHEELSCROLLCHARS, 0, out chars, 0);

    public static (bool? HoverInactiveWindowScrollEnabled, int? MouseWheelRoutingRaw, int? WheelScrollLines, int? WheelScrollChars)
        QuerySystemMouseWheelParameters()
    {
        int? wheelLines = TryGetWheelScrollLines(out uint lines)
            ? (lines == uint.MaxValue ? -1 : unchecked((int)Math.Min(lines, int.MaxValue)))
            : null;
        int? wheelChars = TryGetWheelScrollChars(out uint chars)
            ? (chars == uint.MaxValue ? -1 : unchecked((int)Math.Min(chars, int.MaxValue)))
            : null;

        int? routingRaw = SystemParametersInfoInt(SPI_GETMOUSEWHEELROUTING, 0, out int spiRouting, 0)
            ? spiRouting
            : null;
        int? effectiveRouting = routingRaw ?? TryReadDesktopMouseWheelRoutingRegistryValue();
        bool? hoverEnabled = effectiveRouting.HasValue
            ? effectiveRouting.Value != 0
            : true;

        return (hoverEnabled, effectiveRouting, wheelLines, wheelChars);
    }

    private static int? TryReadDesktopMouseWheelRoutingRegistryValue()
    {
        try
        {
            using var desktopKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Control Panel\Desktop",
                writable: false);
            object? raw = desktopKey?.GetValue("MouseWheelRouting");
            return raw switch
            {
                int intVal => intVal,
                string strVal when int.TryParse(strVal, out int parsed) => parsed,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }
}
