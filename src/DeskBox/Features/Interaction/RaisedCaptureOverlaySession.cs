using DeskBox.Platform;
using System.Runtime.InteropServices;

namespace DeskBox.Services;

/// <summary>Tracks a temporary capture window only for the current F7 reveal.</summary>
internal sealed class RaisedCaptureOverlaySession(Func<nint, bool> ownsWindow)
{
    private nint _captureRoot;
    private nint _returnedTo;

    internal bool Hold(nint foreground, nint sourceForeground, ref bool visitedDeskBox)
    {
        if (_captureRoot != 0 && (foreground == 0 || foreground == _captureRoot ||
            Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOTOWNER) == _captureRoot))
            return true;

        nint capture = FindCaptureRoot(foreground);
        if (capture != 0)
        {
            _captureRoot = capture;
            _returnedTo = 0;
            return true;
        }

        if (_captureRoot != 0)
        {
            _captureRoot = 0;
            _returnedTo = foreground;
            // Esc may reactivate the fullscreen source rather than a widget.
            // Keep F7 up until a fresh outside press or a different foreground.
            if (foreground == sourceForeground) visitedDeskBox = false;
            return false;
        }

        if (_returnedTo != foreground) _returnedTo = 0;
        return false;
    }

    internal bool ConsumeReturn(nint foreground)
    {
        if (foreground == 0 || _returnedTo != foreground) return false;
        _returnedTo = 0;
        return true;
    }

    internal void Reset()
    {
        _captureRoot = 0;
        _returnedTo = 0;
    }

    private nint FindCaptureRoot(nint foreground)
    {
        if (foreground == 0) return 0;
        int style = Win32Helper.GetWindowLong(foreground, Win32Helper.GWL_EXSTYLE);
        if ((style & Win32Helper.WS_EX_TOOLWINDOW) == 0 || ownsWindow(foreground))
            return 0;
        if (IsCaptureSurface(foreground, style)) return foreground;
        nint owner = Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOTOWNER);
        return owner != 0 && owner != foreground &&
            IsCaptureSurface(owner, Win32Helper.GetWindowLong(owner, Win32Helper.GWL_EXSTYLE)) ? owner : 0;
    }

    private static bool IsCaptureSurface(nint hwnd, int style)
    {
        // PixPin's frozen canvas is a layered topmost tool window spanning one
        // or more monitors. Its HWND can take focus before the Shell reports BUSY.
        const int required = Win32Helper.WS_EX_TOPMOST | Win32Helper.WS_EX_TOOLWINDOW | Win32Helper.WS_EX_LAYERED;
        const int appWindow = 0x00040000;
        if ((style & (required | appWindow)) != required || !Win32Helper.IsWindowVisible(hwnd) ||
            !Win32Helper.GetWindowRect(hwnd, out var bounds)) return false;
        nint monitor = Win32Helper.MonitorFromWindow(hwnd, 0); // MONITOR_DEFAULTTONULL
        var info = new Win32Helper.MONITORINFO { cbSize = Marshal.SizeOf<Win32Helper.MONITORINFO>() };
        return monitor != 0 && Win32Helper.GetMonitorInfo(monitor, ref info) &&
            bounds.Left <= info.rcMonitor.Left && bounds.Top <= info.rcMonitor.Top &&
            bounds.Right >= info.rcMonitor.Right && bounds.Bottom >= info.rcMonitor.Bottom;
    }
}
