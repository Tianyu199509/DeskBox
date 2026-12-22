using DeskBox.Models;
using DeskBox.Services.Display;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    internal sealed record AdaptiveUndo(string Key, string Display, string Frame, long Generation,
        Dictionary<string, WidgetSurfaceLayoutProfile> Entries, bool RestoreLearning);

    private AdaptiveUndo? _adaptiveUndo;

    internal bool ChangeLayout(AppSettings settings, string action, string display, string frame, long generation,
        WidgetDisplayTopologySnapshot? snapshot = null)
    {
        var topology = snapshot ?? CaptureCurrentTopology();
        DisplayLayoutTrace.Begin("layoutAction", settings);
        DisplayLayoutTrace.Monitors(topology);
        if (!settings.WidgetLayout.AdaptiveDisplayLayout || !topology.CanPersist ||
            topology.Key != settings.WidgetLayout.ActiveWidgetTopologyKey ||
            !settings.WidgetLayout.WidgetTopologyLayouts.TryGetValue(topology.Key, out var profile) ||
            !HaveSameProjectionMetadata(profile.Monitors, topology.Monitors) ||
            string.IsNullOrWhiteSpace(display) || action is not ("reset" or "reference" or "undo" or "remember" or "basic")) return false;
        bool learning = settings.WidgetLayout.LayoutLearningEnabled && !DisplayPlacementResolver.IsDegenerateIdentity(display);
        if (!learning && action is "remember" or "basic") return false;

        var matches = profile.Monitors.Where(m => string.Equals(m.StableId, display,
            StringComparison.OrdinalIgnoreCase) && AdaptiveMode(m) == frame).ToList();
        if (matches.Count != 1) return false;
        var target = matches[0];
        DisplayLayoutTrace.Write($"stage=action action={action} screen={DisplayLayoutTrace.Id(target.StableId)}");
        var entries = new Dictionary<string, WidgetSurfaceLayoutProfile>(StringComparer.Ordinal);
        foreach (var (id, config, group) in EnumerateSurfaces(settings))
        {
            if (!LayoutParticipation.Occupies(settings, config) || !profile.Surfaces.TryGetValue(id, out var entry) ||
                ResolveRealizationMonitor(entry, profile.Monitors) != target ||
                IsBorrowedFallbackSurface(config, group, profile) ||
                (entry.IsAuthoritative != true && HasOfflineAuthoritativeOrigin(settings, id, profile))) continue;
            entries[id] = CloneLayout(entry);
        }
        if (entries.Count == 0) return false;

        if (action == "undo")
        {
            if (_adaptiveUndo is not { } undo || undo.Generation != generation || undo.Display != display ||
                undo.Frame != frame || undo.Key != topology.Key || undo.Entries.Count != entries.Count ||
                !entries.Keys.All(undo.Entries.ContainsKey)) return false;
            foreach (var pair in undo.Entries) profile.Surfaces[pair.Key] = pair.Value;
            if (undo.RestoreLearning) Learning.Undo();
            _adaptiveUndo = null;
        }
        else
        {
            bool train = learning && action is "reference" or "remember" or "basic";
            if (train)
            {
                Learning.Checkpoint();
                if (action == "basic") Learning.Reject(display, frame);
                else Learning.Confirm(display, frame, Examples(settings, entries, target));
            }
            foreach (var id in entries.Keys)
            {
                if (action is "remember" or "basic") continue;
                var entry = profile.Surfaces[id];
                if (entry.FrameReferences is { } map)
                {
                    map.Remove(frame);
                    if (map.Count == 0) entry.FrameReferences = null;
                    else if (entry.Reference is { } original && FrameTuningFor(entry, target) is not null)
                    {
                        original.AutomaticModes = (original.AutomaticModes ?? []).Prepend(frame)
                            .Distinct(StringComparer.Ordinal).Take(Display.WidgetFrameReferences.MaxEntriesPerSurface).ToArray();
                    }
                }
                if (action == "reference" && DeriveReference(entry, target) is { } reference)
                {
                    var previous = entries[id];
                    var previousReference = FrameTuningFor(previous, target) ?? previous.Reference;
                    reference.AutomaticModes = entry.Reference?.AutomaticModes;
                    reference.SnappedEdges = previousReference?.SnappedEdges;
                    reference.DisplayMode = frame;
                    reference.InitialSnapSpacing = SettingsService.NormalizeWidgetSnapSpacing(settings.WidgetShell.WidgetSnapSpacing);
                    reference.AuthoredAtUtc = DateTimeOffset.UtcNow;
                    entry.Reference = reference;
                    entry.IsAuthoritative = true;
                    entry.AuthoredAtUtc = reference.AuthoredAtUtc;
                }
            }
            _adaptiveUndo = new(topology.Key, display, frame, generation + 1, entries, train);
        }
        ApplyProfile(settings, profile, selectedMonitor: target);
        return true;
    }
}

public sealed partial class WidgetManager
{
    private bool _pendingDisplayLayoutSave;
    private bool _layoutLimitReported;

    private void ReportAdaptiveLayoutLimit()
    {
        bool limited = _settingsService.Settings.WidgetLayout.AdaptiveDisplayLayout &&
            _topologyLayoutService.HasLimitedSurfaces;
        if (limited && !_layoutLimitReported)
        {
            DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                "display-layout-limited", _localizationService.T("Settings.Displays.Adaptive.Limited"),
                DesktopToastSeverity.Warning, DesktopToastPriority.ContextualGuide), _settingsService);
        }
        _layoutLimitReported = limited;
    }

    internal async Task ChangeAdaptiveLayoutAsync(string action, string display, string frame)
    {
        if (_sessionManager.IsInteractionActive) throw new InvalidOperationException("Placement in progress");
        if (action == "clear-learning")
        {
            _topologyLayoutService.ClearLearning();
            return;
        }
        _settingsService.MutateGraphUnderLock(() =>
        {
            if (!_topologyLayoutService.ChangeLayout(_settingsService.Settings, action, display, frame, _placementGeneration))
                throw new InvalidOperationException("Display layout changed");
            _placementGeneration++;
        });
        RepositionAllLoadedWindows();
        ReportAdaptiveLayoutLimit();
        await _settingsService.SaveAsync();
        ScheduleCapsuleArrangementConsistencyCheck("adaptive-layout");
        NotifyScreenHomeChangedAction?.Invoke();
    }
}
