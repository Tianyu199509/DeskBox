using System.Runtime.InteropServices;

namespace DeskBox.Platform;

internal static partial class OleDragSourceNativeMethods
{
    internal const int WM_POINTERDOWN = 0x0246;
    internal const int WM_POINTERUP = 0x0247;
    internal const int WM_POINTERCAPTURECHANGED = 0x024C;

    [StructLayout(LayoutKind.Sequential)]
    internal struct InputSource
    {
        internal uint DeviceType;
        internal uint OriginId;
    }

    [LibraryImport("user32.dll")]
    internal static partial int GetCurrentInputMessageSource(out InputSource source);

    [LibraryImport("user32.dll")]
    internal static partial nuint GetMessageExtraInfo();
    internal const int WM_LBUTTONUP = 0x0202;
    internal const int WM_LBUTTONDBLCLK = 0x0203;
    internal const int WM_RBUTTONUP = 0x0205;
    internal const int WM_RBUTTONDBLCLK = 0x0206;
    internal const int WM_CAPTURECHANGED = 0x0215;
    internal const int WM_CANCELMODE = 0x001F;
    internal const int HTTRANSPARENT = -1;
    internal const int SS_NOTIFY = 0x0100;
    internal const int RGN_OR = 2;

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static partial nint LoadCursor(nint instance, nint name);

    [LibraryImport("user32.dll")]
    private static partial nint SetCursor(nint cursor);

    internal static bool TryShowOpenCursor()
    {
        // IDC_HAND is a shared system cursor. Its lifetime belongs to Windows.
        nint hand = LoadCursor(0, 32649);
        if (hand == 0) return false;
        SetCursor(hand);
        return true;
    }

    [LibraryImport("shell32.dll")]
    internal static partial int SHDoDragDrop(nint owner, nint data, nint source, uint allowed, out uint result);

    [LibraryImport("user32.dll")]
    internal static partial nint SetCapture(nint window);
    [LibraryImport("user32.dll")]
    internal static partial nint GetCapture();
    [LibraryImport("user32.dll")]
    internal static partial int ReleaseCapture();
    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial int SetWindowRgn(nint hwnd, nint region, int redraw);
    [LibraryImport("gdi32.dll")]
    internal static partial int CombineRgn(nint dest, nint a, nint b, int mode);
    [LibraryImport("user32.dll")]
    internal static partial int GetPointerType(uint id, out uint type);
}
