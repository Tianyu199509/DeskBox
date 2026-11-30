namespace DeskBox.Services;

/// <summary>
/// Semantic intent classification for pointer and focus interactions on
/// DesktopPinned widget windows. Keeps passive blank/chrome clicks harmless
/// (#454 / #574) while letting explicit command-surface and text-input clicks
/// reliably acquire Win32 foreground and XAML keyboard focus.
/// </summary>
public enum DesktopPinnedActivationIntent
{
    PassivePointer = 0,
    KeyboardCommandSurface = 1,
    TextInputSession = 2
}

/// <summary>
/// Pure activation and focus-guard decision policy for DesktopPinned (and
/// Dynamic fallback) widget interactions.
/// </summary>
public static class DesktopPinnedActivationPolicy
{
    /// <summary>
    /// Resolves the three-tier interaction intent from the caller flags.
    /// </summary>
    public static DesktopPinnedActivationIntent ResolveIntent(
        bool isKeyboardInput,
        bool expectTextInput)
    {
        if (expectTextInput)
        {
            return DesktopPinnedActivationIntent.TextInputSession;
        }

        return isKeyboardInput
            ? DesktopPinnedActivationIntent.KeyboardCommandSurface
            : DesktopPinnedActivationIntent.PassivePointer;
    }

    /// <summary>
    /// Preserves #454 (avoid raising DefView-owned windows on passive clicks
    /// when the desktop shell owns the foreground after Win+D) for passive
    /// pointer presses only. Command surfaces and text inputs still activate.
    /// </summary>
    public static bool ShouldSkipActivationForDesktopForeground(
        DesktopPinnedActivationIntent intent,
        string reason,
        bool foregroundIsDesktopShell)
    {
        return intent == DesktopPinnedActivationIntent.PassivePointer &&
               string.Equals(reason, "routed-pointer", StringComparison.Ordinal) &&
               foregroundIsDesktopShell;
    }

    /// <summary>
    /// Determines whether a deferred keyboard/pointer activation may still
    /// proceed when the OS foreground window changed between enqueue and landing.
    /// </summary>
    public static bool ShouldProceedWhenForegroundChangedBeforeLanding(
        DesktopPinnedActivationIntent intent,
        bool foregroundNowIsTarget,
        bool foregroundNowIsDeskBoxOtherTopLevel,
        bool foregroundNowIsDesktopShellOrNone,
        bool transientMenuOrImeHandoffAllowed)
    {
        if (foregroundNowIsTarget)
        {
            return true;
        }

        if (intent == DesktopPinnedActivationIntent.PassivePointer)
        {
            return false;
        }

        // Never steal focus away from another DeskBox top-level window such as
        // SearchPopupWindow, SettingsWindow, or a sibling widget that just claimed it.
        if (foregroundNowIsDeskBoxOtherTopLevel)
        {
            return false;
        }

        // If the previously foreground foreign app (e.g. a browser being closed
        // or minimized via Win+D / taskbar) yielded back to the desktop shell or
        // null foreground while our click landed, allow keyboard activation to complete.
        if (foregroundNowIsDesktopShellOrNone)
        {
            return true;
        }

        return transientMenuOrImeHandoffAllowed;
    }

    /// <summary>
    /// Prevents a stale WM_MOUSEACTIVATE suppression restore callback from
    /// undoing an active or newer keyboard-command activation request.
    /// </summary>
    public static bool ShouldRunDeferredNativeSuppressionRestore(
        bool windowAlive,
        bool isMovedTitleBarDrag,
        bool activationQueued,
        bool activationInProgress,
        long sequenceAtSuppress,
        long currentSequence,
        long elapsedSinceKeyboardRequestMs,
        bool shouldDeferRestoreForFocusedTextInput)
    {
        if (!windowAlive ||
            isMovedTitleBarDrag ||
            activationQueued ||
            activationInProgress ||
            sequenceAtSuppress != currentSequence ||
            shouldDeferRestoreForFocusedTextInput)
        {
            return false;
        }

        return elapsedSinceKeyboardRequestMs < 0 || elapsedSinceKeyboardRequestMs >= 250;
    }

    /// <summary>
    /// Controls whether WindowWheelAndFocusGuard should suppress rescuing Win32
    /// focus to InputSiteWindowClass on WM_ACTIVATE. Allows rescue once a
    /// DesktopPinned widget holds genuine foreground (critical on Windows 10
    /// where DesktopWindowContentBridge can trap focus).
    /// </summary>
    public static bool ShouldSuppressWheelAndFocusGuardActivateFocus(
        bool isClosing,
        bool isHideAnimationRunning,
        bool isTrayHideInputSuppressed,
        bool isMovedTitleBarDrag,
        bool usesDesktopPinnedMode,
        bool isForegroundWindow,
        bool isWindowNoActivate,
        bool activationInProgress)
    {
        if (isClosing ||
            isHideAnimationRunning ||
            isTrayHideInputSuppressed ||
            isMovedTitleBarDrag)
        {
            return true;
        }

        if (!usesDesktopPinnedMode)
        {
            return false;
        }

        if (isForegroundWindow)
        {
            return false;
        }

        if (activationInProgress)
        {
            return false;
        }

        return isWindowNoActivate || !isForegroundWindow;
    }

    /// <summary>
    /// Gates keyboard-command activation on Clipboard card left-clicks so
    /// PasteOnSingle (which targets the previously active external app) and the
    /// QuickPaste popup stay undisturbed.
    /// </summary>
    public static bool ShouldActivateClipboardCardForKeyboardCommand(
        bool isLeftButtonPressed,
        bool isQuickPastePopup,
        bool isMultiSelectMode,
        bool isControlDown,
        string? clickBehavior)
    {
        if (!isLeftButtonPressed || isQuickPastePopup)
        {
            return false;
        }

        return isMultiSelectMode ||
               isControlDown ||
               !string.Equals(clickBehavior, "PasteOnSingle", StringComparison.OrdinalIgnoreCase);
    }
}
