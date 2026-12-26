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
        string source = "raise-from-tray", CreationReveal? creation = null)
    {
        using var perfScope = PerformanceLogger.Measure("WidgetManager.RaiseWidgetsFromTray");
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
        IntPtr sourceForeground = Win32Helper.GetForegroundWindow();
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
        if (creation is null || creation.CoversAllDisplays)
            ClearStartupHiddenSession(source);
        try
        {
            CancelActiveTrayAnimationsAndRestorePositions();
            var candidates = _settingsService.Settings.Widgets
                .Where(IsSessionCandidate)
                .Where(widget => creation is null || creation.Participants.Contains(widget.Id))
                .ToList();
            App.LogVerbose($"[TrayBatch] Raise candidates={candidates.Count} widgets={FormatWidgetList(candidates)}");

            var windowsToRaise = new List<IDesktopWidgetWindow>();
            foreach (var widget in candidates)
            {
                try
                {
                    var window = await PrepareWidgetForBatchShowAsync(widget, showRaisedWhileInitializing: true);
                    if (window is null)
                    {
                        continue;
                    }

                    windowsToRaise.Add(window);
                }
                catch (Exception ex)
                {
                    App.Log($"[WidgetManager] Failed to prepare widget for tray raise '{widget.Name}' ({widget.Id}): {ex}");
                }
            }

            App.LogVerbose($"[TrayBatch] Raise prepared={windowsToRaise.Count}/{candidates.Count}");
            var windowsToAnimate = windowsToRaise
                .Where(window => !window.Visible)
                .ToList();
            PrepareTrayShowAnimations(windowsToAnimate);

            _widgetsRaisedFromTray = windowsToRaise.Count > 0;
            var shownWindows = new List<IDesktopWidgetWindow>();
            foreach (var window in windowsToRaise)
            {
                try
                {
                    if (creation is not null && !creation.Raise(window.Config.Id))
                    {
                        if (!window.Visible)
                            window.ShowPreparedAtDesktopLayer(
                                persistVisibility: false, deferRevealUntilAnimationReady: true);
                    }
                    else if (window.Visible)
                    {
                        window.EnsureRaisedFromTrayTopMost();
                    }
                    else
                    {
                        window.ShowPreparedRaisedFromTray(
                            persistVisibility: false,
                            deferRevealUntilAnimationReady: true);
                    }

                    shownWindows.Add(window);
                }
                catch (Exception ex)
                {
                    try { window.RevealPreparedTrayShow(); }
                    catch { }
                    App.Log($"[WidgetManager] Failed to show prepared widget from tray {FormatHostWindow(window)}: {ex}");
                }
            }

            await CommitAndRevealPreparedTrayShowWindowsAsync(shownWindows);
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
            SetWidgetsRaisedFromTray(shownWindows.Count > 0);
            if (WidgetLayerService.UsesQuickRevealMode())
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
                QueueTrayRaiseBandRecheck(
                    shownWindows,
                    _trayRaiseBatchGeneration);
            }

            App.LogVerbose($"[TrayBatch] Raise completed raised={_widgetsRaisedFromTray} prepared={windowsToRaise.Count} shown={shownWindows.Count} animated={windowsToAnimate.Count}");
            return _widgetsRaisedFromTray;
        }
        finally
        {
            _isTogglingWidgetsDesktopLayer = false;
            ApplyDeferredLayerSettings();
        }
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
                    try { window.RevealPreparedTrayShow(); }
                    catch { }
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
            RevealPreparedTrayShowWindows(windows);
            App.Log($"[TrayBatch] Error during batch animation: {ex}");
        }
    }

    private async Task CommitAndRevealPreparedTrayShowWindowsAsync(
        IReadOnlyList<IDesktopWidgetWindow> shownWindows)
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
            RevealPreparedTrayShowWindows(shownWindows);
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
        if (GetWindowsInIdleHighestFirstOrder(windows).FirstOrDefault() is not { } window)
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

        IReadOnlyList<IDesktopWidgetWindow> visibleWindows =
            GetWindowsInIdleHighestFirstOrder(
                windows.Where(window => window.Visible));
        IReadOnlyList<IntPtr> visibleHandles = visibleWindows
            .Select(window => window.WindowHandle)
            .ToList();
        if (WidgetLayerService.UsesQuickRevealMode())
        {
            // Quick reveal behaves like a system flyout: it stays above the
            // newly activated application without taking focus, then releases
            // TOPMOST only from each window's hide-animation completion path.
            if (!_sessionManager.HasPendingDialog) HoldQuickReveal(visibleHandles);
            return;
        }

        IntPtr activeHandle = visibleWindows.FirstOrDefault()?.WindowHandle ?? IntPtr.Zero;
        WidgetLayerService.BringGroupTemporarilyToFront(
            visibleHandles,
            activeHandle);
        WidgetLayerService.ApplyPeerOrderHighestToLowest(visibleHandles);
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
    private void QueueTrayRaiseBandRecheck(
        IReadOnlyList<IDesktopWidgetWindow> windows,
        long generation)
    {
        if (windows.Count == 0)
        {
            return;
        }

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

                if (windows.Any(window => window.IsTitleBarDragTransitionActive))
                {
                    return;
                }

                List<IntPtr> handles = windows
                    .Where(window => window.Visible && _presentation.Contains(window.WindowHandle) &&
                        Win32Helper.IsWindow(window.WindowHandle))
                    .Select(window => window.WindowHandle)
                    .ToList();
                if (handles.Count < 2 ||
                    !WidgetLayerService.IsForeignWindowAboveRaisedPeers(
                        handles,
                        exemptShellDesktopWindows: true))
                {
                    return;
                }

                WidgetLayerService.BringGroupTemporarilyToFront(handles, handles[0]);
                WidgetLayerService.ApplyPeerOrderHighestToLowest(handles);
                App.Log(
                    "[ZOrder] Raised band split repaired by delayed recheck " +
                    $"generation={generation} count={handles.Count} " +
                    $"active=0x{handles[0].ToInt64():X}");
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
