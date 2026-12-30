using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private readonly HashSet<string> _waitingForDisplay = new(StringComparer.Ordinal);
    private bool _allHiddenByUser;
    private bool _screenRevealHintShown;
    private bool _disconnectPending;
    private long _lastScreenHint;
    private int _hiddenOnDisconnectedScreens;
    internal int HiddenOnDisconnectedScreens => Volatile.Read(ref _hiddenOnDisconnectedScreens);

    internal void RefreshDisconnectedCount()
    {
        if (_waitingForDisplay.Count != 0 || HiddenOnDisconnectedScreens != 0) UpdateHiddenCount();
    }
    internal Action? OpenDisplayRecovery { get; set; }

    private void InitializeDisplayPresence()
    {
        var settings = _settingsService.Settings;
        ScreenPresence.Observe(settings, WidgetScreenCatalog.Capture().Select(m => m.StableId));
        foreach (var w in ScreenPresence.ManagedHosts(settings))
            if (ScreenPresence.Hidden(settings, w)) _waitingForDisplay.Add(w.Id);
        UpdateHiddenCount();
        _disconnectPending = false;
    }

    // Called as soon as a display disappears, before the topology grace
    // period expires. Restoring an HWND is deferred until the layout settles.
    internal void SuspendDisconnectedWindows(bool refresh = true)
    {
        var settings = _settingsService.Settings;
        if (_waitingForDisplay.Count == 0 && !settings.WidgetLayout.Widgets.Any(w => w.OnlyOnBoundScreen) &&
            !settings.WidgetLayout.WidgetGroups.Any(g => g.OnlyOnBoundScreen))
        {
            if (HiddenOnDisconnectedScreens != 0) UpdateHiddenCount();
            return;
        }
        if (refresh)
        {
            var screens = WidgetScreenCatalog.Capture();
            if (screens.Count == 0) return;
            ScreenPresence.Observe(settings,screens.Select(m => m.StableId));
        }
        foreach (var host in GetLoadedDesktopWindows())
        {
            if (!ScreenPresence.Hidden(settings,host.Config)) continue;
            if (host is ContentWidgetWindow window && (host.Visible || window.IsTrayShowAnimationInFlight))
                window.HideForDisconnectedDisplay();
        }
        foreach (var w in ScreenPresence.ManagedHosts(settings))
            if (ScreenPresence.Hidden(settings,w) && _waitingForDisplay.Add(w.Id))
                _disconnectPending = true;
        UpdateHiddenCount();
    }

    private int UpdateHiddenCount()
    {
        var settings = _settingsService.Settings;
        int count = ScreenPresence.Count(settings);
        int previous = Interlocked.Exchange(ref _hiddenOnDisconnectedScreens,count);
        if (previous != count)
        {
            if (count == 0) _screenRevealHintShown = false;
            NotifyScreenHomeChangedAction?.Invoke();
        }
        return count;
    }

    private async Task FinishDisplayPresenceAsync(string reason)
    {
        var settings = _settingsService.Settings;
        foreach (string id in _waitingForDisplay.ToArray())
        {
            var widget = FindConfig(id);
            if (widget is not null && ScreenPresence.Hidden(settings,widget)) continue;
            _waitingForDisplay.Remove(id);
            if (widget is null || _startupHiddenSessionActive || _allHiddenByUser ||
                !ScreenPresence.ShouldReturn(settings,widget) || !IsSessionCandidate(widget)) continue;
            try { await ShowWidgetAsync(id, autoRestoreOnReveal: false); }
            catch (Exception ex) { App.Log($"[Displays] Restore after reconnect failed: {ex.Message}"); }
        }

        int count = UpdateHiddenCount();
        bool pending = _disconnectPending;
        _disconnectPending = false;
        if (!DisplayHintPolicy.FirstDisconnect(reason, count, pending, _allHiddenByUser || _startupHiddenSessionActive)) return;
        TryDisplayHint(count, firstDisconnect: true, allMissing: false);
    }

    private void OnRequestedDisplayReveal()
    {
        _allHiddenByUser = false;
        SuspendDisconnectedWindows();
        var settings = _settingsService.Settings;
        // An explicit show request restores user visibility intent without
        // overriding screen eligibility. It does not start hidden windows.
        foreach (var w in ScreenPresence.ManagedHosts(settings))
        {
            if (!ScreenPresence.Hidden(settings,w)) continue;
            w.IsVisible = true;
            SetWidgetGroupVisibility(w, true, false);
        }
        int count = UpdateHiddenCount();
        if (count == 0) return;
        bool allMissing = !settings.WidgetLayout.Widgets.Any(IsSessionCandidate);
        if (DisplayHintPolicy.ExplicitReveal(count,allMissing,_screenRevealHintShown))
            _screenRevealHintShown |= TryDisplayHint(count, false, allMissing);
    }

    private bool TryDisplayHint(int count, bool firstDisconnect, bool allMissing)
    {
        if (OpenDisplayRecovery is null ||
            !DisplayHintPolicy.CanShow(Win32Helper.IsFullscreenAppActive(),_lastScreenHint,Environment.TickCount64)) return false;
        var message = _localizationService.Format(allMissing ? "DisplayScope.AllHidden" :
            firstDisconnect ? "DisplayScope.First" : "DisplayScope.StillHidden", count);
        bool shown = DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
            firstDisconnect ? "display-scope-first" : "display-scope-reveal", message,
            Priority: DesktopToastPriority.ContextualGuide, ActionButtonText: _localizationService.T("DisplayScope.View"),
            OnActionAsync: () => { OpenDisplayRecovery?.Invoke(); return Task.CompletedTask; },
            PersistOnceOnShow: firstDisconnect),_settingsService);
        if (shown) _lastScreenHint = Environment.TickCount64;
        return shown;
    }

    private async Task RefreshDisplayRulesAsync()
    {
        SuspendDisconnectedWindows();
        await RecalibrateDisplayLayoutAsync();
        await FinishDisplayPresenceAsync("rule");
        NotifyScreenHomeChangedAction?.Invoke();
    }

    private void OfferDisplayUndo(WidgetMoveAllUndoToken snapshot)
    {
        if (snapshot.Surfaces.Count == 0) return;
        var previous = snapshot.Surfaces[0];
        // Drag-end already updated the live config. The pre-gesture entry
        // still contains the original physical rectangle and compact anchor.
        if (snapshot.ActiveProfileEntries?.GetValueOrDefault(previous.SurfaceId) is { } saved)
            snapshot.Surfaces[0] = previous with
            {
                X=saved.X,Y=saved.Y,Width=saved.Width,Height=saved.Height,
                Anchor=saved.PositionAnchor,MarginX=saved.PositionMarginX,MarginY=saved.PositionMarginY,
                MonitorKey=saved.PositionMonitorKey,MonitorDeviceName=saved.PositionMonitorDeviceName,
                MonitorStableId=saved.PositionMonitorStableId,MonitorWasPrimary=saved.PositionMonitorWasPrimary,
                Compact=saved.CompactPlacement,CompactWidth=saved.CompactWidth
            };
        snapshot.PlacementVersion = _placementGeneration;
        DesktopToastHudService.Shared.TryShow(new DesktopToastRequest("display-rule-moved",
            _localizationService.T("DisplayScope.Updated"), Priority:DesktopToastPriority.ContextualGuide,
            ActionButtonText:_localizationService.T("DisplayScope.Undo"),
            OnActionAsync:() => UndoMoveAllWidgetSurfacesAsync(snapshot)),_settingsService);
    }

    private WidgetMoveAllUndoToken? _lastDisplayEdit;
    private long _displayEditSerial;

    internal async Task<DisplayRuleState> DisplayRuleAsync(DisplayRuleChange request)
    {
        var settings = _settingsService.Settings;
        long undo = 0;
        if (request.Action == DisplayRuleAction.Query) RefreshDisconnectedCount();
        if (request.Action == DisplayRuleAction.Locate)
        {
            var widget = FindConfig(request.WidgetId ?? "") ?? throw new InvalidOperationException("Widget unavailable");
            string id = WidgetGroupSettings.FindByMember(settings, widget.Id)?.ActiveMemberId ?? widget.Id;
            if (FindConfig(id) is not { } active || !IsSessionCandidate(active) ||
                _sessionManager.IsInteractionActive || ScreenPresence.Hidden(settings, active))
                throw new InvalidOperationException("Widget cannot be revealed");

            // Reuse the temporary single-window raise and its auto-restore timer.
            // A visible host needs no topology restore, rebind or group switch.
            if (GetLoadedWindow(id)?.Visible != true &&
                !await ShowWidgetAsync(id, reveal: false, autoRestoreOnReveal: false))
                throw new InvalidOperationException("Widget unavailable");
            if (GetLoadedWindow(id) is not ContentWidgetWindow { IsClosing: false } window ||
                !IsSessionCandidate(active) || ScreenPresence.Hidden(settings, active))
                throw new InvalidOperationException("Widget unavailable");
            window.RevealFromTray(autoRestore: true);
            // The locator's own timer now owns this window. An older startup
            // batch may still settle, but must not lower the target early.
            _temporaryRaiseLease = WidgetTemporaryRaiseLeasePolicy.Forget(_temporaryRaiseLease, window.WindowHandle);
            if (WidgetAnimationSettings.NormalizeEffect(settings.WidgetShell.WidgetAnimationEffect)
                != SettingsService.WidgetAnimationEffectNone)
                window.EmphasizeNewPlacement();
        }
        else if (request.Action == DisplayRuleAction.Undo)
        {
            if (!long.TryParse(request.Target, out var token) || token != _displayEditSerial ||
                _lastDisplayEdit is not { } snapshot || !await UndoMoveAllWidgetSurfacesAsync(snapshot))
                throw new InvalidOperationException("Layout changed");
            _lastDisplayEdit = null;
        }
        else if (request.Action != DisplayRuleAction.Query)
        {
            var widget = FindConfig(request.WidgetId ?? "") ?? throw new InvalidOperationException("Widget unavailable");
            var group = WidgetGroupSettings.FindByMember(settings, widget.Id);
            var home = group is null ? widget.BoundScreenId : group.BoundScreenId;
            if (!string.Equals(home, request.Home, StringComparison.OrdinalIgnoreCase) ||
                LayoutParticipation.InactiveReason(settings, widget) is not null ||
                _sessionManager.IsInteractionActive) throw new InvalidOperationException("Display placement changed");
            var screens = WidgetScreenCatalog.Capture();
            if (screens.Count == 0) throw new InvalidOperationException("Display unavailable");
            ScreenPresence.Observe(settings,screens.Select(m => m.StableId));
            var before = CaptureDisplayUndo(widget.Id);
            if (request.Action == DisplayRuleAction.Place)
            {
                if (request.Target is not null && (WidgetScreenCatalog.TryFindScreen(screens, request.Target) is null ||
                    !ScreenPresence.Reliable(request.Target))) throw new InvalidOperationException("Target unavailable");
                await ApplyScreenBindingAsync(widget.Id, request.Target is null ? WidgetScreenBindingMode.FollowPrimary :
                    WidgetScreenBindingMode.Pinned, request.Target);
            }
            else
            {
                bool connected = WidgetScreenCatalog.TryFindScreen(screens,home) is not null;
                bool only = ScreenPresence.RestrictedHome(settings,widget) is not null;
                bool temporary = request.Action == DisplayRuleAction.ShowTemporarily;
                if (request.Action == DisplayRuleAction.Restrict)
                {
                    if (!connected || !ScreenPresence.Reliable(home) ||
                        Win32Helper.GetSystemMetrics(Win32Helper.SM_REMOTESESSION) != 0)
                        throw new InvalidOperationException("Display unavailable");
                }
                else if (!only || (request.Action != DisplayRuleAction.Clear &&
                    (connected || request.Action is not (DisplayRuleAction.ShowTemporarily or DisplayRuleAction.EndTemporary))))
                    throw new InvalidOperationException("Display rule changed");

                _settingsService.MutateGraphUnderLock(() =>
                    ScreenPresence.Set(settings,widget,request.Action != DisplayRuleAction.Clear, temporary));
                _placementGeneration++;
                SuspendDisconnectedWindows(false);
                if (request.Action is DisplayRuleAction.Restrict or DisplayRuleAction.Clear)
                    await _settingsService.SaveAsync();
                string activeId = group?.ActiveMemberId ?? widget.Id;
                if (temporary) _waitingForDisplay.Remove(activeId);
                await RefreshDisplayRulesAsync();
                if (temporary)
                    await ShowWidgetAsync(activeId, autoRestoreOnReveal: false);
            }
            if (request.Action is DisplayRuleAction.Place or DisplayRuleAction.Restrict or DisplayRuleAction.Clear)
            {
                before.PlacementVersion = _placementGeneration;
                _lastDisplayEdit = before;
                undo = ++_displayEditSerial;
            }
        }
        var hidden = ScreenPresence.ManagedHosts(settings).Where(w => ScreenPresence.Hidden(settings,w) &&
            ScreenPresence.ShouldReturn(settings,w)).Select(w => w.Id).ToArray();
        return new(ScreenPresence.TemporaryIds(settings),hidden, Undo: undo);
    }
}
