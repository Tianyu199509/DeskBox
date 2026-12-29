using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    bool IDesktopWidgetWindow.IsHideAnimationRunning => IsHideAnimationRunning;

    internal void CancelPreparedCreationShow(bool configuredVisible)
    {
        HideWindowCore(keepIntent: true);
        if (!Visible && !IsClosing)
            UpdatePersistedVisibility(configuredVisible, persistVisibility: false);
        RestoreBackdropAfterInteraction();
    }

    public WidgetTrayAnimationProfile GetPlannedTrayAnimationProfile(bool isShowing) =>
        GetTrayAnimationProfile(isShowing);

    public WidgetTrayBatchAnimationEntry? BeginSharedTrayShowAnimation(int delayMs = 0)
    {
        long generation = TrayAnimation.NextGeneration();
        TrayAnimation.Stop();
        IsHideAnimationRunning = false;
        _isHidePrepared = false;

        var options = GetEffectiveTrayAnimationOptions();
        var profile = GetTrayAnimationProfile(isShowing: true);
        if (!profile.IsEnabled)
        {
            LogTrayWindow($"SharedShow skipped reason=animation-disabled gen={generation}");
            CompleteTrayShowWithoutAnimation();
            return null;
        }

        LogTrayWindow($"SharedShow gen={generation} durationMs={profile.DurationMs} delayMs={delayMs}");
        return TrayAnimation.BeginSharedAnimate(
            profile.ShowOffsetX,
            profile.ShowOffsetY,
            0,
            0,
            profile.ShowStartOpacity,
            WidgetTrayAnimationController.RestingOpacity,
            profile.ShowStartScale,
            WidgetTrayAnimationController.RestingScale,
            profile.DurationMs,
            true,
            generation,
            options.EasingIntensity,
            () =>
            {
                TrayAnimation.RestoreVisualState();
                TrayAnimation.RestoreWindowPosition();
                NotifyVisibleContentRevealCompleted();
            },
            failed: NotifyVisibleContentRevealCompleted,
            delayMs: delayMs);
    }

    public WidgetTrayBatchAnimationEntry? BeginSharedTrayHideAnimation(int delayMs = 0)
    {
        if (!_isHidePrepared || !IsHideAnimationRunning)
        {
            return null;
        }

        long generation = TrayAnimation.Generation;
        var options = GetEffectiveTrayAnimationOptions();
        var profile = GetTrayAnimationProfile(isShowing: false);
        if (!profile.IsEnabled)
        {
            LogTrayWindow($"SharedHide skipped reason=animation-disabled gen={generation}");
            CompleteTrayHideAnimation();
            return null;
        }

        LogTrayWindow($"SharedHide gen={generation} durationMs={profile.DurationMs} delayMs={delayMs}");
        return TrayAnimation.BeginSharedAnimate(
            0,
            0,
            profile.HideOffsetX,
            profile.HideOffsetY,
            WidgetTrayAnimationController.RestingOpacity,
            profile.HideEndOpacity,
            WidgetTrayAnimationController.RestingScale,
            profile.HideEndScale,
            profile.DurationMs,
            false,
            generation,
            options.EasingIntensity,
            () =>
            {
                if (!Visible)
                {
                    CompleteTrayHideAnimation();
                }
            },
            failed: CompleteTrayHideAnimation,
            delayMs: delayMs);
    }

    private void PlayTrayRaiseAnimation()
    {
        long generation = TrayAnimation.NextGeneration();
        TrayAnimation.Stop();
        IsHideAnimationRunning = false;
        _isHidePrepared = false;

        var profile = GetSingleWidgetAnimationProfile(isShowing: true);
        if (!profile.IsEnabled)
        {
            LogTrayWindow($"PlayShow skipped reason=animation-disabled gen={generation}");
            CompleteTrayShowWithoutAnimation();
            return;
        }

        LogTrayWindow($"PlayShow gen={generation} durationMs={profile.DurationMs}");
        TrayAnimation.Animate(
            profile.ShowOffsetX,
            profile.ShowOffsetY,
            0,
            0,
            profile.ShowStartOpacity,
            WidgetTrayAnimationController.RestingOpacity,
            profile.ShowStartScale,
            WidgetTrayAnimationController.RestingScale,
            profile.DurationMs,
            true,
            generation,
            SettingsService.WidgetAnimationEasingStandard,
            () =>
            {
                TrayAnimation.RestoreVisualState();
                TrayAnimation.RestoreWindowPosition();
                NotifyVisibleContentRevealCompleted();
            },
            failed: NotifyVisibleContentRevealCompleted);
    }

    private void StartTrayRaiseAnimationAfterVisualCommit(bool activateOnReveal)
    {
        _ = PlayTrayRaiseAnimationAfterVisualCommitCoreAsync(activateOnReveal);
    }

    private async Task PlayTrayRaiseAnimationAfterVisualCommitCoreAsync(bool activateOnReveal)
    {
        try
        {
            if (!Visible || IsClosing)
            {
                TrayAnimation.RevealWindowForTrayShow();
                return;
            }

            long preparedGeneration = TrayAnimation.Generation;
            try
            {
                if (TrayAnimation.IsWindowCloakedForTrayShow)
                {
                    await WaitForPreparedTrayShowCommitAsync();
                }
            }
            finally
            {
                TrayAnimation.RevealWindowForTrayShow();
            }

            if (!Visible || IsClosing || TrayAnimation.Generation != preparedGeneration)
            {
                return;
            }

            if (activateOnReveal)
            {
                ActivateRaisedFromTrayBatch();
            }

            PlayTrayRaiseAnimation();
        }
        catch (Exception ex)
        {
            try { TrayAnimation.RevealWindowForTrayShow(); }
            catch { }
            LogTrayWindow($"PlayTrayRaiseAnimationAfterVisualCommit failed: {ex.Message}");
        }
    }

    private void PlayTrayHideAnimation(Action completed)
    {
        long generation = TrayAnimation.Generation;
        var profile = GetSingleWidgetAnimationProfile(isShowing: false);
        if (!profile.IsEnabled)
        {
            LogTrayWindow($"PlayHide skipped reason=animation-disabled gen={generation}");
            completed();
            return;
        }

        LogTrayWindow($"PlayHide gen={generation} durationMs={profile.DurationMs}");
        TrayAnimation.Animate(
            0,
            0,
            profile.HideOffsetX,
            profile.HideOffsetY,
            WidgetTrayAnimationController.RestingOpacity,
            profile.HideEndOpacity,
            WidgetTrayAnimationController.RestingScale,
            profile.HideEndScale,
            profile.DurationMs,
            false,
            generation,
            SettingsService.WidgetAnimationEasingStandard,
            () =>
            {
                if (!Visible)
                {
                    completed();
                }
            },
            failed: CompleteTrayHideAnimation);
    }

    internal async Task PlayDeleteExitAnimationAsync()
    {
        if (!Visible || IsClosing || !DispatcherQueue.HasThreadAccess)
        {
            return;
        }

        var profile = GetSingleWidgetAnimationProfile(isShowing: false);
        if (!profile.IsEnabled)
        {
            return;
        }

        _autoRestoreTimer?.Stop();
        CancelPendingDesktopLayerRestore();
        SetTrayHideInputSuppressed(true);

        long generation = TrayAnimation.NextGeneration();
        TrayAnimation.Stop();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TrayAnimation.Animate(
            0,
            0,
            0,
            0,
            WidgetTrayAnimationController.RestingOpacity,
            profile.HideEndOpacity,
            WidgetTrayAnimationController.RestingScale,
            profile.HideEndScale,
            profile.DurationMs,
            false,
            generation,
            SettingsService.WidgetAnimationEasingStandard,
            () => tcs.TrySetResult(),
            failed: () => tcs.TrySetResult());

        await Task.WhenAny(tcs.Task, Task.Delay(profile.DurationMs + 50));
        TrayAnimation.Stop();
    }

    private void CompleteTrayHideAnimation()
    {
        if (Visible || IsClosing || _hideInProgress || !IsHideAnimationRunning)
        {
            return;
        }

        _hideInProgress = true;
        try
        {
            IsHideAnimationRunning = false;
            _isHidePrepared = false;
            TrayAnimation.Stop();
            FinishWindowHide(Environment.TickCount64, releaseBackdrop: false);
            LogTrayWindow("CompleteHide");
        }
        finally
        {
            _hideInProgress = false;
        }
    }

    // ── Title bar & layout ─────────────────────────────────────
}
