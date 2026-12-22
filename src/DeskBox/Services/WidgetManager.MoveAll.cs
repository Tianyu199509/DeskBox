using DeskBox.Models;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// Undo snapshot for "把所有格子移到这里" (spec 5.9): every surface's mode,
/// home id, geometry fields, and deep copy of its active-profile entry.
/// </summary>
public sealed class WidgetMoveAllUndoToken
{
    /// <summary>
    /// Set only on tokens minted by the remote settings-host facade: the
    /// main-process registry id the host must send back to undo. Null for
    /// ordinary in-process tokens.
    /// </summary>
    public long? IpcHandleId { get; init; }

    internal sealed record SurfaceSnapshot(
        string SurfaceId,
        string ApplyWidgetId,
        WidgetScreenBindingMode Mode,
        string? BoundScreenId,
        string? BoundScreenLabel,
        string? DisconnectCollapsedForScreenId,
        DateTimeOffset? LastUserPlacementUtc,
        string? LastUserPlacementTopologyKey,
        double X, double Y,
        string? Anchor,
        double MarginX, double MarginY,
        string? MonitorKey,
        string? MonitorDeviceName,
        string? MonitorStableId,
        bool? MonitorWasPrimary,
        double Width, double Height, bool Only, WidgetCompactPlacement? Compact, double? CompactWidth,
        bool Collapsed, bool Visible);

    internal List<SurfaceSnapshot> Surfaces { get; } = [];
    internal Dictionary<string, WidgetSurfaceLayoutProfile>? ActiveProfileEntries { get; set; }
    internal string? ActiveProfileKey { get; set; }
    internal List<DisplayArrangement>? Frames { get; set; }
    internal List<ColumnHeightReference>? Columns { get; set; }
    internal string[] Temporary { get; set; } = [];
    internal string? Signature { get; set; }

    /// <summary>
    /// Placement generation captured when the move-all ran (H3): undo refuses
    /// to restore once any later placement/binding change invalidated it.
    /// </summary>
    internal long PlacementVersion { get; set; }

    /// <summary>
    /// Whether the batch's single trailing persistence (one physical save for
    /// the whole move) succeeded. False means every in-memory binding is
    /// applied and undo still works, but nothing reached disk — callers
    /// surface that as an error without discarding the batch result.
    /// </summary>
    internal bool Persisted { get; set; }
}

public sealed partial class WidgetManager
{
    /// <summary>
    /// "把所有格子移到这里" (spec 5.9): one-shot move of every surface
    /// (widgets, groups, hidden, lazy, FollowPrimary) to the named display,
    /// with an undo token restoring mode/home/geometry/entries verbatim.
    /// Returns the moved count and the token.
    /// </summary>
    public async Task<(int MovedCount, WidgetMoveAllUndoToken Token)> MoveAllWidgetSurfacesToDisplayAsync(
        string displayStableId)
    {
        if (string.IsNullOrWhiteSpace(displayStableId))
        {
            return (0, new WidgetMoveAllUndoToken());
        }

        var token = CaptureDisplayUndo();
        // 2. Move every surface onto the display. Each binding is applied to
        // memory and live windows only; the batch persists once below.
        int moved = 0;
        foreach (WidgetMoveAllUndoToken.SurfaceSnapshot snapshot in token.Surfaces)
        {
            await ApplyScreenBindingAsync(
                snapshot.ApplyWidgetId,
                WidgetScreenBindingMode.Pinned,
                displayStableId,
                persistImmediately: false);
            moved++;
        }

        // H3: the move itself advanced the generation once per changed
        // surface; re-baseline so only LATER placement changes invalidate
        // the token. The batch runs on the UI thread with the triggering
        // button disabled, so a user drag interleaving between surfaces is
        // accepted as part of the move.
        token.PlacementVersion = _placementGeneration;

        // 3. Single transactional persistence for the whole batch (was: one
        // save per surface inside ApplyScreenBindingAsync → N physical saves
        // and N SettingsChanged notifications). The checked save reports
        // whether the batch actually reached disk; on failure the in-memory
        // bindings above are still applied and the undo token stays valid.
        SuspendDisconnectedWindows();
        token.Persisted = await _settingsService.SaveCheckedAsync();

        return (moved, token);
    }

    private WidgetMoveAllUndoToken CaptureDisplayUndo(string? onlyId = null)
    {
        var token = new WidgetMoveAllUndoToken
        {
            PlacementVersion = _placementGeneration,
            Signature = DisplayAreaWatcherService.CaptureCurrentSignature(),
            Temporary = ScreenPresence.TemporaryIds(_settingsService.Settings),
        };
        var settings = _settingsService.Settings;

        // 1. Snapshot: surface fields + deep copy of active-profile entries.
        string? activeKey = settings.ActiveWidgetTopologyKey;
        token.ActiveProfileKey = activeKey;
        if (!string.IsNullOrWhiteSpace(activeKey) &&
            settings.WidgetTopologyLayouts.TryGetValue(activeKey, out var activeProfile))
        {
            token.Frames = activeProfile.Arrangements?.Select(frame => frame with
                { Members = new(frame.Members, StringComparer.Ordinal) }).ToList();
            token.Columns = activeProfile.ColumnHeights?.Select(c => c with { Members = [.. c.Members] }).ToList();
            token.ActiveProfileEntries = activeProfile.Surfaces.ToDictionary(
                pair => pair.Key,
                pair => CloneLayoutShallow(pair.Value),
                StringComparer.Ordinal);
        }

        foreach (var config in ScreenPresence.ManagedHosts(settings))
        {
            WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(settings,config.Id);
            string surfaceId = group?.SurfaceId ?? config.Id;
            if (onlyId is null && ScreenPresence.Hidden(settings,config)) continue;
            if (onlyId is not null && config.Id != onlyId && group?.MemberIds.Contains(onlyId) != true) continue;
            token.Surfaces.Add(new WidgetMoveAllUndoToken.SurfaceSnapshot(
                surfaceId,
                config.Id,
                group?.ScreenBindingMode ?? config.ScreenBindingMode,
                group?.BoundScreenId ?? config.BoundScreenId,
                group?.BoundScreenLabel ?? config.BoundScreenLabel,
                group?.DisconnectCollapsedForScreenId ?? config.DisconnectCollapsedForScreenId,
                group?.LastUserPlacementUtc ?? config.LastUserPlacementUtc,
                group?.LastUserPlacementTopologyKey ?? config.LastUserPlacementTopologyKey,
                group?.X ?? config.X,
                group?.Y ?? config.Y,
                group?.PositionAnchor ?? config.PositionAnchor,
                group?.PositionMarginX ?? config.PositionMarginX,
                group?.PositionMarginY ?? config.PositionMarginY,
                group?.PositionMonitorKey ?? config.PositionMonitorKey,
                group?.PositionMonitorDeviceName ?? config.PositionMonitorDeviceName,
                group?.PositionMonitorStableId ?? config.PositionMonitorStableId,
                group?.PositionMonitorWasPrimary ?? config.PositionMonitorWasPrimary,
                group?.Width ?? config.Width,
                group?.Height ?? config.Height,
                group?.OnlyOnBoundScreen ?? config.OnlyOnBoundScreen,
                WidgetTopologyLayoutService.CloneCompactPlacement(group is null ? config.CompactPlacement : group.CompactPlacement),
                group is null ? config.CompactWidth : group.CompactWidth,
                group?.IsCollapsed ?? config.IsCollapsed, group?.IsVisible ?? config.IsVisible));
        }

        return token;
    }

    /// <summary>
    /// Restores every snapshot field and the active-profile entries, then
    /// recomputes actual positions for all loaded windows (spec 5.9).
    /// Returns false without touching anything when a placement change after
    /// the move invalidated the token (H3).
    /// </summary>
    public async Task<bool> UndoMoveAllWidgetSurfacesAsync(WidgetMoveAllUndoToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.PlacementVersion != _placementGeneration ||
            token.ActiveProfileKey != _settingsService.Settings.WidgetLayout.ActiveWidgetTopologyKey ||
            token.Signature != DisplayAreaWatcherService.CaptureCurrentSignature())
        {
            return false;
        }

        var settings = _settingsService.Settings;

        foreach (WidgetMoveAllUndoToken.SurfaceSnapshot snapshot in token.Surfaces)
        {
            WidgetConfig? config = FindConfig(snapshot.ApplyWidgetId);
            if (config is null)
            {
                continue;
            }

            WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(settings, config.Id);
            if (group is not null)
            {
                group.OnlyOnBoundScreen = snapshot.Only;
                group.CompactPlacement = WidgetTopologyLayoutService.CloneCompactPlacement(snapshot.Compact);
                group.CompactWidth = snapshot.CompactWidth;
                group.IsCollapsed = snapshot.Collapsed;
                group.ScreenBindingMode = snapshot.Mode;
                group.BoundScreenId = snapshot.BoundScreenId;
                group.BoundScreenLabel = snapshot.BoundScreenLabel;
                group.DisconnectCollapsedForScreenId = snapshot.DisconnectCollapsedForScreenId;
                group.LastUserPlacementUtc = snapshot.LastUserPlacementUtc;
                group.LastUserPlacementTopologyKey = snapshot.LastUserPlacementTopologyKey;
                group.X = snapshot.X;
                group.Y = snapshot.Y;
                group.PositionAnchor = snapshot.Anchor;
                group.PositionMarginX = snapshot.MarginX;
                group.PositionMarginY = snapshot.MarginY;
                group.PositionMonitorKey = snapshot.MonitorKey;
                group.PositionMonitorDeviceName = snapshot.MonitorDeviceName;
                group.PositionMonitorStableId = snapshot.MonitorStableId;
                group.PositionMonitorWasPrimary = snapshot.MonitorWasPrimary;
                group.Width = snapshot.Width;
                group.Height = snapshot.Height;
            }

            config.OnlyOnBoundScreen = snapshot.Only;
            config.CompactPlacement = WidgetTopologyLayoutService.CloneCompactPlacement(snapshot.Compact);
            config.CompactWidth = snapshot.CompactWidth;
            config.IsCollapsed = snapshot.Collapsed;
            config.ScreenBindingMode = snapshot.Mode;
            config.BoundScreenId = snapshot.BoundScreenId;
            config.BoundScreenLabel = snapshot.BoundScreenLabel;
            config.DisconnectCollapsedForScreenId = snapshot.DisconnectCollapsedForScreenId;
            config.LastUserPlacementUtc = snapshot.LastUserPlacementUtc;
            config.LastUserPlacementTopologyKey = snapshot.LastUserPlacementTopologyKey;
            config.X = snapshot.X;
            config.Y = snapshot.Y;
            config.PositionAnchor = snapshot.Anchor;
            config.PositionMarginX = snapshot.MarginX;
            config.PositionMarginY = snapshot.MarginY;
            config.PositionMonitorKey = snapshot.MonitorKey;
            config.PositionMonitorDeviceName = snapshot.MonitorDeviceName;
            config.PositionMonitorStableId = snapshot.MonitorStableId;
            config.PositionMonitorWasPrimary = snapshot.MonitorWasPrimary;
            config.Width = snapshot.Width;
            config.Height = snapshot.Height;
            if (group is not null) ApplyGroupLayoutToMembers(group);
            _settingsService.UpdateWidget(config, notifySubscribers: false);
        }

        // Restore the active-profile entries last (deep copies).
        if (token.ActiveProfileKey is not null &&
            settings.WidgetTopologyLayouts.TryGetValue(token.ActiveProfileKey, out var profile))
        {
            profile.Arrangements = token.Frames;
            profile.ColumnHeights = token.Columns;
            foreach (var saved in token.Surfaces)
                if (token.ActiveProfileEntries?.ContainsKey(saved.SurfaceId) != true) profile.Surfaces.Remove(saved.SurfaceId);
            foreach ((string surfaceId, WidgetSurfaceLayoutProfile entry) in
                     token.ActiveProfileEntries ?? [])
            {
                profile.Surfaces[surfaceId] = CloneLayoutShallow(entry);
            }
        }

        _placementGeneration++;
        ScreenPresence.Observe(settings,WidgetScreenCatalog.Capture().Select(screen=>screen.StableId),token.Temporary);
        SuspendDisconnectedWindows(false);
        await _settingsService.SaveAsync();
        RepositionAllLoadedWindows();
        await FinishDisplayPresenceAsync("undo");
        NotifyScreenHomeChangedAction?.Invoke();
        return true;
    }

    /// <summary>
    /// Single-surface move (spec 5.10) — semantic wrapper over
    /// ApplyScreenBindingAsync for menu/settings callers.
    /// </summary>
    /// <summary>
    /// Manually recalibrates active display topology layout and repositions all
    /// loaded widget windows onto their resolved bounds for the current topology.
    /// </summary>
    public async Task<int> RecalibrateDisplayLayoutAsync()
    {
        int surfaceCount = 0;
        _settingsService.MutateGraphUnderLock(() =>
        {
            var settings = _settingsService.Settings;
            _ = _topologyLayoutService.RecalibrateCurrentTopology(settings);
            surfaceCount = EnumerateLayoutSurfaces(settings).Count();
        });

        RepositionAllLoadedWindows();
        ReportAdaptiveLayoutLimit();
        await Task.Yield();
        ApplyDisconnectCollapsePolicy(
            DeskBox.Platform.Win32Helper.GetMonitorWorkAreaInfos()
                .Select(area => string.IsNullOrWhiteSpace(area.StableId)
                    ? DeskBox.Platform.Win32Helper.ResolveStableMonitorId(area.DeviceName)
                    : area.StableId)
                .ToList());
        ScheduleCapsuleArrangementConsistencyCheck("manual-display-recalibrate");
        _settingsService.SaveDebounced(notifySubscribers: false);
        NotifyScreenHomeChangedAction?.Invoke();
        return surfaceCount;
    }

    public Task MoveSurfaceToDisplayAsync(string widgetId, string displayStableId) =>
        ApplyScreenBindingAsync(widgetId, WidgetScreenBindingMode.Pinned, displayStableId);

    /// <summary>
    /// "始终在主显示器" toggle (spec 5.10): on → FollowPrimary; off → Pinned to
    /// the display the surface currently sits on (no move).
    /// </summary>
    public async Task SetFollowPrimaryAsync(string widgetId, bool on)
    {
        if (on)
        {
            await ApplyScreenBindingAsync(widgetId, WidgetScreenBindingMode.FollowPrimary, null);
            return;
        }

        if (FindConfig(widgetId) is not { } config)
        {
            return;
        }

        var screens = WidgetScreenCatalog.Capture();
        Windows.Graphics.PointInt32 point = new(
            (int)Math.Round(config.X),
            (int)Math.Round(config.Y));
        WidgetScreenInfo? current = WidgetScreenCatalog.FindScreenForPoint(screens, point);
        await ApplyScreenBindingAsync(
            widgetId,
            WidgetScreenBindingMode.Pinned,
            current?.StableId);
    }

    /// <summary>
    /// Collapse-on-disconnect (spec 5.7): when the setting is
    /// CollapseToCapsule and a surface's home display left the new topology,
    /// collapse it non-persistently and stamp the marker; when the home
    /// returns and the surface is still system-collapsed, expand it.
    /// Called at the end of every topology activation.
    /// </summary>
    public void ApplyDisconnectCollapsePolicy(IReadOnlyCollection<string> currentDisplayIds)
    {
        bool legacyCollapse = SettingsService.NormalizeWidgetDisplayDisconnectBehavior(
            _settingsService.Settings.WidgetDisplayDisconnectBehavior) ==
            SettingsService.WidgetDisplayDisconnectCollapseToCapsule;

        var settings = _settingsService.Settings;
        bool HomeOnline(string? homeId) =>
            homeId is not null &&
            !DisplayPlacementResolver.IsDegenerateIdentity(homeId) &&
            currentDisplayIds.Any(id => string.Equals(id.Trim(), homeId.Trim(), StringComparison.OrdinalIgnoreCase));

        // Materialize first: SetSurfaceCollapsed updates the enumerated
        // widgets (UpdateWidget) and triggers debounced saves whose background
        // pass can normalize the Widgets list — a lazy enumeration would race
        // those mutations.
        var surfaces = EnumerateLayoutSurfaces(settings).ToList();
        foreach ((string surfaceId, WidgetConfig config, WidgetGroupConfig? group) in surfaces)
        {
            string? homeId = group?.BoundScreenId ?? config.BoundScreenId;
            if (ScreenPresence.RestrictedHome(settings,config) is not null) continue;
            string? marker = group?.DisconnectCollapsedForScreenId ?? config.DisconnectCollapsedForScreenId;
            bool visible = group?.IsVisible ?? config.IsVisible;
            bool collapsed = group?.IsCollapsed ?? config.IsCollapsed;

            if (marker is not null)
            {
                if (!HomeOnline(marker))
                {
                    continue;
                }

                // Home display returned (S23): a surface still system-collapsed
                // expands again; one the user already expanded manually just
                // clears its stale marker.
                SetSurfaceCollapsed(config, group, collapsed: false, marker: null);
            }
            else if (!collapsed && visible && !HomeOnline(homeId) && HomeIdUsable(homeId) &&
                (legacyCollapse || _topologyLayoutService.CrowdedVisitors.Contains(surfaceId)))
            {
                // Home display just left: collapse non-persistently.
                SetSurfaceCollapsed(config, group, collapsed: true, marker: homeId);
            }
        }
    }

    /// <summary>
    /// Clears a disconnect-collapse marker after a MANUAL expand/collapse
    /// (spec 5.7 / S23): once the user touched the surface during the
    /// disconnect, reconnect must not auto-expand it. Mirrors the group
    /// resolution of <see cref="SetSurfaceCollapsed"/>; persistence is left
    /// to the caller's save.
    /// </summary>
    public void ClearDisconnectCollapseMarker(WidgetConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var settings = _settingsService.Settings;
        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(settings, config.Id);
        if (group is null)
        {
            if (config.DisconnectCollapsedForScreenId is not null)
            {
                config.DisconnectCollapsedForScreenId = null;
                _settingsService.UpdateWidget(config, notifySubscribers: false);
            }

            return;
        }

        if (group.DisconnectCollapsedForScreenId is not null)
        {
            group.DisconnectCollapsedForScreenId = null;
        }

        foreach (string memberId in group.MemberIds)
        {
            if (FindConfig(memberId) is { } member &&
                member.DisconnectCollapsedForScreenId is not null)
            {
                member.DisconnectCollapsedForScreenId = null;
                _settingsService.UpdateWidget(member, notifySubscribers: false);
            }
        }
    }

    private void SetSurfaceCollapsed(
        WidgetConfig config,
        WidgetGroupConfig? group,
        bool collapsed,
        string? marker)
    {
        if (group is not null)
        {
            group.IsCollapsed = collapsed;
            group.DisconnectCollapsedForScreenId = marker;
            foreach (string memberId in group.MemberIds)
            {
                if (FindConfig(memberId) is { } member)
                {
                    member.IsCollapsed = collapsed;
                    member.DisconnectCollapsedForScreenId = marker;
                    _settingsService.UpdateWidget(member, notifySubscribers: false);
                }
            }
        }
        else
        {
            config.IsCollapsed = collapsed;
            config.DisconnectCollapsedForScreenId = marker;
            _settingsService.UpdateWidget(config, notifySubscribers: false);
        }

        // Resolve the owning group once (L7): the host window's identity may
        // be any member of the surface, not just the representative config.
        WidgetGroupConfig? ownerGroup = WidgetGroupSettings.FindByMember(
            _settingsService.Settings,
            config.Id);

        // Apply to the live window when present (H4): drive the real host
        // window into the requested compact state so a disconnect collapse —
        // and the expand when the home display returns — is visible at once.
        foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
        {
            if (window.Identity.WidgetId is not { } id ||
                (!string.Equals(id, config.Id, StringComparison.Ordinal) &&
                 (ownerGroup is null || !ownerGroup.MemberIds.Contains(id))))
            {
                continue;
            }

            try
            {
                window.RequestCompactState(collapsed, animate: false);
            }
            catch (Exception ex)
            {
                App.Log($"[ScreenHome] Disconnect-collapse window state request failed: {ex.Message}");
            }

            try
            {
                window.RestoreBoundsForCurrentTopology();
            }
            catch (Exception ex)
            {
                App.Log($"[ScreenHome] Disconnect-collapse reposition failed: {ex.Message}");
            }

            break;
        }
    }

    private static bool HomeIdUsable(string? homeId) =>
        !string.IsNullOrWhiteSpace(homeId) &&
        !DisplayPlacementResolver.IsDegenerateIdentity(homeId);

    private void RepositionAllLoadedWindows()
    {
        long generation = DateTimeOffset.UtcNow.UtcTicks;
        IReadOnlyList<IDesktopWidgetWindow> windows = GetLoadedDesktopWindows();
        foreach (IDesktopWidgetWindow window in windows)
        {
            window.BeginDisplayTopologyTransition(generation);
        }

        try
        {
            foreach (IDesktopWidgetWindow window in windows)
            {
                try
                {
                    if (!ScreenPresence.Hidden(_settingsService.Settings,window.Config))
                        window.RestoreBoundsForCurrentTopology();
                }
                catch (Exception ex)
                {
                    App.Log($"[MoveAll] Undo reposition failed for '{window.Identity.WidgetId}': {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (IDesktopWidgetWindow window in windows)
            {
                window.EndDisplayTopologyTransition(generation);
            }
        }
    }

    internal IEnumerable<(string SurfaceId, WidgetConfig Config, WidgetGroupConfig? Group)> EnumerateLayoutSurfaces(
        AppSettings settings)
    {
        var grouped = new HashSet<string>(
            settings.WidgetGroups.SelectMany(group => group.MemberIds),
            StringComparer.Ordinal);
        foreach (WidgetConfig widget in settings.Widgets)
        {
            if (grouped.Contains(widget.Id) || !LayoutParticipation.Occupies(settings, widget))
            {
                continue;
            }

            yield return (widget.Id, widget, null);
        }

        foreach (WidgetGroupConfig group in settings.WidgetGroups)
        {
            WidgetConfig? representative = LayoutParticipation.Member(settings, group);
            if (representative is not null)
            {
                yield return (group.SurfaceId, representative, group);
            }
        }
    }

    private static WidgetSurfaceLayoutProfile CloneLayoutShallow(WidgetSurfaceLayoutProfile source) => new()
    {
        PositionMonitorStableId = source.PositionMonitorStableId,
        ScreenBindingMode = source.ScreenBindingMode,
        BoundScreenId = source.BoundScreenId,
        IsAuthoritative = source.IsAuthoritative,
        AuthoredAtUtc = source.AuthoredAtUtc,
        X = source.X,
        Y = source.Y,
        PositionAnchor = source.PositionAnchor,
        PositionMarginX = source.PositionMarginX,
        PositionMarginY = source.PositionMarginY,
        PositionMonitorKey = source.PositionMonitorKey,
        PositionMonitorDeviceName = source.PositionMonitorDeviceName,
        PositionMonitorWasPrimary = source.PositionMonitorWasPrimary,
        BoundsCoordinateVersion = source.BoundsCoordinateVersion,
        Width = source.Width,
        Height = source.Height,
        // Deep copy: WidgetCompactPlacement is a mutable class, and the
        // snapshot must not alias the live entry (later capsule drags would
        // otherwise mutate the undo token).
        CompactPlacement = source.CompactPlacement is { } compact
            ? new WidgetCompactPlacement
            {
                X = compact.X,
                Y = compact.Y,
                PositionAnchor = compact.PositionAnchor,
                PositionMarginX = compact.PositionMarginX,
                PositionMarginY = compact.PositionMarginY,
                PositionMonitorKey = compact.PositionMonitorKey,
                PositionMonitorDeviceName = compact.PositionMonitorDeviceName,
                PositionMonitorStableId = compact.PositionMonitorStableId,
                PositionMonitorWasPrimary = compact.PositionMonitorWasPrimary,
                BoundsCoordinateVersion = compact.BoundsCoordinateVersion,
            }
            : null,
        CompactWidth = source.CompactWidth,
        ManualHeightDips = source.ManualHeightDips,
        Reference = source.Reference?.Clone(),
        FrameReferences = DeskBox.Services.Display.WidgetFrameReferences.Clone(source.FrameReferences)
    };
}
