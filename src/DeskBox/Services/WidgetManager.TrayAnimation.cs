// Copyright (c) DeskBox. All rights reserved.

using DeskBox.Contracts;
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
/// Partial class containing TrayAnimation logic for WidgetManager.
/// </summary>
public sealed partial class WidgetManager
{

    private const double OffscreenAnimationPadding = 16.0;
    private long _trayRaiseBatchGeneration;
    private TrayForegroundHandoff? _taskbarHandoff;

    private static bool IsSwitchingApplications() =>
        Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Menu) &&
        Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Tab);

    private static TrayForegroundHandoff CaptureTrayForeground()
    {
        var source = Win32Helper.GetForegroundWindow();
        bool taskbar = IsTaskbarWindow(source) || (Win32Helper.IsWindowInCurrentProcess(source) &&
            WindowHasClass(source, static name => name == "DeskBoxTrayMessageWindow"));
        return new(source, taskbar, taskbar && Win32Helper.IsAnyMouseButtonDown(),
            taskbar && IsSwitchingApplications());
    }

    private static bool ForegroundHandedOff(TrayForegroundHandoff request)
    {
        var current = Win32Helper.GetForegroundWindow();
        bool external = current != request.Source && IsExternalApplicationForeground(current);
        if (!request.FromTaskbar) return request.Observe(current, external);
        bool down = Win32Helper.IsAnyMouseButtonDown();
        bool clicked = external && down && Win32Helper.GetCursorPos(out var point) &&
            Win32Helper.GetAncestor(Win32Helper.WindowFromPoint(point), Win32Helper.GA_ROOT) == current;
        return request.Observe(current, external, down, clicked, IsSwitchingApplications());
    }

    // Single shared driver for batch tray animations: one clock and one
    // atomic DeferWindowPos commit per frame, so all windows slide in
    // lockstep instead of staggering per-window (the "wave" effect).
    private readonly WidgetTrayBatchAnimationDriver _trayBatchAnimationDriver = new(App.LogVerbose);

    private void CancelStalledHideBatchForQueuedToggle()
    {
        UiDispatch.PostAfterCallback(() =>
        {
            if (_trayBatchAnimationDriver.IsHiding)
            {
                _trayBatchAnimationDriver.Cancel();
            }
        });
    }

    /// <summary>
    /// Bring desktop widgets to the front of the normal Z-order from the tray.
    /// </summary>
    public Task<bool?> RaiseWidgetsFromTrayAsync()
    {
        return RunOnUiThreadAsync(async () =>
        {
            if (_trayBatchAnimationDriver.IsHiding)
            {
                _trayBatchAnimationDriver.Cancel();
            }

            bool? result = null;
            await ExecuteTrayVisibilityOperationAsync(
                "raise-from-tray",
                async () => result = await RaiseWidgetsFromTrayCoreAsync());
            return result;
        });
    }

    private async Task<bool?> RaiseWidgetsFromTrayCoreAsync(
        string source = "raise-from-tray", CreationReveal? creation = null,
        TrayForegroundHandoff? request = null)
    {
        using var perfScope = PerformanceLogger.Measure("WidgetManager.RaiseWidgetsFromTray");
        // A shell choice owns the foreground until it completes. Dragging
        // without a prompt must still allow revealing a drop destination.
        if (DialogOwnsForeground || (request is not null && ForegroundHandedOff(request))) return null;
        // A user reveal ends any open removal grace (spec 5.6): the parked
        // topology restore applies before the widgets are shown.
        if (creation is null) EndRemovalGraceByUserAction?.Invoke();
        if (WidgetLayerService.UsesDesktopPinnedMode())
        {
            App.LogVerbose("[TrayBatch] Raise redirected to desktop-pinned show");
            await SetAllWidgetsVisibleCoreAsync(true);
            return false;
        }

        if (creation is null) OnRequestedDisplayReveal();
        var now = DateTime.UtcNow;
        bool preserveSourceForeground =
            WidgetLayerService.UsesQuickRevealMode() &&
            string.Equals(source, "desktop-double-click", StringComparison.Ordinal);
        request ??= CaptureTrayForeground();
        IntPtr sourceForeground = request.Source;
        double sinceLastToggleMs = (now - _lastTrayLayerToggleUtc).TotalMilliseconds;
        App.LogVerbose(
            $"[TrayBatch] Raise requested source={source} preserveSourceForeground={preserveSourceForeground} " +
            $"raised={_widgetsRaisedFromTray} toggling={_isTogglingWidgetsDesktopLayer} " +
            $"sinceLastMs={sinceLastToggleMs:F0} loadedFile={_fileWidgets.Count} loadedContent={_contentWidgets.Count}");
        // ⭐ 移除 320ms 节流限制，确保即时响应
        if (_isTogglingWidgetsDesktopLayer)
        {
            App.LogVerbose("[TrayBatch] Raise ignored reason=busy");
            return null;
        }

        _isTogglingWidgetsDesktopLayer = true;
        _lastTrayLayerToggleUtc = now;
        _lastRaiseOriginatedFromTrayIcon =
            string.Equals(source, "tray-icon", StringComparison.Ordinal);
        // A tray raise (tray icon, hotkey, desktop double-click, Quick Reveal)
        // is the first explicit user reveal of a hidden startup session.
        if (creation is null) ClearStartupHiddenSession(source);
        try
        {
            if (request.FromTaskbar) _taskbarHandoff = request;
            CancelActiveTrayAnimationsAndRestorePositions();
            var (windowsToRaise, windowsToAnimate) = await PrepareTrayBatchAsync(creation);
            if (DialogOwnsForeground || ForegroundHandedOff(request)) return null;
            bool wasRaised = _widgetsRaisedFromTray;
            var hidden = creation is null ? null : windowsToAnimate.Where(w => !w.Visible).Distinct()
                .ToDictionary(w => w, w => CaptureCreationVisibility(w.Config));
            var shownWindows = ShowPreparedBatch(windowsToRaise, windowsToAnimate, raise: true, creation);

            if (creation is null)
                await CommitAndRevealPreparedTrayShowWindowsAsync(shownWindows);
            else
            {
                // A dialog can open while the newly created surface paints.
                // Withdraw the optional peers before their cloaks come off.
                bool interrupted = false;
                await CommitAndRevealPreparedTrayShowWindowsAsync(shownWindows, () =>
                {
                    if (!DialogOwnsForeground && !ForegroundHandedOff(request)) return;
                    interrupted = true;
                    _widgetsRaisedFromTray = wasRaised;
                    FinishInterruptedCreation(creation, shownWindows, windowsToAnimate, hidden!);
                });
                if (interrupted) return false;
                // A cancelled creation leaves the startup-hidden peers at
                // rest. Deferred group restoration must still respect that.
                if (creation.CoversAllDisplays) ClearStartupHiddenSession(source);
            }
            _taskbarHandoff = null;
            // Group selection and the active virtual desktop can change
            // during the first-frame await. Never activate a stale host.
            shownWindows.RemoveAll(w => ObserveTrayWindow(w) == TrayWindowState.Unavailable);
            // Single scope still restores the other windows on this display,
            // but they must not join the foreground band or its delayed check.
            if (creation is { RaiseOnlyRequested: true })
                shownWindows.RemoveAll(window => !creation.Raise(window.Config.Id));

            // Keep the foreground that originated the request. Capturing after
            // showing the windows observes DeskBox's own temporary activation
            // instead of the desktop/application the user actually invoked it from.
            var participants = shownWindows.Select(static w => w.WindowHandle).ToHashSet();
            if (creation is not null && _presentation.HasMembers && !WidgetLayerService.UsesQuickRevealMode())
                ReturnToDesktop(GetLoadedDesktopWindows().Where(w =>
                    _presentation.Contains(w.WindowHandle) && !participants.Contains(w.WindowHandle)),
                    "creation-scope-replaced");
            if (WidgetLayerService.UsesQuickRevealMode())
                participants.UnionWith(GetLoadedDesktopWindows()
                    .Where(w => w.Visible && _presentation.Contains(w.WindowHandle)).Select(w => w.WindowHandle));
            _presentation.Begin(participants, global: creation is null);
            _foregroundAtRaiseTime = sourceForeground;
            _suppressTrayLayerRestoreUntilUtc = DateTime.UtcNow.AddMilliseconds(160);
            SetWidgetsRaisedFromTray(_presentation.HasMembers);
            if (!DialogOwnsForeground && ForegroundHandedOff(request))
            {
                // A slow first frame must not steal focus back from a new
                // app. Finish all prepared visuals before returning the band.
                foreach (var window in windowsToAnimate) CompleteInterruptedTrayShow(window);
                RestoreRaisedWidgetsToDesktopLayer(force: true);
                if (WidgetLayerService.UsesQuickRevealMode()) _hideAfterOperation = true;
                else SaveBatchVisibilityState();
                return false;
            }
            if (DialogOwnsForeground)
            {
                // The dialog may have arrived while waiting for the cold
                // frame. Do not activate a widget behind its owner's back.
                YieldQuickReveal();
            }
            else if (WidgetLayerService.UsesQuickRevealMode())
            {
                // Activation pulses TOPMOST back into the normal band for the
                // ordinary dynamic layer. In quick-reveal mode, activate first
                // and then establish the persistent, non-activating overlay.
                // A desktop double-click is still being delivered to Explorer;
                // activating DeskBox here makes that same click look like a later
                // deskbox-leave transition and immediately dismisses the reveal.
                if (!preserveSourceForeground)
                {
                    ActivateIdleHighestWindow(shownWindows);
                }

                QueueTrayRaiseTopMostConfirmation(shownWindows);
            }
            else
            {
                // The HWND_TOP group lift cannot cross the foreground window
                // while DeskBox is still a background process; activating the
                // idle-highest widget first gives the lift a foreground owner
                // so every raised window lands above the application the user
                // invoked from (first-raise-after-idle otherwise shows only
                // the activated widget).
                ActivateIdleHighestWindow(shownWindows);
                QueueTrayRaiseTopMostConfirmation(shownWindows);
            }
            PlayPreparedTrayShowAnimations(windowsToAnimate);
            // Release the raised group once the foreground leaves DeskBox (e.g. the
            // user clicks another app window). Start monitoring after launching the
            // show animation so the 2nd click's release bounce cannot cancel it mid-flight.
            StartTrayLayerRestoreMonitor(
                shownWindows.Count > 0,
                preserveSourceForeground);
            await _trayBatchAnimationDriver.WaitForIdleAsync();
            if (preserveSourceForeground && shownWindows.Count > 0)
            {
                _suppressTrayLayerRestoreUntilUtc = DateTime.UtcNow.AddMilliseconds(160);
            }
            SaveBatchVisibilityState();
            if (!WidgetLayerService.UsesQuickRevealMode() &&
                shownWindows.Count > 0)
            {
                // The one-shot band recheck must observe the settled band:
                // queued from the confirm itself, the delayed callback always
                // landed inside this raise's own toggle window (animations
                // run 137ms+ against an 80ms delay) and aborted on the
                // toggling guard — the guard's only effect was blocking the
                // raise that queued it. After the idle await the toggle
                // window has closed; a new raise or hide still aborts the
                // callback through the generation and session guards.
                QueueTrayRaiseBandRecheck(_trayRaiseBatchGeneration);
            }

            App.LogVerbose($"[TrayBatch] Raise completed raised={_widgetsRaisedFromTray} prepared={windowsToRaise.Count} shown={shownWindows.Count} animated={windowsToAnimate.Count}");
            return _widgetsRaisedFromTray;
        }
        finally
        {
            _taskbarHandoff = null;
            _isTogglingWidgetsDesktopLayer = false;
            if (_widgetsRaisedFromTray && WidgetLayerService.UsesQuickRevealMode())
                RestorePreferredPeerOrder();
        }
    }

    private async Task<(List<IDesktopWidgetWindow> Participants, List<IDesktopWidgetWindow> Pending)>
        PrepareTrayBatchAsync(CreationReveal? creation)
    {
        var candidates = _settingsService.Settings.Widgets.Where(IsSessionCandidate)
            .Where(widget => creation is null || creation.Participants.Contains(widget.Id)).ToList();
        var windows = new List<IDesktopWidgetWindow>(candidates.Count);
        foreach (var widget in candidates)
        {
            try
            {
                if (await PrepareWidgetForBatchShowAsync(widget, showRaisedWhileInitializing: true) is { } window)
                    windows.Add(window);
            }
            catch (Exception ex)
            {
                App.Log($"[TrayBatch] Failed to prepare widget id={widget.Id}: {ex.Message}");
            }
        }
        var pending = TrayToggleDecisionPolicy.PlanShow(windows, ObserveTrayWindow);
        App.LogVerbose($"[TrayBatch] prepared={windows.Count}/{candidates.Count} needsShow={pending.Count}");
        return (windows, pending);
    }

    // Visibility and foreground membership are independent. A creation
    // can reveal peers on the desktop while raising only the requested one.
    private List<IDesktopWidgetWindow> ShowPreparedBatch(IReadOnlyList<IDesktopWidgetWindow> participants,
        List<IDesktopWidgetWindow> pending, bool raise, CreationReveal? creation)
    {
        PrepareTrayShowAnimations(pending);
        if (raise) _widgetsRaisedFromTray = participants.Count > 0;
        var needsShow = new HashSet<IDesktopWidgetWindow>(pending, ReferenceEqualityComparer.Instance);
        var shown = new List<IDesktopWidgetWindow>(participants.Count);
        foreach (var window in participants)
        {
            try
            {
                bool foreground = raise && (creation is null || creation.Raise(window.Config.Id));
                if (needsShow.Contains(window))
                {
                    if (foreground)
                        window.ShowPreparedRaisedFromTray(persistVisibility: false, deferRevealUntilAnimationReady: true);
                    else
                        window.ShowPreparedAtDesktopLayer(persistVisibility: false, deferRevealUntilAnimationReady: true);
                }
                else if (foreground) window.EnsureRaisedFromTrayTopMost();
                shown.Add(window);
            }
            catch (Exception ex)
            {
                if (pending.Remove(window)) CompleteInterruptedTrayShow(window);
                App.Log($"[TrayBatch] Failed to show {FormatHostWindow(window)}: {ex.Message}");
            }
        }
        return shown;
    }

    private TrayWindowState ObserveTrayWindow(IDesktopWidgetWindow window) =>
        !IsSessionCandidate(window.Config) || window.IsTitleBarDragTransitionActive ||
        window is WidgetWindowBase { IsClosing: true }
            ? TrayWindowState.Unavailable
            : TrayToggleDecisionPolicy.Observe(window.WindowHandle, window.Visible, window.IsTrayShowWindowCloaked);

    private static void CompleteInterruptedTrayShow(IDesktopWidgetWindow window)
    {
        try { window.CompleteTrayShowWithoutAnimation(); }
        catch (Exception ex) { App.Log($"[TrayBatch] Show recovery failed: {ex.Message}"); }
        try { window.RestoreBackdropAfterInteraction(); }
        catch (Exception ex) { App.LogVerbose($"[TrayBatch] Backdrop recovery failed: {ex.Message}"); }
    }

    private async Task<IDesktopWidgetWindow?> PrepareWidgetForBatchShowAsync(
        WidgetConfig config,
        bool showRaisedWhileInitializing = false)
    {
        if (IsDeleted(config.Id))
        {
            App.LogVerbose($"[TrayBatch] Prepare skipped reason=deleted widget={FormatWidget(config)}");
            return null;
        }

        if (config.IsDisabled || ScreenPresence.Hidden(_settingsService.Settings,config))
        {
            App.LogVerbose($"[TrayBatch] Prepare skipped reason=disabled widget={FormatWidget(config)}");
            return null;
        }

        if (config.WidgetKind != WidgetKind.File)
        {
            if (IsContentFeatureWidgetKind(config.WidgetKind))
            {
                if (!GetFeatureWidgetEnabledState(config.WidgetKind))
                {
                    App.LogVerbose($"[TrayBatch] Prepare skipped reason=feature-disabled widget={FormatWidget(config)}");
                    return null;
                }

                if (_contentWidgets.TryGetValue(config.Id, out var existingContent))
                {
                    App.LogVerbose($"[TrayBatch] Prepare useLoaded content widget={FormatWidget(config)} {FormatHostWindow(existingContent)}");
                    existingContent.RestoreBoundsForCurrentTopology();
                    return existingContent;
                }

                App.LogVerbose($"[TrayBatch] Prepare createContent widget={FormatWidget(config)} raisedInit={showRaisedWhileInitializing}");
                return await CreateRegisteredWidgetFromConfigAsync(
                    config,
                    keepPreparedForAnimation: true,
                    showRaisedWhileInitializing: showRaisedWhileInitializing);
            }

            App.LogVerbose($"[TrayBatch] Prepare skipped reason=unsupported-kind widget={FormatWidget(config)}");
            return null;
        }

        if (GetLoadedWindow(config.Id) is { } existing)
        {
            App.LogVerbose($"[TrayBatch] Prepare useLoaded widget={FormatWidget(config)} {FormatHostWindow(existing)}");
            existing.RestoreBoundsForCurrentTopology();
            return existing;
        }

        App.LogVerbose($"[TrayBatch] Prepare createFile widget={FormatWidget(config)} raisedInit={showRaisedWhileInitializing}");
        var window = await CreateRegisteredWidgetFromConfigAsync(
            config,
            keepPreparedForAnimation: true,
            showRaisedWhileInitializing: showRaisedWhileInitializing);
        return window;
    }

    private void CancelActiveTrayAnimationsAndRestorePositions()
    {
        _trayBatchAnimationDriver.Cancel();
        TrayAnimationInterruptionCoordinator.CancelAndRestore(
            GetLoadedDesktopWindows(),
            window => window.CancelTrayAnimationAndRestorePosition(),
            (window, ex) => App.Log(
                $"[TrayBatch] Failed to reset interrupted animation " +
                $"{FormatHostWindow(window)}: {ex}"));
    }

    private void PlayPreparedTrayShowAnimations(
        IReadOnlyList<IDesktopWidgetWindow> windows,
        WidgetAnimationOptions? optionsOverride = null,
        bool? staggerOverride = null)
    {
        if (windows.Count == 0)
        {
            return;
        }

        App.LogVerbose($"[TrayBatch] Starting batch show for {windows.Count} widgets...");

        // ⭐ 统一驱动：同一时钟 + DeferWindowPos 原子批量提交，所有窗口锁步滑动
        try
        {
            ApplyTrayAnimationGroupOffset(windows);

            var options = optionsOverride ?? WidgetAnimationSettings.From(_settingsService.Settings);
            bool staggerEnabled = staggerOverride ??
                _settingsService.Settings.WidgetShell.WidgetAnimationStaggerEnabled;
            int[] delays = ComputeBatchStaggerDelaysMs(
                windows,
                isShowing: true,
                options,
                staggerEnabled);

            var entries = new List<WidgetTrayBatchAnimationEntry>(windows.Count);
            for (int index = 0; index < windows.Count; index++)
            {
                var window = windows[index];
                try
                {
                    var entry = window.BeginSharedTrayShowAnimation(delays[index]);
                    if (entry is not null)
                    {
                        entries.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    CompleteInterruptedTrayShow(window);
                    App.Log($"[WidgetManager] Failed to play widget show animation {window}: {ex}");
                }
            }

            _trayBatchAnimationDriver.Start(
                entries,
                options.ShowDurationMs,
                options.EasingIntensity,
                isShowing: true,
                startDelayFrames: 0);
            _ = RestoreInteractionBackdropsWhenIdleAsync(windows);
        }
        catch (Exception ex)
        {
            foreach (var window in windows) CompleteInterruptedTrayShow(window);
            App.Log($"[TrayBatch] Error during batch animation: {ex}");
        }
    }

    private async Task CommitAndRevealPreparedTrayShowWindowsAsync(
        IReadOnlyList<IDesktopWidgetWindow> shownWindows, Action? beforeReveal = null)
    {
        try
        {
            IDesktopWidgetWindow? cloakedWindow = null;
            for (int index = 0; index < shownWindows.Count; index++)
            {
                if (shownWindows[index].IsTrayShowWindowCloaked)
                {
                    // The commit is shared. Prefer a cold participant so a
                    // warm first window cannot skip the first-frame wait.
                    cloakedWindow ??= shownWindows[index];
                    if (shownWindows[index] is ContentWidgetWindow { NeedsColdTrayFrame: true } cold)
                    {
                        cloakedWindow = cold;
                        break;
                    }
                }
            }

            if (cloakedWindow is not null)
            {
                await cloakedWindow.WaitForPreparedTrayShowCommitAsync();
            }
        }
        catch (Exception ex)
        {
            App.Log($"[TrayBatch] Prepared show visual commit wait failed: {ex}");
        }
        finally
        {
            try { beforeReveal?.Invoke(); }
            finally { RevealPreparedTrayShowWindows(shownWindows); }
        }
    }

    private void RevealPreparedTrayShowWindows(
        IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        WidgetTrayAnimationPreparation.RevealAllSafely(
            windows,
            static window => window.RevealPreparedTrayShow(),
            (window, ex) => App.Log(
                $"[TrayBatch] Failed to reveal prepared widget {FormatHostWindow(window)}: {ex}"));
    }

    private void PrepareTrayShowAnimations(IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        ApplyTrayAnimationGroupOffset(windows);
        foreach (var window in windows)
        {
            try
            {
                window.PrepareTrayShowAnimation();
                window.SimplifyBackdropForInteraction();
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Failed to prepare widget show animation {FormatHostWindow(window)}: {ex}");
            }
        }
    }

    private void PlayPreparedTrayHideAnimations(
        IReadOnlyList<IDesktopWidgetWindow> windows,
        WidgetAnimationOptions? optionsOverride = null,
        bool? staggerOverride = null)
    {
        if (windows.Count == 0)
        {
            return;
        }

        App.LogVerbose($"[TrayBatch] Starting batch hide for {windows.Count} widgets...");

        // ⭐ 与批量显示相同：统一驱动 + DeferWindowPos 原子批量提交
        try
        {
            ApplyTrayAnimationGroupOffset(windows);

            var options = optionsOverride ?? WidgetAnimationSettings.From(_settingsService.Settings);
            bool staggerEnabled = staggerOverride ??
                _settingsService.Settings.WidgetShell.WidgetAnimationStaggerEnabled;
            int[] delays = ComputeBatchStaggerDelaysMs(
                windows,
                isShowing: false,
                options,
                staggerEnabled);

            var entries = new List<WidgetTrayBatchAnimationEntry>(windows.Count);
            for (int index = 0; index < windows.Count; index++)
            {
                var window = windows[index];
                try
                {
                    var entry = window.BeginSharedTrayHideAnimation(delays[index]);
                    if (entry is not null)
                    {
                        entries.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    App.Log($"[WidgetManager] Failed to play widget hide animation {FormatHostWindow(window)}: {ex}");
                }
            }

            _trayBatchAnimationDriver.Start(
                entries,
                options.HideDurationMs,
                options.EasingIntensity,
                isShowing: false,
                startDelayFrames: 0);
            _ = RestoreInteractionBackdropsWhenIdleAsync(windows);
        }
        catch (Exception ex)
        {
            App.Log($"[TrayBatch] Error during batch animation: {ex}");
        }
    }

    private static int[] ComputeBatchStaggerDelaysMs(
        IReadOnlyList<IDesktopWidgetWindow> windows,
        bool isShowing,
        WidgetAnimationOptions options,
        bool staggerEnabled)
    {
        if (!staggerEnabled ||
            windows.Count <= 1 ||
            WidgetAnimationSettings.NormalizeEffect(options.Effect) == SettingsService.WidgetAnimationEffectNone)
        {
            return new int[windows.Count];
        }
        var items = new List<(double BaseX, double BaseY, double MotionX, double MotionY)>(windows.Count);
        for (int index = 0; index < windows.Count; index++)
        {
            IDesktopWidgetWindow window = windows[index];
            var rest = window.RestingAnimationBounds;
            var profile = window.GetPlannedTrayAnimationProfile(isShowing);
            double motionX = isShowing ? -profile.ShowOffsetX : profile.HideOffsetX;
            double motionY = isShowing ? -profile.ShowOffsetY : profile.HideOffsetY;
            items.Add((rest.X, rest.Y, motionX, motionY));
        }

        return WidgetAnimationSettings.ComputeStaggerDelaysMs(items, staggerEnabled, options.Effect);
    }

    /// <summary>
    /// Restores each window's full blurred legacy acrylic once the batch slide
    /// finishes, so Win10 interaction simplification never outlives the tray
    /// animation. No-op for windows that were never simplified.
    /// </summary>
    private async Task RestoreInteractionBackdropsWhenIdleAsync(
        IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        try
        {
            await _trayBatchAnimationDriver.WaitForIdleAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[TrayBatch] Backdrop restore idle wait failed: {ex}");
        }

        foreach (var window in windows)
        {
            try
            {
                window.RestoreBackdropAfterInteraction();
            }
            catch (Exception ex)
            {
                App.Log($"[TrayBatch] Failed to restore backdrop {FormatHostWindow(window)}: {ex}");
            }
        }
    }

    private void ApplyTrayAnimationGroupOffset(IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        if (windows.Count == 0)
        {
            return;
        }

        foreach (var window in windows)
        {
            window.SetTrayAnimationOffsetOverride(null, null);
        }

        var options = WidgetAnimationSettings.From(_settingsService.Settings);
        if (!options.UsesGroupOffset)
        {
            return;
        }

        string direction = WidgetAnimationSettings.GetEffectiveSlideDirection(
            options.Effect, options.SlideDirection);
        if (direction == SettingsService.WidgetAnimationSlideDirectionNone)
        {
            return;
        }

        foreach (var group in windows.GroupBy(GetAnimationWorkAreaKey))
        {
            var groupWindows = group.ToList();
            if (groupWindows.Count == 0)
            {
                continue;
            }

            var workArea = GetAnimationWorkArea(groupWindows[0]);

            // Use resting bounds: during prepare/play the HWNDs are physically
            // displaced offscreen, which would collapse the group offset to ~0
            // and leave windows parked at their final position when uncloaked.
            double groupLeft = groupWindows.Min(window => window.RestingAnimationBounds.Left);
            double groupTop = groupWindows.Min(window => window.RestingAnimationBounds.Top);
            double groupRight = groupWindows.Max(window => window.RestingAnimationBounds.Right);
            double groupBottom = groupWindows.Max(window => window.RestingAnimationBounds.Bottom);

            // The group ejects past this monitor's work-area boundary on a
            // single axis; the other override stays 0. Windows crossing onto
            // an adjacent display dissolve per-window: each window fades over
            // its own boundary span inside the tray animation controller.
            double offsetX = 0;
            double offsetY = 0;
            switch (direction)
            {
                case SettingsService.WidgetAnimationSlideDirectionLeft:
                    offsetX = -(groupRight - workArea.X + OffscreenAnimationPadding);
                    break;

                case SettingsService.WidgetAnimationSlideDirectionUp:
                    offsetY = -(groupBottom - workArea.Y + OffscreenAnimationPadding);
                    break;

                case SettingsService.WidgetAnimationSlideDirectionDown:
                    offsetY = workArea.Y + workArea.Height - groupTop + OffscreenAnimationPadding;
                    break;

                default:
                    offsetX = workArea.X + workArea.Width - groupLeft + OffscreenAnimationPadding;
                    break;
            }

            foreach (var window in groupWindows)
            {
                window.SetTrayAnimationOffsetOverride(offsetX, offsetY);
            }
        }
    }

    private static string GetAnimationWorkAreaKey(IDesktopWidgetWindow window)
    {
        var workArea = GetAnimationWorkArea(window);
        return WidgetPositioningService.CreateMonitorKey(workArea);
    }

    private static Windows.Graphics.RectInt32 GetAnimationWorkArea(IDesktopWidgetWindow window)
    {
        return GetAnimationDisplayArea(window).WorkArea;
    }

    private static DisplayArea GetAnimationDisplayArea(IDesktopWidgetWindow window)
    {
        var point = new Windows.Graphics.PointInt32(
            (int)Math.Round(window.RestingAnimationBounds.Left + Math.Max(1.0, window.RestingAnimationBounds.Width) * 0.5),
            (int)Math.Round(window.RestingAnimationBounds.Top + Math.Max(1.0, window.RestingAnimationBounds.Height) * 0.5));
        return DisplayArea.GetFromPoint(point, DisplayAreaFallback.Primary);
    }

    private static void ActivateIdleHighestWindow(IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        if (GetWindowsInIdleHighestFirstOrder(windows.Where(IsLivePeer)).FirstOrDefault() is not { } window)
        {
            return;
        }

        try
        {
            window.ActivateRaisedFromTrayBatch();
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetManager] Failed to activate raised widget {FormatHostWindow(window)}: {ex}");
        }
    }

    private void QueueTrayRaiseTopMostConfirmation(IReadOnlyList<IDesktopWidgetWindow> windows)
    {
        if (windows.Count == 0)
        {
            return;
        }

        long generation = ++_trayRaiseBatchGeneration;
        ConfirmTrayRaiseTopMost(windows, generation);
    }

    private void ConfirmTrayRaiseTopMost(IReadOnlyList<IDesktopWidgetWindow> windows, long generation)
    {
        if (generation != _trayRaiseBatchGeneration || !_widgetsRaisedFromTray)
        {
            return;
        }

        if (WidgetLayerService.UsesQuickRevealMode())
        {
            // A creation can join an existing Quick Reveal. Include the
            // previous members in the same non-activating placement.
            var visibleHandles = GetRaisedPeerOrder();
            if (!DialogOwnsForeground) HoldQuickReveal(visibleHandles);
            return;
        }

        var ordered = GetWindowsInIdleHighestFirstOrder(windows.Where(IsLivePeer))
            .Select(w => w.WindowHandle).ToList();
        if (ordered.Count == 0 || DialogOwnsForeground) return;
        WidgetLayerService.BringGroupTemporarilyToFront(ordered, ordered[0]);
        WidgetLayerService.ApplyPeerOrderHighestToLowest(ordered);
    }

    private const int TrayRaiseBandRecheckDelayMs = 80;

    /// <summary>
    /// One-shot band-integrity recheck after the synchronous raise
    /// confirmation. While DeskBox is still a background process the group
    /// lift cannot cross the then-foreground window, so a raise can settle
    /// into a split band where only the activated widget crossed the line;
    /// the Activated-driven reassert repairs that only after the user clicks
    /// a widget, leaving the split visible until then. Unlike the repeated
    /// v1.0.7 confirmations (removed in v1.2.9 for fighting the user's
    /// foreground switches) this aborts unless DeskBox still owns the
    /// foreground, never re-lifts when a foreign window legitimately covers
    /// the whole band, and skips windows mid title-bar drag.
    /// </summary>
    private void QueueTrayRaiseBandRecheck(long generation)
    {
        UiDispatch.RunOrDefer(async () =>
        {
            try
            {
                await Task.Delay(TrayRaiseBandRecheckDelayMs);
                if (generation != _trayRaiseBatchGeneration ||
                    !_widgetsRaisedFromTray ||
                    _isTogglingWidgetsDesktopLayer ||
                    IsWidgetInteractionActive ||
                    !IsForegroundDeskBoxWindow())
                {
                    return;
                }

                IntPtr foreground = Win32Helper.GetForegroundWindow();
                if (!_presentation.Contains(foreground) || BlocksOutsideDismiss ||
                    ShellContextMenuProxy.IsMenuRoundInFlight ||
                    GetLoadedDesktopWindows().Any(window => window.IsTitleBarDragTransitionActive))
                {
                    return;
                }

                var handles = GetRaisedPeerOrder(foreground);
                if (handles.Count < 2 || !handles.Contains(foreground)) return;
                if (!WidgetLayerService.IsForeignWindowAboveRaisedPeers(
                        handles, exemptShellDesktopWindows: true))
                {
                    // Activation may have changed only the peer order, with
                    // no other app splitting the group.
                    if (handles[0] != foreground)
                        WidgetLayerService.ApplyPeerOrderHighestToLowest(handles);
                    return;
                }

                if (Win32Helper.GetForegroundWindow() != foreground) return;
                WidgetLayerService.BringGroupTemporarilyToFront(handles, foreground);
                App.Log(
                    "[ZOrder] Raised band split repaired by delayed recheck " +
                    $"generation={generation} count={handles.Count} " +
                    $"active=0x{foreground.ToInt64():X}");
            }
            catch (Exception ex)
            {
                App.Log($"[ZOrder] Delayed tray-raise band recheck failed: {ex.Message}");
            }
        });
    }

    private void SaveBatchVisibilityState()
    {
        _settingsService.SaveDebounced(notifySubscribers: false);
    }

}
