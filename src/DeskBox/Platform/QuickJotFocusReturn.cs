using System.Runtime.InteropServices;

namespace DeskBox.Platform;

// Carry the original HWND and its owner across the asynchronous save.
// Let Windows choose focus whenever either side of the handoff changed.
internal readonly record struct QuickJotFocusReturn(nint Window, uint Process, uint Thread)
{
    internal static QuickJotFocusReturn Capture(nint window)
    {
        if (window == 0) return default;
        uint thread = Win32Helper.GetWindowThreadProcessId(window, out uint process);
        return process == 0 || thread == 0 ? default : new(window, process, thread);
    }

    internal bool CanRestore(nint editor, nint beforeClose, nint afterClose, bool closed,
        QuickJotFocusReturn current, bool visible, bool minimized, bool cloaked, bool onCurrentDesktop) =>
        closed && editor != 0 && beforeClose == editor && afterClose == 0 &&
        Window != 0 && Window != editor && Process != 0 && Thread != 0 && current == this &&
        visible && !minimized && !cloaked && onCurrentDesktop;

    internal void TryRestore(nint editor, nint beforeClose, bool closed)
    {
        // A non-null foreground after closing includes the case where the OS
        // has already returned focus to the intended application.
        if (!closed || beforeClose != editor || Window == 0 || Window == editor ||
            Win32Helper.GetForegroundWindow() != 0 || Capture(Window) != this) return;
        bool onCurrentDesktop = IsOnCurrentDesktop(Window);
        if (CanRestore(editor, beforeClose, Win32Helper.GetForegroundWindow(), closed,
                Capture(Window), Win32Helper.IsWindowVisible(Window),
                MonitorAndBackdropInterop.IsIconic(Window) != 0, Win32Helper.IsWindowCloaked(Window),
                onCurrentDesktop) && Win32Helper.GetForegroundWindow() == 0)
            _ = Win32Helper.SetForegroundWindow(Window);
    }

    private static unsafe bool IsOnCurrentDesktop(nint window)
    {
        // Windows SDK ShObjIdl_core.h, IVirtualDesktopManager slot 3
        // IsWindowOnCurrentVirtualDesktop(HWND, BOOL*). No classic RCW in AOT.
        var clsid = new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a");
        var iid = new Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b");
        if (!ComVtable.TryCreateInProcessInstance(ref clsid, ref iid, out var manager)) return false;
        try
        {
            int current = 0;
            var probe = (delegate* unmanaged[Stdcall]<nint, nint, int*, int>)ComVtable.SlotPointer(manager, 3);
            return probe(manager, window, &current) == 0 && current != 0;
        }
        finally { Marshal.Release(manager); }
    }
}
