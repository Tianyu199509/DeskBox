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
            existing.CompactWidth == captured.CompactWidth &&
            existing.CompactPlacement?.PositionMarginX == captured.CompactPlacement?.PositionMarginX &&
            existing.CompactPlacement?.PositionMarginY == captured.CompactPlacement?.PositionMarginY &&
            (edges is null || prior.SnappedEdges == edges))
        {
            captured.Reference = original.Clone();
            return;
        }
        if (edges is null && existing.Width == captured.Width && existing.Height == captured.Height &&
            existing.PositionAnchor == captured.PositionAnchor && existing.PositionMarginX == captured.PositionMarginX &&
            existing.PositionMarginY == captured.PositionMarginY && captured.CompactPlacement is { } compact)
        {
            // A capsule-only edit is an overlay on the current physical mode,
            // never an inversion of the expanded panel into the shared reference.
            bool referenceFrame = WidgetFrameReferences.IsSameFrame(original, edited.FrameWidth, edited.FrameHeight) &&
                (original.DisplayMode is null || original.DisplayMode == mode);
            if (referenceFrame || !ReferenceEquals(prior, original) &&
                WidgetFrameReferences.IsSameFrame(prior, edited.FrameWidth, edited.FrameHeight))
            {
                edited = (referenceFrame ? original : prior).Clone();
            }
            else edited.CompactOnly = true;
            edited.CompactPositionAnchor = compact.PositionAnchor;
            edited.CompactPositionMarginX = compact.PositionMarginX;
            edited.CompactPositionMarginY = compact.PositionMarginY;
            edited.CompactWidthDips = captured.CompactWidth ?? 0;
            if (!referenceFrame && original.CompactWidthDips is null)
            {
                original = original.Clone();
                original.CompactWidthDips = existing.CompactWidth ?? 0;
            }
            edited.DisplayMode = mode;
            edited.AuthoredAtUtc = DateTimeOffset.UtcNow;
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

    private static bool IsInCapsuleBar(WidgetShellSettingsSlice shell) =>
        SettingsService.NormalizeWidgetCapsuleArrangementMode(shell.WidgetCapsuleArrangementMode) ==
        SettingsService.WidgetCapsuleArrangementBar;

    private static WidgetSurfaceLayoutReference CompactReference(WidgetShellSettingsSlice shell,
        WidgetConfig config, WidgetSurfaceLayoutProfile layout, WidgetSurfaceLayoutReference source,
        WidgetGroupConfig? group = null)
    {
        var r = source.Clone();
        var mode = WidgetCompactPrivacyPolicy.ResolveContentMode(shell.WidgetCompactContentMode,
            shell.WidgetCompactHideSensitiveContent, config.WidgetKind);
        bool aligned = shell.WidgetCompactWidthMode == SettingsService.WidgetCompactWidthModeAligned;
        r.Width = WidgetCompactBoundsCalculator.ResolveLogicalWidth(mode, config.WidgetKind,
            aligned ? source.Width : source.CompactWidthDips == 0 ? null : source.CompactWidthDips ?? layout.CompactWidth,
            clampCustomWidth: !aligned);
        r.Height = WidgetCompactBoundsCalculator.ResolveLogicalHeight(shell.WidgetCompactContentMode,
            config.WidgetKind, WidgetCompactBoundsCalculator.EffectiveHeight(shell));
        if (IsCornerAnchor(source.CompactPositionAnchor))
        {
            r.PositionAnchor = source.CompactPositionAnchor;
            r.PositionMarginX = source.CompactPositionMarginX ?? source.PositionMarginX;
            r.PositionMarginY = source.CompactPositionMarginY ?? source.PositionMarginY;
        }
        else
        {
            // Preserve the reference's coordinate system. With a forced
            // reverse direction the bar is on the opposite vertical edge.
            var anchor = WidgetCompactExpansionDirectionPolicy.ResolveDerivedPositionAnchor(
                source.PositionAnchor, ExpansionDirection(shell, config, group));
            if (IsFarAnchorY(anchor) != IsFarAnchorY(source.PositionAnchor))
                r.PositionMarginY += source.Height - r.Height;
        }
        return r;
    }

    // A tuned neighbour can have a different source frame. Reconstruct
    // adjacency in the shared authored frame, then transfer it to the live
    // frame. Otherwise a lone capsule follows a separate elastic plan.
    private static void AlignAdjacentCapsules(AdaptiveItem[] items,
        List<WidgetSurfaceLayoutProfile> layouts, double scale, double? spacing)
    {
        for (int i = 0; i < items.Length; ++i)
        {
            var item = items[i];
            if (!item.Capsule || item.Tuned || item.Pinned) continue;
            var source = item.Source;
            double nearest = WidgetElasticLayout.SpacingThresholdDips;
            var preferred = item.Preferred;
            for (int j = 0; j < items.Length; ++j)
            {
                if (!items[j].Tuned || items[j].Capsule ||
                    layouts[j].Reference is not { } other ||
                    !WidgetFrameReferences.IsSameFrame(other, item.FrameWidth, item.FrameHeight)) continue;
                var panel = PlaceRect(other, item.FrameWidth, item.FrameHeight);
                double gap = panel.Top - source.Bottom;
                bool top = gap >= -1;
                if (!top) gap = source.Top - panel.Bottom;
                if (gap < -1 || gap > nearest ||
                    (Math.Abs(panel.Left - source.Left) > 1 && Math.Abs(panel.Right - source.Right) > 1)) continue;
                var peer = items[j].Preferred;
                int pixels = (int)Math.Round(Math.Max(0, spacing.HasValue && item.InitialSpacing is { } initial &&
                    Math.Abs(gap - initial) <= 1 ? spacing.Value : gap) * scale);
                preferred.X = Math.Abs(panel.Left - source.Left) <= 1 ? peer.X : peer.X + peer.Width - preferred.Width;
                preferred.Y = top ? peer.Y - preferred.Height - pixels : peer.Y + peer.Height + pixels;
                nearest = gap;
            }
            items[i] = item with { Preferred = preferred };
        }
    }

    internal HashSet<string> CrowdedVisitors { get; } = new(StringComparer.Ordinal);
    internal bool HasLimitedSurfaces => LayoutNoticeKey is not null;
    internal string? LayoutNoticeKey { get; private set; }

    private void CoordinateDisplayLayouts(AppSettings settings,
        List<(string SurfaceId, WidgetConfig Config, WidgetGroupConfig? Group,
            WidgetSurfaceLayoutProfile Layout, bool IsBorrowedFallback)> surfaces,
        WidgetTopologyLayoutProfile profile)
    {
        var monitors = profile.Monitors;
        bool grow = settings.WidgetLayout.WidgetDisplayScalingMode == SettingsService.WidgetDisplayScalingElasticScale;
        double? spacing = settings.WidgetShell.ResizeSnapEnabled
            ? SettingsService.NormalizeWidgetSnapSpacing(settings.WidgetShell.WidgetSnapSpacing) : null;

        foreach (var cohort in surfaces.Where(i => LayoutParticipation.Occupies(settings, i.Config))
                     .GroupBy(i => ResolveRealizationMonitor(i.Layout, monitors)))
        {
            if (cohort.Key is not { } monitor || monitor.WorkAreaWidth <= 0 || monitor.WorkAreaHeight <= 0) continue;
            double scale = NormalizeScale(monitor.DpiScale);
            int width = monitor.WorkAreaWidth, height = monitor.WorkAreaHeight;
            var local = new List<AdaptiveItem>();
            var layouts = new List<WidgetSurfaceLayoutProfile>();
            var occupied = new List<RectInt32>();
            var shell = settings.WidgetShell;
            var capsules = new Dictionary<string, RestingPlacement>(StringComparer.Ordinal);
            int gap = (int)Math.Round((spacing ?? 0) * scale);
            var visitors = new List<(string Id, WidgetSurfaceLayoutProfile Layout, RectInt32 Preferred, bool Locked)>();
            bool needsPlan = false;
            foreach (var item in cohort.OrderBy(i => i.SurfaceId, StringComparer.Ordinal))
            {
                var layout = item.Layout;
                var rect = Physical(layout);
                var tuned = FrameTuningFor(layout, monitor);
                bool isCompact = LayoutParticipation.CompactAfterActivation(settings, item.Config, item.Group, monitors);
                if (isCompact && IsInCapsuleBar(shell)) continue;
                if (isCompact)
                {
                    var capsule = RestingPlacement.Resolve(shell, item.Config, item.Group, layout, monitor, true);
                    capsules.Add(item.SurfaceId, capsule);
                    rect = capsule.Bounds;
                }
                if (!WidgetFrameReferences.IsUsable(layout.Reference) || !IsCornerAnchor(layout.Reference!.PositionAnchor))
                {
                    occupied.Add(rect);
                    continue;
                }

                var reference = layout.Reference!;
                bool usesTuning = tuned is not null && (isCompact || !tuned.CompactOnly) &&
                    WidgetFrameReferences.IsSameFrame(tuned, width / scale, height / scale);
                if (usesTuning) reference = tuned!;
                bool locked = IsSizeLockedSurface(item.Config, item.Group);
                if (isCompact)
                {
                    reference = CompactReference(shell, item.Config, layout, reference, item.Group);
                    locked = true;
                }
                else if (locked)
                {
                    rect.Width = WidgetPositioningService.ToPhysicalPixels(reference.Width, scale);
                    rect.Height = WidgetPositioningService.ToPhysicalPixels(reference.Height, scale);
                }

                if (item.IsBorrowedFallback)
                {
                    visitors.Add((item.SurfaceId, layout, rect, locked));
                    continue;
                }
                var source = PlaceRect(reference, reference.FrameWidth, reference.FrameHeight);
                var (minW, minH) = item.Config.WidgetKind switch
                {
                    WidgetKind.Weather or WidgetKind.Glance => (176, 116),
                    WidgetKind.Music or WidgetKind.SystemMonitor => (160, 84),
                    WidgetKind.Todo or WidgetKind.QuickCapture => (180, 116),
                    _ => (140, 96)
                };
                int mask = reference.SnappedEdges is >= 0 and <= 15 ? reference.SnappedEdges.Value : 0;
                int contact = WorkAreaEdges(layout, shell, item.Config, isCompact, spacing);
                needsPlan |= contact != 0 || !WidgetFrameReferences.IsSameFrame(reference, width / scale, height / scale)
                    || mask != 0 && spacing.HasValue && reference.InitialSnapSpacing != spacing
                    || rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > width || rect.Y + rect.Height > height;
                local.Add(new(item.SurfaceId, source, reference.FrameWidth, reference.FrameHeight,
                    rect, locked, item.Group?.IsPositionLocked ?? item.Config.IsPositionLocked,
                    usesTuning, IsFixedContentSurface(settings, item.Config, item.Group), reference.InitialSnapSpacing, mask,
                    (int)Math.Round(minW * scale), (int)Math.Round(minH * scale), isCompact, contact));
                layouts.Add(layout);
            }

            var frame = SelectArrangement(profile, monitor, local);
            var columns = ColumnReferences(profile, monitor.StableId);
            needsPlan |= columns.Count != 0;
            var inputs = local.ToArray();
            needsPlan |= frame is not null || RestoreLegacyColumns(inputs, layouts, width, height, scale);
            needsPlan |= !WorkspaceLayout.Valid(local.Select(i => i.Preferred).ToArray(), width, height);
            DisplayLayoutTrace.Write($"stage=plan screen={DisplayLayoutTrace.Id(monitor.StableId)} required={needsPlan} count={local.Count} visitors={visitors.Count} capsules={capsules.Count} workPx={width},{height} scale={scale:0.####} gapDip={spacing}");
            if (needsPlan && local.Count > 0)
            {
                AdaptiveFit fit;
                RectInt32[] result;
                if (frame is not null)
                    fit = ArrangementPlanner.Project(frame, inputs, width, height, scale, spacing, grow, out result);
                else
                {
                    AlignAdjacentCapsules(inputs, layouts, scale, spacing);
                    fit = AdaptiveDisplayPlan.Compute(inputs, width, height, scale, spacing, grow, out result);
                }
                if (columns.Count > 0 && fit != AdaptiveFit.Conflict &&
                    WorkspaceLayout.Valid(result, width, height))
                    ColumnHeightPlanner.Apply(columns, inputs, result, width, height, scale);
                DisplayLayoutTrace.Write($"stage=arrangement source={frame?.Mode ?? "legacy"} fit={fit} matched={frame?.Members.Count ?? 0} target={AdaptiveMode(monitor)}");
                if (!WorkspaceLayout.InBounds(result, width, height) || fit == AdaptiveFit.Conflict)
                    LayoutNoticeKey = "DisplayLayout.NoRoom";
                else if (local.Where((item, i) => item.Locked && !item.Capsule &&
                         (result[i].Width < item.Preferred.Width || result[i].Height < item.Preferred.Height)).Any())
                    LayoutNoticeKey ??= "DisplayLayout.LockReduced";
                if (fit is AdaptiveFit.Conflict or AdaptiveFit.Limited or AdaptiveFit.Reordered)
                    App.Log($"[DisplayTopology] Adaptive fit={fit} surfaces={result.Length} area={width}x{height}");
                for (int i = 0; i < result.Length; i++)
                {
                    var item = local[i];
                    if (item.Capsule)
                    {
                        var capsule = capsules[item.Id];
                        var slot = result[i];
                        ResizeCapsule(capsule, slot);
                        var area = capsule.AvailableArea(monitor, slot);
                        if (slot.X < area.X || slot.Y < area.Y || slot.X + slot.Width > area.X + area.Width ||
                            slot.Y + slot.Height > area.Y + area.Height)
                        {
                            // Reserve all other planned slots, including peers
                            // that have not been written back yet.
                            var peers = result.Where((_, j) => j != i).ToList();
                            if (!AdaptiveDisplayPlan.TrySlot(slot, peers, area, gap, out result[i]))
                                LayoutNoticeKey = "DisplayLayout.NoRoom";
                        }
                        capsule.Position(monitor, result[i]);
                    }
                    else if (!result[i].Equals(Physical(layouts[i])) ||
                        (!item.Locked && !item.Tuned && (item.FrameWidth * scale > width || item.FrameHeight * scale > height)))
                        Place(layouts[i], result[i], item.Locked || item.Tuned);
                    DisplayLayoutTrace.Write($"stage=solve unit={DisplayLayoutTrace.Id(item.Id)} fit={fit} inputLocalPx={DisplayLayoutTrace.Rect(item.Preferred)} resultLocalPx={DisplayLayoutTrace.Rect(result[i])} minimumPx={item.MinimumWidth},{item.MinimumHeight} pinned={item.Pinned} tuned={item.Tuned} fixedContent={item.FixedContent} snapEdges={item.SnapEdges} workEdges={item.WorkAreaEdges} capsule={item.Capsule}");
                    occupied.Add(result[i]);
                }
            }
            else occupied.AddRange(local.Select(i => i.Preferred));

            foreach (var (id, layout, preferred, locked) in visitors)
            {
                bool isCompact = capsules.TryGetValue(id, out var capsule);
                var area = isCompact ? capsule.AvailableArea(monitor, preferred) : new RectInt32(0, 0, width, height);
                if (!AdaptiveDisplayPlan.TrySlot(preferred, occupied, area, gap, out var slot))
                {
                    if (!isCompact)
                    {
                        // Keep the original expanded size for reconnection. Only
                        // the temporary visitor can yield its space, not local panels.
                        var visitor = cohort.First(s => s.SurfaceId == id);
                        if (ScreenPresence.RestrictedHome(settings,visitor.Config) is null)
                        {
                            CrowdedVisitors.Add(id);
                            var bar = RestingPlacement.Resolve(shell, visitor.Config, visitor.Group, layout, monitor, true);
                            if (AdaptiveDisplayPlan.TrySlot(bar.Bounds, occupied,
                                bar.AvailableArea(monitor, bar.Bounds), gap, out var free))
                            {
                                bar.Position(monitor, free);
                                occupied.Add(free);
                                continue;
                            }
                        }
                    }
                    var smaller = new RectInt32(preferred.X, preferred.Y,
                        Math.Min(preferred.Width, (int)Math.Round(140 * scale)),
                        Math.Min(preferred.Height, (int)Math.Round(96 * scale)));
                    if (locked || !AdaptiveDisplayPlan.TrySlot(smaller, occupied, width, height, 0, out var compact))
                    {
                        LayoutNoticeKey = "DisplayLayout.NoRoom";
                        App.Log("[DisplayTopology] Borrowed surface does not fit available space");
                    }
                    else slot = compact;
                }
                if (isCompact) capsule.Position(monitor, slot);
                else if (!slot.Equals(preferred)) Place(layout, slot);
                occupied.Add(slot);
            }

            void ResizeCapsule(RestingPlacement capsule, RectInt32 slot)
            {
                var layout = capsule.Layout;
                // The window and the settings preview both derive the resting
                // width from the expanded width in aligned mode. Apply the plan
                // to that runtime value too, without changing the authored frame.
                if (shell.WidgetCompactWidthMode == SettingsService.WidgetCompactWidthModeAligned)
                {
                    if (WidgetPositioningService.ToPhysicalPixels(layout.Width, scale) != slot.Width)
                        layout.Width = slot.Width / scale;
                }
                else if (slot.Width != capsule.Bounds.Width)
                    layout.CompactWidth = slot.Width / scale;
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
