using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private RectInt32 ResolveDraggedFreeCompactBounds(
        RectInt32 compactStart,
        RectInt32 expandedStart,
        RectInt32 clampedExpanded)
    {
        var shiftedCompact = new RectInt32(
            compactStart.X + (clampedExpanded.X - expandedStart.X),
            compactStart.Y + (clampedExpanded.Y - expandedStart.Y),
            compactStart.Width,
            compactStart.Height);
        RectInt32 workArea = ResolveCompactWorkArea(clampedExpanded);
        shiftedCompact = ClampBoundsIntoWorkArea(shiftedCompact, workArea);
        double scale = WidgetPositioningService.GetDpiScale(workArea);
        if (WidgetCompactTransitionPolicy.UsesFreeCapsuleArrangement(
                SettingsService.Settings.WidgetShell.WidgetCapsuleArrangementMode,
                _compactArrangementSizeOverride is not null) &&
            !WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
                shiftedCompact,
                clampedExpanded,
                scale))
        {
            shiftedCompact = ReattachCompactBoundsToExpanded(clampedExpanded, scale);
        }

        return shiftedCompact;
    }

    private bool ShouldResetCompactPairBeforeInteraction(RectInt32 expanded, RectInt32 compact)
    {
        DisplayArea? expandedDisplay = DisplayArea.GetFromRect(expanded, DisplayAreaFallback.Nearest);
        DisplayArea? compactDisplay = DisplayArea.GetFromRect(compact, DisplayAreaFallback.Nearest);
        if (expandedDisplay is null || compactDisplay is null)
        {
            return false;
        }

        if (expandedDisplay.DisplayId.Value != compactDisplay.DisplayId.Value)
        {
            return true;
        }

        bool freeArrangement = WidgetCompactTransitionPolicy.UsesFreeCapsuleArrangement(
            SettingsService.Settings.WidgetShell.WidgetCapsuleArrangementMode,
            _compactArrangementSizeOverride is not null);
        bool detachedOnSameDisplay = freeArrangement &&
            !WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
                compact,
                expanded,
                WidgetPositioningService.GetDpiScale(expandedDisplay.WorkArea));
        return detachedOnSameDisplay;
    }

    private RectInt32 ReattachCompactBoundsToExpanded(RectInt32 expandedBounds, double dpiScale)
    {
        string anchor = _compactExpansionAnchor is { } knownAnchor
            ? WidgetCompactExpansionCalculator.ToPositionAnchor(knownAnchor)
            : (EffectiveCompactExpansionDirection is { } direction
                ? WidgetCompactExpansionDirectionPolicy.ResolveDerivedPositionAnchor(
                    Config.PositionAnchor,
                    direction)
                : (Config.CompactPlacement?.PositionAnchor ??
                   Config.PositionAnchor ??
                   WidgetPositionAnchors.LeftTop));
        bool alignWidth = UsesAlignedCompactWidth();
        double? compactWidth = alignWidth ? Config.Width : Config.CompactWidth;
        return ClampBoundsIntoWorkArea(
            WidgetCompactBoundsCalculator.Calculate(
                expandedBounds,
                anchor,
                dpiScale,
                ResolveEffectiveCompactContentMode(),
                Config.WidgetKind,
                compactWidth,
                clampCustomWidth: !alignWidth,
                compactHeight: WidgetCompactBoundsCalculator.EffectiveHeight(SettingsService.Settings.WidgetShell),
                heightContentMode: SettingsService.Settings.WidgetShell.WidgetCompactContentMode),
            ResolveCompactWorkArea(expandedBounds));
    }

    private RectInt32 HealDetachedCompactPlacementOnExpandedRestore(
        RectInt32 contentBounds,
        RectInt32 resolvedCompact)
    {
        if (Config.CompactPlacement is null ||
            !WidgetCompactTransitionPolicy.UsesFreeCapsuleArrangement(
                SettingsService.Settings.WidgetShell.WidgetCapsuleArrangementMode,
                _compactArrangementSizeOverride is not null))
        {
            return resolvedCompact;
        }

        RectInt32 targetWorkArea = ResolveCompactWorkArea(contentBounds);
        double scale = WidgetPositioningService.GetDpiScale(targetWorkArea);
        if (WidgetCompactBoundsCalculator.IsCompactPlacementAttachedToExpanded(
                resolvedCompact,
                contentBounds,
                scale))
        {
            return resolvedCompact;
        }

        Config.CompactPlacement = null;
        InvalidateStableCompactBounds();
        return GetCompactBounds(contentBounds);
    }

    private SizeInt32 ResolveExpandedPhysicalSize(RectInt32 workArea)
    {
        if (Config.BoundsCoordinateVersion < WidgetConfig.CurrentBoundsCoordinateVersion)
        {
            RectInt32 legacy = WidgetPositioningService.ResolveBoundsForCurrentTopology(Config);
            return new SizeInt32(legacy.Width, legacy.Height);
        }

        EnsureHealthyExpandedHeight();
        double scale = WidgetPositioningService.GetDpiScale(workArea);
        double logicalWidth = double.IsFinite(Config.Width)
            ? Math.Max(SettingsService.MinWidgetWidth, Config.Width)
            : SettingsService.DefaultWidgetWidth;
        double logicalHeight = double.IsFinite(Config.Height)
            ? Math.Max(SettingsService.MinWidgetHeight, Config.Height)
            : SettingsService.DefaultWidgetHeight;
        return new SizeInt32(
            WidgetPositioningService.ToPhysicalPixels(logicalWidth, scale),
            WidgetPositioningService.ToPhysicalPixels(logicalHeight, scale));
    }

    /// <summary>
    /// Capsule height in DIP for the global capsule content mode: the same
    /// source <see cref="GetCompactBounds"/> sizes the capsule with.
    /// </summary>
    private double ResolveCapsuleLogicalHeight() =>
        WidgetCompactBoundsCalculator.ResolveLogicalHeight(
            SettingsService.Settings.WidgetShell.WidgetCompactContentMode,
            Config.WidgetKind, WidgetCompactBoundsCalculator.EffectiveHeight(SettingsService.Settings.WidgetShell));

    /// <summary>
    /// Restores a usable expanded height when the persisted one does not clear
    /// the capsule height. Only capsule bounds captured as the expanded size,
    /// or a manual resize below the capsule from before the floor existed, can
    /// leave such a value; every expansion then lands on a capsule-sized strip
    /// with no room for content.
    /// </summary>
    private void EnsureHealthyExpandedHeight()
    {
        if (!UsesCompactExpansionGeometry() ||
            Config.BoundsCoordinateVersion < WidgetConfig.CurrentBoundsCoordinateVersion ||
            !WidgetCompactBoundsCalculator.IsExpandedHeightDegenerate(
                Config.Height,
                ResolveCapsuleLogicalHeight()))
        {
            return;
        }

        double previousLogicalHeight = Config.Height;
        Config.Height = SettingsService.DefaultWidgetHeight;
        App.Log(
            $"[Compact] Expanded height did not clear the capsule; restored the default " +
            $"kind={Config.WidgetKind} id={Config.Id} previous={previousLogicalHeight:0.##} " +
            $"capsule={ResolveCapsuleLogicalHeight():0.##} restored={Config.Height:0.##}");
        if (_isDisplayTopologyTransitionActive)
        {
            // Topology restores never write placement intent. The in-memory
            // value already serves this resolve; the next user commit persists it.
            return;
        }

        SettingsService.UpdateWidget(Config, notifySubscribers: false);
        SettingsService.SaveDebounced(notifySubscribers: false);
        SynchronizeWidgetGroupLayout();
    }

    /// <summary>
    /// Raises a minimum size to the expanded capsule floor while the window is
    /// logically expanded in capsule mode. Below it the "expanded" panel is a
    /// capsule-sized strip again, which a manual resize down to the plain
    /// widget minimum (25 DIP) could rebuild by hand.
    /// </summary>
    protected SizeInt32 ApplyExpandedCapsuleFloor(SizeInt32 minimum)
    {
        if (!_collapseInitialized ||
            IsCompactBoundsStateActive ||
            !UsesCompactExpansionGeometry())
        {
            return minimum;
        }

        int floor = WidgetCompactBoundsCalculator.MinimumExpandedPhysicalHeight(
            ResolveCapsuleLogicalHeight(),
            Win32Helper.GetDpiScaleForWindow(HWnd, RootElement.XamlRoot));
        return minimum.Height >= floor
            ? minimum
            : new SizeInt32(minimum.Width, floor);
    }

    /// <summary>
    /// True while the window is logically expanded in capsule mode but is no
    /// taller than its capsule. Bounds like these must never be captured as
    /// the expanded size: that is how a capsule-sized strip becomes the
    /// persisted panel, and every later drag of the strip commits it again.
    /// </summary>
    protected bool IsBelowExpandedCapsuleFloor(int physicalHeight) =>
        ApplyExpandedCapsuleFloor(new SizeInt32(1, Math.Max(1, physicalHeight))).Height
            > Math.Max(1, physicalHeight);

    private bool _loggedDegenerateExpandedCapture;

    /// <summary>
    /// One line per window for a rejected capsule-sized capture, so the writer
    /// that produced a degenerate expanded size can still be traced.
    /// </summary>
    protected void LogDegenerateExpandedCaptureOnce(int physicalHeight, string source)
    {
        if (_loggedDegenerateExpandedCapture)
        {
            return;
        }

        _loggedDegenerateExpandedCapture = true;
        App.Log(
            $"[Compact] Capsule-sized bounds reached the expanded capture path; size kept " +
            $"kind={Config.WidgetKind} id={Config.Id} source={source} " +
            $"physicalHeight={physicalHeight} configHeight={Config.Height:0.##}");
    }

    private RectInt32 ClampExpandedBoundsAboveCapsuleFloor(RectInt32 bounds)
    {
        if (!IsBelowExpandedCapsuleFloor(bounds.Height))
        {
            return bounds;
        }

        int floor = ApplyExpandedCapsuleFloor(new SizeInt32(1, Math.Max(1, bounds.Height))).Height;
        App.Log(
            $"[Compact] Expanded resize landed below the capsule floor; raised " +
            $"kind={Config.WidgetKind} id={Config.Id} physicalHeight={bounds.Height} floor={floor}");
        return new RectInt32(bounds.X, bounds.Y, bounds.Width, floor);
    }

    /// <summary>
    /// Clears the bookkeeping of an expansion request that a running window
    /// drag or resize turned away, so the widget does not stay "about to
    /// expand" once the gesture is over.
    /// </summary>
    private void DropExpandRequestBlockedByBoundsInteraction(
        bool collapsed,
        bool allowDuringInteraction)
    {
        if (collapsed || !_isBoundsInteractionActive || allowDuringInteraction)
        {
            return;
        }

        CancelPendingCompactExpansion();
        if (_targetCollapsed)
        {
            _compactState = WidgetCompactState.Collapsed;
            UpdateCompactViewState();
        }
    }
}
