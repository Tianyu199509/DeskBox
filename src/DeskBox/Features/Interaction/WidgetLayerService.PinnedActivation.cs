using DeskBox.Platform;

namespace DeskBox.Services;

public static partial class WidgetLayerService
{
    private static bool IsExpandedPeer(IntPtr handle) =>
        App.Current?.WidgetManager?.IsExpandedDesktopPeer(handle) == true;

    // During activation Windows reorders the owner and its siblings together.
    // Suppressing the activated member as well can strand it below Progman
    // until the next foreground observation (#783). A XAML island may receive
    // WM_MOUSEACTIVATE instead of the top-level HWND, so its timestamp cannot
    // identify the activating member. Passive siblings carry SWP_NOACTIVATE.
    internal static bool IsPinnedActivationRequest(uint flags)
    {
        const uint stationary = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE;
        const uint excluded = Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOZORDER |
            Win32Helper.SWP_HIDEWINDOW | Win32Helper.SWP_SHOWWINDOW | Win32Helper.SWP_FRAMECHANGED;
        return (flags & (stationary | excluded)) == stationary;
    }

    // Called synchronously from WM_WINDOWPOSCHANGING after the ordinary
    // mode/visibility/owner guards. Keep activation, but constrain its request
    // to the normal peers immediately above this HWND. Never issue a nested
    // SetWindowPos, change focus, or mutate ownership inside the callback.
    internal static unsafe bool TryAllowPinnedActivation(
        IntPtr windowPosition, IntPtr handle, IntPtr owner, Func<IntPtr, bool> isExpanded)
    {
        if (!Win32Helper.TryReadWindowPos(windowPosition, out var position) ||
            position.hwnd != handle || !IsPinnedActivationRequest(position.flags) ||
            position.hwndInsertAfter == Win32Helper.HWND_BOTTOM ||
            position.hwndInsertAfter == Win32Helper.HWND_TOPMOST ||
            position.hwndInsertAfter == Win32Helper.HWND_NOTOPMOST ||
            owner == IntPtr.Zero || !IsVisiblePeer(handle) ||
            Win32Helper.GetWindowLongPtr(handle, Win32Helper.GWLP_HWNDPARENT) != owner ||
            IsWindowCoveredByForeignWindow(handle))
            return false;

        IntPtr previous = handle;
        for (int i = 0; i < MaxBeddingWalkWindows; i++)
        {
            previous = Win32Helper.GetWindow(previous, Win32Helper.GW_HWNDPREV);
            if (previous == position.hwndInsertAfter) return true;
            if (previous == IntPtr.Zero || previous == handle) return false;
            if (Win32Helper.IsWindowTopMost(previous))
                return position.hwndInsertAfter == Win32Helper.HWND_TOP;
            if (!Win32Helper.IsWindowVisible(previous) ||
                MonitorAndBackdropInterop.IsIconic(previous) != 0 || Win32Helper.IsWindowCloaked(previous))
                continue;
            if (Win32Helper.IsWindowInCurrentProcess(previous) &&
                Win32Helper.GetWindowLongPtr(previous, Win32Helper.GWLP_HWNDPARENT) == owner &&
                !isExpanded(previous))
                continue;

            // Keep every application, expanded capsule and independent
            // popup above the newly active window. Preserve the native
            // activation bit, coordinates and all unrelated flags.
            if (!Win32Helper.IsWindow(previous) || Win32Helper.IsWindowTopMost(previous)) return false;
            var request = (Win32Helper.WINDOWPOS*)windowPosition;
            request->hwndInsertAfter = previous;
            request->flags |= Win32Helper.SWP_NOOWNERZORDER;
            return true;
        }
        return false;
    }
}
