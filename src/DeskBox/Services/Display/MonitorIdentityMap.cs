using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services.Display;

/// <summary>One topology activation's unambiguous old-to-live PnP paths.</summary>
internal sealed class MonitorIdentityMap
{
    private readonly Dictionary<string, string> _replacements = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _modelMatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WidgetTopologyMonitorProfile> _bySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WidgetTopologyMonitorProfile> _byModel = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguousSerials = new(StringComparer.Ordinal);

    internal MonitorIdentityMap(
        IReadOnlyList<WidgetTopologyMonitorProfile> current,
        IEnumerable<WidgetTopologyLayoutProfile> profiles)
    {
        var ambiguousModels = new HashSet<string>(StringComparer.Ordinal);
        var knownSerials = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var monitors in profiles.Select(p => p.Monitors).Append(current))
        {
            var models = new HashSet<string>(StringComparer.Ordinal);
            var serials = new HashSet<string>(StringComparer.Ordinal);
            foreach (var monitor in monitors)
            {
                string? serial = monitor.HardwareId;
                if (serial is not null && !serials.Add(serial))
                {
                    _ambiguousSerials.Add(serial);
                }

                if (MonitorHardwareIdentity.ModelOf(monitor.StableId) is not { } model)
                {
                    continue;
                }

                // Coexistence (including in an offline layout) or two known
                // serials proves that the model alone cannot identify a panel.
                if (!models.Add(model) ||
                    (serial is not null && !knownSerials.TryAdd(model, serial) && knownSerials[model] != serial))
                {
                    ambiguousModels.Add(model);
                }
            }
        }

        foreach (var monitor in current)
        {
            _seen.Add(monitor.StableId);
            if (monitor.HardwareId is { } serial && !_ambiguousSerials.Contains(serial))
            {
                _bySerial.Add(serial, monitor);
            }
            if (MonitorHardwareIdentity.ModelOf(monitor.StableId) is { } model && !ambiguousModels.Contains(model))
            {
                _byModel.Add(model, monitor);
            }
        }
    }

    internal bool HasReplacements => _replacements.Count != 0;
    internal bool ReferencesChanged { get; private set; }

    internal void Observe(string path, string? fingerprint)
    {
        if (!_seen.Add(path) || DisplayPlacementResolver.IsDegenerateIdentity(path))
        {
            return;
        }

        if (fingerprint is not null)
        {
            if (_ambiguousSerials.Contains(fingerprint))
            {
                return;
            }
            if (_bySerial.TryGetValue(fingerprint, out var identified))
            {
                _replacements[path] = identified.StableId;
                return;
            }
        }

        if (MonitorHardwareIdentity.ModelOf(path) is { } model && _byModel.TryGetValue(model, out var fallback) &&
            (fingerprint is null || fallback.HardwareId is null))
        {
            _replacements[path] = fallback.StableId;
            _modelMatches.Add(path);
        }
    }

    internal (string? Id, WidgetScreenBindingMode Mode, string? Label) ResolveHome(
        string? path, WidgetScreenBindingMode mode, string? label, bool restricted = false)
    {
        string? resolved = ResolveBinding(path);
        // Model-only substitution is suitable for ordinary placement, not
        // for making a restricted widget visible on another physical device.
        if (restricted && path is not null && (resolved is null || _modelMatches.Contains(path)))
            return (path, mode, label);
        if (path is not null && resolved is null)
        {
            return (null, mode == WidgetScreenBindingMode.Pinned ? WidgetScreenBindingMode.Unbound : mode, null);
        }

        return (resolved, mode, label);
    }

    internal string? ResolveBinding(string? path)
    {
        if (MonitorHardwareIdentity.IsDisconnected(path))
        {
            ReferencesChanged = true;
            return null;
        }

        if (path is null || _seen.Contains(path))
        {
            return Replace(path);
        }

        // Bindings can outlive the profile cache. Only migrate such an orphan
        // by model if the old device instance has actually been removed.
        if (MonitorHardwareIdentity.ModelOf(path) is { } model)
        {
            string? serial = MonitorHardwareIdentity.Read(path);
            if ((serial is not null && _bySerial.ContainsKey(serial)) ||
                (_byModel.ContainsKey(model) && MonitorHardwareIdentity.IsInstanceMissing(path)))
            {
                Observe(path, serial);
                return Replace(path);
            }
        }

        _seen.Add(path);
        return path;
    }

    internal bool HasReplacement(string? path) => path is not null && _replacements.ContainsKey(path);

    internal int MatchCost(IReadOnlyList<WidgetTopologyMonitorProfile> monitors) =>
        monitors.Any(m => _modelMatches.Contains(m.StableId)) ? 2 :
        monitors.Any(m => HasReplacement(m.StableId)) ? 1 : 0;

    internal string? Project(string? id) =>
        id is not null && _replacements.TryGetValue(id, out var mapped) ? mapped : id;

    internal string? Replace(string? id)
    {
        string? replacement = Project(id);
        ReferencesChanged |= replacement != id;
        return replacement;
    }

    internal void UpdateCompact(WidgetCompactPlacement? compact)
    {
        if (compact is not null)
        {
            compact.PositionMonitorStableId = Replace(compact.PositionMonitorStableId);
        }
    }
}
