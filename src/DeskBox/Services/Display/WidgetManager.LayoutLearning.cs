using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

internal enum LayoutEditIntent { Ignore, Correction, Local, SuggestReference }

internal sealed partial class WidgetTopologyLayoutService
{
    internal LayoutLearning Learning { get; set; } = new();
    private readonly Dictionary<string, (string Screen, long At)> _newWidgets = new(StringComparer.Ordinal);

    internal void WatchNew(WidgetConfig widget, WidgetScreenInfo display, long now)
    {
        if (_newWidgets.Count >= 128) _newWidgets.Remove(_newWidgets.MinBy(p => p.Value.At).Key);
        _newWidgets[widget.Id] = (display.StableId, now);
    }
    private readonly Dictionary<string, (string Mode, RectInt32 Preferred, RectInt32 Actual)> _automatic = [];
    private readonly HashSet<string> _edited = new(StringComparer.Ordinal);
    private readonly HashSet<string> _offered = new(StringComparer.Ordinal);
    private string? _editMode;
    private long _lastEdit;

    internal void ClearLearning()
    {
        Learning.Clear();
        _automatic.Clear();
        _newWidgets.Clear();
        _edited.Clear();
        _offered.Clear();
        _adaptiveUndo = null;
    }

    private void TrackAutomaticPositions(WidgetTopologyMonitorProfile monitor, AdaptiveItem[] items, RectInt32[] result)
    {
        string mode = AdaptiveMode(monitor);
        for (int i = 0; i < items.Length; ++i)
        {
            if (_automatic.Count >= 512) _automatic.Clear();
            _automatic[items[i].Id] = (mode, items[i].Preferred, result[i]);
        }
    }

    private static IEnumerable<LayoutExample> Examples(AppSettings settings,
        Dictionary<string, WidgetSurfaceLayoutProfile> entries, WidgetTopologyMonitorProfile monitor)
    {
        double scale = NormalizeScale(monitor.DpiScale);
        var shell = settings.WidgetShell;
        foreach (var (id, config, group) in EnumerateSurfaces(settings))
        {
            if (!entries.TryGetValue(id, out var layout)) continue;
            var reference = DeriveReference(layout, monitor);
            if (reference is null) continue;
            bool compact = LayoutParticipation.Compact(shell, config, group);
            if (compact && IsInCapsuleBar(shell)) continue;
            if (compact) reference = CompactReference(shell, config, layout, reference);
            var r = PlaceRect(reference, reference.FrameWidth, reference.FrameHeight);
            var bounds = new RectInt32((int)Math.Round(r.Left * scale), (int)Math.Round(r.Top * scale),
                WidgetPositioningService.ToPhysicalPixels(reference.Width, scale),
                WidgetPositioningService.ToPhysicalPixels(reference.Height, scale));
            yield return LayoutLearning.Sample(monitor.StableId, id, compact, bounds, monitor.WorkAreaWidth,
                monitor.WorkAreaHeight, true);
        }
    }

    internal LayoutEditIntent RecordEdit(AppSettings settings, WidgetConfig config, WidgetGroupConfig? group,
        WidgetScreenInfo screen, RectInt32 bounds, bool compact, long now)
    {
        var options = settings.WidgetLayout;
        string id = group is null ? config.Id : ResolveGroupSurfaceId(group);
        if (!options.AdaptiveDisplayLayout || !(options.LayoutLearningEnabled || options.LayoutReferenceSuggestions) ||
            !LayoutParticipation.Occupies(settings, config) || (compact && IsInCapsuleBar(settings.WidgetShell)) ||
            DisplayPlacementResolver.IsDegenerateIdentity(screen.StableId) ||
            options.ActiveWidgetTopologyKey is not { } key ||
            !options.WidgetTopologyLayouts.TryGetValue(key, out var profile) ||
            !profile.Surfaces.TryGetValue(id, out var entry) || IsBorrowedFallbackSurface(config, group, profile) ||
            ResolveRealizationMonitor(entry, profile.Monitors) is not { } monitor ||
            !string.Equals(monitor.StableId, screen.StableId, StringComparison.OrdinalIgnoreCase) ||
            AdaptiveMode(screen) != AdaptiveMode(monitor))
            return LayoutEditIntent.Ignore;

        bounds.X -= screen.WorkArea.X;
        bounds.Y -= screen.WorkArea.Y;
        var mode = AdaptiveMode(monitor);
        string context = key + "|" + monitor.StableId + "|" + mode;
        if (_editMode != context || now - _lastEdit > 90000) _edited.Clear();
        _editMode = context;
        _lastEdit = now;
        var example = LayoutLearning.Sample(monitor.StableId, id, compact, bounds,
            screen.WorkArea.Width, screen.WorkArea.Height);
        if (!example.Valid) return LayoutEditIntent.Ignore;
        if (options.LayoutLearningEnabled)
        {
            // Creation itself is never a positive example. Transfer only a
            // deliberate correction on the original screen to future widgets.
            if (!compact && group is null && _newWidgets.TryGetValue(config.Id, out var created) &&
                created.Screen == screen.StableId && now - created.At is >= 0 and <= 300000)
                example = example with { CreatedKind = (int)config.WidgetKind };
            Learning.Observe(example, mode, bounds);
        }
        if (_automatic.Remove(id, out var prior) && prior.Mode == mode &&
            !prior.Actual.Equals(prior.Preferred) &&
            Math.Abs(prior.Preferred.X - bounds.X) <= 6 && Math.Abs(prior.Preferred.Y - bounds.Y) <= 6 &&
            (Math.Abs(prior.Actual.X - bounds.X) > 8 || Math.Abs(prior.Actual.Y - bounds.Y) > 8))
            return LayoutEditIntent.Correction;
        if (!options.LayoutReferenceSuggestions || _offered.Contains(context) ||
            entry.Reference?.DisplayMode == mode) return LayoutEditIntent.Local;

        _edited.Add(id);
        if (_edited.Count < 3) return LayoutEditIntent.Local;
        var local = EnumerateSurfaces(settings).Where(item =>
            LayoutParticipation.Occupies(settings, item.Config) &&
            profile.Surfaces.TryGetValue(item.SurfaceId, out var surface) &&
            ResolveRealizationMonitor(surface, profile.Monitors) == monitor &&
            !IsBorrowedFallbackSurface(item.Config, item.Group, profile)).ToList();
        if (local.Count(item => _edited.Contains(item.SurfaceId)) * 2 < local.Count) return LayoutEditIntent.Local;
        return LayoutEditIntent.SuggestReference;
    }

    internal bool AcceptPromptWindow(string screen, string mode)
    {
        if (_editMode is null || !_editMode.EndsWith("|" + screen + "|" + mode, StringComparison.Ordinal)) return false;
        if (_offered.Count >= 32) _offered.Clear();
        return _offered.Add(_editMode);
    }
}

public sealed partial class WidgetManager
{
    private void ObserveLayoutEdit(WidgetConfig config, WidgetGroupConfig? group, WidgetScreenInfo screen,
        RectInt32 content, bool compact)
    {
        var options = _settingsService.Settings.WidgetLayout;
        if (!options.AdaptiveDisplayLayout || !(options.LayoutLearningEnabled || options.LayoutReferenceSuggestions)) return;
        LayoutEditIntent intent = LayoutEditIntent.Ignore;
        _settingsService.MutateGraphUnderLock(() =>
            intent = _topologyLayoutService.RecordEdit(_settingsService.Settings, config, group, screen,
                content, compact, Environment.TickCount64));
        DisplayLayoutTrace.Write($"stage=editIntent kind={config.WidgetKind} intent={intent} learning={options.LayoutLearningEnabled}");
        if (intent == LayoutEditIntent.SuggestReference && OpenDisplayPreferences is not null)
            _ = SuggestAfterPauseAsync(screen, _placementGeneration);
    }

    private async Task SuggestAfterPauseAsync(WidgetScreenInfo screen, long generation)
    {
        await Task.Delay(2400).ConfigureAwait(false);
        UiDispatch.RunOrDefer(() =>
        {
            try
            {
                if (App.IsShuttingDown || _sessionManager.IsInteractionActive || generation != _placementGeneration ||
                    !_settingsService.Settings.WidgetLayout.LayoutReferenceSuggestions ||
                    !_settingsService.Settings.WidgetLayout.AdaptiveDisplayLayout) return;
                var live = WidgetScreenCatalog.TryFindScreen(WidgetScreenCatalog.Capture(), screen.StableId);
                string mode = WidgetTopologyLayoutService.AdaptiveMode(screen);
                if (live is null || WidgetTopologyLayoutService.AdaptiveMode(live) != mode ||
                    !_topologyLayoutService.AcceptPromptWindow(screen.StableId, mode)) return;
                DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                    "layout-reference-suggestion",
                    _localizationService.T("Settings.Displays.Learn.Prompt") + " · " + screen.PhysicalSizeText,
                    Priority: DesktopToastPriority.ContextualGuide,
                    ActionButtonText: _localizationService.T("Settings.Displays.Learn.Preview"),
                    OnActionAsync: () =>
                    {
                        OpenDisplayPreferences?.Invoke();
                        return Task.CompletedTask;
                    }, DurationMs: 9000), _settingsService);
            }
            catch (Exception ex) { App.Log($"[LayoutLearning] Skipped suggestion ({ex.GetType().Name})"); }
        });
    }
}
