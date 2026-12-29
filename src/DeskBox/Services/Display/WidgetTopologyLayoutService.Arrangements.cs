using DeskBox.Models;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    private static void RememberColumn(WidgetTopologyLayoutProfile profile, ColumnHeightReference column)
    {
        if (!ColumnHeightPlanner.Usable(column)) return;
        var ids = column.Members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var saved = profile.ColumnHeights ??= [];
        saved.RemoveAll(c => !ColumnHeightPlanner.Usable(c) ||
            c.Members.Any(m => ids.Contains(m.Id)));
        saved.Add(column);
    }

    private static List<ColumnHeightReference> ColumnReferences(WidgetTopologyLayoutProfile profile, string screen)
    {
        var result = profile.ColumnHeights?.Where(c => ColumnHeightPlanner.Usable(c) &&
            string.Equals(c.Screen, screen, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        if (profile.Arrangements is not { Count: > 0 } frames) return result;

        // Older builds stored a single DIP height. Use it only to locate a
        // complete manual checkpoint, never to constrain a new screen directly.
        var seen = result.SelectMany(c => c.Members.Select(m => m.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var frame in frames.AsEnumerable().Reverse())
        {
            if (frame is null || !string.Equals(frame.Screen, screen, StringComparison.OrdinalIgnoreCase) ||
                frame.Members is not { Count: >= 3 and <= 256 } ||
                !ArrangementPlanner.Valid(frame, 1, checkPixels: false)) continue;
            foreach (var (id, box) in frame.Members)
            {
                if (seen.Contains(id) || box.Capsule || !profile.Surfaces.TryGetValue(id, out var entry)) continue;
                double edited = ManualHeight(profile, id, entry);
                if (edited <= 0 || Math.Abs(box.Height - edited) > .5 ||
                    ColumnHeightPlanner.Capture(frame, id) is not { } candidate ||
                    candidate.Members[0].Id == id || candidate.Members[^1].Id == id ||
                    candidate.Members.Any(m => seen.Contains(m.Id))) continue;
                result.Add(candidate);
                foreach (var member in candidate.Members) seen.Add(member.Id);
            }
        }
        return result;
    }

    private static double ManualHeight(WidgetTopologyLayoutProfile profile, string id, WidgetSurfaceLayoutProfile entry)
    {
        if (entry.ManualHeightDips is { } height) return height is > 0 and <= 100000 ? height : 0;
        // Older builds recorded the final vertical snap but did not distinguish
        // resize from move. Only recover an edit corroborated by the matching
        // screen checkpoint. Never take an arbitrary projected neighbour's size.
        if (profile.Arrangements is not { Count: > 0 } frames) return 0;
        WidgetSurfaceLayoutReference? latest = null;
        Consider(entry.Reference);
        if (entry.FrameReferences is { } history)
            foreach (var candidate in history.Values) Consider(candidate);
        if (latest is not { DisplayMode: { } mode, SnappedEdges: { } edges } || (edges & 12) == 0)
            return 0;
        var frame = frames.LastOrDefault(f => f?.Mode == mode && string.Equals(f.Screen,
            entry.PositionMonitorStableId, StringComparison.OrdinalIgnoreCase));
        if (frame?.Members?.GetValueOrDefault(id) is not { Capsule: false } saved ||
            saved.Height is not (> 0 and <= 100000) || Math.Abs(saved.Height - latest.Height) > .5) return 0;
        return saved.Height;

        void Consider(WidgetSurfaceLayoutReference? candidate)
        {
            if (candidate is not { CompactOnly: false, AuthoredAtUtc: { } at } ||
                !WidgetFrameReferences.IsUsable(candidate)) return;
            if (latest is null || at > latest.AuthoredAtUtc) latest = candidate;
        }
    }

    // Enabling adaptive placement is a user decision. Adopt what is on screen
    // before recalibration can replay a pre-upgrade or previously active frame.
    internal void SetAdaptiveLayout(AppSettings settings, bool enabled, WidgetDisplayTopologySnapshot? snapshot = null)
    {
        if (settings.WidgetLayout.AdaptiveDisplayLayout == enabled) return;
        if (!enabled) { settings.WidgetLayout.AdaptiveDisplayLayout = false; return; }
        var topology = snapshot ?? CaptureCurrentTopology();
        if (!topology.CanPersist) throw new InvalidOperationException("Display layout is not stable.");
        if (settings.WidgetLayout.ActiveWidgetTopologyKey != topology.Key ||
            !settings.WidgetLayout.WidgetTopologyLayouts.TryGetValue(topology.Key, out var profile) ||
            !HaveSameProjectionMetadata(profile.Monitors, topology.Monitors))
        {
            if (!string.IsNullOrEmpty(settings.WidgetLayout.ActiveWidgetTopologyKey))
                throw new InvalidOperationException("Display layout changed during activation.");
            Activate(settings, topology);
            profile = settings.WidgetLayout.WidgetTopologyLayouts[topology.Key];
        }
        CaptureAllSurfaces(settings, profile);
        foreach (var monitor in profile.Monitors)
            CaptureArrangement(settings, profile, monitor, null, null);
        settings.WidgetLayout.AdaptiveDisplayLayout = true;
    }

    // Record only creations already committed to the active graph. Rollbacks,
    // borrowed display positions and intermediate animation frames are excluded.
    internal void RecordCreatedSurfaces(AppSettings settings, IReadOnlyList<WidgetConfig> created,
        WidgetDisplayTopologySnapshot? snapshot = null)
    {
        if (!settings.WidgetLayout.AdaptiveDisplayLayout || created.Count == 0 ||
            settings.WidgetLayout.ActiveWidgetTopologyKey is not { } key ||
            !settings.WidgetLayout.WidgetTopologyLayouts.TryGetValue(key, out var profile)) return;
        var topology = snapshot ?? CaptureCurrentTopology();
        if (!topology.CanPersist || topology.Key != key ||
            !HaveSameProjectionMetadata(profile.Monitors, topology.Monitors)) return;

        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var config in created)
        {
            if (config.NeedsInitialPlacement || config.LastUserPlacementUtc is null ||
                config.LastUserPlacementTopologyKey != key || !settings.WidgetLayout.Widgets.Contains(config) ||
                WidgetGroupSettings.FindByMember(settings, config.Id) is not null ||
                settings.WidgetLayout.DeletedWidgetIds.Contains(config.Id)) continue;
            var entry = CaptureWidgetLayout(config, profile.Monitors);
            if (entry.Reference is not { } reference || !IsCapturedOnIntendedMonitor(config, null, entry, profile) ||
                ResolveRealizationMonitor(entry, profile.Monitors) is not { } monitor) continue;
            entry.IsAuthoritative = true;
            entry.AuthoredAtUtc = config.LastUserPlacementUtc;
            reference.DisplayMode = AdaptiveMode(monitor);
            reference.InitialSnapSpacing = SettingsService.NormalizeWidgetSnapSpacing(settings.WidgetShell.WidgetSnapSpacing);
            profile.Surfaces.TryAdd(config.Id, entry);
            added.Add(config.Id);
        }
        if (added.Count == 0) return;
        foreach (var monitor in profile.Monitors)
            CaptureArrangement(settings, profile, monitor, null, null, added: added);
    }

    private static void CaptureArrangement(AppSettings settings, WidgetTopologyLayoutProfile profile,
        WidgetTopologyMonitorProfile monitor, string? editedId, int? edges, bool resizedHeight = false,
        IReadOnlySet<string>? added = null)
    {
        if (string.IsNullOrEmpty(monitor.StableId) ||
            DisplayPlacementResolver.IsDegenerateIdentity(monitor.StableId)) return;
        var members = new Dictionary<string, ArrangedSurface>(StringComparer.Ordinal);
        var shell = settings.WidgetShell;
        double scale = NormalizeScale(monitor.DpiScale);
        var (width, height) = EffectiveWorkArea(monitor);
        string mode = AdaptiveMode(monitor);
        var frames = profile.Arrangements;
        var prior = frames?.LastOrDefault(f => f?.Screen == monitor.StableId && f.Mode == mode);
        foreach (var (id, config, group) in EnumerateSurfaces(settings))
        {
            if (config.NeedsInitialPlacement || settings.WidgetLayout.DeletedWidgetIds.Contains(config.Id) ||
                IsBorrowedFallbackSurface(config, group, profile)) continue;
            // A feature switch, parked instance or closing host is not deletion.
            // Adding a new surface also must not rewrite any existing anchors.
            bool inactive = LayoutParticipation.InactiveReason(settings, config) is not null;
            if ((inactive || added is not null && !added.Contains(id)) &&
                prior?.Members?.GetValueOrDefault(id) is { } saved)
            {
                members[id] = saved;
                continue;
            }
            if (ScreenPresence.Hidden(settings, config)) continue;
            var layout = group is null ? CaptureWidgetLayout(config, profile.Monitors) :
                CaptureGroupLayout(group, profile.Monitors);
            if (ResolveRealizationMonitor(layout, profile.Monitors) != monitor) continue;
            if (layout.Reference is not { } r) continue;
            bool compact = LayoutParticipation.Compact(shell, config, group);
            if (compact && IsInCapsuleBar(shell)) continue;
            if (compact) r = CompactReference(shell, config, layout, r, group);
            var rect = PlaceRect(r, width, height);
            int? mask = id == editedId ? edges : prior?.Members?.GetValueOrDefault(id)?.SnapEdges;
            if (mask is null && profile.Surfaces.TryGetValue(id, out var stored))
                mask = (FrameTuningFor(stored, monitor) ?? stored.Reference)?.SnappedEdges;
            var box = new ArrangedSurface(rect.Left, rect.Top, r.Width, r.Height, compact, mask ?? 0);
            if (inactive && !ArrangementPlanner.Fits(box, width, height, scale)) continue;
            members[id] = box;
        }
        if (members.Count == 0 || editedId is not null && !members.ContainsKey(editedId) ||
            added is not null && !members.Keys.Any(added.Contains)) return;
        var frame = new DisplayArrangement(monitor.StableId, mode, width, height,
            SettingsService.NormalizeWidgetSnapSpacing(shell.WidgetSnapSpacing), members);
        if (!ArrangementPlanner.Valid(frame, scale))
        {
            DisplayLayoutTrace.Write($"stage=arrangementSkipped reason=invalid count={members.Count}");
            return;
        }

        // Keep an older, verified column even if this edit only changes
        // width or replaces the last whole-screen checkpoint containing it.
        foreach (var recovered in ColumnReferences(profile, monitor.StableId))
            if (profile.ColumnHeights?.Contains(recovered) != true) RememberColumn(profile, recovered);
        if (resizedHeight && editedId is not null && ColumnHeightPlanner.Capture(frame, editedId) is { } column)
            RememberColumn(profile, column);
        frames = profile.Arrangements ??= [];
        frames.RemoveAll(f => f is null || f.Screen == monitor.StableId && f.Mode == mode);
        frames.Add(frame);
        while (frames.Count(f => f.Screen == monitor.StableId) > WidgetFrameReferences.MaxEntriesPerSurface)
            frames.RemoveAt(frames.FindIndex(f => f.Screen == monitor.StableId));
        DisplayLayoutTrace.Write($"stage=arrangementSaved screen={DisplayLayoutTrace.Id(monitor.StableId)} mode={mode} count={members.Count}");
    }

    // Connecting or losing another monitor changes the topology key. Seed
    // only panels that inherited the very same edit on a surviving display.
    // A destination's own arrangements and temporary visitors always win.
    private static bool CarryLayeredFrames(WidgetTopologyLayoutProfile source, WidgetTopologyLayoutProfile target)
    {
        if (source.Arrangements is not { Count: > 0 } frames || ReferenceEquals(source, target)) return false;
        var existing = target.Arrangements?.Where(f => f is not null).Select(f => f.Screen)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        bool changed = false;
        foreach (var frame in frames)
        {
            if (frame?.Members is null || existing.Contains(frame.Screen) ||
                !ArrangementPlanner.Valid(frame, 1, checkPixels: false) ||
                !target.Monitors.Any(m => string.Equals(frame.Screen, m.StableId, StringComparison.OrdinalIgnoreCase)))
                continue;
            var matching = new Dictionary<string, ArrangedSurface>(StringComparer.Ordinal);
            foreach (var (id, bounds) in frame.Members)
            {
                if (source.Surfaces.GetValueOrDefault(id) is { IsAuthoritative: true, AuthoredAtUtc: { } stamp } before &&
                    target.Surfaces.GetValueOrDefault(id) is { IsAuthoritative: true } after &&
                    stamp == after.AuthoredAtUtc &&
                    string.Equals(before.PositionMonitorStableId, frame.Screen, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(after.PositionMonitorStableId, frame.Screen, StringComparison.OrdinalIgnoreCase))
                    matching[id] = bounds;
            }
            if (!ArrangementPlanner.HasOverlap(matching.Values)) continue;
            (target.Arrangements ??= []).Add(frame with { Members = matching });
            changed = true;
        }
        return changed;
    }

    private static DisplayArrangement? SelectArrangement(WidgetTopologyLayoutProfile profile,
        WidgetTopologyMonitorProfile monitor, List<AdaptiveItem> items)
    {
        if (profile.Arrangements is not { Count: > 0 } frames || items.Count == 0) return null;
        string mode = AdaptiveMode(monitor);
        double scale = NormalizeScale(monitor.DpiScale);
        var (width, height) = EffectiveWorkArea(monitor);
        int best = 0;
        double distance = double.PositiveInfinity;
        DisplayArrangement? chosen = null;
        foreach (var frame in frames)
        {
            if (frame is null || !string.Equals(frame.Screen, monitor.StableId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(frame.Mode) || frame.Members is not { Count: > 0 and <= 256 } ||
                !ArrangementPlanner.Valid(frame, scale, checkPixels: false)) continue;
            int matches = items.Count(i => frame.Members.TryGetValue(i.Id, out var box) &&
                box is not null && box.Capsule == i.Capsule);
            if (matches == 0) continue;
            if (frame.Mode == mode) return frame;
            // Match the whole display in logical units. Creation order only
            // breaks ties; a recent small-screen edit is not a new size limit.
            double score = Distance(frame.Width, frame.Height);
            if (matches < best || matches == best && score > distance) continue;
            best = matches;
            distance = score;
            chosen = frame;
        }
        if (chosen is null || items.Any(i => i.Tuned) ||
            items.All(i => profile.Surfaces.GetValueOrDefault(i.Id)?.Reference?.DisplayMode == mode)) return null;

        // Before whole-screen history existed, an installation could have an
        // authored large desktop but only one new (smaller) manual checkpoint.
        // Reconstruct a complete original in memory. Never save the projection.
        if (width > chosen.Width || height > chosen.Height)
        {
            var common = items.GroupBy(i => (i.FrameWidth, i.FrameHeight)).MaxBy(g => g.Count());
            if (common is not null && common.Count() * 2 > items.Count)
            {
                var (w, h) = common.Key;
                if ((w > chosen.Width || h > chosen.Height) && Distance(w, h) < distance &&
                    OriginalArrangement(profile, monitor, items, chosen, w, h) is { } original)
                    return original;
            }
        }
        return chosen;

        double Distance(double w, double h) =>
            Math.Abs(Math.Log(w / width)) + Math.Abs(Math.Log(h / height));
    }

    private static DisplayArrangement? OriginalArrangement(WidgetTopologyLayoutProfile profile,
        WidgetTopologyMonitorProfile monitor, List<AdaptiveItem> items, DisplayArrangement recent,
        double width, double height)
    {
        var members = new Dictionary<string, ArrangedSurface>(StringComparer.Ordinal);
        string? mode = null;
        foreach (var item in items)
        {
            if (!profile.Surfaces.TryGetValue(item.Id, out var layout)) return null;
            if (item.FrameWidth != width || item.FrameHeight != height) continue;
            string? key = layout.Reference?.DisplayMode;
            if (key is not null && mode is not null && key != mode) return null;
            mode ??= key;
            var box = item.Source;
            members[item.Id] = new(box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top,
                item.Capsule, item.SnapEdges);
        }

        foreach (var item in items.Where(i => !members.ContainsKey(i.Id) && !i.Capsule))
        {
            var edits = profile.Surfaces[item.Id].FrameReferences;
            if (edits is null) return null;
            var entry = mode is null ? null : edits.GetValueOrDefault(mode);
            entry ??= edits.GetValueOrDefault(WidgetFrameReferences.FrameKey(width, height));
            if (entry is null && mode is null)
            {
                var compatible = edits.Values.Where(e => WidgetFrameReferences.IsUsable(e) &&
                    WidgetFrameReferences.IsSameFrame(e, width, height)).Take(2).ToList();
                if (compatible.Count == 1) entry = compatible[0];
            }
            if (entry is null || entry.CompactOnly || !WidgetFrameReferences.IsUsable(entry) ||
                !WidgetFrameReferences.IsSameFrame(entry, width, height) || !IsCornerAnchor(entry.PositionAnchor)) return null;
            var box = PlaceRect(entry, width, height);
            members[item.Id] = new(box.Left, box.Top, entry.Width, entry.Height, false, entry.SnappedEdges ?? 0);
        }
        foreach (var item in items.Where(i => !members.ContainsKey(i.Id)))
        {
            // The only transferable information for a missing capsule is its
            // attachment to an existing panel, never the old screen coordinates.
            if (!item.Capsule || item.Pinned || !recent.Members.TryGetValue(item.Id, out var bar) ||
                !bar.Capsule) return null;
            ArrangedSurface? match = null;
            foreach (var (id, panel) in members)
            {
                if (panel.Capsule || !recent.Members.TryGetValue(id, out var previous) || previous.Capsule ||
                    Math.Abs(previous.X - bar.X) > 1) continue;
                bool below = bar.Y >= previous.Y + previous.Height - .5;
                double gap = below ? bar.Y - previous.Y - previous.Height : previous.Y - bar.Y - bar.Height;
                if (gap is < -.5 or > 32) continue;
                if (match is not null) return null;
                match = bar with { X = panel.X, Y = below ? panel.Y + panel.Height + gap : panel.Y - gap - bar.Height };
            }
            if (match is null) return null;
            members[item.Id] = match;
        }
        var original = new DisplayArrangement(monitor.StableId, mode ?? "original", width, height,
            recent.Spacing, members);
        // Reconstructed legacy entries were never confirmed together.
        return ArrangementPlanner.Valid(original, NormalizeScale(monitor.DpiScale)) &&
            !ArrangementPlanner.HasOverlap(original.Members.Values) ? original : null;
    }
}
