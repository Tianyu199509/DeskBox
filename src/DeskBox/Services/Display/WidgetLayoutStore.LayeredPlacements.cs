using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;

namespace DeskBox.Core.Persistence;

// 1.6.4 writes the same schema as 1.6.5 but drops whole-display checkpoints.
// Keep only geometry and edit identities, never paths, content or widget metadata.
internal sealed record LayeredPlacementBackup(string Topology, DisplayArrangement Frame,
    Dictionary<string, DateTimeOffset?> Edited);

public sealed partial class WidgetLayoutStore
{
    private string LayeredPath => _layoutPath + ".placements";
    private string? _pendingPlacements;
    private string? _committedPlacements;

    // Runs inside the same graph lock as the main document serialization.
    internal void StageLayeredPlacements(WidgetLayoutSettingsSlice layout)
    {
        _pendingPlacements = null;
        List<LayeredPlacementBackup> keep = [];
        if (layout.AdaptiveDisplayLayout)
        {
            foreach (var (key, profile) in layout.WidgetTopologyLayouts)
            {
                if (profile?.Arrangements is not { } frames) continue;
                foreach (var frame in frames)
                {
                    if (profile.Surfaces is null || frame?.Members is null ||
                        !ArrangementPlanner.Valid(frame, 1, checkPixels: false) ||
                        !ArrangementPlanner.HasOverlap(frame.Members.Values)) continue;
                    var edited = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
                    foreach (var id in frame.Members.Keys)
                        if (profile.Surfaces.GetValueOrDefault(id) is { } entry)
                            edited[id] = entry.AuthoredAtUtc;
                    if (edited.Count == frame.Members.Count && edited.Values.Any(stamp => stamp.HasValue))
                        keep.Add(new(key, frame, edited));
                }
            }
        }
        _pendingPlacements = keep.Count == 0 ? "[]" :
            JsonSerializer.Serialize(keep.ToArray(), WidgetLayoutJsonContext.Default.LayeredPlacements);
    }

    // Update only after both layout and settings commits succeeded. A failed
    // shadow write cannot invalidate an already durable settings transaction.
    internal async Task CommitLayeredPlacementsAsync()
    {
        var json = _pendingPlacements;
        _pendingPlacements = null;
        if (json is null || json == _committedPlacements) return;
        try
        {
            if (json != "[]" || File.Exists(LayeredPath))
                await ResilientJsonStore.SaveAsync(LayeredPath, json);
            _committedPlacements = json;
        }
        catch (Exception ex) { App.Log($"[WidgetLayout] Placement backup unavailable: {ex.Message}"); }
    }

    private async Task<bool> TryRestoreLayeredPlacementsAsync(WidgetLayoutSettingsSlice layout)
    {
        if (!File.Exists(LayeredPath)) return false;
        try
        {
            await using var stream = File.OpenRead(LayeredPath);
            if (stream.Length > 8 * 1024 * 1024) return false;
            var backup = await JsonSerializer.DeserializeAsync(stream, WidgetLayoutJsonContext.Default.LayeredPlacements);
            if (backup is null) return false;
            var restore = new List<(WidgetTopologyLayoutProfile Profile, DisplayArrangement Frame)>();
            var seen = new HashSet<(string, string, string)>();
            foreach (var item in backup)
            {
                if (item?.Frame is not { Members.Count: > 0 } frame || item.Edited is null ||
                    string.IsNullOrEmpty(item.Topology) || string.IsNullOrEmpty(frame.Mode) || string.IsNullOrEmpty(frame.Screen) ||
                    !layout.WidgetTopologyLayouts.TryGetValue(item.Topology, out var profile) ||
                    profile?.Surfaces is null || profile.Monitors is null ||
                    !profile.Monitors.Any(m => m?.StableId == frame.Screen) ||
                    !ArrangementPlanner.Valid(frame, 1, checkPixels: false) ||
                    !ArrangementPlanner.HasOverlap(frame.Members.Values) ||
                    !frame.Members.Keys.Any(id => item.Edited.GetValueOrDefault(id).HasValue) ||
                    frame.Members.Keys.Any(id => !item.Edited.TryGetValue(id, out var saved) ||
                        !profile.Surfaces.TryGetValue(id, out var live) || live is null || live.AuthoredAtUtc != saved) ||
                    profile.Arrangements?.Any(f => f?.Screen == frame.Screen && f.Mode == frame.Mode) == true ||
                    !seen.Add((item.Topology, frame.Screen, frame.Mode)))
                    continue;
                restore.Add((profile, frame));
            }
            if (restore.Count == 0) return false;
            foreach (var (profile, frame) in restore)
                (profile.Arrangements ??= []).Add(frame);
            layout.AdaptiveDisplayLayout = true;
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetLayout] Ignoring unusable placement backup: {ex.Message}");
            return false;
        }
    }
}
