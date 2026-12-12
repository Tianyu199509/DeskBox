using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    // Keep PnP paths for CCD and screen binding. When Windows assigns a new
    // interface path, use the hardware fingerprint to recover the previous one.
    private bool ReconcileMonitorIdentities(
        WidgetLayoutSettingsSlice layout,
        IReadOnlyList<WidgetTopologyMonitorProfile> current)
    {
        var profiles = layout.WidgetTopologyLayouts.Values
            .Where(profile => profile?.Monitors is { Count: > 0 })
            .OrderByDescending(profile => profile.LastUsedAtUtc).ToList();
        var saved = profiles.SelectMany(profile => profile.Monitors).ToList();
        foreach (var monitor in current)
        {
            monitor.HardwareId ??= MonitorHardwareIdentity.Read(monitor.StableId);
        }

        PreserveHardwareIds(saved, current);
        if (current.All(m => m.HardwareId is null))
        {
            return false;
        }

        // Backfill layouts from earlier releases while the old device instance
        // is still registered. Carry the fingerprint across future OS upgrades.
        bool changed = false;
        foreach (var monitor in saved.Where(m => m.HardwareId is null))
        {
            monitor.HardwareId = current.FirstOrDefault(m =>
                string.Equals(m.StableId, monitor.StableId, StringComparison.OrdinalIgnoreCase))?.HardwareId
                ?? MonitorHardwareIdentity.Read(monitor.StableId);
            changed |= monitor.HardwareId is not null;
        }

        foreach (var monitor in current)
        {
            if (monitor.HardwareId is null ||
                current.Count(m => m.HardwareId == monitor.HardwareId) != 1 ||
                profiles.Any(p => p.Monitors.Count(m => m.HardwareId == monitor.HardwareId) > 1))
            {
                continue;
            }

            // The same panel may already have several historical paths. Prefer
            // an exact path, otherwise migrate only its most recently used one.
            var previous = saved.FirstOrDefault(m => m.HardwareId == monitor.HardwareId);
            if (previous is null || DisplayPlacementResolver.IsDegenerateIdentity(previous.StableId) ||
                saved.Any(m => string.Equals(m.StableId, monitor.StableId, StringComparison.OrdinalIgnoreCase)) ||
                current.Any(m => string.Equals(m.StableId, previous.StableId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            changed |= TryRebindMonitor(layout, previous.StableId, monitor.StableId);
        }

        return changed;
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

    private bool TryRebindMonitor(WidgetLayoutSettingsSlice layout, string previous, string current)
    {
        bool Matches(string? id) => string.Equals(previous, id, StringComparison.OrdinalIgnoreCase);
        string? Replace(string? id) => Matches(id) ? current : id;
        void UpdateCompact(WidgetCompactPlacement? compact)
        {
            if (compact is not null)
            {
                compact.PositionMonitorStableId = Replace(compact.PositionMonitorStableId);
            }
        }

        // Validate the entire key change before touching the live graph. A
        // collision can mean two distinct screens advertise the same serial.
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, profile) in layout.WidgetTopologyLayouts)
        {
            if (profile?.Monitors is not { Count: > 0 } || !profile.Monitors.Any(m => Matches(m.StableId)))
            {
                continue;
            }

            var monitors = CloneMonitors(profile.Monitors);
            if (monitors.Count(m => Matches(m.StableId)) != 1 ||
                monitors.Any(m => string.Equals(m.StableId, current, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            monitors.First(m => Matches(m.StableId)).StableId = current;
            string next = CreateTopologyKey(monitors);
            if (layout.WidgetTopologyLayouts.ContainsKey(next) || !destinations.Add(next))
            {
                return false;
            }
            keys[key] = next;
        }

        foreach (var (key, next) in keys)
        {
            var profile = layout.WidgetTopologyLayouts[key];
            profile.Monitors.First(m => Matches(m.StableId)).StableId = current;
            layout.WidgetTopologyLayouts.Remove(key);
            layout.WidgetTopologyLayouts.Add(next, profile);
            if (_provisionalProfiles.Remove(key, out var firstSeen))
            {
                _provisionalProfiles[next] = firstSeen;
            }
        }

        foreach (var profile in layout.WidgetTopologyLayouts.Values)
        {
            if (profile?.Surfaces is null)
            {
                continue;
            }

            foreach (var surface in profile.Surfaces.Values)
            {
                if (surface is null)
                {
                    continue;
                }

                surface.PositionMonitorStableId = Replace(surface.PositionMonitorStableId);
                surface.BoundScreenId = Replace(surface.BoundScreenId);
                UpdateCompact(surface.CompactPlacement);
            }
        }

        string? ReKey(string? key) => key is not null && keys.TryGetValue(key, out string? mapped) ? mapped : key;
        layout.ActiveWidgetTopologyKey = ReKey(layout.ActiveWidgetTopologyKey);
        layout.WidgetDefaultBoundScreenId = Replace(layout.WidgetDefaultBoundScreenId);
        foreach (var widget in layout.Widgets)
        {
            widget.BoundScreenId = Replace(widget.BoundScreenId);
            widget.DisconnectCollapsedForScreenId = Replace(widget.DisconnectCollapsedForScreenId);
            widget.PositionMonitorStableId = Replace(widget.PositionMonitorStableId);
            widget.LastUserPlacementTopologyKey = ReKey(widget.LastUserPlacementTopologyKey);
            UpdateCompact(widget.CompactPlacement);
        }

        foreach (var group in layout.WidgetGroups)
        {
            group.BoundScreenId = Replace(group.BoundScreenId);
            group.DisconnectCollapsedForScreenId = Replace(group.DisconnectCollapsedForScreenId);
            group.PositionMonitorStableId = Replace(group.PositionMonitorStableId);
            group.LastUserPlacementTopologyKey = ReKey(group.LastUserPlacementTopologyKey);
            UpdateCompact(group.CompactPlacement);
        }

        return true;
    }
}
