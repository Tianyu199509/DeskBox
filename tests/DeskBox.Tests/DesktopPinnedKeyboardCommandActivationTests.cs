using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox.Tests;

public sealed class DesktopPinnedKeyboardCommandActivationTests
{
    [Theory]
    [InlineData(false, false, DesktopPinnedActivationIntent.PassivePointer)]
    [InlineData(true, false, DesktopPinnedActivationIntent.KeyboardCommandSurface)]
    [InlineData(false, true, DesktopPinnedActivationIntent.TextInputSession)]
    [InlineData(true, true, DesktopPinnedActivationIntent.TextInputSession)]
    public void ResolveIntent_MapsFlagsToExpectedThreeTierSemantics(
        bool isKeyboardInput,
        bool expectTextInput,
        DesktopPinnedActivationIntent expected)
    {
        Assert.Equal(
            expected,
            DesktopPinnedActivationPolicy.ResolveIntent(isKeyboardInput, expectTextInput));
    }

    [Theory]
    [InlineData(DesktopPinnedActivationIntent.PassivePointer, "routed-pointer", true, true)]
    [InlineData(DesktopPinnedActivationIntent.PassivePointer, "routed-pointer", false, false)]
    [InlineData(DesktopPinnedActivationIntent.PassivePointer, "routed-pointer-suppressed", true, false)]
    [InlineData(DesktopPinnedActivationIntent.KeyboardCommandSurface, "routed-pointer", true, false)]
    [InlineData(DesktopPinnedActivationIntent.KeyboardCommandSurface, "file-item-select", true, false)]
    [InlineData(DesktopPinnedActivationIntent.TextInputSession, "routed-pointer", true, false)]
    [InlineData(DesktopPinnedActivationIntent.TextInputSession, "routed-keyboard-input", true, false)]
    public void ShouldSkipActivationForDesktopForeground_Preserves454OnlyForPassiveRoutedPointer(
        DesktopPinnedActivationIntent intent,
        string reason,
        bool foregroundIsDesktopShell,
        bool expectedSkip)
    {
        Assert.Equal(
            expectedSkip,
            DesktopPinnedActivationPolicy.ShouldSkipActivationForDesktopForeground(
                intent,
                reason,
                foregroundIsDesktopShell));
    }

    [Theory]
    // Already foreground on target always proceeds.
    [InlineData(DesktopPinnedActivationIntent.PassivePointer, true, false, false, false, true)]
    // Passive pointer never chases foreground changes.
    [InlineData(DesktopPinnedActivationIntent.PassivePointer, false, false, true, true, false)]
    // Foreign app minimized/closed to desktop shell or null: command/text activation proceeds!
    [InlineData(DesktopPinnedActivationIntent.KeyboardCommandSurface, false, false, true, false, true)]
    [InlineData(DesktopPinnedActivationIntent.TextInputSession, false, false, true, false, true)]
    // Another DeskBox top-level window claimed focus: never steal it.
    [InlineData(DesktopPinnedActivationIntent.KeyboardCommandSurface, false, true, false, true, false)]
    [InlineData(DesktopPinnedActivationIntent.TextInputSession, false, true, true, true, false)]
    // Another foreign window claimed focus (and not desktop shell or transient IME/menu): drop it.
    [InlineData(DesktopPinnedActivationIntent.KeyboardCommandSurface, false, false, false, false, false)]
    // Transient menu/IME handoff explicitly allowed when permitted.
    [InlineData(DesktopPinnedActivationIntent.TextInputSession, false, false, false, true, true)]
    public void ShouldProceedWhenForegroundChangedBeforeLanding_HandlesDesktopYieldVsForeignFocusChange(
        DesktopPinnedActivationIntent intent,
        bool foregroundNowIsTarget,
        bool foregroundNowIsDeskBoxOtherTopLevel,
        bool foregroundNowIsDesktopShellOrNone,
        bool transientMenuOrImeHandoffAllowed,
        bool expectedProceed)
    {
        Assert.Equal(
            expectedProceed,
            DesktopPinnedActivationPolicy.ShouldProceedWhenForegroundChangedBeforeLanding(
                intent,
                foregroundNowIsTarget,
                foregroundNowIsDeskBoxOtherTopLevel,
                foregroundNowIsDesktopShellOrNone,
                transientMenuOrImeHandoffAllowed));
    }

    [Theory]
    // All clear after 250ms and no newer request: allow native suppression restore.
    [InlineData(true, false, false, false, 5L, 5L, 250L, false, true)]
    [InlineData(true, false, false, false, 5L, 5L, 500L, false, true)]
    // Sequence incremented by a newer keyboard request -> suppress stale restore even past 250ms.
    [InlineData(true, false, false, false, 5L, 6L, 500L, false, false)]
    // Queued or in-flight activation -> suppress restore.
    [InlineData(true, false, true, false, 5L, 5L, 500L, false, false)]
    [InlineData(true, false, false, true, 5L, 5L, 500L, false, false)]
    // Within 250ms grace window -> suppress restore even if sequence matched.
    [InlineData(true, false, false, false, 5L, 5L, 0L, false, false)]
    [InlineData(true, false, false, false, 5L, 5L, 249L, false, false)]
    // Dead window, title-bar drag, or active text input -> suppress restore.
    [InlineData(false, false, false, false, 5L, 5L, 500L, false, false)]
    [InlineData(true, true, false, false, 5L, 5L, 500L, false, false)]
    [InlineData(true, false, false, false, 5L, 5L, 500L, true, false)]
    public void ShouldRunDeferredNativeSuppressionRestore_PreventsRaceWithKeyboardRequests(
        bool windowAlive,
        bool isMovedTitleBarDrag,
        bool activationQueued,
        bool activationInProgress,
        long sequenceAtSuppress,
        long currentSequence,
        long elapsedSinceKeyboardRequestMs,
        bool shouldDeferRestoreForFocusedTextInput,
        bool expectedRun)
    {
        Assert.Equal(
            expectedRun,
            DesktopPinnedActivationPolicy.ShouldRunDeferredNativeSuppressionRestore(
                windowAlive,
                isMovedTitleBarDrag,
                activationQueued,
                activationInProgress,
                sequenceAtSuppress,
                currentSequence,
                elapsedSinceKeyboardRequestMs,
                shouldDeferRestoreForFocusedTextInput));
    }

    [Theory]
    // Closing/hiding/dragging always suppresses activate-focus.
    [InlineData(true, false, false, false, false, true, false, false, true)]
    [InlineData(false, true, false, false, false, true, false, false, true)]
    [InlineData(false, false, true, false, false, true, false, false, true)]
    [InlineData(false, false, false, true, false, true, false, false, true)]
    // Non-DesktopPinned allows rescue when healthy.
    [InlineData(false, false, false, false, false, false, false, false, false)]
    // DesktopPinned: suppress only while background/no-activate; allow once legitimately foreground (Win10 bridge rescue).
    [InlineData(false, false, false, false, true, false, true, false, true)]
    [InlineData(false, false, false, false, true, true, false, false, false)]
    [InlineData(false, false, false, false, true, true, true, false, false)]
    [InlineData(false, false, false, false, true, false, true, true, false)]
    public void ShouldSuppressWheelAndFocusGuardActivateFocus_AllowsForegroundIslandRescueInDesktopPinned(
        bool isClosing,
        bool isHideAnimationRunning,
        bool isTrayHideInputSuppressed,
        bool isMovedTitleBarDrag,
        bool usesDesktopPinnedMode,
        bool isForegroundWindow,
        bool isWindowNoActivate,
        bool activationInProgress,
        bool expectedSuppress)
    {
        Assert.Equal(
            expectedSuppress,
            DesktopPinnedActivationPolicy.ShouldSuppressWheelAndFocusGuardActivateFocus(
                isClosing,
                isHideAnimationRunning,
                isTrayHideInputSuppressed,
                isMovedTitleBarDrag,
                usesDesktopPinnedMode,
                isForegroundWindow,
                isWindowNoActivate,
                activationInProgress));
    }

    [Theory]
    [InlineData(false, false, false, false, "CopyOnSingle", false)]
    [InlineData(true, true, false, false, "CopyOnSingle", false)]
    [InlineData(true, false, false, false, "PasteOnSingle", false)]
    [InlineData(true, false, true, false, "PasteOnSingle", true)]
    [InlineData(true, false, false, true, "PasteOnSingle", true)]
    [InlineData(true, false, false, false, "CopyOnSingle", true)]
    [InlineData(true, false, false, false, "CopyOnDouble", true)]
    [InlineData(true, false, false, false, "CopyOnSinglePasteOnDouble", true)]
    public void ShouldActivateClipboardCardForKeyboardCommand_RespectsPasteOnSingleAndQuickPaste(
        bool isLeftButtonPressed,
        bool isQuickPastePopup,
        bool isMultiSelectMode,
        bool isControlDown,
        string clickBehavior,
        bool expectedActivate)
    {
        Assert.Equal(
            expectedActivate,
            DesktopPinnedActivationPolicy.ShouldActivateClipboardCardForKeyboardCommand(
                isLeftButtonPressed,
                isQuickPastePopup,
                isMultiSelectMode,
                isControlDown,
                clickBehavior));
    }

    [Theory]
    [InlineData("file-item-select", false)]
    [InlineData("file-surface-pointer", false)]
    [InlineData("file-marquee-select", false)]
    [InlineData("clipboard-item-select", false)]
    [InlineData("todo-list-select", false)]
    [InlineData("music-inline-volume", false)]
    public void KeyboardCommandSurfaceReasons_DoNotTriggerTextInputDeferral(
        string reason,
        bool expectedTextInputReason)
    {
        Assert.Equal(
            expectedTextInputReason,
            WidgetWindowBase.IsDesktopPinnedKeyboardActivationReason(reason));
    }

    [Fact]
    public void FileSurfaceContent_ActivatesMainSurfaceWithoutCrossTriggeringStackPopover()
    {
        string itemVisuals = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ItemVisuals.cs"));
        string itemPressed = SliceBetween(
            itemVisuals,
            "private void ItemSurface_PointerPressed(",
            "private static bool IsPointerWithinNameLabel(");
        Assert.Contains("!IsHostedInStackPopover(sender)", itemPressed, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(border.XamlRoot, XamlRoot)", itemPressed, StringComparison.Ordinal);
        Assert.Contains("\"file-item-select\"", itemPressed, StringComparison.Ordinal);
        Assert.Contains("expectTextInput: false", itemPressed, StringComparison.Ordinal);

        string selectionAndMenus = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/FileSurfaceContent.SelectionAndMenus.cs"));
        string handlePressed = SliceBetween(
            selectionAndMenus,
            "private void HandleItemsPointerPressed(",
            "private void Items_PointerMoved(");
        Assert.Contains("isLeftButtonPressed && !ReferenceEquals(listView, _stackPopoverItemsView)", handlePressed, StringComparison.Ordinal);
        Assert.Contains("\"file-surface-pointer\"", handlePressed, StringComparison.Ordinal);
        Assert.Contains("expectTextInput: false", handlePressed, StringComparison.Ordinal);

        string fileSurfaceMain = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs"));
        Assert.Contains("internal void EnsureSurfaceKeyboardFocusIfUnfocused(", fileSurfaceMain, StringComparison.Ordinal);
        Assert.Contains("Root_PointerPressedHandled", fileSurfaceMain, StringComparison.Ordinal);
        string rootPressedHandled = SliceBetween(
            fileSurfaceMain,
            "private void Root_PointerPressedHandled(",
            "private bool HasBlockingInlineEditorOpen()");
        Assert.Contains("\"file-surface-pointer\"", rootPressedHandled, StringComparison.Ordinal);
        Assert.Contains("expectTextInput: false", rootPressedHandled, StringComparison.Ordinal);

        string itemsClick = SliceBetween(
            fileSurfaceMain,
            "private async void Items_ItemClick(",
            "private void TryStartSlowClickRename(");
        Assert.Contains("!IsFromStackPopover(sender)", itemsClick, StringComparison.Ordinal);
        Assert.Contains("\"file-item-select\"", itemsClick, StringComparison.Ordinal);

        string onActivated = SliceBetween(
            fileSurfaceMain,
            "internal void OnActivated()",
            "internal void OnDeactivated()");
        Assert.Contains("EnsureSurfaceKeyboardFocusIfUnfocused();", onActivated, StringComparison.Ordinal);
    }

    [Fact]
    public void ClipboardTodoMusicAndWindowBase_PreserveKeyboardCommandActivationContracts()
    {
        string clipboardSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/ClipboardWidgetContent.xaml.cs"));
        string cardPressed = SliceBetween(
            clipboardSource,
            "private async void CardRoot_PointerPressed(",
            "private async void CardRoot_Tapped(");
        Assert.Contains("ShouldActivateClipboardCardForKeyboardCommand(", cardPressed, StringComparison.Ordinal);
        Assert.Contains("\"clipboard-item-select\"", cardPressed, StringComparison.Ordinal);

        string todoSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/TodoWidgetContent.ListInteraction.cs"));
        string todoPressed = SliceBetween(
            todoSource,
            "private void TodoListView_PointerPressed(",
            "private void TodoListView_PointerMoved(");
        Assert.Contains("\"todo-list-select\"", todoPressed, StringComparison.Ordinal);
        Assert.Contains("expectTextInput: false", todoPressed, StringComparison.Ordinal);

        string musicGuardsSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/MusicWidgetContent.LyricsAndPointerGuards.cs"));
        string musicVolumeActivate = SliceBetween(
            musicGuardsSource,
            "private void ActivateOwnerForInlineVolumeKeyboardFocus(",
            "private void InlineVolumePanel_PointerEndedHandled(");
        Assert.Contains("\"music-inline-volume\"", musicVolumeActivate, StringComparison.Ordinal);
        Assert.Contains("expectTextInput: false", musicVolumeActivate, StringComparison.Ordinal);

        string boundsSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.Bounds.cs"));
        string routedPointer = SliceBetween(
            boundsSource,
            "private void RootElement_PointerPressedForDesktopPinnedLayer(",
            "private bool WasRecentlyNativeSuppressed()");
        Assert.Contains("_desktopPinnedActivationQueued && _desktopPinnedQueuedIsKeyboard", routedPointer, StringComparison.Ordinal);
    }

    private static string SliceBetween(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found: {endMarker}");
        return source[start..end];
    }
}
