using DeskBox.Features.Search;

namespace DeskBox.Tests;

public sealed class SearchPopupFocusPolicyTests
{
    [Fact]
    public void SwitchingToAnotherWindowHidesEvenWithinDeskBox_ButAnOwnedDialogDoesNot()
    {
        using var popup = new HiddenWindow();
        using var dialog = new HiddenWindow(popup.Handle);
        using var other = new HiddenWindow();

        Assert.InRange(SearchPopupFocusPolicy.FocusTransferDelay.TotalMilliseconds, 1, 150);
        Assert.Equal(SearchPopupFocusAction.Recheck, Evaluate(popup.Handle, dialog.Handle));
        Assert.Equal(SearchPopupFocusAction.Hide, Evaluate(popup.Handle, other.Handle));
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, popup.Handle));
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, other.Handle, active: true));
    }

    [Fact]
    public void MenuOrGestureDefersDismissal_ExternalDropOwnsItsKeepOpenDecision()
    {
        using var popup = new HiddenWindow();
        nint desktop = Win32Helper.GetDesktopWindow();

        Assert.Equal(SearchPopupFocusAction.Recheck, Evaluate(popup.Handle, desktop, interacting: true));
        Assert.Equal(SearchPopupFocusAction.Hide, Evaluate(popup.Handle, desktop));
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, desktop, draggingOut: true));
    }

    [Fact]
    public void MissingForegroundIsRetriedOnce_AndReactivationCancelsPendingDismissal()
    {
        using var popup = new HiddenWindow();
        Assert.Equal(SearchPopupFocusAction.Recheck, Evaluate(popup.Handle, 0));
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, 0, active: true, waited: true));
        Assert.Equal(SearchPopupFocusAction.Hide, Evaluate(popup.Handle, 0, waited: true));
    }

    [Fact]
    public void DisablingAutoHideStopsPendingChecksEvenDuringFocusTransfer()
    {
        using var popup = new HiddenWindow();
        using var other = new HiddenWindow();
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, other.Handle, autoHide: false));
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, 0, waited: true, autoHide: false));
        Assert.Equal(SearchPopupFocusAction.Stop, Evaluate(popup.Handle, other.Handle, interacting: true, autoHide: false));
        Assert.Equal(SearchPopupFocusAction.Hide, Evaluate(popup.Handle, other.Handle, autoHide: true));
    }

    private static SearchPopupFocusAction Evaluate(nint popup, nint foreground,
        bool active = false, bool draggingOut = false, bool interacting = false, bool waited = false, bool autoHide = true) =>
        SearchPopupFocusPolicy.Evaluate(popup, foreground, active, draggingOut, interacting, waited, autoHide);

    private sealed class HiddenWindow : IDisposable
    {
        internal nint Handle { get; }

        internal HiddenWindow(nint owner = 0)
        {
            Handle = Win32Helper.CreateWindowEx(Win32Helper.WS_EX_NOACTIVATE, "STATIC", null,
                Win32Helper.WS_POPUP, 0, 0, 1, 1, owner, 0, 0, 0);
            Assert.NotEqual(0, Handle);
        }

        public void Dispose() => Win32Helper.DestroyWindow(Handle);
    }
}
