// Copyright (c) DeskBox. All rights reserved.

using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Distinguishes Explorer's blank desktop surface from desktop icons using
/// MSAA hit-testing and a read-only Shell view fallback when the accessibility
/// proxy cannot query Explorer. We also check the shell process. These classes
/// also appear inside third-party applications, and their blank areas must not
/// trigger desktop gestures.
/// </summary>
internal static partial class DesktopBlankHitTest
{
    public static bool IsBlankDesktopPoint(Win32Helper.POINT screenPoint)
    {
        IntPtr pointWindow = Win32Helper.WindowFromPoint(screenPoint);
        if (pointWindow == IntPtr.Zero)
        {
            return false;
        }

        IntPtr listView = IntPtr.Zero;
        bool walkedFromChildOfListView = false;
        IntPtr current = pointWindow;
        while (current != IntPtr.Zero)
        {
            string className = GetWindowClass(current);
            if (string.Equals(className, "SysListView32", StringComparison.Ordinal))
            {
                listView = current;
                walkedFromChildOfListView = current != pointWindow;
                break;
            }

            if (string.Equals(className, "SHELLDLL_DefView", StringComparison.Ordinal))
            {
                listView = Win32Helper.FindWindowEx(
                    current,
                    IntPtr.Zero,
                    "SysListView32",
                    null);
                break;
            }

            if (string.Equals(className, "Progman", StringComparison.Ordinal) ||
                string.Equals(className, "WorkerW", StringComparison.Ordinal))
            {
                return IsDesktopHostWindow(current);
            }

            current = Win32Helper.GetChildParent(current);
        }

        if (walkedFromChildOfListView)
        {
            // Inline desktop icon rename (Edit) or other child controls inside
            // SysListView32 are never treated as blank desktop clicks.
            return false;
        }

        return listView != IntPtr.Zero &&
               IsShellDesktopListView(listView) &&
               IsVerifiedDesktopShellWindow(listView, allowDefView: true) &&
               IsBlankListViewPoint(listView, screenPoint);
    }

    /// <summary>
    /// Confirms a SysListView32 window belongs to the shell process. The class
    /// name alone is not proof: third-party applications host the same
    /// list-view class, so their blank areas would be mistaken for the
    /// desktop. Process ids are compared instead of process names because a
    /// replacement shell keeps its identity in the window registered via
    /// GetShellWindow. The class-only verdict is retained while Explorer is
    /// restarting and GetShellWindow temporarily returns zero.
    /// </summary>
    internal static bool IsShellDesktopListView(IntPtr listView)
    {
        if (listView == IntPtr.Zero)
        {
            return false;
        }

        IntPtr shellWindow = Win32Helper.GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            return true;
        }

        Win32Helper.GetWindowThreadProcessId(shellWindow, out uint shellProcessId);
        Win32Helper.GetWindowThreadProcessId(listView, out uint listProcessId);
        return IsShellDesktopListViewForProcessIds(listView, shellWindow, shellProcessId, listProcessId);
    }

    internal static bool IsShellDesktopListViewForProcessIds(
        IntPtr listView,
        IntPtr shellWindow,
        uint shellProcessId,
        uint listProcessId)
    {
        if (listView == IntPtr.Zero)
        {
            return false;
        }

        if (shellWindow == IntPtr.Zero)
        {
            return true;
        }

        return shellProcessId == 0 ||
               listProcessId == 0 ||
               shellProcessId == listProcessId;
    }

    /// <summary>
    /// Confirms a Progman/WorkerW window in the ancestor chain belongs to the
    /// shell-owned desktop surface. Windows hosts that surface on a mix of
    /// Progman and top-level WorkerW windows, and wallpaper engines parent
    /// their content into it from a separate process, so the process id of the
    /// root window is compared with the shell window's instead of the hit
    /// window's own: content parented into the desktop stays part of it while
    /// third-party WorkerW windows outside the shell process are rejected.
    /// The class-only verdict is retained while Explorer is restarting and
    /// GetShellWindow temporarily returns zero.
    /// </summary>
    internal static bool IsDesktopHostWindow(IntPtr window) =>
        IsDesktopHostWindow(window, Win32Helper.GetShellWindow());

    internal static bool IsDesktopHostWindow(IntPtr window, IntPtr shellWindow)
    {
        if (window == IntPtr.Zero)
        {
            return false;
        }

        // WorkerW is also used as a child of non-desktop Explorer windows.
        // The quick ancestor path must validate the root even when the
        // shell happens to share the same process or is restarting.
        IntPtr root = Win32Helper.GetAncestor(window, Win32Helper.GA_ROOT);
        if (root == IntPtr.Zero ||
            (root != window && root != shellWindow && !DesktopToastHudInterop.IsDesktopRootWindowClass(GetWindowClass(root))))
            return false;

        if (shellWindow == IntPtr.Zero)
        {
            return true;
        }

        Win32Helper.GetWindowThreadProcessId(shellWindow, out uint shellProcessId);
        Win32Helper.GetWindowThreadProcessId(root, out uint rootProcessId);
        return shellProcessId == 0 ||
               rootProcessId == 0 ||
               shellProcessId == rootProcessId;
    }

    internal static bool IsVerifiedDesktopShellWindow(
        IntPtr windowHandle,
        bool allowDefView = true)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return false;
        }

        IntPtr root = Win32Helper.GetAncestor(windowHandle, Win32Helper.GA_ROOT);
        if (root != IntPtr.Zero)
        {
            string rootClass = GetWindowClass(root);
            // An Explorer folder window (CabinetWClass/ExploreWClass) or common
            // file dialog (#32770) also hosts SHELLDLL_DefView inside explorer.exe
            // or the host app, and must never be mistaken for the desktop surface.
            if (string.Equals(rootClass, "CabinetWClass", StringComparison.Ordinal) ||
                string.Equals(rootClass, "ExploreWClass", StringComparison.Ordinal) ||
                string.Equals(rootClass, "#32770", StringComparison.Ordinal))
            {
                return false;
            }
        }

        IntPtr current = windowHandle;
        while (current != IntPtr.Zero)
        {
            string className = GetWindowClass(current);
            if (string.Equals(className, "SHELLDLL_DefView", StringComparison.Ordinal))
            {
                if (!allowDefView)
                {
                    return false;
                }

                current = Win32Helper.GetChildParent(current);
                continue;
            }

            if (string.Equals(className, "Progman", StringComparison.Ordinal) ||
                string.Equals(className, "WorkerW", StringComparison.Ordinal))
            {
                return IsDesktopHostWindow(current);
            }

            current = Win32Helper.GetChildParent(current);
        }

        if (root != IntPtr.Zero)
        {
            string rootClass = GetWindowClass(root);
            if (string.Equals(rootClass, "Progman", StringComparison.Ordinal) ||
                string.Equals(rootClass, "WorkerW", StringComparison.Ordinal))
            {
                return IsDesktopHostWindow(root);
            }
        }

        return false;
    }

    private static bool IsBlankListViewPoint(
        IntPtr listView,
        Win32Helper.POINT screenPoint)
    {
        // When Windows "Show desktop icons" is unchecked, SHELLDLL_DefView hides
        // its child SysListView32. Every point on the desktop is visually blank.
        if (!Win32Helper.IsWindowVisible(listView))
        {
            return true;
        }

        return DesktopListViewAccessibilityInterop.TryHitTestBlankListView(
            listView,
            screenPoint.X,
            screenPoint.Y);
    }

    private static string GetWindowClass(IntPtr windowHandle)
    {
        Span<char> className = stackalloc char[128];
        int length = Win32Helper.GetClassName(windowHandle, className);
        return length > 0 ? new string(className[..length]) : string.Empty;
    }
}
