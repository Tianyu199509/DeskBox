using DeskBox.Helpers;

namespace DeskBox.Features.Search;

internal enum SearchPopupFocusAction
{
    Stop,
    Recheck,
    Hide
}

internal static class SearchPopupFocusPolicy
{
    // Let WinUI finish transferring activation before changing the popup's visual tree.
    internal static readonly TimeSpan FocusTransferDelay = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan RecheckDelay = TimeSpan.FromMilliseconds(200);

    internal static SearchPopupFocusAction Evaluate(
        nint popup, nint foreground, bool isActive, bool isDraggingOut,
        bool hasInteraction, bool alreadyWaitedForForeground, bool autoHideEnabled)
    {
        // The outbound drag owns dismissal, including Alt+drop and edit-mode exceptions.
        if (!autoHideEnabled || isActive || isDraggingOut || foreground == popup)
        {
            return SearchPopupFocusAction.Stop;
        }

        if (hasInteraction)
        {
            return SearchPopupFocusAction.Recheck;
        }

        if (foreground == 0)
        {
            // Windows can briefly report no foreground HWND between two activations.
            return alreadyWaitedForForeground ? SearchPopupFocusAction.Hide : SearchPopupFocusAction.Recheck;
        }

        if (TransientInputFocusGuard.IsOwnedPopupOrTextInput(popup, foreground))
        {
            // A menu or IME can hand focus straight to another app without another
            // Window.Activated notification on the search window.
            return SearchPopupFocusAction.Recheck;
        }

        return SearchPopupFocusAction.Hide;
    }
}
