using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class RaisedCaptureOverlaySessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F7OverFullscreenApp_EscBackToSourceRearmsOutsideClick(bool visitedDeskBox)
    {
        using var source = new Window(fullMonitor: true);
        using var widget = new Window();
        using var capture = new Window(fullMonitor: true, tool: true);
        using var toolbar = new Window(tool: true, owner: capture.Handle);
        var session = new RaisedCaptureOverlaySession(hwnd => hwnd == widget.Handle);

        Assert.True(session.Hold(capture.Handle, source.Handle, ref visitedDeskBox));
        Assert.True(session.Hold(toolbar.Handle, source.Handle, ref visitedDeskBox));
        Win32Helper.ShowWindow(capture.Handle, Win32Helper.SW_HIDE);
        Assert.True(session.Hold(capture.Handle, source.Handle, ref visitedDeskBox));
        Assert.True(session.Hold(0, source.Handle, ref visitedDeskBox));
        Assert.False(session.Hold(source.Handle, source.Handle, ref visitedDeskBox));
        Assert.False(visitedDeskBox);
        Assert.True(session.ConsumeReturn(source.Handle));
        Assert.False(session.ConsumeReturn(source.Handle));
    }

    [Fact]
    public void EscBackToWidget_PreservesItsReturnOnceButAllowsNextApplicationSwitch()
    {
        using var source = new Window(fullMonitor: true);
        using var widget = new Window();
        using var capture = new Window(fullMonitor: true, tool: true);
        using var app = new Window();
        var session = new RaisedCaptureOverlaySession(hwnd => hwnd == widget.Handle);
        bool visited = true;
        Assert.True(session.Hold(capture.Handle, source.Handle, ref visited));
        Assert.False(session.Hold(widget.Handle, source.Handle, ref visited));
        Assert.False(session.Hold(widget.Handle, source.Handle, ref visited)); // mouse sampler can run first
        Assert.True(session.ConsumeReturn(widget.Handle));
        Assert.False(session.ConsumeReturn(widget.Handle));
        Assert.False(session.Hold(app.Handle, source.Handle, ref visited));
        Assert.True(visited);

        Assert.True(session.Hold(capture.Handle, source.Handle, ref visited));
        Assert.False(session.Hold(app.Handle, source.Handle, ref visited)); // Alt+Tab to a different app
        Assert.True(visited);
        session.Reset();
        Assert.False(session.ConsumeReturn(app.Handle));
    }

    [Fact]
    public void OrdinaryFullscreenApp_SmallTopmostTool_AndDeskBoxItselfAreNotCapture()
    {
        using var fullscreen = new Window(fullMonitor: true);
        using var smallTool = new Window(tool: true);
        using var ownWindow = new Window(fullMonitor: true, tool: true);
        var session = new RaisedCaptureOverlaySession(hwnd => hwnd == ownWindow.Handle);
        bool visited = true;
        foreach (var h in new[] { fullscreen.Handle, smallTool.Handle, ownWindow.Handle })
        {
            Assert.False(session.Hold(h, fullscreen.Handle, ref visited));
            Assert.False(session.ConsumeReturn(h));
        }
        Assert.True(visited);
    }

    private sealed class Window : IDisposable
    {
        internal nint Handle { get; }

        internal Window(bool fullMonitor = false, bool tool = false, nint owner = default)
        {
            Assert.True(Win32Helper.TryGetMonitorWorkArea(0, 0, out var screen, out _));
            int style = Win32Helper.WS_EX_LAYERED | Win32Helper.WS_EX_NOACTIVATE | Win32Helper.WS_EX_TRANSPARENT;
            if (tool) style |= Win32Helper.WS_EX_TOOLWINDOW | Win32Helper.WS_EX_TOPMOST;
            Handle = Win32Helper.CreateWindowEx(style, "STATIC", null, Win32Helper.WS_POPUP,
                screen.Left, screen.Top, fullMonitor ? screen.Right - screen.Left : 64,
                fullMonitor ? screen.Bottom - screen.Top : 32, owner, 0, 0, 0);
            Assert.NotEqual(0, Handle);
            Assert.True(Win32Helper.SetLayeredWindowAttributes(Handle, 0, 0, Win32Helper.LWA_ALPHA));
            Win32Helper.ShowWindow(Handle, Win32Helper.SW_SHOWNOACTIVATE);
        }

        public void Dispose() => Win32Helper.DestroyWindow(Handle);
    }
}
