using DeskBox.Models;
using DeskBox.Platform;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// Context for placing a brand-new widget through the unified funnel
/// (spec 5.8). Explicit bounds (organizer-planned rects) win; otherwise the
/// source surface's display (created from inside another widget); otherwise
/// the "新格子出现在" setting.
/// </summary>
public sealed record NewWidgetPlacementContext(
    RectInt32? ExplicitBounds = null,
    string? SourceSurfaceId = null);

public sealed partial class WidgetManager
{
    /// <summary>
    /// Applies the new-widget placement funnel (spec 5.8) BEFORE the config
    /// joins <c>Settings.Widgets</c>: resolves the target display, places the
    /// widget in available space, and sets its home to the
    /// creation display ("放哪属于哪"). Only for brand-new configs —
    /// re-enabling an existing feature widget keeps its stored position.
    /// </summary>
    public void ApplyNewWidgetPlacement(WidgetConfig config, NewWidgetPlacementContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ApplyNewWidgetPlacementCore(
            config,
            WidgetScreenCatalog.Capture(),
            context,
            isRemoteSession: Win32Helper.GetSystemMetrics(Win32Helper.SM_REMOTESESSION) != 0);
    }

    internal void ApplyNewWidgetPlacementCore(
        WidgetConfig config,
        IReadOnlyList<WidgetScreenInfo> screens,
        NewWidgetPlacementContext? context = null,
        bool isRemoteSession = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(screens);

        context ??= new NewWidgetPlacementContext();

        // 1. Organizer-planned rect.
        if (context.ExplicitBounds is { } planned && screens.Count > 0)
        {
            WidgetScreenInfo display = FindDisplayByMaxIntersection(screens, planned);
            WidgetPositioningService.CaptureOnDisplay(config, planned, display);
            ApplyNewWidgetHome(config, display, isRemoteSession);
            WatchNewPlacement(config, display, isRemoteSession);
            CommitInitialNewWidgetAuthority(config);
            return;
        }

        WidgetScreenInfo? target = null;

        // 2. Created from inside another widget surface.
        if (!string.IsNullOrWhiteSpace(context.SourceSurfaceId) &&
            FindConfig(context.SourceSurfaceId) is { } source &&
            screens.Count > 0)
        {
            target = FindDisplayByMaxIntersection(screens, GetPlacementSurface(source, screens).Bounds);
        }

        // 3. The "新格子出现在" setting.
        string setting = SettingsService.NormalizeWidgetNewPlacementTarget(
            _settingsService.Settings.WidgetNewPlacementTarget);
        if (target is null)
        {
            target = setting switch
            {
                SettingsService.WidgetNewPlacementMainDisplay =>
                    screens.FirstOrDefault(screen => screen.IsPrimary) ?? screens.FirstOrDefault(),
                SettingsService.WidgetNewPlacementSpecificDisplay =>
                    WidgetScreenCatalog.TryFindScreen(
                        screens,
                        _settingsService.Settings.WidgetDefaultBoundScreenId) ??
                    screens.FirstOrDefault(screen => screen.IsPrimary) ??
                    screens.FirstOrDefault(),
                _ => CursorScreen(screens)
            };
        }

        // 4. Nothing usable — keep the deferred initial-placement path.
        if (target is null || target.WorkArea.Width <= 0 || target.WorkArea.Height <= 0)
        {
            config.NeedsInitialPlacement = true;
            return;
        }

        PlaceOnDisplay(config, target, screens);
        ApplyNewWidgetHome(config, target, isRemoteSession);
        WatchNewPlacement(config, target, isRemoteSession);
        CommitInitialNewWidgetAuthority(config);
    }

    /// <summary>
    /// Spec 5.8: brand-new widget placements stamp placement lineage on the
    /// config without mutating <c>WidgetTopologyLayouts</c> before the config
    /// joins <c>Widgets</c> (so rolled-back organizer candidates leave no
    /// orphan topology entries). Topology capture/seeding promotes this stamp
    /// onto the matching topology profile automatically.
    /// </summary>
    private void CommitInitialNewWidgetAuthority(WidgetConfig config)
    {
        config.LastUserPlacementUtc = DateTimeOffset.UtcNow;
        config.LastUserPlacementTopologyKey = _settingsService.Settings.WidgetLayout.ActiveWidgetTopologyKey;
    }

    private static void ApplyNewWidgetHome(
        WidgetConfig config,
        WidgetScreenInfo display,
        bool isRemoteSession)
    {
        if (isRemoteSession ||
            DisplayPlacementResolver.IsDegenerateIdentity(display.StableId))
        {
            config.ScreenBindingMode = WidgetScreenBindingMode.Unbound;
            config.BoundScreenId = null;
            config.BoundScreenLabel = null;
            return;
        }

        config.ScreenBindingMode = WidgetScreenBindingMode.Pinned;
        config.BoundScreenId = display.StableId;
        config.BoundScreenLabel = LabelFromDisplay(display);
    }

    internal List<WidgetPlacementPlanner.Obstacle> CollectPlacementObstacles(
        IReadOnlyList<WidgetScreenInfo> screens, string? skip = null,
        IReadOnlySet<string>? exclude = null, bool useSavedPositions = false)
    {
        var settings = _settingsService.Settings;
        var obstacles = new List<WidgetPlacementPlanner.Obstacle>();
        // IsVisible is false after a tray hide. Reserve every surface that
        // would return with the batch, including configs awaiting a host.
        foreach (var peer in settings.WidgetLayout.Widgets)
        {
            if (peer.Id == skip || peer.NeedsInitialPlacement || exclude?.Contains(peer.Id) == true ||
                !IsSessionCandidate(peer)) continue;
            var surface = GetPlacementSurface(peer, screens, useSavedPositions || !HasUiThreadAccess());
            obstacles.Add(new(surface.Bounds));
            if (surface.Expanded is { } expanded) obstacles.Add(new(expanded, ExpandedPreview: true));
        }
        return obstacles;
    }

    private void PlaceOnDisplay(WidgetConfig config, WidgetScreenInfo target,
        IReadOnlyList<WidgetScreenInfo> screens, RectInt32? saved = null,
        IReadOnlySet<string>? exclude = null, bool useSavedPositions = false)
    {
        var settings = _settingsService.Settings;
        double scale = target.EffectiveDpiScale;
        var obstacles = CollectPlacementObstacles(screens, config.Id, exclude, useSavedPositions);
        var preferred = saved ?? InitialFileWidgetPlacementPolicy.CalculateRightAlignedBounds(
            target.WorkArea, config.Width, config.Height, scale);
        int gap = (int)Math.Round(SettingsService.NormalizeWidgetSnapSpacing(settings.WidgetShell.WidgetSnapSpacing) * scale);
        int title = WidgetPositioningService.ToPhysicalPixels(32, scale);
        var workspace = new Display.WorkspaceLayout(target.WorkArea, obstacles, gap, title);
        RectInt32 bounds;
        if (saved.HasValue)
        {
            if (!workspace.TryCommit(preferred, config.IsSizeLocked, (int)Math.Round(140 * scale),
                (int)Math.Round(96 * scale), out bounds))
                bounds = WidgetPlacementPlanner.Place(target.WorkArea, preferred, obstacles, gap, title, restore: true);
        }
        else if (workspace.TryCreate(1, preferred, out var batch,
            LearnedCreationTarget(target, config.WidgetKind, preferred.Width, preferred.Height)))
            bounds = batch[0];
        else
        {
            // A singleton must remain accessible even on a totally full screen.
            // This is a temporary landing, not a successful organization plan.
            DisplayLayoutTrace.Write($"stage=noFreeSlot kind={config.WidgetKind}");
            bounds = WidgetPlacementPlanner.Place(target.WorkArea, preferred, obstacles, gap, title);
        }
        bool moved = !saved.HasValue || !bounds.Equals(saved.Value);
        if (moved)
        {
            WidgetPositioningService.CaptureOnDisplay(config, bounds, target);
            config.NeedsInitialPlacement = false;
        }
        // Independent compact positions survive mode changes. Only replace
        // one if the capsule itself would overlap a returning surface.
        if (InitialCompactBounds(config, bounds, target) is { } compact)
        {
            var available = WidgetPlacementPlanner.Place(target.WorkArea, compact, obstacles,
                gap, compact.Height, restore: true);
            if (!available.Equals(compact))
            {
                WidgetCompactBoundsCalculator.CapturePlacementCore(config, available, target.WorkArea, target);
                moved = true;
            }
        }
        if (saved.HasValue && moved)
        {
            // Temporary displacement on re-enable must not replace an earlier
            // hand-authored home. A subsequent user drag goes through normal commit.
            var layout = settings.WidgetLayout;
            if (layout.AdaptiveDisplayLayout && layout.ActiveWidgetTopologyKey is { } key &&
                layout.WidgetTopologyLayouts.TryGetValue(key, out var profile) &&
                profile.Surfaces.GetValueOrDefault(config.Id)?.Reference is not null) return;
            CommitInitialNewWidgetAuthority(config);
            MarkSurfaceEntryAuthoritative(config, authoredAtUtc: config.LastUserPlacementUtc);
        }
    }

    private (RectInt32 Bounds, RectInt32? Expanded) GetPlacementSurface(
        WidgetConfig config, IReadOnlyList<WidgetScreenInfo> screens, bool useSavedPositions = false)
    {
        var settings = _settingsService.Settings;
        var host = useSavedPositions ? null : GetLoadedWindow(config.Id);
        RectInt32? resting = null;
        if (host is not null)
        {
            var rect = host.RestingAnimationBounds;
            if (rect.Width > 0 && rect.Height > 0)
                resting = new RectInt32((int)Math.Round(rect.X), (int)Math.Round(rect.Y),
                    (int)Math.Round(rect.Width), (int)Math.Round(rect.Height));
            if (resting is { } live && !host.IsCompactArrangementActive) return (live, null);
        }

        if (WidgetGroupSettings.FindByMember(settings, config.Id) is { } group)
        {
            config = new WidgetConfig { Id = config.Id, WidgetKind = config.WidgetKind };
            ApplyGroupLayoutToMember(group, config);
        }
        var display = ResolvePlacementDisplay(config, screens);
        var expanded = WidgetPositioningService.ResolveOnWorkArea(
            config, display.WorkArea, display.EffectiveDpiScale, out _);
        if (resting is { } capsule) return (capsule, expanded);
        return InitialCompactBounds(config, expanded, display) is { } compact
            ? (compact, expanded) : (expanded, null);
    }

    private RectInt32? InitialCompactBounds(WidgetConfig config, RectInt32 expanded, WidgetScreenInfo display)
    {
        var shell = _settingsService.Settings.WidgetShell;
        var behavior = WidgetCollapseBehaviorNames.Resolve(config, shell.WidgetCollapseBehavior);
        if (behavior != WidgetCollapseBehavior.Smart &&
            !(behavior == WidgetCollapseBehavior.Click && config.IsCollapsed))
            return null;
        return WidgetCompactBoundsCalculator.Resolve(config, expanded, display.EffectiveDpiScale,
            WidgetCompactPrivacyPolicy.ResolveContentMode(shell.WidgetCompactContentMode,
                shell.WidgetCompactHideSensitiveContent, config.WidgetKind),
            alignToExpandedWidth: SettingsService.NormalizeWidgetCompactWidthMode(shell.WidgetCompactWidthMode)
                == SettingsService.WidgetCompactWidthModeAligned,
            compactHeight: WidgetCompactBoundsCalculator.EffectiveHeight(shell),
            heightContentMode: shell.WidgetCompactContentMode, resolvedWorkArea: display.WorkArea);
    }

    private static WidgetScreenInfo ResolvePlacementDisplay(WidgetConfig config, IReadOnlyList<WidgetScreenInfo> screens)
    {
        // Legacy unbound layouts can have just desktop coordinates. With
        // no monitor hints the offline-monitor heuristic would otherwise
        // choose the first secondary display regardless of those coordinates.
        if (config.ScreenBindingMode == WidgetScreenBindingMode.Unbound &&
            string.IsNullOrWhiteSpace(config.BoundScreenId) &&
            string.IsNullOrWhiteSpace(config.PositionMonitorKey) &&
            string.IsNullOrWhiteSpace(config.PositionMonitorStableId) &&
            string.IsNullOrWhiteSpace(config.PositionMonitorDeviceName) &&
            config.PositionMonitorWasPrimary is null)
        {
            return FindDisplayByMaxIntersection(screens, new RectInt32(
                (int)Math.Round(config.X), (int)Math.Round(config.Y),
                Math.Max(1, (int)Math.Round(config.Width)), Math.Max(1, (int)Math.Round(config.Height))));
        }
        return DisplayPlacementResolver.Resolve(new(config.ScreenBindingMode, config.BoundScreenId),
            new(config.PositionMonitorStableId, config.PositionMonitorDeviceName, config.PositionMonitorKey,
                config.PositionMonitorWasPrimary), screens).Display;
    }

    private static WidgetScreenInfo? CursorScreen(IReadOnlyList<WidgetScreenInfo> screens)
    {
        if (screens.Count == 0)
        {
            return null;
        }

        PointInt32 cursor = new(0, 0);
        if (Win32Helper.GetCursorPos(out Win32Helper.POINT point))
        {
            cursor = new PointInt32(point.X, point.Y);
        }

        return WidgetScreenCatalog.FindScreenForPoint(screens, cursor) ?? screens.FirstOrDefault();
    }

}
