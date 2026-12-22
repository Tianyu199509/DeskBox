using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private long _lastWorkspaceRepair = -1;

    internal RectInt32? LearnedCreationTarget(WidgetScreenInfo display, WidgetKind kind, int width, int height)
    {
        var layout = _settingsService.Settings.WidgetLayout;
        if (!layout.AdaptiveDisplayLayout || !layout.LayoutLearningEnabled ||
            DisplayPlacementResolver.IsDegenerateIdentity(display.StableId) ||
            Win32Helper.GetSystemMetrics(Win32Helper.SM_REMOTESESSION) != 0) return null;
        var hint = _topologyLayoutService.Learning.CreationTarget(display.StableId,
            WidgetTopologyLayoutService.AdaptiveMode(display), (int)kind, display.WorkArea, width, height);
        if (hint is { } preferred)
            DisplayLayoutTrace.Write($"stage=creationPreference kind={kind} requestPx={DisplayLayoutTrace.Rect(preferred)}");
        return hint;
    }

    private void WatchNewPlacement(WidgetConfig config, WidgetScreenInfo display, bool remote)
    {
        var layout = _settingsService.Settings.WidgetLayout;
        if (!remote && layout.AdaptiveDisplayLayout && layout.LayoutLearningEnabled)
            _topologyLayoutService.WatchNew(config, display, Environment.TickCount64);
    }

    private void LearnCoordinatedMove(CoordinatedMoveSession session)
    {
        var settings = _settingsService.Settings;
        if (!settings.WidgetLayout.AdaptiveDisplayLayout || !settings.WidgetLayout.LayoutLearningEnabled ||
            Win32Helper.GetSystemMetrics(Win32Helper.SM_REMOTESESSION) != 0) return;
        var display = WidgetScreenCatalog.Capture().FirstOrDefault(s => s.WorkArea.Equals(session.WorkArea));
        if (display is null || DisplayPlacementResolver.IsDegenerateIdentity(display.StableId)) return;
        var units = new List<string>();
        var bounds = new List<RectInt32>();
        foreach (var entry in session.Entries)
        {
            var config = entry.Window.Config;
            if (!IsSessionCandidate(config) || (config.ScreenBindingMode == WidgetScreenBindingMode.Pinned &&
                !string.Equals(config.BoundScreenId, display.StableId, StringComparison.OrdinalIgnoreCase))) return;
            var r = entry.Window.CoordinatedMoveBounds;
            r.X -= display.WorkArea.X;
            r.Y -= display.WorkArea.Y;
            units.Add(entry.Window.Identity.SurfaceId);
            bounds.Add(r);
        }
        _topologyLayoutService.Learning.ObserveFormation(display.StableId,
            WidgetTopologyLayoutService.AdaptiveMode(display), units.ToArray(), bounds.ToArray(),
            display.WorkArea.Width, display.WorkArea.Height);
        DisplayLayoutTrace.Write($"stage=formation units={units.Count} dx={session.LastAppliedDelta.X} dy={session.LastAppliedDelta.Y}");
    }

    internal bool ResolveGesture(WidgetConfig config, RectInt32 requested, bool compact,
        bool locked, SizeInt32 minimum, out RectInt32 accepted)
    {
        var settings = _settingsService.Settings;
        var shell = settings.WidgetShell;
        accepted = requested;
        if (!settings.WidgetLayout.AdaptiveDisplayLayout ||
            compact && shell.WidgetCapsuleArrangementMode == SettingsService.WidgetCapsuleArrangementBar)
            return true;
        var screens = WidgetScreenCatalog.Capture();
        if (screens.Count == 0) return false;
        var display = FindDisplayByMaxIntersection(screens, requested);
        double scale = display.EffectiveDpiScale;
        var scene = new WorkspaceLayout(display.WorkArea, CollectPlacementObstacles(screens, config.Id),
            (int)Math.Round(SettingsService.NormalizeWidgetSnapSpacing(shell.WidgetSnapSpacing) * scale),
            WidgetPositioningService.ToPhysicalPixels(32, scale));
        bool found = scene.TryCommit(requested, compact || locked,
            Math.Max(minimum.Width, WidgetPositioningService.ToPhysicalPixels(140, scale)),
            Math.Max(minimum.Height, WidgetPositioningService.ToPhysicalPixels(96, scale)), out accepted);
        DisplayLayoutTrace.Write($"stage=gesture widget={DisplayLayoutTrace.Id(config.Id)} requestedPx={DisplayLayoutTrace.Rect(requested)} acceptedPx={DisplayLayoutTrace.Rect(accepted)} valid={found}");
        return found;
    }

    // A generation can be physically wrong even if every HWND followed its own
    // request. Validate the complete resting set after all windows have settled.
    private static bool VerifyRestingWindows(IReadOnlyList<IDesktopWidgetWindow> windows,
        AppSettings settings, long generation)
    {
        if (!settings.WidgetLayout.AdaptiveDisplayLayout) return true;
        var occupied = new List<RectInt32>();
        var screens = WidgetScreenCatalog.Capture();
        if (screens.Count == 0) return false;
        foreach (var window in windows)
        {
            if (!window.Visible || !LayoutParticipation.Occupies(settings, window.Config) ||
                window.IsHideAnimationRunning || window.IsBoundsTransitionActive) continue;
            var group = WidgetGroupSettings.FindByMember(settings, window.Config.Id);
            bool compact = LayoutParticipation.Compact(settings.WidgetShell, window.Config, group);
            // Hover panels and the separately arranged bar are transient.
            if (compact && (!window.IsCompactArrangementActive ||
                settings.WidgetShell.WidgetCapsuleArrangementMode == SettingsService.WidgetCapsuleArrangementBar)) continue;
            var resting = window.RestingAnimationBounds;
            if (resting.Width <= 0 || resting.Height <= 0) continue;
            var r = new RectInt32((int)Math.Round(resting.X), (int)Math.Round(resting.Y),
                (int)Math.Round(resting.Width), (int)Math.Round(resting.Height));
            var area = FindDisplayByMaxIntersection(screens, r).WorkArea;
            if (!WorkspaceLayout.Inside(new(r.X - area.X, r.Y - area.Y, r.Width, r.Height), area.Width, area.Height) ||
                occupied.Any(b => WorkspaceLayout.Intersects(r, b)))
            {
                DisplayLayoutTrace.Write($"stage=invalidReadback gen={generation} unit={DisplayLayoutTrace.Id(window.Identity.SurfaceId)} actualPx={DisplayLayoutTrace.Rect(r)}");
                return false;
            }
            occupied.Add(r);
        }
        return true;
    }
}
