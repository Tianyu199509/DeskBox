using DeskBox.Contracts;
using DeskBox.Platform;

namespace DeskBox.Services;

internal enum RelativeLayerRestoreDisposition
{
    DesktopBottom,
    PreservePeerOrder,
    BehindForeground,
}

internal static class RelativeLayerRestorePolicy
{
    public const int DefaultTaskbarShowDesktopSliverPx = 28;

    public static bool ShouldAttachToDesktop(
        bool usesDesktopPinnedMode,
        bool keepVisibleOnShowDesktop)
    {
        return usesDesktopPinnedMode || keepVisibleOnShowDesktop;
    }

    public static bool ShouldSuppressSystemMinimize(
        bool keepVisibleOnShowDesktop,
        bool isQuickRevealMode) =>
        keepVisibleOnShowDesktop && !isQuickRevealMode;

    public static bool ShouldReattachDetachedWidgetForShowDesktop(
        bool keepVisibleOnShowDesktop,
        bool isQuickRevealMode,
        bool isDesktopHostTopMost,
        bool isOwnedByDesktopShell) =>
        keepVisibleOnShowDesktop &&
        !isQuickRevealMode &&
        isDesktopHostTopMost &&
        !isOwnedByDesktopShell;

    public static RelativeLayerRestoreDisposition Decide(
        bool hasForeground,
        bool foregroundIsDesktopShell,
        bool foregroundIsSelf,
        bool foregroundIsDeskBox)
    {
        if (!hasForeground || foregroundIsDesktopShell)
        {
            return RelativeLayerRestoreDisposition.DesktopBottom;
        }

        if (foregroundIsSelf || foregroundIsDeskBox)
        {
            return RelativeLayerRestoreDisposition.PreservePeerOrder;
        }

        return RelativeLayerRestoreDisposition.BehindForeground;
    }

    public static bool UsesPeerClickRaise(string? normalizedScope)
    {
        return !string.Equals(
            normalizedScope,
            DynamicClickRaiseScopes.Single,
            StringComparison.Ordinal);
    }

    public static bool ShouldScopeRaiseToMonitor(string? normalizedScope)
    {
        return !string.Equals(
                   normalizedScope,
                   DynamicClickRaiseScopes.AllDisplays,
                   StringComparison.Ordinal) &&
               !string.Equals(
                   normalizedScope,
                   DynamicClickRaiseScopes.Group,
                   StringComparison.Ordinal);
    }

    public static bool IsShellOrSystemOverlayWindowClass(
        string? className,
        bool isTopMost)
    {
        if (string.IsNullOrEmpty(className))
        {
            return false;
        }

        if (string.Equals(className, "Shell_TrayWnd", StringComparison.Ordinal) ||
            string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.Ordinal) ||
            string.Equals(className, "NotifyIconOverflowWindow", StringComparison.Ordinal) ||
            string.Equals(className, "TopLevelWindowForOverflowXamlIsland", StringComparison.Ordinal) ||
            string.Equals(className, "XamlExplorerHostIslandWindow", StringComparison.Ordinal) ||
            string.Equals(className, "MultitaskingViewFrame", StringComparison.Ordinal) ||
            string.Equals(className, "Shell_InputSwitchTopLevelWindow", StringComparison.Ordinal) ||
            string.Equals(className, "ControlCenterWindow", StringComparison.Ordinal))
        {
            return true;
        }

        return isTopMost &&
               string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.Ordinal);
    }

    public static (List<T> SameMonitor, List<T> OtherMonitors) PartitionByMonitor<T>(
        IReadOnlyList<T> items,
        IntPtr targetMonitor,
        Func<T, IntPtr> getMonitor)
    {
        var sameMonitor = new List<T>(items.Count);
        var otherMonitors = new List<T>();
        if (targetMonitor == IntPtr.Zero)
        {
            sameMonitor.AddRange(items);
            return (sameMonitor, otherMonitors);
        }

        for (int index = 0; index < items.Count; index++)
        {
            T item = items[index];
            IntPtr itemMonitor = getMonitor(item);
            if (itemMonitor == IntPtr.Zero || itemMonitor == targetMonitor)
            {
                sameMonitor.Add(item);
            }
            else
            {
                otherMonitors.Add(item);
            }
        }

        return (sameMonitor, otherMonitors);
    }

    public static List<T> FilterToMonitor<T>(
        IReadOnlyList<T> items,
        IntPtr targetMonitor,
        Func<T, IntPtr> getMonitor)
    {
        var filtered = new List<T>(items.Count);
        if (targetMonitor == IntPtr.Zero)
        {
            filtered.AddRange(items);
            return filtered;
        }

        for (int index = 0; index < items.Count; index++)
        {
            T item = items[index];
            if (getMonitor(item) == targetMonitor)
            {
                filtered.Add(item);
            }
        }

        return filtered;
    }

    public static bool IsTaskbarShowDesktopCornerHit(
        string? hitClassName,
        Win32Helper.RECT taskbarRect,
        Win32Helper.POINT cursorPoint,
        bool isRightToLeftLayout = false,
        int cornerSliverPx = DefaultTaskbarShowDesktopSliverPx)
    {
        if (string.Equals(hitClassName, "TrayShowDesktopButtonWClass", StringComparison.Ordinal))
        {
            return true;
        }

        int width = taskbarRect.Right - taskbarRect.Left;
        int height = taskbarRect.Bottom - taskbarRect.Top;
        if (width <= 0 || height <= 0 || cornerSliverPx <= 0)
        {
            return false;
        }

        if (cursorPoint.X < taskbarRect.Left ||
            cursorPoint.X > taskbarRect.Right ||
            cursorPoint.Y < taskbarRect.Top ||
            cursorPoint.Y > taskbarRect.Bottom)
        {
            return false;
        }

        if (width >= height)
        {
            return isRightToLeftLayout
                ? cursorPoint.X <= taskbarRect.Left + cornerSliverPx
                : cursorPoint.X >= taskbarRect.Right - cornerSliverPx;
        }

        return cursorPoint.Y >= taskbarRect.Bottom - cornerSliverPx;
    }
}
