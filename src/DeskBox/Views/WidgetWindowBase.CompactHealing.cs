using DeskBox.Models;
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
}
