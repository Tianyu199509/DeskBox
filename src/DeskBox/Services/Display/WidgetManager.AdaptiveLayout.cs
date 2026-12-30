using DeskBox.Models;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    internal sealed record AdaptiveUndo(string Key, string Display, string Frame, long Generation,
        Dictionary<string, WidgetSurfaceLayoutProfile> Entries, List<DisplayArrangement>? Frames);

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
            string.IsNullOrWhiteSpace(display) || action is not ("reset" or "reference" or "undo")) return false;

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
            profile.Arrangements = undo.Frames;
            _adaptiveUndo = null;
        }
        else
        {
            foreach (var id in entries.Keys)
            {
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
            _adaptiveUndo = new(topology.Key, display, frame, generation + 1, entries, profile.Arrangements);
            profile.Arrangements = profile.Arrangements?.Where(f => f.Screen != display || f.Mode != frame).ToList();
            if (action == "reference")
                CaptureArrangement(settings, profile, target, entries.Keys.First(), null);
        }
        ApplyProfile(settings, profile, selectedMonitor: target);
        return true;
    }
}

public sealed partial class WidgetManager
{
    internal void SetAdaptiveLayout(bool enabled) =>
        _topologyLayoutService.SetAdaptiveLayout(_settingsService.Settings, enabled);

    private bool _pendingDisplayLayoutSave;
    private string? _reportedLayoutNotice;

    private void ReportAdaptiveLayoutLimit()
    {
        string? key = _settingsService.Settings.WidgetLayout.AdaptiveDisplayLayout
            ? _topologyLayoutService.LayoutNoticeKey : null;
        if (key is not null && key != _reportedLayoutNotice)
        {
            string message = _localizationService.T(key);
            if (!string.IsNullOrWhiteSpace(message) && message != key)
                DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                    "display-layout-limited", message,
                    DesktopToastSeverity.Warning, DesktopToastPriority.ContextualGuide), _settingsService);
        }
        _reportedLayoutNotice = key;
    }

    internal async Task ChangeAdaptiveLayoutAsync(string action, string display, string frame)
    {
        if (_sessionManager.IsInteractionActive) throw new InvalidOperationException("Placement in progress");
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
