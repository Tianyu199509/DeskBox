using System.Runtime.InteropServices;

namespace DeskBox.Platform;

internal static unsafe partial class DesktopIconPositionInterop
{
    private const uint LvmGetItemCount = 0x1000 + 4;
    private const uint LvmGetNextItem = 0x1000 + 12;
    private const int FocusedAndSelected = 0x0001 | 0x0002;
    private const uint SmtoErrorOnExit = 0x0020;
    private const int ScanBudgetMs = 200; // Leave room for cleanup before the 250 ms STA watchdog.

    // These messages carry scalars only. A failed send must not look like a
    // successful zero count, no edit control, or no selected item.
    private static bool TryReadListValue(nint list, uint message, nuint w, nint l, out nuint value) =>
        Win32Helper.SendMessageTimeout(
            list, message, w, l, SmtoAbortIfHung | SmtoErrorOnExit, 35, out value) != 0;

    internal static int? ReadListViewCount(nint list) =>
        TryReadListValue(list, LvmGetItemCount, 0, 0, out nuint count) && count <= int.MaxValue
            ? (int)count
            : null;

    /// <summary>
    /// Called only for a verified desktop list on the existing hit-test STA.
    /// True requires a complete, consistent scan. False means occupied and null
    /// means unverifiable. Never cache a blank verdict between mouse downs.
    /// </summary>
    internal static bool? HitTestDesktopIcons(nint list, int x, int y, int count, long started)
    {
        if (list == 0 || count < 0 || !Win32Helper.IsWindowVisible(list) ||
            !TryGetClientPoint(list, x, y, out DesktopIconPoint point) ||
            Environment.TickCount64 - started >= ScanBudgetMs)
        {
            return null;
        }

        if (count > 0)
        {
            if (!TryAcquireDesktopFolderView(out DesktopViewHandles handles))
            {
                return null;
            }

            try
            {
                if (GetDesktopListView(handles.ShellView, out _) != list)
                {
                    return null;
                }

                bool? blank = CheckIconCells(handles.FolderView, list, point, count, started);
                if (blank != true)
                {
                    return blank;
                }
            }
            finally
            {
                handles.Release();
            }
        }

        // Also guard the empty fast path and a rename that started during the scan.
        if (ReadListViewCount(list) != count ||
            !TryReadListValue(list, LvmGetEditControl, 0, 0, out nuint edit) ||
            !Win32Helper.IsWindowVisible(list) ||
            Environment.TickCount64 - started >= ScanBudgetMs)
        {
            return null;
        }

        return edit == 0;
    }

    private static bool? CheckIconCells(
        nint view, nint list, DesktopIconPoint point, int count, long started)
    {
        // IFolderView::ItemCount, GetSpacing, Item and GetItemPosition. Include
        // virtual Shell items and auto-arranged icons, without resolving paths.
        nint* table = *(nint**)view;
        var itemCount = (delegate* unmanaged[Stdcall]<nint, uint, int*, int>)table[7];
        var getSpacing = (delegate* unmanaged[Stdcall]<nint, NativePoint*, int>)table[12];
        int actual = 0;
        NativePoint spacing = default;
        if (itemCount(view, SvgioAllView, &actual) != 0 || actual != count ||
            getSpacing(view, &spacing) != 0 ||
            !TryReadListValue(list, LvmGetNextItem, nuint.MaxValue, FocusedAndSelected, out nuint focused))
        {
            return null;
        }

        return ScanIconCells(
            point, new(spacing.X, spacing.Y), count, unchecked((int)focused), started,
            index => ReadIconPosition(view, index));
    }

    private static DesktopIconPoint? ReadIconPosition(nint view, int index)
    {
        nint* table = *(nint**)view;
        var item = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)table[6];
        var getPosition = (delegate* unmanaged[Stdcall]<nint, nint, NativePoint*, int>)table[11];
        nint pidl = 0;
        try
        {
            NativePoint position = default;
            if (item(view, index, &pidl) != 0 || pidl == 0 ||
                getPosition(view, pidl, &position) != 0)
            {
                return null;
            }

            return new(position.X, position.Y);
        }
        finally
        {
            if (pidl != 0)
            {
                CoTaskMemFree(pidl);
            }
        }
    }

    internal static bool? ScanIconCells(
        DesktopIconPoint point,
        DesktopIconPoint cell,
        int count,
        int expanded,
        long started,
        Func<int, DesktopIconPoint?> readPosition)
    {
        if (cell.X <= 0 || cell.Y <= 0 || count <= 0 || expanded < -1 || expanded >= count)
        {
            return null;
        }

        for (int index = 0; index < count; index++)
        {
            // Never use a partial enumeration as evidence of empty space.
            if (Environment.TickCount64 - started >= ScanBudgetMs ||
                readPosition(index) is not { } position)
            {
                return null;
            }

            if (MayHitIconOrLabel(point, position, cell, index == expanded))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MayHitIconOrLabel(
        DesktopIconPoint point, DesktopIconPoint icon, DesktopIconPoint cell, bool expanded)
    {
        // Explorer reports the image origin, not necessarily the left edge
        // of the centered filename. Protect the leading half-cell as well.
        // The focused selected item's wrapped label can extend below its row.
        long dx = (long)point.X - icon.X;
        long dy = (long)point.Y - icon.Y;
        return dx >= -(cell.X / 2L) && dx < cell.X &&
               dy >= -(cell.Y / 8L) && (expanded || dy < cell.Y);
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowDpiAwarenessContext(nint window);

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PhysicalToLogicalPointForPerMonitorDPI(nint window, ref NativePoint point);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int MapWindowPoints(nint from, nint to, ref NativePoint point, uint count);

    private static bool TryGetClientPoint(nint list, int x, int y, out DesktopIconPoint client)
    {
        client = default;
        nint context = GetWindowDpiAwarenessContext(list);
        nint previous = context != 0 ? SetThreadDpiAwarenessContext(context) : 0;
        if (previous == 0)
        {
            return false;
        }

        try
        {
            // Low-level input is in physical screen coordinates. Match the view's
            // DPI context and let USER32 handle virtual origins and mirrored views.
            var point = new NativePoint { X = x, Y = y };
            if (!PhysicalToLogicalPointForPerMonitorDPI(list, ref point) ||
                (MapWindowPoints(0, list, ref point, 1) == 0 && Marshal.GetLastPInvokeError() != 0) ||
                !GetClientRect(list, out NativeRect bounds) ||
                point.X < bounds.Left || point.X >= bounds.Right ||
                point.Y < bounds.Top || point.Y >= bounds.Bottom)
            {
                return false;
            }

            client = new(point.X, point.Y);
            return true;
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(previous);
        }
    }
}
