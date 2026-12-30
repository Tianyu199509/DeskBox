using DeskBox.Platform;

namespace DeskBox.Services;

internal enum TrayWindowState { Unavailable, NeedsShow, Presented }

// Explorer can hand the foreground back to the previous application when a
// tray click completes. Allow one such return, not a second app switch while
// the first frame commits. A release, a mouse move or a held drag is not a
// new press. This state lives only for this one show request.
internal sealed class TrayForegroundHandoff(IntPtr source, bool fromTaskbar,
    bool mouseDown = false, bool switching = false)
{
    private IntPtr _returnedApplication;
    private bool _mouseDown = mouseDown;
    private bool _switching = switching;
    private bool _newInput;

    internal IntPtr Source => source;
    internal bool FromTaskbar => fromTaskbar;

    internal bool Observe(IntPtr current, bool external, bool buttonDown = false,
        bool pointerOnApplication = false, bool taskSwitch = false)
    {
        _newInput |= (taskSwitch && !_switching) ||
            (buttonDown && !_mouseDown && pointerOnApplication && external);
        _switching = taskSwitch;
        _mouseDown = buttonDown;
        if (source == IntPtr.Zero || current == IntPtr.Zero || source == current || !external)
            return false;
        if (!fromTaskbar) return true;
        if (_returnedApplication == IntPtr.Zero) _returnedApplication = current;
        return _newInput || current != _returnedApplication;
    }
}

internal readonly record struct TrayToggleDecisionContext(
    bool IsDesktopPinnedMode,
    bool IsQuickRevealMode,
    bool IsRaisedSession,
    bool HasVisibleWidgets,
    bool IsForegroundLocal);

internal static class TrayToggleDecisionPolicy
{
    // Observe once before preparation changes native visibility and DWM
    // cloaking. Only these windows enter the hidden visual state, and the
    // exact same set must finish it even when Visible was already true.
    internal static List<T> PlanShow<T>(List<T> candidates, Func<T, TrayWindowState> observe)
    {
        var pending = new List<T>();
        candidates.RemoveAll(window =>
        {
            var state = observe(window);
            if (state == TrayWindowState.NeedsShow) pending.Add(window);
            return state == TrayWindowState.Unavailable;
        });
        return pending;
    }

    // Explorer can hide or minimize a logical participant while the app
    // still considers it visible. Recheck only on an explicit show/toggle,
    // never from a passive Win+D repair or an animation frame.
    internal static TrayWindowState Observe(IntPtr handle, bool logicalVisible, bool preparedCloak)
    {
        if (!Win32Helper.IsWindowInCurrentProcess(handle) ||
            (preparedCloak ? Win32Helper.IsWindowShellCloaked(handle) : Win32Helper.IsWindowCloaked(handle)))
            return TrayWindowState.Unavailable;

        return logicalVisible && !preparedCloak && Win32Helper.IsWindowVisible(handle) &&
            MonitorAndBackdropInterop.IsIconic(handle) == 0
                ? TrayWindowState.Presented : TrayWindowState.NeedsShow;
    }

    public static bool ShouldHide(TrayToggleDecisionContext context)
    {
        // Desktop-pinned widgets deliberately never enter a raised session.
        // In that mode the hotkey is a pure visibility toggle, independent of
        // which application currently owns the foreground window.
        if (context.IsDesktopPinnedMode || context.IsQuickRevealMode)
        {
            return context.HasVisibleWidgets;
        }

        if (context.IsRaisedSession)
        {
            return true;
        }

        if (!context.HasVisibleWidgets)
        {
            return false;
        }

        return context.IsForegroundLocal;
    }
}
