using DeskBox.Models;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    internal static string AdaptiveMode(WidgetScreenInfo display) =>
        FrameSignature(display.Monitor.Width, display.Monitor.Height, display.EffectiveDpiScale,
            display.WorkArea.Width, display.WorkArea.Height, display.WorkArea.X - display.Monitor.X,
            display.WorkArea.Y - display.Monitor.Y);

    internal static string AdaptiveMode(WidgetTopologyMonitorProfile m) =>
        FrameSignature(m.MonitorWidth, m.MonitorHeight, NormalizeScale(m.DpiScale), m.WorkAreaWidth,
            m.WorkAreaHeight, m.WorkAreaX - m.MonitorX, m.WorkAreaY - m.MonitorY);

    private static string FrameSignature(int width, int height, double scale, int workW, int workH, int x, int y) =>
        FormattableString.Invariant($"v1/{width}x{height}@{Math.Round(scale * 96)}/{workW}x{workH}/{x},{y}");

    private static void CaptureAdaptiveEdit(WidgetSurfaceLayoutProfile? existing, WidgetSurfaceLayoutProfile captured,
        WidgetSurfaceLayoutReference edited, WidgetTopologyMonitorProfile monitor, int? edges, double spacing)
    {
        string mode = AdaptiveMode(monitor);
        edited.DisplayMode = mode;
        edited.InitialSnapSpacing = SettingsService.NormalizeWidgetSnapSpacing(spacing);
        edited.SnappedEdges = edges;
        edited.AuthoredAtUtc = DateTimeOffset.UtcNow;
        if (existing?.Reference is not { } original || !WidgetFrameReferences.IsUsable(original)) return;
        if (!string.Equals(existing.PositionMonitorStableId, captured.PositionMonitorStableId, StringComparison.OrdinalIgnoreCase))
        {
            // Deliberate relocation to another monitor starts a new reference.
            captured.FrameReferences = null;
            return;
        }

        var prior = FrameTuningFor(existing, monitor) ?? original;
        if (original.AutomaticModes is { Length: > 0 } exceptions)
            edited.AutomaticModes = [.. exceptions.Where(x => x != mode).Take(WidgetFrameReferences.MaxEntriesPerSurface)];
        // The legacy 1 DIP capture tolerance is for passive HWND noise.
        // At 200% an explicit one-pixel move is a real half-DIP adjustment.
        if (ProjectionMatches(existing, captured) &&
            existing.PositionMarginX == captured.PositionMarginX && existing.PositionMarginY == captured.PositionMarginY &&
            existing.Width == captured.Width && existing.Height == captured.Height &&
            (edges is null || prior.SnappedEdges == edges))
        {
            captured.Reference = original.Clone();
            return;
        }
        if (edges is null && existing.Width == captured.Width && existing.Height == captured.Height &&
            existing.PositionAnchor == captured.PositionAnchor && existing.PositionMarginX == captured.PositionMarginX &&
            existing.PositionMarginY == captured.PositionMarginY && captured.CompactPlacement is not null)
        {
            // A capsule-only move must not replace the projected expanded layout.
            edited = prior.Clone();
            edited.CompactPositionAnchor = captured.CompactPlacement?.PositionAnchor;
            edited.CompactPositionMarginX = captured.CompactPlacement?.PositionMarginX;
            edited.CompactPositionMarginY = captured.CompactPlacement?.PositionMarginY;
            if (ReferenceEquals(prior, original))
            {
                captured.Reference = edited;
                return;
            }
        }

        if (WidgetFrameReferences.IsSameFrame(original, edited.FrameWidth, edited.FrameHeight) &&
            (original.DisplayMode is null || original.DisplayMode == mode))
        {
            captured.Reference = edited;
            return;
        }
        captured.Reference = original.Clone();
        captured.FrameReferences ??= new(StringComparer.Ordinal);
        captured.FrameReferences[mode] = edited;
        WidgetFrameReferences.Trim(captured.FrameReferences);
    }

    internal bool HasLimitedSurfaces { get; private set; }

    private void CoordinateDisplayLayouts(AppSettings settings,
        List<(string SurfaceId, WidgetConfig Config, WidgetGroupConfig? Group,
            WidgetSurfaceLayoutProfile Layout, bool IsBorrowedFallback)> surfaces,
        IReadOnlyList<WidgetTopologyMonitorProfile> monitors)
    {
        bool grow = settings.WidgetLayout.WidgetDisplayScalingMode == SettingsService.WidgetDisplayScalingElasticScale;
        double? spacing = settings.WidgetShell.ResizeSnapEnabled
            ? SettingsService.NormalizeWidgetSnapSpacing(settings.WidgetShell.WidgetSnapSpacing) : null;

        foreach (var cohort in surfaces.Where(i => !i.Config.IsDisabled)
                     .GroupBy(i => ResolveRealizationMonitor(i.Layout, monitors)))
        {
            if (cohort.Key is not { } monitor || monitor.WorkAreaWidth <= 0 || monitor.WorkAreaHeight <= 0) continue;
            double scale = NormalizeScale(monitor.DpiScale);
            int width = monitor.WorkAreaWidth, height = monitor.WorkAreaHeight;
            var local = new List<AdaptiveItem>();
            var layouts = new List<WidgetSurfaceLayoutProfile>();
            var occupied = new List<RectInt32>();
            var borrowed = new List<(WidgetSurfaceLayoutProfile Layout, bool Locked)>();
            bool needsPlan = false;
            foreach (var item in cohort.OrderBy(i => i.SurfaceId, StringComparer.Ordinal))
            {
                var layout = item.Layout;
                if (item.IsBorrowedFallback)
                {
                    borrowed.Add((layout, IsSizeLockedSurface(item.Config, item.Group)));
                    continue;
                }
                var rect = Physical(layout);
                if (!WidgetFrameReferences.IsUsable(layout.Reference) || !IsCornerAnchor(layout.Reference!.PositionAnchor))
                {
                    occupied.Add(rect);
                    continue;
                }

                var reference = layout.Reference!;
                var tuned = FrameTuningFor(layout, monitor);
                var source = PlaceRect(reference, reference.FrameWidth, reference.FrameHeight);
                if (tuned is not null && WidgetFrameReferences.IsSameFrame(tuned, width / scale, height / scale))
                {
                    // Explicit edits may swap the order of neighbours. Re-evaluate
                    // their edges against the destination, not the pre-drag order.
                    reference = tuned;
                    source = PlaceRect(tuned, tuned.FrameWidth, tuned.FrameHeight);
                }
                bool locked = IsSizeLockedSurface(item.Config, item.Group);
                if (locked)
                {
                    rect.Width = WidgetPositioningService.ToPhysicalPixels((tuned ?? reference).Width, scale);
                    rect.Height = WidgetPositioningService.ToPhysicalPixels((tuned ?? reference).Height, scale);
                }
                var fixedContent = IsFixedContentSurface(settings, item.Config, item.Group);
                var kind = item.Config.WidgetKind;
                var (minW, minH) = kind switch
                {
                    WidgetKind.Weather or WidgetKind.Glance => (176, 116),
                    WidgetKind.Music or WidgetKind.SystemMonitor => (160, 84),
                    WidgetKind.Todo or WidgetKind.QuickCapture => (180, 116),
                    _ => (140, 96)
                };
                int mask = reference.SnappedEdges is >= 0 and <= 15 ? reference.SnappedEdges.Value : 0;
                needsPlan |= !WidgetFrameReferences.IsSameFrame(reference, width / scale, height / scale)
                    || mask != 0 && spacing.HasValue && reference.InitialSnapSpacing != spacing
                    || rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > width || rect.Y + rect.Height > height;
                local.Add(new(item.SurfaceId, source, reference.FrameWidth, reference.FrameHeight,
                    rect, locked, item.Group?.IsPositionLocked ?? item.Config.IsPositionLocked,
                    tuned is not null, fixedContent, reference.InitialSnapSpacing, mask,
                    (int)Math.Round(minW * scale), (int)Math.Round(minH * scale)));
                layouts.Add(layout);
            }

            // Identity frames retain the user's exact sub-pixel margins and intentional overlaps.
            DisplayLayoutTrace.Write($"stage=plan screen={DisplayLayoutTrace.Id(monitor.StableId)} required={needsPlan} count={local.Count} visitors={borrowed.Count} workPx={width},{height} scale={scale:0.####} gapDip={spacing}");
            if (needsPlan && local.Count > 0)
            {
                var fit = AdaptiveDisplayPlan.Compute(local.ToArray(), width, height, scale, spacing, grow, out var result);
                HasLimitedSurfaces |= fit is AdaptiveFit.Conflict or AdaptiveFit.Limited ||
                    local.Any(i => i.Locked && (i.Preferred.Width > width || i.Preferred.Height > height));
                if (fit is AdaptiveFit.Conflict or AdaptiveFit.Limited or AdaptiveFit.Reordered)
                    App.Log($"[DisplayTopology] Adaptive fit={fit} surfaces={result.Length} area={width}x{height}");
                for (int i = 0; i < result.Length; i++)
                {
                    if (!result[i].Equals(Physical(layouts[i])) ||
                        (!local[i].Locked && !local[i].Tuned &&
                         (local[i].FrameWidth * scale > width || local[i].FrameHeight * scale > height)))
                        Place(layouts[i], result[i], local[i].Locked || local[i].Tuned);
                    var item = local[i];
                    DisplayLayoutTrace.Write($"stage=solve unit={DisplayLayoutTrace.Id(item.Id)} fit={fit} inputLocalPx={DisplayLayoutTrace.Rect(item.Preferred)} resultLocalPx={DisplayLayoutTrace.Rect(result[i])} minimumPx={item.MinimumWidth},{item.MinimumHeight} pinned={item.Pinned} tuned={item.Tuned} fixedContent={item.FixedContent} snapEdges={item.SnapEdges}");
                    occupied.Add(result[i]);
                }
            }
            else occupied.AddRange(local.Select(i => i.Preferred));

            // Visitors may use free space, never evict or resize a home surface.
            foreach (var (layout, locked) in borrowed)
            {
                var preferred = Physical(layout);
                if (!AdaptiveDisplayPlan.TrySlot(preferred, occupied, width, height,
                    (int)Math.Round((spacing ?? 0) * scale), out var slot))
                {
                    var smaller = new RectInt32(preferred.X, preferred.Y,
                        Math.Min(preferred.Width, (int)Math.Round(140 * scale)),
                        Math.Min(preferred.Height, (int)Math.Round(96 * scale)));
                    if (locked || !AdaptiveDisplayPlan.TrySlot(smaller, occupied, width, height, 0, out var compact))
                    {
                        HasLimitedSurfaces = true;
                        App.Log("[DisplayTopology] Borrowed surface does not fit available space");
                    }
                    else slot = compact;
                }
                if (!slot.Equals(preferred)) Place(layout, slot);
                occupied.Add(slot);
            }

            // Free capsules have their own authored anchor. The bar is one
            // arrangement and is restored by the existing bar coordinator.
            var shell = settings.WidgetShell;
            if (needsPlan && shell.WidgetCapsuleArrangementMode != SettingsService.WidgetCapsuleArrangementBar)
            {
                var free = new List<(string Id, WidgetCompactPlacement Position, RectInt32 Bounds)>();
                var resting = new List<RectInt32>();
                var restingIds = new List<string>();
                foreach (var item in cohort.OrderBy(i => i.IsBorrowedFallback).ThenBy(i => i.SurfaceId, StringComparer.Ordinal))
                {
                    var layout = item.Layout;
                    var behavior = WidgetCollapseBehaviorNames.Resolve(item.Config, shell.WidgetCollapseBehavior);
                    if (layout.CompactPlacement is not { } compact ||
                        !(behavior == WidgetCollapseBehavior.Smart ||
                          behavior == WidgetCollapseBehavior.Click && (item.Group?.IsCollapsed ?? item.Config.IsCollapsed)))
                    {
                        resting.Add(Physical(layout));
                        restingIds.Add(item.SurfaceId);
                        continue;
                    }
                    var proxy = new WidgetConfig { Id = item.Config.Id, WidgetKind = item.Config.WidgetKind };
                    ApplyToWidget(proxy, layout);
                    var area = new RectInt32(monitor.WorkAreaX, monitor.WorkAreaY, width, height);
                    var panel = Physical(layout);
                    panel.X += area.X;
                    panel.Y += area.Y;
                    var capsule = WidgetCompactBoundsCalculator.Resolve(proxy, panel, scale,
                        WidgetCompactPrivacyPolicy.ResolveContentMode(shell.WidgetCompactContentMode,
                            shell.WidgetCompactHideSensitiveContent, proxy.WidgetKind),
                        alignToExpandedWidth: shell.WidgetCompactWidthMode == SettingsService.WidgetCompactWidthModeAligned,
                        compactHeight: WidgetCompactBoundsCalculator.EffectiveHeight(shell),
                        heightContentMode: shell.WidgetCompactContentMode, resolvedWorkArea: area);
                    capsule.X -= area.X;
                    capsule.Y -= area.Y;
                    free.Add((item.SurfaceId, compact, capsule));
                }
                foreach (var (id, position, bounds) in free)
                {
                    int gap = (int)Math.Round((spacing ?? 0) * scale);
                    bool found = AdaptiveDisplayPlan.TrySlot(bounds, resting, width, height, gap, out var slot);
                    if (!found) HasLimitedSurfaces = true;
                    DisplayLayoutTrace.Write($"stage=capsule unit={DisplayLayoutTrace.Id(id)} preferredLocalPx={DisplayLayoutTrace.Rect(bounds)} chosenLocalPx={DisplayLayoutTrace.Rect(slot)} gapPx={gap} found={found} dx={slot.X-bounds.X} dy={slot.Y-bounds.Y}");
                    if (!slot.Equals(bounds) || !found)
                    {
                        for (int j = 0; j < resting.Count; j++)
                            if (DisplayLayoutTrace.Overlap(bounds, resting[j]) is { } overlap)
                                DisplayLayoutTrace.Write($"stage=blocked unit={DisplayLayoutTrace.Id(id)} other={DisplayLayoutTrace.Id(restingIds[j])} otherLocalPx={DisplayLayoutTrace.Rect(resting[j])} overlapLocalPx={DisplayLayoutTrace.Rect(overlap)}");
                    }
                    if (!slot.Equals(bounds))
                    {
                        position.PositionMarginX = (IsFarAnchorX(position.PositionAnchor) ? width - slot.X - slot.Width : slot.X) / scale;
                        position.PositionMarginY = (IsFarAnchorY(position.PositionAnchor) ? height - slot.Y - slot.Height : slot.Y) / scale;
                        position.X = monitor.WorkAreaX + slot.X;
                        position.Y = monitor.WorkAreaY + slot.Y;
                    }
                    resting.Add(slot);
                    restingIds.Add(id);
                }
            }

            RectInt32 Physical(WidgetSurfaceLayoutProfile layout) => new(
                (int)Math.Round(layout.X) - monitor.WorkAreaX,
                (int)Math.Round(layout.Y) - monitor.WorkAreaY,
                WidgetPositioningService.ToPhysicalPixels(layout.Width, scale),
                WidgetPositioningService.ToPhysicalPixels(layout.Height, scale));

            void Place(WidgetSurfaceLayoutProfile layout, RectInt32 slot, bool preserveLogicalSize = true)
            {
                // Moving an edge must not quantize a locked logical width or height.
                if (!preserveLogicalSize || WidgetPositioningService.ToPhysicalPixels(layout.Width, scale) != slot.Width)
                    layout.Width = slot.Width / scale;
                if (!preserveLogicalSize || WidgetPositioningService.ToPhysicalPixels(layout.Height, scale) != slot.Height)
                    layout.Height = slot.Height / scale;
                layout.PositionMarginX = (IsFarAnchorX(layout.PositionAnchor) ? width - slot.X - slot.Width : slot.X) / scale;
                layout.PositionMarginY = (IsFarAnchorY(layout.PositionAnchor) ? height - slot.Y - slot.Height : slot.Y) / scale;
                layout.X = monitor.WorkAreaX + slot.X;
                layout.Y = monitor.WorkAreaY + slot.Y;
            }
        }
    }
}
