using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Display;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    // The persisted v4 key and all runtime bindings continue to use real PnP
    // paths. Resolve port changes before choosing a profile, so that a weak
    // model match can never give two known panels the same permanent key.
    private bool ReconcileMonitorIdentities(
        WidgetLayoutSettingsSlice layout,
        WidgetDisplayTopologySnapshot topology,
        out bool adopted)
    {
        var current = topology.Monitors;
        var profiles = layout.WidgetTopologyLayouts
            .Where(pair => pair.Value?.Monitors is { Count: > 0 })
            .OrderByDescending(pair => pair.Key == layout.ActiveWidgetTopologyKey)
            .ThenByDescending(pair => pair.Value.LastUsedAtUtc)
            .ToList();
        var saved = profiles.SelectMany(pair => pair.Value.Monitors).ToList();
        foreach (var monitor in current)
        {
            monitor.HardwareId ??= MonitorHardwareIdentity.Read(monitor.StableId);
        }

        PreserveHardwareIds(saved, current);
        bool changed = false;
        foreach (var monitor in saved.Where(m => m.HardwareId is null))
        {
            monitor.HardwareId = current.FirstOrDefault(m =>
                MonitorStableIdEquals(m.StableId, monitor.StableId))?.HardwareId
                ?? MonitorHardwareIdentity.Read(monitor.StableId);
            changed |= monitor.HardwareId is not null;
        }

        var matches = new MonitorIdentityMap(current, profiles.Select(p => p.Value));
        // A pre-upgrade profile can lack a serial that a different layout
        // already recorded for the very same path. Prefer that evidence.
        foreach (var monitor in saved.OrderByDescending(m => m.HardwareId is not null))
        {
            matches.Observe(monitor.StableId, monitor.HardwareId);
        }

        var moves = MigrateMatchingProfiles(layout, topology, profiles, matches);
        adopted = moves.ContainsValue(topology.Key);
        UpdateBindingReferences(layout, matches, moves);
        return changed || moves.Count > 0 || matches.ReferencesChanged;
    }

    private Dictionary<string, string> MigrateMatchingProfiles(
        WidgetLayoutSettingsSlice layout,
        WidgetDisplayTopologySnapshot topology,
        List<KeyValuePair<string, WidgetTopologyLayoutProfile>> profiles,
        MonitorIdentityMap matches)
    {
        var moves = new Dictionary<string, string>(StringComparer.Ordinal);
        if (matches.HasReplacements || !layout.WidgetTopologyLayouts.ContainsKey(topology.Key))
        {
            // Rank the entire combination, never its individual widgets.
            // Within an equal match tier the active profile wins, then recency.
            var destinations = new HashSet<string>(layout.WidgetTopologyLayouts.Keys, StringComparer.Ordinal);
            foreach (var (key, profile) in profiles.OrderBy(p => matches.MatchCost(p.Value.Monitors)))
            {
                if (profile.Monitors.Any(m => MonitorHardwareIdentity.IsDisconnected(m.StableId)))
                {
                    continue;
                }

                bool remapped = profile.Monitors.Any(m => matches.HasReplacement(m.StableId));
                if (!remapped && (destinations.Contains(topology.Key) ||
                    !profile.Monitors.Any(m => MonitorHardwareIdentity.ModelOf(m.StableId) is not null)))
                {
                    continue;
                }

                var projected = CloneMonitors(profile.Monitors);
                foreach (var monitor in projected)
                {
                    monitor.StableId = matches.Project(monitor.StableId)!;
                }

                string next = CreateTopologyKey(projected);
                if ((!remapped && next != topology.Key) || !destinations.Add(next))
                {
                    continue;
                }

                moves[key] = next;
                profile.Monitors = projected;
                if (profile.ColumnHeights is { } columns)
                {
                    for (int i = 0; i < columns.Count; i++)
                        if (columns[i] is { Screen.Length: > 0 } c && matches.Replace(c.Screen) is { } updated)
                            columns[i] = c with { Screen = updated };
                }
                if (profile.Arrangements is { } frames)
                {
                    for (int i = 0; i < frames.Count; i++)
                        if (frames[i] is { Screen.Length: > 0 } frame && matches.Replace(frame.Screen) is { } nextScreen)
                            frames[i] = frame with { Screen = nextScreen };
                }
                if (next == topology.Key)
                {
                    PreserveHardwareIds(projected, topology.Monitors);
                }

                foreach (var surface in profile.Surfaces.Values)
                {
                    surface.PositionMonitorStableId = matches.Replace(surface.PositionMonitorStableId);
                    matches.UpdateCompact(surface.CompactPlacement);
                }
            }
        }

        foreach (var (key, next) in moves)
        {
            var profile = layout.WidgetTopologyLayouts[key];
            layout.WidgetTopologyLayouts.Remove(key);
            layout.WidgetTopologyLayouts.Add(next, profile);
            if (_provisionalProfiles.Remove(key, out var firstSeen))
            {
                _provisionalProfiles[next] = firstSeen;
            }

            if (next == topology.Key)
            {
                App.Log($"[DisplayTopology] Adopted same-hardware layout profile {key} -> {next}");
            }
        }

        return moves;
    }

    private static void UpdateBindingReferences(
        WidgetLayoutSettingsSlice layout,
        MonitorIdentityMap matches,
        Dictionary<string, string> moves)
    {
        string? ReKey(string? key) => key is not null && moves.TryGetValue(key, out string? mapped) ? mapped : key;
        layout.ActiveWidgetTopologyKey = ReKey(layout.ActiveWidgetTopologyKey);
        layout.WidgetDefaultBoundScreenId = matches.ResolveBinding(layout.WidgetDefaultBoundScreenId);
        foreach (var widget in layout.Widgets)
        {
            (widget.BoundScreenId, widget.ScreenBindingMode, widget.BoundScreenLabel) =
                matches.ResolveHome(widget.BoundScreenId, widget.ScreenBindingMode, widget.BoundScreenLabel, widget.OnlyOnBoundScreen);
            widget.DisconnectCollapsedForScreenId = matches.ResolveBinding(widget.DisconnectCollapsedForScreenId);
            widget.PositionMonitorStableId = matches.Replace(widget.PositionMonitorStableId);
            widget.LastUserPlacementTopologyKey = ReKey(widget.LastUserPlacementTopologyKey);
            matches.UpdateCompact(widget.CompactPlacement);
        }

        foreach (var group in layout.WidgetGroups)
        {
            (group.BoundScreenId, group.ScreenBindingMode, group.BoundScreenLabel) =
                matches.ResolveHome(group.BoundScreenId, group.ScreenBindingMode, group.BoundScreenLabel, group.OnlyOnBoundScreen);
            group.DisconnectCollapsedForScreenId = matches.ResolveBinding(group.DisconnectCollapsedForScreenId);
            group.PositionMonitorStableId = matches.Replace(group.PositionMonitorStableId);
            group.LastUserPlacementTopologyKey = ReKey(group.LastUserPlacementTopologyKey);
            matches.UpdateCompact(group.CompactPlacement);
        }

        foreach (var profile in layout.WidgetTopologyLayouts.Values)
        {
            if (profile?.Surfaces is null)
            {
                continue;
            }

            foreach (var surface in profile.Surfaces.Values)
            {
                if (surface is not null)
                {
                    (surface.BoundScreenId, surface.ScreenBindingMode, _) =
                        matches.ResolveHome(surface.BoundScreenId, surface.ScreenBindingMode, null);
                }
            }
        }
    }

    private static void PreserveHardwareIds(
        IReadOnlyList<WidgetTopologyMonitorProfile> saved,
        IReadOnlyList<WidgetTopologyMonitorProfile> current)
    {
        foreach (var monitor in current)
        {
            monitor.HardwareId ??= saved.FirstOrDefault(m => m.HardwareId is not null &&
                string.Equals(m.StableId, monitor.StableId, StringComparison.OrdinalIgnoreCase))?.HardwareId;
        }
    }
}
