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
    internal bool Contains(IntPtr handle) => _members.Contains(handle);
    internal bool OwnsTopMost(IntPtr handle) => _topMost.Contains(handle);
    internal bool Yielded { get; private set; }
    internal long Revision => _revision;

    internal void Begin(IEnumerable<IntPtr> handles)
    {
        Advance();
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
    private bool _refreshAfterOperation;

    private bool BlocksOutsideDismiss => _sessionManager.HasExternalOperation ||
        ActiveDeskBoxDragRegistry.HasActivePointerDragSession;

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
        foreach (IntPtr window in _presentation.Yield())
        {
            if (Win32Helper.IsWindowInCurrentProcess(window) && Win32Helper.IsWindowTopMost(window))
                Win32Helper.SetWindowPos(window, Win32Helper.HWND_NOTOPMOST, 0, 0, 0, 0,
                    Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE |
                    Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER);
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

    private void ResumeQuickReveal()
    {
        var members = GetWindowsInIdleHighestFirstOrder(GetLoadedDesktopWindows()
            .Where(w => w.Visible && _presentation.Contains(w.WindowHandle)));
        HoldQuickReveal(members.Select(w => w.WindowHandle).ToList());
    }

    private void FinishOperation(WidgetInteraction operation)
    {
        if (operation.Epoch != _sessionManager.Epoch || App.IsShuttingDown ||
            _sessionManager.HasExternalOperation) return;
        if (_hideAfterOperation)
        {
            _hideAfterOperation = false;
            _ = SetAllWidgetsVisibleAsync(false);
            return;
        }
        if (_refreshAfterOperation)
        {
            _refreshAfterOperation = false;
            if (LayerSettingsChanged())
                ApplyWidgetLayerModeIfChanged();
            else
                RefreshVisibleWidgetDesktopLayers("interaction-finished");
            return;
        }
        if (_sessionManager.IsInteractionActive) return;
        if (_widgetsRaisedFromTray && WidgetLayerService.UsesQuickRevealMode())
        {
            IntPtr foreground = Win32Helper.GetForegroundWindow();
            if (IsDeskBoxForegroundWindow(foreground) && _presentation.Yielded)
            {
                ResumeQuickReveal();
            }
            // Neither cancellation nor a late completion can call SetForegroundWindow.
            // A real outside hand-off is resolved by the normal foreground monitor.
        }
        if (!_widgetsRaisedFromTray && !IsForegroundDeskBoxWindow())
            RestoreTemporarilyRaisedWidgetsToDesktopLayer($"{operation.Reason}-interaction-ended");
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
        if (!_refreshAfterOperation || _isTogglingWidgetsDesktopLayer || _sessionManager.HasExternalOperation) return;
        _refreshAfterOperation = false;
        if (LayerSettingsChanged()) ApplyWidgetLayerModeIfChanged();
        else RefreshVisibleWidgetDesktopLayers("deferred-layer-setting");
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
