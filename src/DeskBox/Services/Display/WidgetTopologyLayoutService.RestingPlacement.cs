using DeskBox.Models;
using Windows.Graphics;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    private static string ExpansionDirection(WidgetShellSettingsSlice shell, WidgetConfig config, WidgetGroupConfig? group) =>
        WidgetCompactExpansionDirectionPolicy.NormalizeOverride(group?.CompactExpansionDirection)
        ?? WidgetCompactExpansionDirectionPolicy.ResolveEffective(config, shell.WidgetCompactExpansionDirection);

    // The solver and the window must use the same footprint. Independent
    // capsules move their own anchor. A derived capsule moves its panel, so
    // part of the monitor can be unreachable (e.g. the top strip for Up).
    private readonly record struct RestingPlacement(WidgetSurfaceLayoutProfile Layout, RectInt32 Bounds,
        bool Compact, string? DerivedAnchor)
    {
        internal static RestingPlacement Resolve(WidgetShellSettingsSlice shell, WidgetConfig config,
            WidgetGroupConfig? group, WidgetSurfaceLayoutProfile layout, WidgetTopologyMonitorProfile monitor, bool compact)
        {
            var area = new RectInt32(monitor.WorkAreaX, monitor.WorkAreaY, monitor.WorkAreaWidth, monitor.WorkAreaHeight);
            double scale = NormalizeScale(monitor.DpiScale);
            var widget = new WidgetConfig { WidgetKind = config.WidgetKind };
            ApplyToWidget(widget, layout);
            var bounds = WidgetPositioningService.ResolveOnWorkArea(widget, area, scale, out _);
            string? anchor = null;
            if (compact)
            {
                string direction = ExpansionDirection(shell, config, group);
                if (widget.CompactPlacement is null)
                    anchor = WidgetCompactExpansionDirectionPolicy.ResolveDerivedPositionAnchor(widget.PositionAnchor, direction);
                bounds = WidgetCompactBoundsCalculator.Resolve(widget, bounds, scale,
                    WidgetCompactPrivacyPolicy.ResolveContentMode(shell.WidgetCompactContentMode,
                        shell.WidgetCompactHideSensitiveContent, config.WidgetKind),
                    shell.WidgetCompactWidthMode == SettingsService.WidgetCompactWidthModeAligned,
                    shell.WidgetCompactContentMode, direction, area, WidgetCompactBoundsCalculator.EffectiveHeight(shell));
            }
            bounds.X = Math.Clamp(bounds.X - area.X, 0, Math.Max(0, area.Width - bounds.Width));
            bounds.Y = Math.Clamp(bounds.Y - area.Y, 0, Math.Max(0, area.Height - bounds.Height));
            return new(layout, bounds, compact, anchor);
        }

        internal RectInt32 AvailableArea(WidgetTopologyMonitorProfile monitor, RectInt32 slot)
        {
            int w = monitor.WorkAreaWidth, h = monitor.WorkAreaHeight;
            if (DerivedAnchor is null) return new(0, 0, w, h);
            double scale = NormalizeScale(monitor.DpiScale);
            int dx = Math.Max(0, Math.Min(w, WidgetPositioningService.ToPhysicalPixels(Layout.Width, scale)) - slot.Width);
            int dy = Math.Max(0, Math.Min(h, WidgetPositioningService.ToPhysicalPixels(Layout.Height, scale)) - slot.Height);
            return new(IsFarAnchorX(DerivedAnchor) ? dx : 0, IsFarAnchorY(DerivedAnchor) ? dy : 0, w - dx, h - dy);
        }

        internal void Position(WidgetTopologyMonitorProfile monitor, RectInt32 slot)
        {
            double scale = NormalizeScale(monitor.DpiScale);
            int w = monitor.WorkAreaWidth, h = monitor.WorkAreaHeight;
            if (Compact && Layout.CompactPlacement is { } capsule)
            {
                if (!IsCornerAnchor(capsule.PositionAnchor)) capsule.PositionAnchor = WidgetPositionAnchors.LeftTop;
                capsule.PositionMarginX = (IsFarAnchorX(capsule.PositionAnchor) ? w - slot.X - slot.Width : slot.X) / scale;
                capsule.PositionMarginY = (IsFarAnchorY(capsule.PositionAnchor) ? h - slot.Y - slot.Height : slot.Y) / scale;
                capsule.X = monitor.WorkAreaX + slot.X;
                capsule.Y = monitor.WorkAreaY + slot.Y;
                return;
            }

            if (DerivedAnchor is not null)
                slot = WidgetCompactBoundsCalculator.ApplySizeToStablePlacement(slot,
                    WidgetPositioningService.ToPhysicalPixels(Layout.Width, scale),
                    WidgetPositioningService.ToPhysicalPixels(Layout.Height, scale), DerivedAnchor);
            if (!IsCornerAnchor(Layout.PositionAnchor)) Layout.PositionAnchor = WidgetPositionAnchors.LeftTop;
            Layout.PositionMarginX = Math.Max(0, IsFarAnchorX(Layout.PositionAnchor) ? w - slot.X - slot.Width : slot.X) / scale;
            Layout.PositionMarginY = Math.Max(0, IsFarAnchorY(Layout.PositionAnchor) ? h - slot.Y - slot.Height : slot.Y) / scale;
            Layout.X = monitor.WorkAreaX + Math.Max(0, slot.X);
            Layout.Y = monitor.WorkAreaY + Math.Max(0, slot.Y);
        }
    }
}
