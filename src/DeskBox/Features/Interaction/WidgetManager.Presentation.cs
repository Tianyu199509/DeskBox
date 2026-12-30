using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>A raised batch authorizes only its members, until the next display command.</summary>
internal sealed class WidgetPresentation
{
    private readonly HashSet<IntPtr> _members = [];
    private readonly HashSet<IntPtr> _topMost = [];
    private long _revision;
    private long? _queuedExit;
    internal bool HasMembers => _members.Count != 0;
    internal bool IsGlobal { get; private set; }
    internal bool Contains(IntPtr handle) => _members.Contains(handle);
    internal bool OwnsPosition(IntPtr handle, bool raised, WidgetTemporaryRaiseLease temporary) =>
        (raised && Contains(handle)) || temporary.ActiveWindowHandles.Contains(handle);

    internal bool CanReturnFocusTo(IntPtr target, IntPtr closing, IntPtr foreground) =>
        !Yielded && closing != IntPtr.Zero && closing == foreground && target != closing && Contains(target);
    internal bool OwnsTopMost(IntPtr handle) => _topMost.Contains(handle);
    internal bool Yielded { get; private set; }
    internal long Revision => _revision;

    internal void Begin(IEnumerable<IntPtr> handles, bool global = false)
    {
        Advance();
        IsGlobal = global;
        _members.Clear();
        _members.UnionWith(handles.Where(static h => h != IntPtr.Zero));
        _topMost.IntersectWith(_members);
        Yielded = false;
    }

    internal void Advance()
    {
        _revision++;
        _queuedExit = null;
    }

    internal bool MayInherit(IntPtr handle, bool replacingRaisedSurface) =>
        IsGlobal || Contains(handle) || replacingRaisedSurface;

    internal void Join(IntPtr handle)
    {
        if (handle != IntPtr.Zero && _members.Add(handle)) Advance();
    }

    internal void Forget(IntPtr handle)
    {
        if (_members.Remove(handle)) Advance();
        _topMost.Remove(handle);
    }

    internal void RecordTopMost(IntPtr handle)
    {
        if (Contains(handle)) _topMost.Add(handle);
    }

    internal IEnumerable<IntPtr> Yield()
    {
        if (Yielded) return [];
        Yielded = true;
        return _topMost.ToArray();
    }

    internal void Resumed() => Yielded = false;

    internal long? RequestExit(bool blocked)
    {
        if (!HasMembers || blocked || _queuedExit.HasValue) return null;
        _queuedExit = _revision;
        return _revision;
    }

    internal bool ConsumeExit(long revision, bool blocked)
    {
        if (_queuedExit != revision) return false;
        _queuedExit = null;
        return !blocked && HasMembers && _revision == revision;
    }

    internal static bool CanSampleOutside(bool raised, bool switching, bool interactive,
        bool menu, bool suppressed) => raised && !switching && !interactive && !menu && !suppressed;
}

public sealed partial class WidgetManager
{
    private readonly WidgetPresentation _presentation = new();
    private bool _hideAfterOperation;
    // Do not queue a setting value. The user can undo a mode or scope
    // change while a modal prompt is still open. Compare the final values
    // to the last applied ones and track explicit refreshes separately.
    private bool _refreshAfterOperation;
    internal bool HasDeferredLayerWork =>
        _hideAfterOperation || _refreshAfterOperation || LayerSettingsChanged();

    private bool LayerChangeBlocked => BlocksOutsideDismiss ||
        _isTogglingWidgetsDesktopLayer || _trayVisibilityOperationGate.CurrentCount == 0;

    private bool BlocksOutsideDismiss => _sessionManager.HasExternalOperation ||
        ActiveDeskBoxDragRegistry.HasActivePointerDragSession;

    internal bool OwnsRaisedPosition(IntPtr handle) =>
        _presentation.OwnsPosition(handle, _widgetsRaisedFromTray, _temporaryRaiseLease);

    private bool DialogOwnsForeground =>
        _sessionManager.HasPendingDialog || ShellContextMenuProxy.IsMenuRoundInFlight;

    internal void NoteWidgetInput(IntPtr handle)
    {
        _presentation.Advance();
        Interlocked.Increment(ref _desktopInputRevision);
        if (_widgetsRaisedFromTray && _presentation.Contains(handle)) ResetOutsideInput();
    }

    private void ResetOutsideInput()
    {
        _lastMouseButtonsDown = Win32Helper.IsAnyMouseButtonDown();
        _outsideMousePressObserved = false;
        _quickRevealOutsideInteraction = QuickRevealOutsideInteractionState.CreateInitial(_lastMouseButtonsDown);
    }

    internal static WidgetInteraction? TrackWindowOperation(IntPtr origin, string reason, WidgetInteractionKind kind) =>
        App.Current?.WidgetManager?.BeginWidgetInteraction(reason, kind, origin);

    private ShellTransferInteraction BeginShellTransfer(IntPtr owner)
    {
        // Transfer admission can run on a worker. Never block an STA sink
        // on the dispatcher, and never let an old worker acquire a new display.
        long epoch = _sessionManager.Epoch;
        return new ShellTransferInteraction(UiDispatch.RunOrDefer, () =>
            !App.IsShuttingDown && epoch == _sessionManager.Epoch &&
            Win32Helper.IsWindowInCurrentProcess(owner) && Win32Helper.IsWindowVisible(owner)
                ? BeginWidgetInteraction("shell-transfer", WidgetInteractionKind.Shell, owner) : null);
    }

    private void OperationStarted(WidgetInteraction operation)
    {
        _presentation.Advance();
        if (operation.Kind == WidgetInteractionKind.Control) return;
        ResetOutsideInput();
        if (operation.Kind is WidgetInteractionKind.Shell or WidgetInteractionKind.Launch)
        {
            // Never do owner/Z-order work on an input or OLE callback stack.
            if (CallbackDepth.Depth == 0) YieldQuickReveal();
            else UiDispatch.PostAfterCallback(() =>
            {
                if (operation.IsCurrent) YieldQuickReveal();
            });
        }
    }

    private void YieldQuickReveal()
    {
        if (!_widgetsRaisedFromTray || !WidgetLayerService.UsesQuickRevealMode()) return;
        if (_presentation.Yielded) return;
        foreach (IntPtr window in _presentation.Yield())
        {
            if (Win32Helper.IsWindowInCurrentProcess(window))
                WidgetLayerService.YieldWindowForPrompt(window);
        }
        foreach (var (handle, record) in _raisedBandGuests.ToArray())
        {
            Win32Helper.GetWindowThreadProcessId(handle, out uint pid);
            if (record.OwnedLift && pid == record.ProcessId)
                WidgetLayerService.YieldWindowForPrompt(handle);
        }
    }

    private void HoldQuickReveal(IReadOnlyList<IntPtr> handles)
    {
        var managed = handles.Where(h => _presentation.Contains(h) &&
            Win32Helper.IsWindowInCurrentProcess(h) && Win32Helper.IsWindowVisible(h)).ToList();
        foreach (var handle in managed)
        {
            if (!Win32Helper.IsWindowTopMost(handle)) _presentation.RecordTopMost(handle);
        }
        WidgetLayerService.HoldGroupTopMostWithoutActivation(managed);
        _presentation.Resumed();
        HoldVisibleAuxiliaryWindowsAboveRaisedWidgets();
    }

    private static bool IsLivePeer(IDesktopWidgetWindow window) =>
        window.Visible && !window.IsTrayHideInputSuppressed && !window.IsHideAnimationRunning &&
        !window.IsTitleBarDragTransitionActive && window is not Views.WidgetWindowBase { IsClosing: true } &&
        WidgetLayerService.IsVisiblePeer(window.WindowHandle);

    // Re-read the current presentation after each handoff. A group may
    // have switched hosts or an expansion may have ended during animation.
    private List<IntPtr> GetRaisedPeerOrder(IntPtr preferred = default) =>
        GetWindowsInIdleHighestFirstOrder(GetLoadedDesktopWindows().Where(w =>
                _presentation.Contains(w.WindowHandle) && IsLivePeer(w)), preferred: preferred)
            .Select(w => w.WindowHandle).ToList();

    // After a shell dialog, focus may return to a stack or editor rather than
    // its widget. An arbitrary DeskBox window cannot resume this presentation.
    private void TryResumeQuickReveal(IntPtr foreground)
    {
        if (!_presentation.Yielded || DialogOwnsForeground || BlocksOutsideDismiss ||
            !WidgetLayerService.IsVisiblePeer(foreground)) return;
        var members = GetRaisedPeerOrder();
        bool popover = !members.Contains(foreground);
        if (popover && !_contentWidgets.Values.Any(w => members.Contains(w.WindowHandle) &&
            w.OwnsVisibleTransient(foreground))) return;
        if (Win32Helper.GetForegroundWindow() != foreground) return;
        HoldQuickReveal(members);
        if (popover && Win32Helper.GetForegroundWindow() == foreground &&
            WidgetLayerService.IsVisiblePeer(foreground) && Win32Helper.IsWindowTopMost(foreground))
            Win32Helper.SetWindowTopMost(foreground, showWindow: false);
    }

    private void FinishOperation(WidgetInteraction operation)
    {
        if (operation.Epoch != _sessionManager.Epoch || App.IsShuttingDown ||
            _sessionManager.HasExternalOperation) return;
        if (_isTogglingWidgetsDesktopLayer) return;
        if (HasDeferredLayerWork)
        {
            ApplyDeferredLayerSettings();
            return;
        }
        // A surface can finish disposal before XAML has initialized or
        // after its dispatcher has gone away. No focus or timer work then.
        if (_sessionManager.IsInteractionActive || App.UiDispatcherQueue is null ||
            App.Current is null) return;
        RetryDesktopReturns();
        if (_widgetsRaisedFromTray && WidgetLayerService.UsesQuickRevealMode())
        {
            IntPtr foreground = Win32Helper.GetForegroundWindow();
            TryResumeQuickReveal(foreground);
            // Neither cancellation nor a late completion can call SetForegroundWindow.
            // A real outside hand-off is resolved by the normal foreground monitor.
        }
        if (!_widgetsRaisedFromTray && !IsForegroundDeskBoxWindow())
            RestoreDynamicDesktop($"{operation.Reason}-interaction-ended");
        RestorePreferredPeerOrder();
        QueueIdleWidgetZOrderNormalization(operation.Reason);
        App.Current?.ReconcileQuiescenceWorkingSetTrimSchedule();
    }

    private async Task ReturnFromQuickRevealAsync(string mode)
    {
        try
        {
            await SetAllWidgetsVisibleAsync(true);
            if (!App.IsShuttingDown && _lastWidgetLayerMode == mode && !_widgetsRaisedFromTray)
                RefreshVisibleWidgetDesktopLayers("quick-reveal-exit");
        }
        catch (Exception ex) { App.Log($"[WidgetLayer] Quick reveal exit failed: {ex.Message}"); }
    }

    private void ApplyDeferredLayerSettings()
    {
        if (LayerChangeBlocked || App.IsShuttingDown) return;
        if (_hideAfterOperation)
        {
            _hideAfterOperation = false;
            _refreshAfterOperation = false;
            if (LayerSettingsChanged())
            {
                // Explicit hide wins over the implicit show on QuickReveal exit.
                ApplyWidgetLayerModeIfChanged(RefreshVisibleWidgetDesktopLayersCore, keepHidden: true);
            }
            _ = SetAllWidgetsVisibleAsync(false);
            return;
        }
        bool refresh = _refreshAfterOperation;
        _refreshAfterOperation = false;
        if (LayerSettingsChanged()) ApplyWidgetLayerModeIfChanged();
        else if (refresh) RefreshVisibleWidgetDesktopLayers("deferred-layer-setting");
    }

    private bool JoinTransitionWindow(IDesktopWidgetWindow window, bool replacingRaisedSurface)
    {
        if (!_widgetsRaisedFromTray) return replacingRaisedSurface;
        if (!_presentation.MayInherit(window.WindowHandle, replacingRaisedSurface)) return false;
        _presentation.Join(window.WindowHandle);
        ForgetDesktopReturn(window.WindowHandle);
        return true;
    }

    private void EndPresentation(string reason)
    {
        long ended = _trayRaiseBatchGeneration++;
        StopTrayLayerRestoreMonitor();
        foreach (var handle in _presentation.Yield())
        {
            if (Win32Helper.IsWindowInCurrentProcess(handle) && Win32Helper.IsWindowTopMost(handle))
                Win32Helper.ClearWindowTopMost(handle);
        }
        _presentation.Begin([]);
        SetWidgetsRaisedFromTray(false);
        SweepRaisedBandGuests(reason, ended);
    }
}
