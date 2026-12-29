using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using WinRT;

namespace DeskBox.Platform;

/// <summary>Only Explorer's desktop window is eligible. Never capture a monitor or change an HWND's capture affinity.</summary>
internal static class DesktopGlassSource
{
    internal static unsafe GraphicsCaptureItem Open(out Win32Helper.RECT desktop)
    {
        var shell = Win32Helper.GetShellWindow();
        Span<char> name = stackalloc char[32];
        if (shell == 0 || !Win32Helper.GetWindowRect(shell, out desktop) ||
            !name[..Win32Helper.GetClassName(shell, name)].SequenceEqual("Progman") ||
            !GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Desktop scene unavailable.");

        using var interop = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem",
            new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"));
        nint self = interop.ThisPtr;
        // IGraphicsCaptureItemInterop::CreateForWindow
        var create = (delegate* unmanaged[Stdcall]<nint, nint, in Guid, out nint, int>)(*(nint**)self)[3];
        Guid iid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        Marshal.ThrowExceptionForHR(create(self, shell, in iid, out nint item));
        try { return MarshalInterface<GraphicsCaptureItem>.FromAbi(item); }
        finally { Marshal.Release(item); }
    }

    internal static unsafe void Configure(GraphicsCaptureSession session)
    {
        session.IsCursorCaptureEnabled = false;
        session.IsBorderRequired = false;
        if (session.IsBorderRequired) throw new NotSupportedException("Borderless desktop capture unavailable.");

        // IGraphicsCaptureSession5 is newer than the project's target SDK.
        // Older builds still get the dispatcher's single pending frame limit.
        Guid session5 = new("67C0EA62-1F85-5061-925A-239BE0AC09CB");
        if (Marshal.QueryInterface(((IWinRTObject)session).NativeObject.ThisPtr, in session5, out nint value) < 0)
            return;
        try
        {
            var putInterval = (delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)value)[7];
            _ = putInterval(value, TimeSpan.TicksPerSecond / 60);
        }
        finally { Marshal.Release(value); }
    }
}
