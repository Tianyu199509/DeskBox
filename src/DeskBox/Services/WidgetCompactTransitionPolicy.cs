namespace DeskBox.Services;

internal enum WidgetCompactTransitionReason
{
    Interaction,
    CollapseBehaviorDisabled
}

internal static class WidgetCompactTransitionPolicy
{
    public static WidgetCompactTransitionReason ResolveReason(
        WidgetCollapseBehavior previousBehavior,
        WidgetCollapseBehavior currentBehavior)
    {
        return previousBehavior != WidgetCollapseBehavior.Expanded &&
            currentBehavior == WidgetCollapseBehavior.Expanded
                ? WidgetCompactTransitionReason.CollapseBehaviorDisabled
                : WidgetCompactTransitionReason.Interaction;
    }

    public static bool ShouldCaptureCurrentCompactPlacement(
        WidgetCompactTransitionReason reason,
        bool wasTargetCollapsed,
        bool compactBoundsWereActive,
        bool transitionWasActive)
    {
        return reason == WidgetCompactTransitionReason.Interaction &&
            wasTargetCollapsed &&
            compactBoundsWereActive &&
            !transitionWasActive;
    }

    public static bool UsesFreeCapsuleArrangement(
        string? capsuleArrangementMode,
        bool hasArrangementSizeOverride) =>
        !hasArrangementSizeOverride &&
        SettingsService.NormalizeWidgetCapsuleArrangementMode(capsuleArrangementMode) !=
            SettingsService.WidgetCapsuleArrangementBar;

    /// <summary>
    /// Determines whether topology/tray-show/startup bounds restoration should
    /// return the widget's persisted expanded bounds directly instead of
    /// re-deriving expanded geometry from its capsule placement (#1374 / #1444).
    /// </summary>
    public static bool ShouldUsePersistedExpandedBoundsOnRestore(
        bool isCompactBoundsStateActive,
        WidgetCollapseBehavior effectiveBehavior,
        string? capsuleArrangementMode,
        bool hasArrangementSizeOverride,
        bool isSmartPinnedOpen = false)
    {
        if (isCompactBoundsStateActive || hasArrangementSizeOverride)
        {
            return false;
        }

        if (effectiveBehavior == WidgetCollapseBehavior.Expanded)
        {
            return true;
        }

        if (effectiveBehavior == WidgetCollapseBehavior.Smart && isSmartPinnedOpen)
        {
            return UsesFreeCapsuleArrangement(capsuleArrangementMode, hasArrangementSizeOverride);
        }

        if (effectiveBehavior != WidgetCollapseBehavior.Click)
        {
            // Unpinned Smart expansion is a transient hover overlay whose home is the capsule.
            return false;
        }

        return UsesFreeCapsuleArrangement(capsuleArrangementMode, hasArrangementSizeOverride);
    }

    /// <summary>
    /// Determines whether an expanded compact-capable widget should re-anchor
    /// to its capsule bounds in response to a settings change notification.
    /// Unrelated settings saves must never yank or resize a live expanded panel.
    /// </summary>
    public static bool ShouldReanchorExpandedOnSettingsChange(
        bool targetCollapsed,
        bool usesCompactExpansionGeometry,
        WidgetCollapseBehavior previousBehavior,
        WidgetCollapseBehavior currentBehavior,
        string? previousWidthMode,
        string? currentWidthMode,
        string? previousArrangementMode,
        string? currentArrangementMode)
    {
        if (targetCollapsed || !usesCompactExpansionGeometry)
        {
            return false;
        }

        if (previousBehavior != currentBehavior)
        {
            return true;
        }

        string normPrevWidth = SettingsService.NormalizeWidgetCompactWidthMode(previousWidthMode);
        string normCurrWidth = SettingsService.NormalizeWidgetCompactWidthMode(currentWidthMode);
        if (!string.Equals(normPrevWidth, normCurrWidth, StringComparison.Ordinal))
        {
            return true;
        }

        string normPrevArr = SettingsService.NormalizeWidgetCapsuleArrangementMode(previousArrangementMode);
        string normCurrArr = SettingsService.NormalizeWidgetCapsuleArrangementMode(currentArrangementMode);
        return !string.Equals(normPrevArr, normCurrArr, StringComparison.Ordinal);
    }

    /// <summary>
    /// When a user manually expands a Click-mode capsule in Free arrangement,
    /// commits the newly expanded panel's anchor and coordinates (preserving
    /// configured logical Width/Height) so subsequent hide/show or restart
    /// restores stay at the capsule's new location rather than jumping back.
    /// </summary>
    public static bool ShouldCommitExpandedPlacementOnManualExpand(
        bool collapsed,
        bool persistManualState,
        bool restoresPersistedExpandedPlacement,
        bool hasPersistedCompactPlacement,
        WidgetCollapseBehavior effectiveBehavior,
        string? capsuleArrangementMode,
        bool hasArrangementSizeOverride)
    {
        return !collapsed &&
            persistManualState &&
            !restoresPersistedExpandedPlacement &&
            hasPersistedCompactPlacement &&
            !hasArrangementSizeOverride &&
            effectiveBehavior == WidgetCollapseBehavior.Click &&
            SettingsService.NormalizeWidgetCapsuleArrangementMode(capsuleArrangementMode) !=
                SettingsService.WidgetCapsuleArrangementBar;
    }
}
