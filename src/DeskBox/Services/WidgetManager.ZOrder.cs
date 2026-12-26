// Copyright (c) DeskBox. All rights reserved.

using DeskBox.Models;
using DeskBox.Helpers;
using DeskBox.Controls.WidgetContents;
using DeskBox.Platform;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace DeskBox.Services;

/// <summary>
/// Partial class containing ZOrder logic for WidgetManager.
/// </summary>
public sealed partial class WidgetManager
{

    private DispatcherQueueTimer? _trayLayerRestoreTimer;
    private DispatcherQueueTimer? _trayMouseSamplerTimer;
    private bool _widgetsRaisedFromTray;
    private bool _isTogglingWidgetsDesktopLayer;
    private string _lastWidgetLayerMode;
    private bool _lastKeepWidgetsVisibleOnShowDesktop;
    private DateTime _lastTrayLayerToggleUtc = DateTime.MinValue;
    private DateTime _suppressTrayLayerRestoreUntilUtc = DateTime.MinValue;
    private bool _hasDeskBoxForegroundSinceRaise;
    private IntPtr _foregroundAtRaiseTime;
    private bool _lastRaiseOriginatedFromTrayIcon;
    private DateTime _lastQuickRevealDismissUtc = DateTime.MinValue;
    private bool _lastQuickRevealDismissTaskbarOrigin;
    private long _idlePeerOrderGeneration;
    private WidgetTemporaryRaiseLease _temporaryRaiseLease;

    /// <summary>
    /// Cap for the reason string carried by queued normalizations; chained
    /// follow-up suffixes would otherwise grow without bound in pathological
    /// re-tear loops.
    /// </summary>
    private const int MaxNormalizationReasonLength = 96;

    /// <summary>
    /// Info-level rate limit for the idle band-torn repair log: a tear that
    /// keeps re-forming (external windows re-splitting the band) must not
    /// flood the default log at the normalization cadence.
    /// </summary>
    private static readonly TimeSpan IdleBandTornInfoLogInterval = TimeSpan.FromSeconds(60);
    private DateTime _lastIdleBandTornInfoLogUtc = DateTime.MinValue;

    // ── Desktop-pinned global bedding self-heal (289/447/468) ──────────
    // Idle peer normalization is deliberately peer-only, so once the whole
    // pinned group leaks above application windows (Explorer lifting the
    // DefView owner band while hosting a launch, a fullscreen exit, a DPI
    // change), no daily path ever pulls it back. The self-heal is verified,
    // conservative, and re-beds the group through the existing
    // RestoreGroupPreservingForeground primitive — never a blind
    // SetWindowPos. The "already bedded" guard inside the re-bed makes it a
    // no-op transaction set when nothing is wrong.
    private DispatcherQueueTimer? _desktopPinnedBeddingWatchdog;
    private bool _desktopPinnedBeddingWatchdogArmed;
    private readonly DesktopRepairHistory _repairHistory = new();
    private static DesktopRepairHistory.Identity WitnessIdentity(IntPtr window)
    {
        _ = Win32Helper.GetWindowThreadProcessId(window, out uint process);
        return new(window, process);
    }

    private BeddingLeakConfirmationPolicy.LeakTracking _beddingLeakTracking =
        BeddingLeakConfirmationPolicy.LeakTracking.Empty;
    private static readonly TimeSpan DesktopPinnedBeddingWatchdogInterval =
        TimeSpan.FromSeconds(5);
    private const int RequiredBeddingLeakConfirmations = 2;

    // ── 50ms mouse sampler (方案 B) ──
    // Uses the HIGH bit of GetAsyncKeyState (global physical state) instead of
    // the low bit ("since last query") which is unreliable for cross-process
    // clicks. We poll every 50ms, detect up→down edges, and check the cursor
    // position at the moment of pressing. If the press is outside DeskBox /
    // taskbar, we set _outsideMousePressObserved for the 200ms restore monitor
    // to consume.
    private bool _lastMouseButtonsDown;
    private bool _outsideMousePressObserved;
    private readonly RaisedCaptureOverlaySession _raisedCapture = new(Win32Helper.IsWindowInCurrentProcess);
    private QuickRevealOutsideInteractionState _quickRevealOutsideInteraction;
    private DispatcherQueueTimer? _dynamicBlankDesktopTimer;
    private bool _dynamicBlankDesktopPromoted;
    private bool _dynamicBlankDesktopAwaitingClickRelease;
    private bool _dynamicBlankDesktopVisitedDeskBox;
    private IntPtr _dynamicBlankDesktopShellForeground;
    private Win32Helper.POINT _dynamicBlankDesktopPressOrigin;
    private IntPtr _dynamicBlankDesktopMonitor;
    private readonly HashSet<IntPtr> _dynamicBlankDesktopPromotedHandles = [];
    private long _lastDynamicDesktopCandidateTick;
    private int _dynamicDesktopProbeInFlight;

    internal bool HasActiveTemporaryRaiseLease => _temporaryRaiseLease.IsActive;
    internal bool IsTemporarilyRaisedPeer(IntPtr handle) =>
        _temporaryRaiseLease.ActiveWindowHandles.Contains(handle);
    private readonly QuickRevealDesktopDismissTracker _quickRevealDesktopDismissTracker =
        QuickRevealDesktopDismissTracker.CreateForCurrentSystem();
    private WidgetExpandedLayerLease _expandedWidgetLayerLease;

    // ── Quick-reveal raised-band guests ─────────────────────
    // A quick-reveal raised session holds the widget group WS_EX_TOPMOST
    // (system-flyout semantics). DeskBox-owned interactive surfaces (search
    // popup, settings, desktop organization) join that band above the widgets
    // while the session lives, then return to normal Z-order rules.
    // Registration is the authority for whether a window was made topmost
    // here; releases are generation-guarded against fast dismiss-then-reraise
    // sequences.

    private sealed record RaisedBandGuestRecord(string Reason, long SessionGeneration);

    private readonly Dictionary<IntPtr, RaisedBandGuestRecord> _raisedBandGuests = new();

    /// <summary>
    /// App-level provider of candidate auxiliary window handles (search popup,
    /// settings, desktop organization). Consulted when a quick-reveal raise
    /// completes so surfaces that were already open before the raise are
    /// promoted above the widget group too.
    /// </summary>
    internal Func<IReadOnlyList<IntPtr>>? AuxiliaryWindowProvider;

    /// <summary>
    /// Single choke point for bringing a DeskBox-owned auxiliary window to the
    /// front. During a quick-reveal raised session the window joins the
    /// topmost band above the widget group and is registered for release;
    /// otherwise it takes the ordinary TOPMOST→NOTOPMOST pulse.
    /// </summary>
    public void BringAuxiliaryWindowToFront(IntPtr windowHandle, string reason)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(
                () => BringAuxiliaryWindowToFront(windowHandle, reason));
            return;
        }

        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return;
        }

        if (RaisedBandGuestPolicy.ShouldHoldGuest(
                WidgetLayerService.UsesQuickRevealMode(),
                _widgetsRaisedFromTray))
        {
            HoldRaisedBandGuest(windowHandle, reason);
            return;
        }

        Win32Helper.BringWindowTemporarilyToFront(windowHandle);
    }

    /// <summary>
    /// Releases one guest when its own window hides or closes. No-op for
    /// windows that were never held, so stray calls cannot reorder unrelated
    /// windows.
    /// </summary>
    public void ReleaseRaisedBandGuest(IntPtr windowHandle, string reason)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(
                () => ReleaseRaisedBandGuest(windowHandle, reason));
            return;
        }

        if (!_raisedBandGuests.Remove(windowHandle, out RaisedBandGuestRecord? record))
        {
            return;
        }

        ReleaseRaisedBandGuestCore(windowHandle, record, reason);
    }

    private void HoldRaisedBandGuest(IntPtr windowHandle, string reason)
    {
        WidgetLayerService.HoldWindowAboveRaisedWidgets(windowHandle);
        _raisedBandGuests[windowHandle] =
            new RaisedBandGuestRecord(reason, _trayRaiseBatchGeneration);
        App.LogVerbose(
            $"[RaisedBand] Guest held reason={reason} hwnd=0x{windowHandle.ToInt64():X} " +
            $"generation={_trayRaiseBatchGeneration} guests={_raisedBandGuests.Count}");
    }

    /// <summary>
    /// Promotes already-open auxiliary windows above a freshly raised widget
    /// group (the reverse open-then-raise order). Hidden or destroyed handles
    /// are skipped: their own hide paths have already released them.
    /// </summary>
    private void HoldVisibleAuxiliaryWindowsAboveRaisedWidgets()
    {
        if (AuxiliaryWindowProvider is not { } provider)
        {
            return;
        }

        IReadOnlyList<IntPtr> handles;
        try
        {
            handles = provider() ?? Array.Empty<IntPtr>();
        }
        catch (Exception ex)
        {
            App.Log($"[RaisedBand] Auxiliary window provider failed: {ex.Message}");
            return;
        }

        foreach (IntPtr handle in handles)
        {
            if (handle == IntPtr.Zero ||
                !Win32Helper.IsWindow(handle) ||
                !Win32Helper.IsWindowVisible(handle))
            {
                continue;
            }

            HoldRaisedBandGuest(handle, "raise-promoted");
        }
    }

    private void ReleaseRaisedBandGuestCore(
        IntPtr windowHandle,
        RaisedBandGuestRecord record,
        string reason)
    {
        if (!Win32Helper.IsWindow(windowHandle))
        {
            App.LogVerbose(
                $"[RaisedBand] Guest release skipped (destroyed) reason={reason} " +
                $"hwnd=0x{windowHandle.ToInt64():X}");
            return;
        }

        IntPtr foregroundRoot = WidgetLayerService.GetForegroundRoot(
            Win32Helper.GetForegroundWindow());
        bool foreignForeground =
            foregroundRoot != IntPtr.Zero &&
            Win32Helper.IsWindow(foregroundRoot) &&
            foregroundRoot != windowHandle &&
            !App.Current.IsDeskBoxWindow(foregroundRoot);
        RaisedBandReleasePlacement placement =
            RaisedBandGuestPolicy.ResolveReleasePlacement(foreignForeground);

        WidgetLayerService.ReleaseRaisedBandWindow(
            windowHandle,
            placement,
            foreignForeground ? foregroundRoot : IntPtr.Zero);
        App.LogVerbose(
            $"[RaisedBand] Guest released reason={reason} " +
            $"heldReason={record.Reason} placement={placement} " +
            $"hwnd=0x{windowHandle.ToInt64():X} guests={_raisedBandGuests.Count}");
    }

    /// <summary>
    /// Ends band membership for every guest of the dismissed session. Runs
    /// after the hide animations settle so a guest does not sink below widgets
    /// that are still fading out, and is generation-guarded so a fast
    /// dismiss-then-reraise cannot demote guests that now belong to the new
    /// session.
    /// </summary>
    private void SweepRaisedBandGuests(string reason, long endedSessionGeneration)
    {
        if (_raisedBandGuests.Count == 0)
        {
            return;
        }

        List<IntPtr> staleHandles = _raisedBandGuests
            .Where(pair => RaisedBandGuestPolicy.ShouldSweepGuest(
                pair.Value.SessionGeneration,
                endedSessionGeneration))
            .Select(pair => pair.Key)
            .ToList();
        int released = 0;
        foreach (IntPtr handle in staleHandles)
        {
            if (_raisedBandGuests.Remove(handle, out RaisedBandGuestRecord? record))
            {
                ReleaseRaisedBandGuestCore(handle, record, reason);
                released++;
            }
        }

        App.LogVerbose(
            $"[RaisedBand] Sweep reason={reason} " +
            $"endedGeneration={endedSessionGeneration} " +
            $"released={released} remaining={_raisedBandGuests.Count}");
    }

    internal long AcquireExpandedWidgetLayer(IntPtr windowHandle, string reason)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return 0;
        }

        _expandedWidgetLayerLease = WidgetExpandedLayerLeasePolicy.Acquire(
            _expandedWidgetLayerLease,
            windowHandle);
        _idlePeerOrderGeneration++;

        List<IntPtr> peerOrder = [windowHandle];
        peerOrder.AddRange(
            GetWindowsInIdleHighestFirstOrder(
                    GetLoadedDesktopWindows().Where(window =>
                        window.Visible && window.WindowHandle != windowHandle))
                .Select(window => window.WindowHandle));
        bool applied = WidgetLayerService.EnsurePeerOrderHighestToLowest(peerOrder);
        App.LogVerbose(
            $"[ZOrder] Expanded lease acquired reason={reason} " +
            $"generation={_expandedWidgetLayerLease.Generation} " +
            $"owner=0x{windowHandle.ToInt64():X} peers={peerOrder.Count} applied={applied}");
        ApplyMonitorOcclusionState();
        return _expandedWidgetLayerLease.Generation;
    }

    internal bool ReleaseExpandedWidgetLayer(
        IntPtr windowHandle,
        long generation,
        string reason)
    {
        if (!WidgetExpandedLayerLeasePolicy.Owns(
            _expandedWidgetLayerLease,
            windowHandle,
            generation))
        {
            App.LogVerbose(
                $"[ZOrder] Expanded lease release ignored reason={reason} " +
                $"generation={generation} owner=0x{windowHandle.ToInt64():X} " +
                $"activeGeneration={_expandedWidgetLayerLease.Generation} " +
                $"activeOwner=0x{_expandedWidgetLayerLease.WindowHandle.ToInt64():X}");
            return false;
        }

        _expandedWidgetLayerLease = WidgetExpandedLayerLeasePolicy.Release(
            _expandedWidgetLayerLease,
            windowHandle,
            generation);
        App.LogVerbose(
            $"[ZOrder] Expanded lease released reason={reason} " +
            $"generation={generation} owner=0x{windowHandle.ToInt64():X}");
        RestoreTemporarilyRaisedWidgetsToDesktopLayer(
            $"{reason}-temporary-raise");
        // Cohesion exit: this queueing supersedes the one inside the restore
        // above (later generation wins) — the lease just ended with the
        // expanded window on top of the peer order, and compact arrangements
        // read that residue as capsules occluding each other (#302).
        QueueIdleWidgetZOrderNormalization(reason, cohesionExit: true);
        return true;
    }

    internal bool OwnsExpandedWidgetLayer(IntPtr windowHandle, long generation)
    {
        return WidgetExpandedLayerLeasePolicy.Owns(
            _expandedWidgetLayerLease,
            windowHandle,
            generation);
    }

    /// <summary>
    /// Releases an expanded capsule lease for manager-driven teardown (the
    /// raised session returns the whole group to its resting layer while a
    /// capsule is still expanded). Unlike ReleaseExpandedWidgetLayer this
    /// performs no temporary-raise restore and queues no cohesion-exit
    /// normalization — the teardown caller already owns the group's layer
    /// transition — and the generation check keeps a preempted owner's stale
    /// teardown from releasing the live lease.
    /// </summary>
    internal bool TearDownExpandedWidgetLayer(
        IntPtr windowHandle,
        long generation,
        string reason)
    {
        if (!WidgetExpandedLayerLeasePolicy.Owns(
                _expandedWidgetLayerLease,
                windowHandle,
                generation))
        {
            App.LogVerbose(
                $"[ZOrder] Expanded lease teardown ignored reason={reason} " +
                $"generation={generation} owner=0x{windowHandle.ToInt64():X} " +
                $"activeGeneration={_expandedWidgetLayerLease.Generation} " +
                $"activeOwner=0x{_expandedWidgetLayerLease.WindowHandle.ToInt64():X}");
            return false;
        }

        _expandedWidgetLayerLease = WidgetExpandedLayerLeasePolicy.Release(
            _expandedWidgetLayerLease,
            windowHandle,
            generation);
        App.LogVerbose(
            $"[ZOrder] Expanded lease torn down reason={reason} " +
            $"generation={generation} owner=0x{windowHandle.ToInt64():X}");
        return true;
    }

    private bool HasActiveExpandedWidgetLayerLease()
    {
        if (!_expandedWidgetLayerLease.IsActive)
        {
            return false;
        }

        bool ownerVisible = GetLoadedDesktopWindows().Any(window =>
            window.Visible &&
            window.WindowHandle == _expandedWidgetLayerLease.WindowHandle);
        if (ownerVisible)
        {
            return true;
        }

        _expandedWidgetLayerLease = new WidgetExpandedLayerLease(
            IntPtr.Zero,
            _expandedWidgetLayerLease.Generation);
        return false;
    }

    private string _lastClickScope;

    private bool LayerSettingsChanged()
    {
        var shell = _settingsService.Settings.WidgetShell;
        return _lastWidgetLayerMode != SettingsService.NormalizeWidgetLayerModeSetting(shell.WidgetLayerMode) ||
            _lastKeepWidgetsVisibleOnShowDesktop != shell.KeepWidgetsVisibleOnShowDesktop ||
            _lastClickScope != SettingsService.NormalizeDynamicClickRaiseScopeSetting(shell.DynamicClickRaiseScope);
    }

    private void ApplyWidgetLayerModeIfChanged() => ApplyWidgetLayerModeIfChanged(RefreshVisibleWidgetDesktopLayers);

    internal void ApplyWidgetLayerModeIfChanged(Action<string> refreshLayers)
    {
        if (!LayerSettingsChanged()) return;
        _presentation.Advance();
        if (_sessionManager.HasExternalOperation || _isTogglingWidgetsDesktopLayer)
        {
            _refreshAfterOperation = true;
            return;
        }
        string scope = SettingsService.NormalizeDynamicClickRaiseScopeSetting(
            _settingsService.Settings.WidgetShell.DynamicClickRaiseScope);
        bool scopeChanged = scope != _lastClickScope;
        _lastClickScope = scope;
        string layerMode = SettingsService.NormalizeWidgetLayerModeSetting(_settingsService.Settings.WidgetShell.WidgetLayerMode);
        bool keepVisibleOnShowDesktop = _settingsService.Settings.WidgetShell.KeepWidgetsVisibleOnShowDesktop;
        bool showDesktopVisibilityChanged =
            _lastKeepWidgetsVisibleOnShowDesktop != keepVisibleOnShowDesktop;
        if (string.Equals(layerMode, _lastWidgetLayerMode, StringComparison.Ordinal))
        {
            if (!showDesktopVisibilityChanged && !scopeChanged) return;

            // The settings page asks for a layer refresh when the switch is
            // clicked, but that request does not carry the value. The value
            // arrives here with the committed settings, and comparing the layer
            // mode alone returned before any window was touched, so a resting
            // window only picked up the desktop owner on its next restore.
            _lastKeepWidgetsVisibleOnShowDesktop = keepVisibleOnShowDesktop;
            if (layerMode != SettingsService.WidgetLayerModeDynamic) return;
            CancelImeLayerObservation();
            _showDesktopSession.Reset();
            App.Log($"[WidgetManager] Keep visible on show desktop changed -> {keepVisibleOnShowDesktop}");
            if (_widgetsRaisedFromTray && scopeChanged && !showDesktopVisibilityChanged) return;
            refreshLayers(scopeChanged ? "click-scope-changed" : "show-desktop-visibility-changed");
            return;
        }

        CancelImeLayerObservation();
        _showDesktopSession.Reset();
        _lastPinnedSelection = null;
        _sessionManager.InvalidateInteractions("layer-mode-changed");
        _hideAfterOperation = false;
        EndPresentation("layer-mode-changed");
        ClearTemporaryRaiseLease("layer-mode-changed");
        string previousMode = _lastWidgetLayerMode;
        _lastWidgetLayerMode = layerMode;
        _lastKeepWidgetsVisibleOnShowDesktop = keepVisibleOnShowDesktop;
        WidgetLayerService.InvalidateDesktopIconViewCache();
        App.Log($"[WidgetManager] Widget layer mode changed {previousMode}->{layerMode}");
        if (string.Equals(layerMode, SettingsService.WidgetLayerModeQuickReveal, StringComparison.Ordinal))
        {
            _ = SetAllWidgetsVisibleAsync(false);
            return;
        }

        if (string.Equals(previousMode, SettingsService.WidgetLayerModeQuickReveal, StringComparison.Ordinal))
        {
            _ = ReturnFromQuickRevealAsync(layerMode);
            return;
        }

        refreshLayers("layer-mode-changed");
    }

    public void RestoreRaisedWidgetsToDesktopLayer()
    {
        RestoreRaisedWidgetsToDesktopLayer(force: false);
    }

    internal void QueueIdleWidgetZOrderNormalization(
        string reason,
        TimeSpan? delay = null,
        bool cohesionExit = false)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(
                () => QueueIdleWidgetZOrderNormalization(reason, delay, cohesionExit));
            return;
        }

        // Any normalization traffic implies live widgets; piggyback the
        // one-time watchdog arming here so pinned sessions are covered even
        // before the first file-open dispatch.
        if (WidgetLayerService.UsesDesktopPinnedMode() && HasVisibleWidgets)
        {
            EnsureDesktopPinnedBeddingWatchdogArmed();
        }
        else
        {
            StopDesktopPinnedBeddingWatchdog();
        }
        ApplyMonitorOcclusionState();

        // Desktop widgets are shadowless, so resting peers never auto-reorder
        // for drop-shadow overlap. Only two post-idle passes remain:
        //   1. Cohesion-exit (#302): restore canonical peer order after an
        //      expanded-capsule lease ends so compact capsules do not occlude
        //      each other.
        //   2. Dynamic band-integrity sweep: heal a torn Dynamic band when a
        //      foreign window sits between a stranded widget and its bedded
        //      siblings (pinned mode owns its own bedding watchdog).
        if (!cohesionExit && WidgetLayerService.UsesDesktopPinnedMode())
        {
            return;
        }

        long generation = ++_idlePeerOrderGeneration;
        TimeSpan effectiveDelay = delay ?? TimeSpan.FromMilliseconds(120);
        // Chained follow-up reasons ("-band-repaired" on a "-band-sweep"
        // pass) grow without bound in pathological re-tear loops; cap the
        // carried context so log lines stay readable.
        if (reason.Length > MaxNormalizationReasonLength)
        {
            reason = reason[..MaxNormalizationReasonLength];
        }

        App.UiDispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(effectiveDelay);
                if (generation != _idlePeerOrderGeneration)
                {
                    return;
                }

                NormalizeIdleWidgetZOrder(reason, cohesionExit);
            }
            catch (Exception ex)
            {
                App.Log($"[ZOrder] Idle peer normalization failed: {ex.Message}");
            }
        });
    }

    // ── Interaction-leak watchdog (坑 #4) ──────────────────────────

    private static readonly TimeSpan InteractionLeakWatchdogInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan InteractionLeakThreshold = TimeSpan.FromSeconds(10);
    private DispatcherQueueTimer? _interactionLeakWatchdog;
    private DateTime _interactionLeakObservedUtc;

    /// <summary>
    /// First real implementation of the interaction-leak watchdog this
    /// document has promised since 2026-07-24. A leaked BeginInteraction
    /// (missing End on an exception path) permanently blocks the restore
    /// monitor, idle normalization, and the pinned bedding watchdog, and the
    /// natural resets only run after a restore the leak itself is gating —
    /// so only an outside observer can break the cycle.
    /// </summary>
    private void OnSessionInteractionActiveChanged()
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(OnSessionInteractionActiveChanged);
            return;
        }

        if (_sessionManager.IsInteractionActive)
        {
            EnsureInteractionLeakWatchdogArmed();
        }
        else
        {
            StopInteractionLeakWatchdog();
        }
    }

    private void EnsureInteractionLeakWatchdogArmed()
    {
        _interactionLeakWatchdog ??= App.UiDispatcherQueue.CreateTimer();
        _interactionLeakWatchdog.Interval = InteractionLeakWatchdogInterval;
        _interactionLeakWatchdog.Tick -= InteractionLeakWatchdog_Tick;
        _interactionLeakWatchdog.Tick += InteractionLeakWatchdog_Tick;
        if (!_interactionLeakWatchdog.IsRunning)
        {
            _interactionLeakObservedUtc = DateTime.UtcNow;
            _interactionLeakWatchdog.Start();
        }
    }

    private void StopInteractionLeakWatchdog()
    {
        if (_interactionLeakWatchdog is { } timer)
        {
            timer.Stop();
            timer.Tick -= InteractionLeakWatchdog_Tick;
        }

        _interactionLeakObservedUtc = DateTime.MinValue;
    }

    private void InteractionLeakWatchdog_Tick(DispatcherQueueTimer sender, object args)
    {
        if (App.IsShuttingDown || !_sessionManager.IsInteractionActive)
        {
            return;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground != IntPtr.Zero &&
            (IsDeskBoxForegroundWindow(foreground) ||
                IsTaskbarWindow(foreground) ||
                ShellContextMenuProxy.IsMenuRoundInFlight))
        {
            // A live interaction whose foreground sits on DeskBox (dynamic
            // mode), on the taskbar, or inside a proxy-hosted native menu
            // round (pinned mode) is legal without further proof — the
            // original design's "real interactions always have a DeskBox
            // foreground" claim is false in the pinned band.
            _interactionLeakObservedUtc = DateTime.UtcNow;
            return;
        }

        TimeSpan elapsed = DateTime.UtcNow - _interactionLeakObservedUtc;
        // A live Shell prompt, drop choice or managed drag can legitimately
        // have an external foreground for longer than the control watchdog.
        if (_sessionManager.HasExternalOperation || ActiveDeskBoxDragRegistry.HasActiveDrag)
        {
            _interactionLeakObservedUtc = DateTime.UtcNow;
            return;
        }

        TimeSpan threshold = WidgetLayerService.UsesDesktopPinnedMode()
            ? InteractionLeakThreshold * 2
            : InteractionLeakThreshold;
        if (elapsed < threshold)
        {
            return;
        }

        App.Log(
            "[TrayBatch] Interaction watchdog reset " +
            $"elapsedSeconds={(int)elapsed.TotalSeconds} " +
            $"foreground=0x{foreground.ToInt64():X}");
        _sessionManager.ForceResetInteractions("interaction-leak-watchdog");
        QueueIdleWidgetZOrderNormalization("interaction-leak-watchdog");
    }

    // ── Desktop-pinned global bedding self-heal (289/447/468) ──────────

    /// <summary>
    /// Low-frequency watchdog. It only observes: a repair requires the same
    /// leak pattern (a visible foreign application window below the pinned
    /// group) across consecutive ticks, so transient activation states and
    /// deliberate fullscreen/topmost arrangements never trigger it.
    /// </summary>
    private void EnsureDesktopPinnedBeddingWatchdogArmed()
    {
        if (_desktopPinnedBeddingWatchdogArmed)
        {
            return;
        }

        _desktopPinnedBeddingWatchdog ??= App.UiDispatcherQueue.CreateTimer();
        _desktopPinnedBeddingWatchdog.Interval = DesktopPinnedBeddingWatchdogInterval;
        _desktopPinnedBeddingWatchdog.Tick -= DesktopPinnedBeddingWatchdog_Tick;
        _desktopPinnedBeddingWatchdog.Tick += DesktopPinnedBeddingWatchdog_Tick;
        _desktopPinnedBeddingWatchdog.Start();
        _desktopPinnedBeddingWatchdogArmed = true;
        App.LogVerbose(
            "[ZOrder] DesktopPinned bedding watchdog armed " +
            $"intervalMs={(int)DesktopPinnedBeddingWatchdogInterval.TotalMilliseconds}");
    }

    private void DesktopPinnedBeddingWatchdog_Tick(
        DispatcherQueueTimer sender,
        object args)
    {
        if (App.IsShuttingDown)
        {
            return;
        }

        if (ShouldStopDesktopPinnedBeddingWatchdogOnTick())
        {
            ResetBeddingLeakTracking();
            return;
        }

        VerifyDesktopPinnedBedding("watchdog", requireConfirmation: true);
    }

    private bool ShouldStopDesktopPinnedBeddingWatchdogOnTick()
    {
        if (!WidgetLayerService.UsesDesktopPinnedMode() || !HasVisibleWidgets)
        {
            StopDesktopPinnedBeddingWatchdog();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Teardown counterpart of <see cref="EnsureDesktopPinnedBeddingWatchdogArmed"/>:
    /// without this, a tick that lands while CloseAll is already closing windows
    /// would re-bed and re-attach icon layers mid-shutdown.
    /// </summary>
    private void StopDesktopPinnedBeddingWatchdog()
    {
        if (_desktopPinnedBeddingWatchdog is { } timer)
        {
            timer.Stop();
            timer.Tick -= DesktopPinnedBeddingWatchdog_Tick;
        }

        _desktopPinnedBeddingWatchdogArmed = false;
    }

    /// <summary>
    /// Event-driven recheck for a known leak window: after DeskBox dispatches
    /// a file open (the Explorer-hosted launch lifts the DefView owner band,
    /// #447/#468) or after a display-topology restore. Known leak points act
    /// on the first verified observation instead of waiting for the
    /// watchdog's consecutive confirmations, but the leak predicate is still
    /// required — nothing moves when the group is already bedded.
    /// </summary>
    internal void QueueDesktopPinnedBeddingRecheck(string reason, TimeSpan delay)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(() => QueueDesktopPinnedBeddingRecheck(reason, delay));
            return;
        }

        if (WidgetLayerService.UsesDesktopPinnedMode() && HasVisibleWidgets)
        {
            EnsureDesktopPinnedBeddingWatchdogArmed();
        }
        else
        {
            StopDesktopPinnedBeddingWatchdog();
        }
        ApplyMonitorOcclusionState();
        // RunOrDefer instead of a bare dispatcher enqueue: the bare call
        // would NullReference before dispatcher-init.
        UiDispatch.RunOrDefer(async () =>
        {
            try
            {
                await Task.Delay(delay);
                if (App.IsShuttingDown) return;
                if (reason == "display-topology-restored")
                    ObserveShowDesktopLayer(reason);
                VerifyDesktopPinnedBedding(reason, requireConfirmation: false);
                RestorePreferredPeerOrder();
            }
            catch (Exception ex)
            {
                App.Log($"[ZOrder] Deferred desktop bedding verification failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// One-shot re-bed for a pinned group that is floating above a foreign
    /// window when a capsule is about to expand. Hover expansion holds no
    /// interaction lease, so unlike the watchdog this repairs immediately:
    /// letting the expanded capsule ride a promoted owner band floats it
    /// above covering applications (#574).
    /// </summary>
    internal bool TryRebedDesktopPinnedGroupBeforeExpand(
        IntPtr windowHandle,
        string reason)
    {
        if (!HasUiThreadAccess() ||
            !WidgetLayerService.UsesDesktopPinnedMode() ||
            windowHandle == IntPtr.Zero ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            _sessionManager.IsInteractionActive ||
            HasActiveExpandedWidgetLayerLease())
        {
            return false;
        }

        IntPtr witness = WidgetLayerService.FindForeignWindowBelow(windowHandle);
        if (witness == IntPtr.Zero)
        {
            return false;
        }

        RebedDesktopPinnedWidgetGroup(reason, witness);
        return true;
    }

    /// <summary>
    /// Re-beds every visible pinned widget except the activating one in the
    /// same activation cycle. Activating a DefView-owned HWND promotes the
    /// whole owner band above application windows, so without this the
    /// siblings linger above covering apps until the next idle normalization
    /// and read as the whole group flashing to the front (#574). Bedded
    /// siblings skip placement once their order is verified, so the steady state
    /// costs no z-order transactions. The expanded-capsule lease owner is
    /// exempt as well: it legitimately owns the top of the widget band until
    /// it collapses, and bedding it would bury it beneath sibling widgets.
    /// </summary>
    internal void RebedPinnedSiblingsAfterActivation(
        IntPtr activeWindowHandle,
        string reason)
    {
        if (!HasUiThreadAccess() ||
            !WidgetLayerService.UsesDesktopPinnedMode())
        {
            return;
        }

        IntPtr expandedOwnerHandle =
            HasActiveExpandedWidgetLayerLease()
                ? _expandedWidgetLayerLease.WindowHandle
                : IntPtr.Zero;

        List<IntPtr> siblings = GetLoadedDesktopWindows()
            .Where(window =>
                window.Visible &&
                window.WindowHandle != IntPtr.Zero &&
                window.WindowHandle != activeWindowHandle &&
                window.WindowHandle != expandedOwnerHandle)
            .Select(window => window.WindowHandle)
            .ToList();
        if (siblings.Count == 0)
        {
            return;
        }

        bool applied = WidgetLayerService.RestoreGroupPreservingForeground(
            siblings,
            reason);
        RestorePreferredPeerOrder();
        App.LogVerbose(
            $"[ZOrder] Pinned siblings re-bedded after activation " +
            $"reason={reason} count={siblings.Count} applied={applied} " +
            $"expandedOwnerExcluded=0x{expandedOwnerHandle.ToInt64():X}");
    }

    private void VerifyDesktopPinnedBedding(string reason, bool requireConfirmation)
    {
        if (!WidgetLayerService.UsesDesktopPinnedMode() ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            _sessionManager.IsInteractionActive ||
            ShellContextMenuProxy.IsMenuRoundInFlight ||
            (HasActiveExpandedWidgetLayerLease() && !HasExternalApplicationForeground()))
        {
            _beddingLeakTracking = BeddingLeakConfirmationPolicy.ClearPendingObservation(
                _beddingLeakTracking);
            return;
        }

        IntPtr witness = IntPtr.Zero;
        foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
        {
            if (!CanRepairRestingLayer(window) || window.WindowHandle == IntPtr.Zero)
            {
                continue;
            }

            if (window is WidgetWindowBase activeInputWindow &&
                activeInputWindow.IsHoldingDesktopPinnedInputOrPopupFocus())
            {
                continue;
            }

            if (WidgetLayerService.IsDesktopHostTopMost(window.WindowHandle))
            {
                _beddingLeakTracking = BeddingLeakConfirmationPolicy.ClearPendingObservation(
                    _beddingLeakTracking);
                return;
            }

            witness = WidgetLayerService.FindForeignWindowBelow(window.WindowHandle);
            if (witness != IntPtr.Zero)
            {
                break;
            }
        }

        if (_repairHistory.ChangeHost(WidgetLayerService.FindDesktopIconView()) || witness == IntPtr.Zero)
            _beddingLeakTracking = BeddingLeakConfirmationPolicy.LeakTracking.Empty;
        if (witness == IntPtr.Zero) return;

        if (requireConfirmation)
        {
            if (_repairHistory.ShouldDelay(WitnessIdentity(witness), Environment.TickCount64))
            {
                _beddingLeakTracking = BeddingLeakConfirmationPolicy.LeakTracking.Empty;
                return;
            }

            BeddingLeakConfirmationPolicy.LeakTracking previous = _beddingLeakTracking;
            (_beddingLeakTracking, bool confirmed) = BeddingLeakConfirmationPolicy.Observe(
                previous,
                witness,
                RequiredBeddingLeakConfirmations);
            if (!confirmed)
            {
                App.LogVerbose(
                    $"[ZOrder] DesktopPinned bedding leak observed (unconfirmed) " +
                    $"reason={reason} witness=0x{witness.ToInt64():X} " +
                    $"confirmations={_beddingLeakTracking.Confirmations}");
                return;
            }
        }

        RebedDesktopPinnedWidgetGroup(reason, witness);
    }

    private void RebedDesktopPinnedWidgetGroup(string reason, IntPtr witness)
    {
        _beddingLeakTracking = BeddingLeakConfirmationPolicy.LeakTracking.Empty;
        var identity = WitnessIdentity(witness);

        IntPtr expandedLeaseOwner = HasActiveExpandedWidgetLayerLease()
            ? _expandedWidgetLayerLease.WindowHandle
            : IntPtr.Zero;
        List<IntPtr> handles = GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows()
                    .Where(window => CanRepairRestingLayer(window) &&
                        window.WindowHandle != IntPtr.Zero &&
                        Win32Helper.IsWindow(window.WindowHandle) &&
                        !(window is WidgetWindowBase activeInputWindow &&
                          activeInputWindow.IsHoldingDesktopPinnedInputOrPopupFocus())),
                expandedLeaseOwner)
            .Select(window => window.WindowHandle)
            .ToList();
        if (handles.Count == 0)
        {
            return;
        }

        // Geometry order is only a default. Retain the expanded capsule or
        // last clicked overlapping peer across an Explorer-hosted launch.
        IdleWidgetZOrderPolicy.PreferPeer(handles, PreferredPeerHandle());

        // Pinned mode's resting state is the desktop band bottom; the group
        // restore re-attaches every window and re-applies the peer order in
        // one pass. Windows that are already bedded short-circuit inside the
        // attach path (step "already bedded" guard), so the repair only costs
        // transactions for genuinely displaced windows.
        bool applied = WidgetLayerService.RestoreGroupPreservingForeground(
            handles,
            reason);
        var remaining = handles.Select(WidgetLayerService.FindForeignWindowBelow)
            .Where(hwnd => hwnd != IntPtr.Zero).ToHashSet();
        bool witnessStillBelow = remaining.Contains(witness);
        _repairHistory.Record(identity, Environment.TickCount64, witnessStillBelow, remaining.Count > 0);

        App.Log(
            $"[ZOrder] DesktopPinned group re-bedded reason={reason} " +
            $"witness=0x{witness.ToInt64():X} count={handles.Count} applied={applied} " +
            $"unrebeddable={witnessStillBelow} remaining={remaining.Count}");
    }

    private void ResetBeddingLeakTracking()
    {
        _repairHistory.Reset();
        _beddingLeakTracking = BeddingLeakConfirmationPolicy.LeakTracking.Empty;
    }

    private long TrackTemporarilyRaisedWidgets(
        IEnumerable<IntPtr> windowHandles,
        string reason)
    {
        _temporaryRaiseLease = WidgetTemporaryRaiseLeasePolicy.Acquire(
            _temporaryRaiseLease,
            windowHandles);
        App.LogVerbose(
            $"[ZOrder] TemporaryRaise acquired reason={reason} " +
            $"generation={_temporaryRaiseLease.Generation} " +
            $"count={_temporaryRaiseLease.ActiveWindowHandles.Count}");
        ApplyMonitorOcclusionState();
        return _temporaryRaiseLease.Generation;
    }

    // A stuck interaction flag would otherwise re-enqueue the deferred
    // restore forever — every 180 ms of dispatcher work plus a lease that
    // never settles. Bounded retries give up and leave the lease held, so a
    // later explicit restore still resolves the elevation.
    private const int MaxTemporaryRaiseRestoreAttempts = 25;

    private void QueueTemporaryRaisedWidgetRestore(
        string reason,
        long generation,
        TimeSpan delay,
        int attempt = 0)
    {
        App.UiDispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(delay);
                RestoreTemporarilyRaisedWidgetsToDesktopLayerCore(
                    reason,
                    generation,
                    retryWhenBusy: true,
                    attempt);
            }
            catch (Exception ex)
            {
                App.Log($"[ZOrder] Temporary raised widget restore failed: {ex.Message}");
            }
        });
    }

    public bool RestoreTemporarilyRaisedWidgetsToDesktopLayer(string reason)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(
                () => _ = RestoreTemporarilyRaisedWidgetsToDesktopLayer(reason));
            return true;
        }

        return RestoreTemporarilyRaisedWidgetsToDesktopLayerCore(
            reason,
            _temporaryRaiseLease.Generation,
            retryWhenBusy: false);
    }

    private bool RestoreTemporarilyRaisedWidgetsToDesktopLayerCore(
        string reason,
        long generation,
        bool retryWhenBusy,
        int attempt = 0)
    {
        if (!WidgetTemporaryRaiseLeasePolicy.OwnsGeneration(
                _temporaryRaiseLease,
                generation))
        {
            return false;
        }

        bool activeVisualWork = HasActiveVisualWork;
        bool expanded = HasActiveExpandedWidgetLayerLease();
        // An expanded lease controls peer order, not whether the group may
        // obscure an application that just took the foreground.
        if (_widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            _sessionManager.IsInteractionActive ||
            ShellContextMenuProxy.IsMenuRoundInFlight ||
            (expanded && !HasExternalApplicationForeground()) ||
            activeVisualWork)
        {
            App.LogVerbose(
                $"[ZOrder] TemporaryRaise restore deferred reason={reason} " +
                $"generation={generation} trayRaised={_widgetsRaisedFromTray} " +
                $"toggling={_isTogglingWidgetsDesktopLayer} " +
                $"interaction={_sessionManager.IsInteractionActive} " +
                $"visualWork={activeVisualWork} " +
                $"expanded={_expandedWidgetLayerLease.IsActive}");
            if ((retryWhenBusy || activeVisualWork) &&
                attempt < MaxTemporaryRaiseRestoreAttempts &&
                !_widgetsRaisedFromTray &&
                (!expanded || activeVisualWork || _sessionManager.IsInteractionActive ||
                    ShellContextMenuProxy.IsMenuRoundInFlight))
            {
                QueueTemporaryRaisedWidgetRestore(
                    reason,
                    generation,
                    TimeSpan.FromMilliseconds(180),
                    attempt + 1);
            }
            else if (retryWhenBusy)
            {
                App.Log(
                    $"[ZOrder] TemporaryRaise restore gave up after {attempt} retries " +
                    $"reason={reason} generation={generation} — lease stays held " +
                    $"for the next explicit restore.");
            }

            return false;
        }

        if (reason.EndsWith("-fallback", StringComparison.Ordinal) &&
            IsForegroundDeskBoxWindow())
        {
            // Keep the group lease alive while the user is still working inside
            // DeskBox so leaving to a foreign application later lowers the
            // entire group in one atomic DeferWindowPos frame instead of
            // tearing into a two-stage drop.
            QueueTemporaryRaisedWidgetRestore(
                reason,
                generation,
                TimeSpan.FromMilliseconds(2300));
            return false;
        }

        IReadOnlyList<IntPtr> handles =
            _temporaryRaiseLease.ActiveWindowHandles.ToList();
        _temporaryRaiseLease = WidgetTemporaryRaiseLeasePolicy.Release(
            _temporaryRaiseLease,
            generation);

        Dictionary<IntPtr, IDesktopWidgetWindow> windowsByHandle =
            GetLoadedDesktopWindows()
                .Where(window => window.WindowHandle != IntPtr.Zero)
                .GroupBy(window => window.WindowHandle)
                .ToDictionary(group => group.Key, group => group.First());
        List<IDesktopWidgetWindow> visibleWindows = handles
            .Select(handle => windowsByHandle.GetValueOrDefault(handle))
            .Where(static window => window is { Visible: true })
            .Cast<IDesktopWidgetWindow>()
            .ToList();
        int restored = visibleWindows.Count;
        IntPtr expandedOwner = expanded ? _expandedWidgetLayerLease.WindowHandle : IntPtr.Zero;
        if (restored > 1 || (restored == 1 && visibleWindows[0].WindowHandle == expandedOwner))
        {
            foreach (IDesktopWidgetWindow window in visibleWindows)
            {
                try
                {
                    window.PrepareForGroupDesktopRestoreFromManager();
                }
                catch (Exception ex)
                {
                    App.Log(
                        $"[WidgetManager] Temporary desktop layer prepare failed " +
                        $"reason={reason} {FormatHostWindow(window)}: {ex}");
                }
            }

            _idlePeerOrderGeneration++;
            var ordered = visibleWindows.Select(static window => window.WindowHandle).ToList();
            IdleWidgetZOrderPolicy.PreferPeer(ordered, expandedOwner);
            _ = WidgetLayerService.RestoreGroupPreservingForeground(
                ordered,
                $"temp-raise-{reason}",
                out RelativeLayerRestoreDisposition disposition);
            bool placedAtDesktopLayer =
                disposition != RelativeLayerRestoreDisposition.PreservePeerOrder;
            foreach (IDesktopWidgetWindow window in visibleWindows)
            {
                try
                {
                    window.CompleteGroupDesktopRestoreFromManager(placedAtDesktopLayer);
                }
                catch (Exception ex)
                {
                    App.Log(
                        $"[WidgetManager] Temporary desktop layer finalize failed " +
                        $"reason={reason} {FormatHostWindow(window)}: {ex}");
                }
            }
        }
        else if (restored == 1)
        {
            try
            {
                visibleWindows[0].ForceRestoreDesktopLayerFromManager();
            }
            catch (Exception ex)
            {
                App.Log(
                    $"[WidgetManager] Temporary desktop layer restore failed " +
                    $"reason={reason} {FormatHostWindow(visibleWindows[0])}: {ex}");
            }
        }

        App.Log(
            $"[ZOrder] TemporaryRaise restored reason={reason} " +
            $"generation={generation} tracked={handles.Count} restored={restored}");
        return true;
    }

    private void ClearTemporaryRaiseLease(string reason)
    {
        CancelDynamicBlankDesktopPromotion(reason);
        if (!_temporaryRaiseLease.IsActive)
        {
            return;
        }

        int count = _temporaryRaiseLease.ActiveWindowHandles.Count;
        _temporaryRaiseLease = WidgetTemporaryRaiseLeasePolicy.Release(
            _temporaryRaiseLease,
            _temporaryRaiseLease.Generation);
        App.LogVerbose(
            $"[ZOrder] TemporaryRaise cleared reason={reason} count={count}");
    }

    private bool NormalizeIdleWidgetZOrder(string reason, bool cohesionExit = false)
    {
        if (_widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            _sessionManager.IsInteractionActive ||
            _sessionManager.State == WidgetSessionState.Hidden ||
            HasActiveExpandedWidgetLayerLease())
        {
            App.LogVerbose(
                $"[ZOrder] Idle normalize skipped reason={reason} " +
                $"raised={_widgetsRaisedFromTray} toggling={_isTogglingWidgetsDesktopLayer} " +
                $"interaction={_sessionManager.IsInteractionActive} state={_sessionManager.State} " +
                $"expandedOwner=0x{_expandedWidgetLayerLease.WindowHandle.ToInt64():X}");
            return false;
        }

        // Band-integrity sweep (2026-10-17): detect a torn Dynamic band — one
        // widget stranded above foreign windows while its peers rest at the
        // desktop layer — across ALL visible widgets and repair it with the
        // relative-restore funnel. BehindForeground/DesktopBottom really move
        // the band, while PreservePeerOrder (a legitimately raised window owns
        // the foreground) heals nothing, so the sweep verifies the tear is
        // gone before requeueing. Never on cohesion-exit passes (their job is
        // to repair the just-collapsed capsule's peer residue) and never in
        // the pinned band (its own bedding watchdog owns repairs there).
        if (!cohesionExit && !WidgetLayerService.UsesDesktopPinnedMode())
        {
            List<IDesktopWidgetWindow> bandWindows = GetLoadedDesktopWindows()
                .Where(window => window.Visible &&
                    window.WindowHandle != IntPtr.Zero &&
                    Win32Helper.IsWindow(window.WindowHandle))
                .ToList();
            List<IntPtr> bandHandles = GetWindowsInIdleHighestFirstOrder(bandWindows)
                .Select(window => window.WindowHandle)
                .ToList();
            if (bandHandles.Count >= 2 &&
                !bandWindows.Any(window => window.IsTitleBarDragTransitionActive) &&
                WidgetLayerService.IsForeignWindowAboveRaisedPeers(
                    bandHandles,
                    exemptShellDesktopWindows: true))
            {
                // T1 (2026-10-18 review): a DeskBox-owned foreground makes the
                // heal resolve to PreservePeerOrder, whose only non-short-
                // circuited form is lifting bedded siblings up to the stranded
                // z-highest peer — an untracked peer-lift nobody owns the
                // descent for. Skip the heal entirely; the lingering windows'
                // own funnels own their descent, and the next normalization
                // after the foreground leaves DeskBox repairs the band behind
                // the then-foreground via BehindForeground/DesktopBottom.
                IntPtr sweepForeground = Win32Helper.GetForegroundWindow();
                if (sweepForeground != IntPtr.Zero &&
                    IsDeskBoxForegroundWindow(sweepForeground))
                {
                    App.LogVerbose(
                        "[ZOrder] Idle band tear deferred; DeskBox owns foreground " +
                        $"reason={reason} count={bandHandles.Count} " +
                        $"foreground=0x{sweepForeground.ToInt64():X}");
                    return true;
                }

                bool healed = WidgetLayerService.RestoreGroupPreservingForeground(
                    bandHandles,
                    $"{reason}-band-repair");
                bool stillTorn = WidgetLayerService.IsForeignWindowAboveRaisedPeers(
                    bandHandles,
                    exemptShellDesktopWindows: true);
                if (healed && !stillTorn)
                {
                    if (DateTime.UtcNow - _lastIdleBandTornInfoLogUtc >
                        IdleBandTornInfoLogInterval)
                    {
                        _lastIdleBandTornInfoLogUtc = DateTime.UtcNow;
                        App.Log(
                            "[ZOrder] Idle band torn; repaired via relative restore " +
                            $"reason={reason} count={bandHandles.Count} healed={healed}");
                    }
                    else
                    {
                        App.LogVerbose(
                            "[ZOrder] Idle band torn; repaired via relative restore " +
                            $"reason={reason} count={bandHandles.Count} healed={healed}");
                    }

                    QueueIdleWidgetZOrderNormalization($"{reason}-band-repaired");
                }
                else
                {
                    // Unresolved: a legitimately raised window likely owns the
                    // top (its own Deactivated funnel owns the descent). No
                    // requeue — the follow-up pass would re-detect the same
                    // tear and spin at the normalization cadence.
                    App.LogVerbose(
                        "[ZOrder] Idle band tear unresolved; deferring to window funnels " +
                        $"reason={reason} count={bandHandles.Count} healed={healed}");
                }

                return true;
            }
        }

        // Shadowless desktop widgets never auto-reorder resting peers on idle
        // passes. Peer-order restoration only runs on cohesion-exit (#302)
        // when an expanded capsule lease releases.
        if (!cohesionExit)
        {
            return false;
        }

        List<IDesktopWidgetWindow> candidates = GetLoadedDesktopWindows()
            .Where(window => window.Visible && !window.IsRaisedAboveDesktopLayer)
            .ToList();
        IReadOnlyList<IDesktopWidgetWindow> ordered =
            GetWindowsInIdleHighestFirstOrder(candidates);

        // Cohesion-exit normalization is deliberately peer-only. The current
        // highest widget supplies the global boundary, so a group restored
        // directly behind an activated application is not subsequently
        // flattened to HWND_BOTTOM.
        var peerHandles = ordered.Select(window => window.WindowHandle).ToList();
        IdleWidgetZOrderPolicy.PreferPeer(peerHandles, PreferredPeerHandle());
        bool applied = WidgetLayerService.ApplyPeerOrderHighestToLowest(peerHandles);
        App.LogVerbose(
            $"[ZOrder] Cohesion-exit peer normalize reason={reason} count={ordered.Count} " +
            $"applied={applied} order={FormatIdlePeerOrder(ordered)}");
        if (cohesionExit && applied)
        {
            // A cohesion-exit pass deliberately leaves the collapsed capsule's
            // relative residue untouched; follow up with a plain pass so the
            // band-integrity sweep above can evaluate the settled band.
            QueueIdleWidgetZOrderNormalization($"{reason}-band-sweep");
        }

        return applied;
    }

    private static IReadOnlyList<IDesktopWidgetWindow> GetWindowsInIdleHighestFirstOrder(
        IEnumerable<IDesktopWidgetWindow> windows,
        IntPtr expandedLeaseOwner = default)
    {
        Dictionary<IntPtr, IDesktopWidgetWindow> byHandle = windows
            .Where(window => window.WindowHandle != IntPtr.Zero)
            .GroupBy(window => window.WindowHandle)
            .ToDictionary(group => group.Key, group => group.First());
        IReadOnlyList<IdleWidgetZOrderCandidate> ordered =
            IdleWidgetZOrderPolicy.OrderHighestToLowest(
                byHandle.Values.Select(window =>
                {
                    Windows.Foundation.Rect bounds = window.RestingAnimationBounds;
                    bool hasExpandedLease =
                        (expandedLeaseOwner != IntPtr.Zero && window.WindowHandle == expandedLeaseOwner) ||
                        (window is WidgetWindowBase leaseBase && leaseBase.HasExpandedWidgetLayerLease);
                    bool isExpandedCapsule = window is WidgetWindowBase widgetBase && widgetBase.IsExpandedCapsule;
                    return new IdleWidgetZOrderCandidate(
                        window.WindowHandle,
                        GetAnimationWorkAreaKey(window),
                        bounds.Top,
                        bounds.Left,
                        window.Identity.SurfaceId,
                        HasExpandedLease: hasExpandedLease,
                        IsExpandedCapsule: isExpandedCapsule);
                }));
        return ordered
            .Select(candidate => byHandle[candidate.WindowHandle])
            .ToList();
    }

    private static string FormatIdlePeerOrder(
        IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        return string.Join(
            ',',
            windows.Select(window =>
                $"{window.Identity.ShortSurfaceId}@{window.RestingAnimationBounds.Top:F0}"));
    }

    private void RaiseVisibleWidgetsTemporarily(string reason)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode())
        {
            App.LogVerbose($"[ZOrder] BatchTemporaryRaise skipped pinned reason={reason}");
            return;
        }

        IReadOnlyList<IDesktopWidgetWindow> windows =
            GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(window => window.Visible));
        foreach (IDesktopWidgetWindow window in windows)
        {
            window.RaiseTemporarilyFromManager();
        }

        long generation = TrackTemporarilyRaisedWidgets(
            windows.Select(window => window.WindowHandle),
            reason);
        bool applied = WidgetLayerService.ApplyPeerOrderHighestToLowest(
            windows.Select(window => window.WindowHandle).ToList());
        QueueTemporaryRaisedWidgetRestore(
            $"{reason}-settled",
            generation,
            TimeSpan.FromMilliseconds(2300));

        App.Log(
            $"[ZOrder] BatchTemporaryRaise reason={reason} count={windows.Count} " +
            $"applied={applied} " +
            $"handles={string.Join(',', windows.Select(window => $"0x{window.WindowHandle.ToInt64():X}"))}");
    }

    public void ActivateAllVisibleWidgetsFromTitle(IntPtr activeHwnd)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode())
        {
            return;
        }

        List<IDesktopWidgetWindow> allVisibleWindows =
            GetLoadedDesktopWindows().Where(window => window.Visible).ToList();
        if (allVisibleWindows.Count == 0)
        {
            return;
        }

        IntPtr activeMonitor = !WidgetLayerService.UsesDynamicAllDisplaysClickRaiseMode() &&
                               activeHwnd != IntPtr.Zero
            ? Win32Helper.MonitorFromWindow(activeHwnd, Win32Helper.MONITOR_DEFAULTTONEAREST)
            : IntPtr.Zero;
        List<IDesktopWidgetWindow> visibleWindows = activeMonitor == IntPtr.Zero
            ? allVisibleWindows
            : allVisibleWindows
                .Where(window =>
                    window.WindowHandle == activeHwnd ||
                    Win32Helper.MonitorFromWindow(
                        window.WindowHandle,
                        Win32Helper.MONITOR_DEFAULTTONEAREST) == activeMonitor)
                .ToList();
        if (visibleWindows.Count == 0)
        {
            return;
        }

        // Rapid title interaction (press-release-press, or a flyout bouncing
        // focus back to the title bar) used to replay a full group raise for
        // every press even while the previous raise was still live. Reuse the
        // live raise within the suppress window instead of re-issuing the
        // Z-order transactions (#375).
        DateTime nowUtc = DateTime.UtcNow;
        if (TitleActivationRaisePolicy.ShouldSkipRepeatRaise(
                _temporaryRaiseLease.IsActive,
                _lastTitleActivationRaiseWindowHandle == activeHwnd,
                nowUtc - _lastTitleActivationRaiseUtc))
        {
            _lastTitleActivationRaiseUtc = nowUtc;
            App.LogVerbose(
                $"[ZOrder] TitleActivatedAll reuses live raise " +
                $"active=0x{activeHwnd.ToInt64():X}");
            return;
        }

        CancelDynamicBlankDesktopPromotion("title-group-activated");
        var handles = GetWindowsInIdleHighestFirstOrder(visibleWindows)
            .Select(window => window.WindowHandle)
            .ToList();
        _lastTitleActivationRaiseWindowHandle = activeHwnd;
        _lastTitleActivationRaiseUtc = nowUtc;
        long generation = TrackTemporarilyRaisedWidgets(
            handles,
            "title-activated-all");
        WidgetLayerService.BringGroupTemporarilyToFront(handles, activeHwnd);
        foreach (IDesktopWidgetWindow window in visibleWindows)
        {
            window.MarkRaisedAboveDesktopLayerFromManager();
        }
        RebedPassiveOtherDisplaySiblings(visibleWindows, "title-current-display");
        QueueTemporaryRaisedWidgetRestore(
            "title-activated-all-fallback",
            generation,
            TimeSpan.FromMilliseconds(2300));
        App.LogVerbose($"[ZOrder] TitleActivatedAll active=0x{activeHwnd.ToInt64():X}");
    }

    private IntPtr _lastTitleActivationRaiseWindowHandle;
    private DateTime _lastTitleActivationRaiseUtc = DateTime.MinValue;

    /// <summary>
    /// Keeps a tray-raised widget group contiguous after one DeskBox window
    /// or one of its transient owned windows takes activation. Windows can
    /// otherwise insert the previously foreground application between the
    /// active widget and its peers, making the other widgets appear to fall
    /// behind that application.
    /// </summary>
    private DateTime _suppressRaisedGroupReassertUntilUtc = DateTime.MinValue;

    internal void SuppressRaisedGroupReassertBriefly()
    {
        // The popover is permanently topmost (set once at construction), so
        // its open/close no longer performs any band migration. The reassert
        // suppression is kept as a cheap safety net for the activation
        // hand-off that still accompanies a popover close.
        _suppressRaisedGroupReassertUntilUtc =
            DateTime.UtcNow + TimeSpan.FromMilliseconds(400);
    }

    private IntPtr _pendingRaisedGroupReassertHandle;
    private long _pendingRaisedGroupReassertGeneration;
    private string _pendingRaisedGroupReassertReason = string.Empty;
    private bool _raisedGroupReassertQueued;

    internal bool ReassertRaisedWidgetGroupAfterDeskBoxActivation(
        IntPtr activeWidgetHandle,
        string reason)
    {
        if (!_widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            WidgetLayerService.UsesDesktopPinnedMode() ||
            activeWidgetHandle == IntPtr.Zero ||
            !Win32Helper.IsWindow(activeWidgetHandle) ||
            !IsForegroundDeskBoxWindow() ||
            !_presentation.Contains(activeWidgetHandle) || BlocksOutsideDismiss ||
            DateTime.UtcNow < _suppressRaisedGroupReassertUntilUtc)
        {
            return false;
        }

        if (CallbackDepth.Depth > 0)
        {
            _pendingRaisedGroupReassertHandle = activeWidgetHandle;
            _pendingRaisedGroupReassertGeneration = _trayRaiseBatchGeneration;
            _pendingRaisedGroupReassertReason = reason;
            if (!_raisedGroupReassertQueued)
            {
                _raisedGroupReassertQueued = true;
                UiDispatch.PostAfterCallback(() =>
                {
                    _raisedGroupReassertQueued = false;
                    IntPtr target = _pendingRaisedGroupReassertHandle;
                    long generation = _pendingRaisedGroupReassertGeneration;
                    string deferredReason = _pendingRaisedGroupReassertReason;
                    _pendingRaisedGroupReassertHandle = IntPtr.Zero;
                    if (!_widgetsRaisedFromTray ||
                        _isTogglingWidgetsDesktopLayer ||
                        generation != _trayRaiseBatchGeneration ||
                        !Win32Helper.IsWindowInCurrentProcess(target) ||
                        !WidgetLayerService.IsWindowOrOwnedByWidget(
                            Win32Helper.GetForegroundWindow(),
                            target))
                    {
                        return;
                    }

                    _ = ReassertRaisedWidgetGroupAfterDeskBoxActivation(
                        target,
                        deferredReason);
                });
            }

            return false;
        }

        IReadOnlyList<IDesktopWidgetWindow> visibleWindows =
            GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(window => window.Visible && _presentation.Contains(window.WindowHandle)));
        if (!visibleWindows.Any(window =>
                window.WindowHandle == activeWidgetHandle))
        {
            return false;
        }

        List<IntPtr> handles = [activeWidgetHandle];
        handles.AddRange(visibleWindows
            .Select(window => window.WindowHandle)
            .Where(handle => handle != activeWidgetHandle));
        IntPtr foreground = Win32Helper.GetForegroundWindow();
        ObserveRaisedCapture(foreground);
        if (_raisedCapture.ConsumeReturn(foreground) &&
            !WidgetLayerService.IsForeignWindowAboveRaisedPeers(handles, exemptShellDesktopWindows: true))
        {
            // Windows already restored focus to the intact group on Esc.
            return true;
        }

        bool applied =
            WidgetLayerService.ApplyRaisedGroupReassertOrder(handles, activeWidgetHandle);
        App.LogVerbose(
            $"[ZOrder] Raised group reasserted reason={reason} " +
            $"active=0x{activeWidgetHandle.ToInt64():X} " +
            $"count={handles.Count} applied={applied}");
        return applied;
    }

    private bool ObserveRaisedCapture(IntPtr foreground) =>
        _raisedCapture.Hold(foreground, _foregroundAtRaiseTime, ref _hasDeskBoxForegroundSinceRaise);

    private void TryRestoreRaisedWidgetsAfterInteraction(string reason, long generation, IntPtr foreground)
    {
        if (!_widgetsRaisedFromTray ||
            generation != _trayRaiseBatchGeneration ||
            _isTogglingWidgetsDesktopLayer ||
            IsWidgetInteractionActive || BlocksOutsideDismiss ||
            ShellContextMenuProxy.IsMenuRoundInFlight ||
            DateTime.UtcNow < _suppressTrayLayerRestoreUntilUtc)
        {
            return;
        }

        if (WidgetLayerService.UsesQuickRevealMode() &&
            (_quickRevealOutsideInteraction.ShouldHoldForegroundDismiss ||
             Win32Helper.IsAnyMouseButtonDown()))
        {
            App.LogVerbose(
                $"[QuickReveal] RaisedState held during external pointer press/drag reason={reason}");
            return;
        }

        if (foreground == IntPtr.Zero)
        {
            // Activation is mid-transition — for example an owned popover
            // hid itself while its owner widget is being activated, leaving
            // the foreground briefly unassigned. Treat the gap as "still
            // ours" instead of reading it as a DeskBox leave.
            return;
        }

        if (IsDeskBoxForegroundWindow(foreground))
        {
            if (_outsideMousePressObserved && !WidgetLayerService.UsesQuickRevealMode())
            {
                _outsideMousePressObserved = false;
                App.Log($"[TrayBatch] RaisedState released reason={reason}-outside-click foreground=0x{foreground.ToInt64():X}");
                CompleteRaisedSessionAfterExternalInteraction(
                    $"{reason}-outside-click",
                    outsideInteraction: true);
                return;
            }

            if (_presentation.Yielded && WidgetLayerService.UsesQuickRevealMode() &&
                IsWidgetWindow(foreground))
                ResumeQuickReveal();
            _hasDeskBoxForegroundSinceRaise = true;
            App.LogVerbose($"[TrayBatch] RaisedState kept reason={reason} foreground=0x{foreground.ToInt64():X}");
            return;
        }

        if (IsTaskbarWindow(foreground))
        {
            if (QuickRevealTrayRaisePolicy.KeepsRaisedStateOnTaskbarForeground(
                    WidgetLayerService.UsesQuickRevealMode(),
                    _lastRaiseOriginatedFromTrayIcon))
            {
                App.LogVerbose(
                    $"[TrayBatch] RaisedState kept reason={reason} " +
                    "foreground=taskbar raiseSource=tray-icon");
                return;
            }

            if (WidgetLayerService.UsesQuickRevealMode())
            {
                QueueQuickRevealDismiss(
                    $"{reason}-taskbar",
                    outsideInteraction: true,
                    taskbarOrigin: true);
                return;
            }

            App.LogVerbose($"[TrayBatch] RaisedState kept reason={reason} foreground=taskbar");
            return;
        }

        if (!_hasDeskBoxForegroundSinceRaise)
        {
            // The raise happened while a foreign window owned the foreground (e.g.
            // an elevated app rejects our activation). Releasing the raised state
            // just because the foreground is not ours would undo the raise within
            // one tick, so we need evidence that the user actively switched away.
            //
            // Primary signal: the foreground window CHANGED to a different non-DeskBox
            // window since the raise. This is reliable because it does not depend on
            // GetAsyncKeyState (which only sees presses posted to our own thread).
            if (foreground != _foregroundAtRaiseTime && foreground != IntPtr.Zero)
            {
                App.Log($"[TrayBatch] RaisedState released reason={reason}-foreground-changed from=0x{_foregroundAtRaiseTime.ToInt64():X} to=0x{foreground.ToInt64():X}");
                CompleteRaisedSessionAfterExternalInteraction(
                    $"{reason}-foreground-changed",
                    outsideInteraction: true);
                return;
            }

            // Fallback: the foreground is still the same window as at raise time.
            // Use the 50ms mouse sampler's edge-detected _outsideMousePressObserved
            // flag (high-bit GetAsyncKeyState, reliable across processes) instead
            // of the legacy low-bit HasMouseButtonPressSinceLastQuery which fails
            // for clicks delivered to foreign windows.
            if (_outsideMousePressObserved)
            {
                _outsideMousePressObserved = false;
                App.Log($"[TrayBatch] RaisedState released reason={reason}-outside-click foreground=0x{foreground.ToInt64():X}");
                CompleteRaisedSessionAfterExternalInteraction(
                    $"{reason}-outside-click",
                    outsideInteraction: true);
            }

            return;
        }

        App.Log($"[TrayBatch] RaisedState released reason={reason}-deskbox-leave foreground=0x{foreground.ToInt64():X}");
        CompleteRaisedSessionAfterExternalInteraction(
            $"{reason}-deskbox-leave",
            outsideInteraction: true);
    }

    private void CompleteRaisedSessionAfterExternalInteraction(
        string reason,
        bool outsideInteraction)
    {
        if (WidgetLayerService.UsesQuickRevealMode())
        {
            QueueQuickRevealDismiss(reason, outsideInteraction);
            return;
        }

        RestoreRaisedWidgetsToDesktopLayer();
    }

    private void QueueQuickRevealDismiss(
        string reason,
        bool outsideInteraction,
        bool taskbarOrigin = false)
    {
        if (!HasVisibleWidgets || !_widgetsRaisedFromTray ||
            _presentation.RequestExit(BlocksOutsideDismiss || IsWidgetInteractionActive) is not { } stamp) return;

        var cursor = outsideInteraction ? TryGetCursorPosition() : null;
        uint pressedAt = unchecked((uint)Environment.TickCount);
        if (!App.UiDispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await ExecuteTrayVisibilityOperationAsync(reason, async () =>
                {
                    // Recheck after the visibility gate, not just at enqueue time.
                    if (!_presentation.ConsumeExit(stamp, BlocksOutsideDismiss || IsWidgetInteractionActive ||
                        !_widgetsRaisedFromTray || !WidgetLayerService.UsesQuickRevealMode() ||
                        ShellContextMenuProxy.IsMenuRoundInFlight || _isTogglingWidgetsDesktopLayer))
                        return;
                    _lastQuickRevealDismissUtc = DateTime.UtcNow;
                    _lastQuickRevealDismissTaskbarOrigin = taskbarOrigin;
                    if (cursor is { } point)
                        _quickRevealDesktopDismissTracker.Record(point.X, point.Y, pressedAt);
                    else
                        _quickRevealDesktopDismissTracker.Clear();
                    YieldQuickReveal();
                    await SetAllWidgetsVisibleCoreAsync(false);
                });
            }
            catch (Exception ex)
            {
                App.Log($"[QuickReveal] Dismiss failed reason={reason}: {ex}");
            }
        }))
        {
            _presentation.ConsumeExit(stamp, blocked: true);
        }
    }

    internal bool ConsumeQuickRevealDesktopDoubleClickDismiss(
        DesktopDoubleClickSequence sequence)
    {
        if (!WidgetLayerService.UsesQuickRevealMode())
        {
            _quickRevealDesktopDismissTracker.Clear();
            return false;
        }

        return _quickRevealDesktopDismissTracker.ConsumeIfSameSequence(sequence);
    }

    private void StartTrayLayerRestoreMonitor(
        bool hasRaisedWidgets,
        bool preserveSourceForeground = false)
    {
        if (!hasRaisedWidgets)
        {
            App.LogVerbose("[TrayBatch] RestoreMonitor not-started reason=no-raised-windows");
            StopTrayLayerRestoreMonitor();
            return;
        }

        _raisedCapture.Reset();
        _hasDeskBoxForegroundSinceRaise =
            !preserveSourceForeground && IsForegroundDeskBoxWindow();
        _trayLayerRestoreTimer ??= App.UiDispatcherQueue.CreateTimer();
        _trayLayerRestoreTimer.Stop();
        int restoreIntervalMs = WidgetLayerService.UsesQuickRevealMode() ? 50 : 80;
        _trayLayerRestoreTimer.Interval = TimeSpan.FromMilliseconds(restoreIntervalMs);
        _trayLayerRestoreTimer.Tick -= TrayLayerRestoreTimer_Tick;
        _trayLayerRestoreTimer.Tick += TrayLayerRestoreTimer_Tick;
        _trayLayerRestoreTimer.Start();
        App.LogVerbose(
            $"[TrayBatch] RaisedStateMonitor started intervalMs={restoreIntervalMs}");

        StartTrayMouseSampler();
    }

    private void StopTrayLayerRestoreMonitor()
    {
        _raisedCapture.Reset();
        if (_trayLayerRestoreTimer is not null)
        {
            _trayLayerRestoreTimer.Stop();
            _trayLayerRestoreTimer.Tick -= TrayLayerRestoreTimer_Tick;
            App.LogVerbose("[TrayBatch] RaisedStateMonitor stopped");
        }

        StopTrayMouseSampler();
    }

    // ── 50ms mouse sampler (方案 B) ──────────────────────────

    private void StartTrayMouseSampler()
    {
        // Pre-charge current button state so the press that triggered F7
        // (via keyboard hook) isn't mistaken for a new outside click.
        _lastMouseButtonsDown = Win32Helper.IsAnyMouseButtonDown();
        _outsideMousePressObserved = false;
        _quickRevealOutsideInteraction =
            QuickRevealOutsideInteractionState.CreateInitial(_lastMouseButtonsDown);

        int intervalMs = WidgetLayerService.UsesQuickRevealMode() ? 16 : 50;
        _trayMouseSamplerTimer ??= App.UiDispatcherQueue.CreateTimer();
        _trayMouseSamplerTimer.Stop();
        _trayMouseSamplerTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        _trayMouseSamplerTimer.Tick -= TrayMouseSamplerTimer_Tick;
        _trayMouseSamplerTimer.Tick += TrayMouseSamplerTimer_Tick;
        _trayMouseSamplerTimer.Start();
        App.LogVerbose($"[TrayBatch] MouseSampler started intervalMs={intervalMs}");
    }

    private void StopTrayMouseSampler()
    {
        _quickRevealOutsideInteraction = default;
        if (_trayMouseSamplerTimer is null)
        {
            return;
        }

        _trayMouseSamplerTimer.Stop();
        _trayMouseSamplerTimer.Tick -= TrayMouseSamplerTimer_Tick;
        App.LogVerbose("[TrayBatch] MouseSampler stopped");
    }

    internal static bool ShouldSkipTrayMouseSamplerTick(
        bool widgetsRaisedFromTray,
        bool isContextMenuInFlight,
        bool isTogglingDesktopLayer,
        bool withinRestoreSuppressionWindow,
        bool interactive = false) =>
        !WidgetPresentation.CanSampleOutside(widgetsRaisedFromTray, isTogglingDesktopLayer,
            interactive, isContextMenuInFlight, withinRestoreSuppressionWindow);

    private void TrayMouseSamplerTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!_widgetsRaisedFromTray)
        {
            StopTrayMouseSampler();
            return;
        }

        bool isDown = Win32Helper.IsAnyMouseButtonDown();
        if (ShouldSkipTrayMouseSamplerTick(
                _widgetsRaisedFromTray,
                ShellContextMenuProxy.IsMenuRoundInFlight,
                _isTogglingWidgetsDesktopLayer,
                DateTime.UtcNow < _suppressTrayLayerRestoreUntilUtc,
                IsWidgetInteractionActive || BlocksOutsideDismiss))
        {
            ResetOutsideInput();
            return;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (ObserveRaisedCapture(foreground))
        {
            // Selecting or annotating the screenshot is not an outside click.
            _lastMouseButtonsDown = isDown;
            _outsideMousePressObserved = false;
            _quickRevealOutsideInteraction = QuickRevealOutsideInteractionState.CreateInitial(isDown);
            return;
        }

        if (WidgetLayerService.UsesQuickRevealMode())
        {
            Win32Helper.POINT? cursor = TryGetCursorPosition();
            bool overDeskBox = IsPointerOverDeskBoxWindow(cursor);
            bool overTaskbar = IsPointerOverTaskbar(cursor);
            QuickRevealOutsideSampleResult step = _quickRevealOutsideInteraction.Step(
                isDown,
                cursor,
                overDeskBox,
                overTaskbar,
                Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG),
                Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG));
            _lastMouseButtonsDown = isDown;
            switch (step.Action)
            {
                case QuickRevealOutsideSampleActionKind.DismissOutsideClick:
                    QueueQuickRevealDismiss(
                        "mouse-sampler-outside-click",
                        outsideInteraction: true,
                        taskbarOrigin: step.TaskbarOrigin);
                    return;

                case QuickRevealOutsideSampleActionKind.DismissOutsideDragEnded:
                    QueueQuickRevealDismiss(
                        "mouse-sampler-outside-drag-ended",
                        outsideInteraction: true,
                        taskbarOrigin: false);
                    return;

                case QuickRevealOutsideSampleActionKind.KeepOpenAfterDropIntoDeskBox:
                    _foregroundAtRaiseTime = Win32Helper.GetForegroundWindow();
                    _hasDeskBoxForegroundSinceRaise = IsForegroundDeskBoxWindow();
                    _suppressTrayLayerRestoreUntilUtc =
                        DateTime.UtcNow + TimeSpan.FromMilliseconds(260);
                    App.Log("[QuickReveal] Kept open after external drag-drop into DeskBox");
                    return;

                default:
                    return;
            }
        }

        // Detect up→down edge (new press).
        if (isDown && !_lastMouseButtonsDown)
        {
            // Check cursor position at the moment of pressing.
            Win32Helper.POINT? cursor = TryGetCursorPosition();
            bool pressOverTaskbar = IsPointerOverTaskbar(cursor);
            if (!IsPointerOverDeskBoxWindow(cursor) && !pressOverTaskbar)
            {
                _outsideMousePressObserved = true;
                App.LogVerbose($"[TrayBatch] MouseSampler detected outside-press at={FormatPoint(cursor)}");
                _lastMouseButtonsDown = isDown;
                TryRestoreRaisedWidgetsAfterInteraction(
                    "mouse-sampler",
                    _trayRaiseBatchGeneration, foreground);
                return;
            }
        }

        _lastMouseButtonsDown = isDown;
    }

    private void TrayLayerRestoreTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!_widgetsRaisedFromTray)
        {
            StopTrayLayerRestoreMonitor();
            return;
        }

        if (_isTogglingWidgetsDesktopLayer ||
            DateTime.UtcNow < _suppressTrayLayerRestoreUntilUtc)
        {
            return;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (ObserveRaisedCapture(foreground)) return;

        if (ActiveDeskBoxDragRegistry.HasActiveDrag && IsExternalApplicationForeground(foreground))
        {
            // Let a hovered drop target receive the pointer without hiding its source.
            YieldQuickReveal();
        }

        TryRestoreRaisedWidgetsAfterInteraction(
            "restore-monitor",
            _trayRaiseBatchGeneration, foreground);
    }

    private static bool IsPointerOverDeskBoxWindow(Win32Helper.POINT? cursor)
    {
        if (!cursor.HasValue)
        {
            return false;
        }

        IntPtr pointerWindow = Win32Helper.WindowFromPoint(cursor.Value);
        return App.Current.IsDeskBoxOrTextInputExperienceWindow(pointerWindow);
    }

    private static bool HasExternalApplicationForeground() =>
        IsExternalApplicationForeground(Win32Helper.GetForegroundWindow());

    private static bool IsExternalApplicationForeground(IntPtr foreground)
    {
        return foreground != IntPtr.Zero && !IsDeskBoxForegroundWindow(foreground) &&
            !IsDesktopShellWindow(foreground) && !IsTaskbarWindow(foreground);
    }

    private static bool IsForegroundDeskBoxWindow()
    {
        IntPtr foregroundWindow = Win32Helper.GetForegroundWindow();
        return IsDeskBoxForegroundWindow(foregroundWindow);
    }

    private static bool IsDeskBoxForegroundWindow(IntPtr foregroundWindow)
    {
        return foregroundWindow != IntPtr.Zero &&
               App.Current.IsDeskBoxOrTextInputExperienceWindow(foregroundWindow);
    }

    private static bool IsPointerOverTaskbar(Win32Helper.POINT? cursor)
    {
        if (!cursor.HasValue)
        {
            return false;
        }

        IntPtr pointerWindow = Win32Helper.WindowFromPoint(cursor.Value);
        if (pointerWindow == IntPtr.Zero)
        {
            return false;
        }

        IntPtr currentWindow = pointerWindow;
        while (currentWindow != IntPtr.Zero)
        {
            if (IsTaskbarWindow(currentWindow))
            {
                return true;
            }

            currentWindow = Win32Helper.GetChildParent(currentWindow);
        }

        IntPtr rootWindow = Win32Helper.GetAncestor(pointerWindow, Win32Helper.GA_ROOT);
        return IsTaskbarWindow(rootWindow);
    }

    // Internal so WidgetLayerService's foreign-window walks share one taskbar
    // classification (tray, secondary taskbars, and the NotifyIcon overflow
    // popup are all neutral, never "foreign app windows").
    internal static bool IsTaskbarWindow(IntPtr hWnd)
    {
        return WindowOrAncestorHasClass(
            hWnd,
            value => string.Equals(value, "Shell_TrayWnd", StringComparison.Ordinal) ||
                     string.Equals(value, "Shell_SecondaryTrayWnd", StringComparison.Ordinal) ||
                     string.Equals(value, "NotifyIconOverflowWindow", StringComparison.Ordinal));
    }

    private static bool IsDesktopShellWindow(IntPtr hWnd)
    {
        return DesktopBlankHitTest.IsVerifiedDesktopShellWindow(
            hWnd,
            allowDefView: false);
    }

    private static bool WindowOrAncestorHasClass(IntPtr hWnd, Func<string, bool> predicate)
    {
        if (hWnd == IntPtr.Zero)
        {
            return false;
        }

        IntPtr currentWindow = hWnd;
        while (currentWindow != IntPtr.Zero)
        {
            if (WindowHasClass(currentWindow, predicate))
            {
                return true;
            }

            currentWindow = Win32Helper.GetChildParent(currentWindow);
        }

        IntPtr rootWindow = Win32Helper.GetAncestor(hWnd, Win32Helper.GA_ROOT);
        return WindowHasClass(rootWindow, predicate);
    }

    private static bool WindowHasClass(IntPtr hWnd, Func<string, bool> predicate)
    {
        if (hWnd == IntPtr.Zero)
        {
            return false;
        }

        Span<char> className = stackalloc char[256];
        int length = Win32Helper.GetClassName(hWnd, className);
        return length > 0 && predicate(new string(className[..length]));
    }

    private static Win32Helper.POINT? TryGetCursorPosition()
    {
        return Win32Helper.GetCursorPos(out var cursor) ? cursor : null;
    }

    private void SetWidgetsRaisedFromTray(bool raised)
    {
        if (_widgetsRaisedFromTray == raised)
        {
            if (raised)
            {
                _sessionManager.MarkRaisedSession("raised-state-kept");
            }

            return;
        }

        App.LogVerbose($"[TrayBatch] RaisedState changed { _widgetsRaisedFromTray } -> {raised}");
        _widgetsRaisedFromTray = raised;
        if (raised)
        {
            _sessionManager.MarkRaisedSession("tray-raised");
        }
        else if (HasVisibleWidgets)
        {
            _sessionManager.MarkDesktopResting("tray-restored");
        }
        else
        {
            _sessionManager.MarkHidden("tray-hidden");
        }

        TrayLayerStateChanged?.Invoke(raised);
        ApplyMonitorOcclusionState();
    }

    private static string FormatWidgetList(IReadOnlyList<WidgetConfig> widgets)
    {
        return widgets.Count == 0
            ? "[]"
            : "[" + string.Join(", ", widgets.Select(FormatWidget)) + "]";
    }

    private static string FormatWidget(WidgetConfig widget)
    {
        return $"{widget.Name}#{ShortId(widget.Id)} kind={widget.WidgetKind} visible={widget.IsVisible} disabled={widget.IsDisabled}";
    }

    private static string FormatHostWindow(IDesktopWidgetWindow window)
    {
        var identity = window.Identity;
        return $"{identity.LogDisplayName} kind={identity.WidgetKind} hwnd=0x{identity.WindowHandle.ToInt64():X}";
    }

    private static string ShortId(string id)
    {
        return string.IsNullOrWhiteSpace(id)
            ? "none"
            : id.Length <= 8 ? id : id[..8];
    }

    private static string FormatPoint(Win32Helper.POINT? point)
    {
        return point.HasValue ? $"{point.Value.X},{point.Value.Y}" : "unknown";
    }

    internal void PromotePeerWidgetsAfterDynamicBodyActivation(
        IntPtr activeWindowHandle)
    {
        if (activeWindowHandle == IntPtr.Zero ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            WidgetLayerService.UsesDesktopPinnedMode() ||
            WidgetLayerService.UsesQuickRevealMode() ||
            !WidgetLayerService.UsesDynamicGroupClickRaiseMode())
        {
            return;
        }

        CancelDynamicBlankDesktopPromotion("group-body-activated");
        IReadOnlyList<IDesktopWidgetWindow> allVisibleWindows =
            GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(static window => window.Visible));
        if (allVisibleWindows.Count == 0)
        {
            return;
        }

        IntPtr activeMonitor = !WidgetLayerService.UsesDynamicAllDisplaysClickRaiseMode()
            ? Win32Helper.MonitorFromWindow(activeWindowHandle, Win32Helper.MONITOR_DEFAULTTONEAREST)
            : IntPtr.Zero;
        IReadOnlyList<IDesktopWidgetWindow> visibleWindows = activeMonitor == IntPtr.Zero
            ? allVisibleWindows
            : allVisibleWindows
                .Where(window =>
                    window.WindowHandle == activeWindowHandle ||
                    Win32Helper.MonitorFromWindow(
                        window.WindowHandle,
                        Win32Helper.MONITOR_DEFAULTTONEAREST) == activeMonitor)
                .ToList();
        if (visibleWindows.Count == 0)
        {
            return;
        }

        List<IntPtr> handles = visibleWindows
            .Select(static window => window.WindowHandle)
            .ToList();
        List<IntPtr> orderedHandles = handles.Contains(activeWindowHandle)
            ? handles.Where(handle => handle != activeWindowHandle).Prepend(activeWindowHandle).ToList()
            : handles;
        bool needsBandLift =
            !_temporaryRaiseLease.IsActive ||
            visibleWindows.Any(static window => !window.IsRaisedAboveDesktopLayer) ||
            WidgetLayerService.IsForeignWindowAboveRaisedPeers(
                orderedHandles,
                exemptShellDesktopWindows: true);
        if (needsBandLift)
        {
            if (!WidgetLayerService.BringGroupToNormalBandWithoutActivation(
                    orderedHandles,
                    "dynamic-body-group-activated"))
            {
                return;
            }

            foreach (IDesktopWidgetWindow window in visibleWindows)
            {
                window.MarkRaisedAboveDesktopLayerFromManager();
            }
        }

        RebedPassiveOtherDisplaySiblings(visibleWindows, "body-current-display");
        long generation = TrackTemporarilyRaisedWidgets(
            orderedHandles,
            "dynamic-body-group-activated");
        QueueTemporaryRaisedWidgetRestore(
            "dynamic-body-group-activated-fallback",
            generation,
            TimeSpan.FromMilliseconds(2300));
        ApplyMonitorOcclusionState();
    }

    internal void RebedDynamicPassiveSiblingsAfterSingleActivation(
        IntPtr activeWindowHandle,
        string reason)
    {
        if (activeWindowHandle == IntPtr.Zero ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            WidgetLayerService.UsesDesktopPinnedMode() ||
            WidgetLayerService.UsesQuickRevealMode() ||
            WidgetLayerService.UsesDynamicGroupClickRaiseMode())
        {
            return;
        }

        // Preserve an active blank-desktop group summon in Single mode so its
        // monitor still lowers all summoned siblings when foreground leaves DeskBox.
        if (!_dynamicBlankDesktopPromoted)
        {
            CancelDynamicBlankDesktopPromotion("single-widget-activated");
        }
        WidgetLayerService.DetachSingleDynamicWidgetForInteraction(activeWindowHandle);
        ApplyMonitorOcclusionState();

        IntPtr expandedOwner = _expandedWidgetLayerLease.WindowHandle;
        List<IDesktopWidgetWindow> passiveSiblings = GetLoadedDesktopWindows()
            .Where(window =>
                window.Visible &&
                !window.IsRaisedAboveDesktopLayer &&
                window.WindowHandle != IntPtr.Zero &&
                window.WindowHandle != activeWindowHandle &&
                window.WindowHandle != expandedOwner &&
                Win32Helper.IsWindow(window.WindowHandle))
            .ToList();
        if (passiveSiblings.Count == 0)
        {
            return;
        }

        bool anyLeakedAboveForeign = passiveSiblings.Any(static sibling =>
            WidgetLayerService.FindForeignWindowBelow(sibling.WindowHandle) != IntPtr.Zero);
        if (!anyLeakedAboveForeign)
        {
            return;
        }

        IReadOnlyList<IDesktopWidgetWindow> orderedSiblings =
            GetWindowsInIdleHighestFirstOrder(passiveSiblings);
        _ = WidgetLayerService.RestoreGroupPreservingForeground(
            orderedSiblings.Select(static sibling => sibling.WindowHandle).ToList(),
            $"dynamic-single-passive-{reason}");
    }

    internal void NotifyPotentialDynamicDesktopClick(
        Win32Helper.POINT screenPoint,
        bool alreadyVerifiedBlank = false)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode() ||
            WidgetLayerService.UsesQuickRevealMode() ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            !HasVisibleWidgets)
        {
            return;
        }

        long nowTick = Environment.TickCount64;
        long previousTick = Volatile.Read(ref _lastDynamicDesktopCandidateTick);
        if (previousTick > 0 && nowTick - previousTick < 120)
        {
            return;
        }

        Volatile.Write(ref _lastDynamicDesktopCandidateTick, nowTick);
        if (alreadyVerifiedBlank)
        {
            DeskBox.Platform.UiDispatch.RunOrDefer(
                () => BeginDynamicBlankDesktopClickTracking(screenPoint));
            return;
        }

        if (Interlocked.CompareExchange(ref _dynamicDesktopProbeInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (DesktopBlankHitTest.IsBlankDesktopPoint(screenPoint))
                {
                    DeskBox.Platform.UiDispatch.RunOrDefer(
                        () => BeginDynamicBlankDesktopClickTracking(screenPoint));
                }
            }
            finally
            {
                Volatile.Write(ref _dynamicDesktopProbeInFlight, 0);
            }
        });
    }

    private void BeginDynamicBlankDesktopClickTracking(Win32Helper.POINT pressOrigin)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode() ||
            WidgetLayerService.UsesQuickRevealMode() ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            !HasVisibleWidgets)
        {
            return;
        }

        _dynamicBlankDesktopPressOrigin = pressOrigin;
        _dynamicBlankDesktopMonitor = Win32Helper.MonitorFromPoint(
            pressOrigin,
            Win32Helper.MONITOR_DEFAULTTONEAREST);
        if (!Win32Helper.IsLeftMouseButtonDown())
        {
            // Short tap already released before UI dispatch arrived: verify the
            // cursor did not drag across desktop icons before promoting.
            if (Win32Helper.GetCursorPos(out Win32Helper.POINT current) &&
                ExceedsSystemDragThreshold(pressOrigin, current))
            {
                return;
            }

            PromoteWidgetsFromDynamicBlankDesktopClick();
            return;
        }

        _dynamicBlankDesktopAwaitingClickRelease = true;
        EnsureDynamicBlankDesktopTimer(intervalMs: 24);
    }

    private void EnsureDynamicBlankDesktopTimer(int intervalMs)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        if (dispatcher is null)
        {
            return;
        }

        _dynamicBlankDesktopTimer ??= dispatcher.CreateTimer();
        _dynamicBlankDesktopTimer.Stop();
        _dynamicBlankDesktopTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        _dynamicBlankDesktopTimer.Tick -= DynamicBlankDesktopTimer_Tick;
        _dynamicBlankDesktopTimer.Tick += DynamicBlankDesktopTimer_Tick;
        _dynamicBlankDesktopTimer.Start();
    }

    private void DynamicBlankDesktopTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode() ||
            WidgetLayerService.UsesQuickRevealMode() ||
            _widgetsRaisedFromTray ||
            _isTogglingWidgetsDesktopLayer ||
            !HasVisibleWidgets)
        {
            CancelDynamicBlankDesktopPromotion("mode-or-session-changed");
            return;
        }

        if (_dynamicBlankDesktopAwaitingClickRelease)
        {
            if (Win32Helper.GetCursorPos(out Win32Helper.POINT current) &&
                ExceedsSystemDragThreshold(_dynamicBlankDesktopPressOrigin, current))
            {
                // User started a marquee selection drag on the desktop; keep
                // widgets resting undisturbed behind foreign windows.
                CancelDynamicBlankDesktopPromotion("desktop-marquee-drag");
                return;
            }

            if (!Win32Helper.IsLeftMouseButtonDown())
            {
                _dynamicBlankDesktopAwaitingClickRelease = false;
                PromoteWidgetsFromDynamicBlankDesktopClick();
            }

            return;
        }

        if (!_dynamicBlankDesktopPromoted)
        {
            StopDynamicBlankDesktopTimer();
            return;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return;
        }

        if (IsDeskBoxForegroundWindow(foreground) ||
            ShellContextMenuProxy.IsMenuRoundInFlight)
        {
            _dynamicBlankDesktopVisitedDeskBox = true;
            return;
        }

        if (!_dynamicBlankDesktopVisitedDeskBox &&
            (foreground == _dynamicBlankDesktopShellForeground ||
             IsDesktopShellWindow(foreground) ||
             IsTaskbarWindow(foreground)))
        {
            return;
        }

        RestoreDynamicBlankDesktopPromotedWidgets("foreground-left-desktop");
    }

    private void PromoteWidgetsFromDynamicBlankDesktopClick()
    {
        IReadOnlyList<IDesktopWidgetWindow> allVisibleWindows =
            GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(static window => window.Visible));
        IReadOnlyList<IDesktopWidgetWindow> visibleWindows =
            !WidgetLayerService.UsesDynamicAllDisplaysClickRaiseMode() &&
            _dynamicBlankDesktopMonitor != IntPtr.Zero
                ? RelativeLayerRestorePolicy.FilterToMonitor(
                    allVisibleWindows,
                    _dynamicBlankDesktopMonitor,
                    static window => Win32Helper.MonitorFromWindow(
                        window.WindowHandle,
                        Win32Helper.MONITOR_DEFAULTTONEAREST))
                : allVisibleWindows;
        if (visibleWindows.Count == 0)
        {
            CancelDynamicBlankDesktopPromotion("no-visible-windows");
            return;
        }

        List<IntPtr> handles = visibleWindows
            .Select(static window => window.WindowHandle)
            .ToList();
        if (!WidgetLayerService.BringGroupToNormalBandWithoutActivation(
                handles,
                "dynamic-blank-desktop"))
        {
            CancelDynamicBlankDesktopPromotion("raise-failed");
            return;
        }

        _dynamicBlankDesktopPromotedHandles.Clear();
        foreach (IDesktopWidgetWindow window in visibleWindows)
        {
            _dynamicBlankDesktopPromotedHandles.Add(window.WindowHandle);
            window.MarkRaisedAboveDesktopLayerFromManager();
        }

        _dynamicBlankDesktopPromoted = true;
        _dynamicBlankDesktopVisitedDeskBox = false;
        _dynamicBlankDesktopShellForeground = Win32Helper.GetForegroundWindow();
        EnsureDynamicBlankDesktopTimer(intervalMs: 80);
        App.LogVerbose(
            $"[ZOrder] Dynamic blank-desktop click raised group count={handles.Count}");
        ApplyMonitorOcclusionState();
    }

    private void RestoreDynamicBlankDesktopPromotedWidgets(string reason)
    {
        bool wasPromoted = _dynamicBlankDesktopPromoted;
        HashSet<IntPtr>? promotedFilter = _dynamicBlankDesktopPromotedHandles.Count > 0
            ? new HashSet<IntPtr>(_dynamicBlankDesktopPromotedHandles)
            : null;
        CancelDynamicBlankDesktopPromotion(reason);
        if (!wasPromoted)
        {
            return;
        }

        IReadOnlyList<IDesktopWidgetWindow> visibleWindows =
            GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(window =>
                    window.Visible &&
                    (promotedFilter is null || promotedFilter.Contains(window.WindowHandle))));
        if (visibleWindows.Count == 0)
        {
            return;
        }

        foreach (IDesktopWidgetWindow window in visibleWindows)
        {
            window.PrepareForGroupDesktopRestoreFromManager();
        }

        _idlePeerOrderGeneration++;
        _ = WidgetLayerService.RestoreGroupPreservingForeground(
            visibleWindows.Select(static window => window.WindowHandle).ToList(),
            $"dynamic-blank-desktop-{reason}",
            out RelativeLayerRestoreDisposition disposition);
        bool placedAtDesktopLayer =
            disposition != RelativeLayerRestoreDisposition.PreservePeerOrder;
        foreach (IDesktopWidgetWindow window in visibleWindows)
        {
            window.CompleteGroupDesktopRestoreFromManager(placedAtDesktopLayer);
        }
    }

    private void CancelDynamicBlankDesktopPromotion(string reason)
    {
        _dynamicBlankDesktopPromoted = false;
        _dynamicBlankDesktopAwaitingClickRelease = false;
        _dynamicBlankDesktopVisitedDeskBox = false;
        _dynamicBlankDesktopShellForeground = IntPtr.Zero;
        _dynamicBlankDesktopMonitor = IntPtr.Zero;
        _dynamicBlankDesktopPromotedHandles.Clear();
        StopDynamicBlankDesktopTimer();
    }

    private void StopDynamicBlankDesktopTimer()
    {
        if (_dynamicBlankDesktopTimer is null)
        {
            return;
        }

        _dynamicBlankDesktopTimer.Stop();
        _dynamicBlankDesktopTimer.Tick -= DynamicBlankDesktopTimer_Tick;
    }

    private static bool ExceedsSystemDragThreshold(
        Win32Helper.POINT origin,
        Win32Helper.POINT current)
    {
        int dragX = Math.Max(4, Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG));
        int dragY = Math.Max(4, Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG));
        return Math.Abs(current.X - origin.X) >= dragX ||
               Math.Abs(current.Y - origin.Y) >= dragY;
    }

    internal void RestoreForegroundToRaisedWidgetBeforeAuxiliaryHide(
        IntPtr closingAuxiliaryHwnd)
    {
        if (!_widgetsRaisedFromTray ||
            WidgetLayerService.UsesDesktopPinnedMode() ||
            closingAuxiliaryHwnd == IntPtr.Zero ||
            Win32Helper.GetForegroundWindow() != closingAuxiliaryHwnd)
        {
            return;
        }

        IDesktopWidgetWindow? target = GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(static window => window.Visible))
            .FirstOrDefault(static window =>
                window.WindowHandle != IntPtr.Zero &&
                Win32Helper.IsWindow(window.WindowHandle) &&
                Win32Helper.IsWindowVisible(window.WindowHandle));
        if (target is null)
        {
            return;
        }

        _suppressTrayLayerRestoreUntilUtc =
            DateTime.UtcNow + TimeSpan.FromMilliseconds(180);
        _ = Win32Helper.SetForegroundWindow(target.WindowHandle);
    }

    internal void NotifyTransientPopupDismissedFromWidget(IntPtr hostWindowHandle)
    {
        if (hostWindowHandle == IntPtr.Zero ||
            _widgetsRaisedFromTray ||
            WidgetLayerService.UsesDesktopPinnedMode())
        {
            return;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground == IntPtr.Zero || IsDeskBoxForegroundWindow(foreground))
        {
            return;
        }

        if (GetLoadedDesktopWindows()
                .FirstOrDefault(window => window.WindowHandle == hostWindowHandle) is ContentWidgetWindow hostWindow)
        {
            hostWindow.NotifyTransientPopupDismissedToExternalForeground();
        }
    }

    private void RebedPassiveOtherDisplaySiblings(
        IReadOnlyCollection<IDesktopWidgetWindow> raisedWindows,
        string reason)
    {
        if (WidgetLayerService.UsesDynamicAllDisplaysClickRaiseMode())
        {
            return;
        }

        HashSet<IntPtr> raisedHandles = raisedWindows
            .Select(static window => window.WindowHandle)
            .ToHashSet();
        IntPtr expandedOwner = _expandedWidgetLayerLease.WindowHandle;
        List<IDesktopWidgetWindow> passiveSiblings = GetLoadedDesktopWindows()
            .Where(window =>
                window.Visible &&
                !window.IsRaisedAboveDesktopLayer &&
                window.WindowHandle != IntPtr.Zero &&
                !raisedHandles.Contains(window.WindowHandle) &&
                window.WindowHandle != expandedOwner &&
                Win32Helper.IsWindow(window.WindowHandle))
            .ToList();
        if (passiveSiblings.Count == 0 ||
            !passiveSiblings.Any(static sibling =>
                WidgetLayerService.FindForeignWindowBelow(sibling.WindowHandle) != IntPtr.Zero))
        {
            return;
        }

        IReadOnlyList<IDesktopWidgetWindow> orderedSiblings =
            GetWindowsInIdleHighestFirstOrder(passiveSiblings);
        _ = WidgetLayerService.RestoreGroupPreservingForeground(
            orderedSiblings.Select(static sibling => sibling.WindowHandle).ToList(),
            $"dynamic-passive-other-display-{reason}");
    }

}
