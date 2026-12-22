using DeskBox.Models;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    // Only a committed gesture records a screen. Activate, recalibration, borrowed
    // placements and window readback never write these frames.
    private static void CaptureArrangement(AppSettings settings, WidgetTopologyLayoutProfile profile,
        WidgetTopologyMonitorProfile monitor, string editedId, int? edges)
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
            if (!LayoutParticipation.Occupies(settings, config) || IsBorrowedFallbackSurface(config, group, profile)) continue;
            var layout = group is null ? CaptureWidgetLayout(config, profile.Monitors) :
                CaptureGroupLayout(group, profile.Monitors);
            if (ResolveRealizationMonitor(layout, profile.Monitors) != monitor) continue;
            if (layout.Reference is not { } r) return;
            bool compact = LayoutParticipation.Compact(shell, config, group);
            if (compact && IsInCapsuleBar(shell)) continue;
            if (compact) r = CompactReference(shell, config, layout, r);
            var rect = PlaceRect(r, width, height);
            int? mask = id == editedId ? edges : prior?.Members?.GetValueOrDefault(id)?.SnapEdges;
            if (mask is null && profile.Surfaces.TryGetValue(id, out var stored))
                mask = (FrameTuningFor(stored, monitor) ?? stored.Reference)?.SnappedEdges;
            members[id] = new(rect.Left, rect.Top, r.Width, r.Height, compact, mask ?? 0);
        }
        if (!members.ContainsKey(editedId)) return;
        var frame = new DisplayArrangement(monitor.StableId, mode, width, height,
            SettingsService.NormalizeWidgetSnapSpacing(shell.WidgetSnapSpacing), members);
        if (!ArrangementPlanner.Valid(frame, scale))
        {
            DisplayLayoutTrace.Write($"stage=arrangementSkipped reason=invalid count={members.Count}");
            return;
        }

        frames = profile.Arrangements ??= [];
        frames.RemoveAll(f => f is null || f.Screen == monitor.StableId && f.Mode == mode);
        frames.Add(frame);
        while (frames.Count(f => f.Screen == monitor.StableId) > WidgetFrameReferences.MaxEntriesPerSurface)
            frames.RemoveAt(frames.FindIndex(f => f.Screen == monitor.StableId));
        DisplayLayoutTrace.Write($"stage=arrangementSaved screen={DisplayLayoutTrace.Id(monitor.StableId)} mode={mode} count={members.Count}");
    }

    private static DisplayArrangement? SelectArrangement(WidgetTopologyLayoutProfile profile,
        WidgetTopologyMonitorProfile monitor, List<AdaptiveItem> items)
    {
        if (profile.Arrangements is not { Count: > 0 } frames || items.Count == 0) return null;
        string mode = AdaptiveMode(monitor);
        int best = 0;
        DisplayArrangement? chosen = null;
        foreach (var frame in frames)
        {
            if (frame is null || !string.Equals(frame.Screen, monitor.StableId, StringComparison.OrdinalIgnoreCase) || frame.Members is not { Count: > 0 and <= 256 } ||
                string.IsNullOrEmpty(frame.Mode)) continue;
            int matches = items.Count(i => frame.Members.TryGetValue(i.Id, out var box) &&
                box is not null && box.Capsule == i.Capsule);
            if (matches == 0) continue;
            bool exact = frame.Mode == mode;
            // A legacy exact edit or original reference on this mode outranks
            // a newer edit on a different mode. Keep this decision frame-wide.
            if (!exact && (items.Any(i => i.Tuned) ||
                items.All(i => profile.Surfaces.GetValueOrDefault(i.Id)?.Reference?.DisplayMode == mode))) continue;
            int score = (exact ? 1024 : 0) + matches;
            if (score < best || !ArrangementPlanner.Valid(frame, NormalizeScale(monitor.DpiScale), checkPixels: false)) continue;
            best = score;
            chosen = frame;
        }
        return chosen;
    }
}
