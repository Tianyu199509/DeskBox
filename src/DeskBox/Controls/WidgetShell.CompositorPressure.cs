using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Performance;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private bool _isPointerInsideShellCompositor;
    private bool _isShellParkedForCompositorPressure;
    private bool _isShellCompositorPressureAttached;
    private DispatcherQueueTimer? _shellCompositorParkTimer;

    internal bool IsParkedForCompositorPressure =>
        _isShellParkedForCompositorPressure &&
        !_isPointerInsideShellCompositor &&
        CompositorPressureCoordinator.Current.ShouldParkUnfocusedDecorativeAnimations;

    private bool CanRunShellTextMarqueeAnimations() =>
        !IsParkedForCompositorPressure &&
        (Application.Current is not App app ||
         app.SettingsService is null ||
         PerformanceSettingsPolicy.Resolve(app.SettingsService.Settings)
             .AllowTextMarqueeAnimations);

    private bool CanRunShellVinylRotationAnimations() =>
        !IsParkedForCompositorPressure &&
        (Application.Current is not App app ||
         app.SettingsService is null ||
         PerformanceSettingsPolicy.Resolve(app.SettingsService.Settings)
             .AllowVinylRotationAnimations);

    private bool CanRunShellCompactAmbientAnimations() =>
        !IsParkedForCompositorPressure &&
        (Application.Current is not App app ||
         app.SettingsService is null ||
         PerformanceSettingsPolicy.Resolve(app.SettingsService.Settings)
             .AllowCompactAmbientAnimations);

    private void AttachShellCompositorPressureTracking()
    {
        if (_isShellCompositorPressureAttached)
        {
            return;
        }

        _isShellCompositorPressureAttached = true;
        PointerEntered += OnShellCompositorPointerEntered;
        PointerMoved += OnShellCompositorPointerMoved;
        PointerExited += OnShellCompositorPointerExited;
        CompositorPressureCoordinator.StateChanged += OnShellCompositorPressureStateChanged;
        ReconcileShellCompositorPressureState(resyncIfUnparked: false);
    }

    private void DetachShellCompositorPressureTracking()
    {
        if (_isShellCompositorPressureAttached)
        {
            _isShellCompositorPressureAttached = false;
            PointerEntered -= OnShellCompositorPointerEntered;
            PointerMoved -= OnShellCompositorPointerMoved;
            PointerExited -= OnShellCompositorPointerExited;
            CompositorPressureCoordinator.StateChanged -= OnShellCompositorPressureStateChanged;
        }

        _isPointerInsideShellCompositor = false;
        _isShellParkedForCompositorPressure = false;
        ReleaseShellCompositorParkTimer();
    }

    private void OnShellCompositorPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInsideShellCompositor = true;
        ReconcileShellCompositorPressureState(resyncIfUnparked: true);
    }

    private void OnShellCompositorPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerInsideShellCompositor)
        {
            _isPointerInsideShellCompositor = true;
            ReconcileShellCompositorPressureState(resyncIfUnparked: true);
        }
    }

    private void OnShellCompositorPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInsideShellCompositor = false;
        ReconcileShellCompositorPressureState(resyncIfUnparked: false);
    }

    private void OnShellCompositorPressureStateChanged()
    {
        if (DispatcherQueue is { } queue && !queue.HasThreadAccess)
        {
            _ = queue.TryEnqueue(() => ReconcileShellCompositorPressureState(resyncIfUnparked: true));
            return;
        }

        ReconcileShellCompositorPressureState(resyncIfUnparked: true);
    }

    private void ReconcileShellCompositorPressureState(bool resyncIfUnparked)
    {
        if (!IsLoaded || !_isHostVisualActivityEnabled)
        {
            _shellCompositorParkTimer?.Stop();
            _isShellParkedForCompositorPressure = false;
            return;
        }

        bool shouldParkWhenIdle =
            CompositorPressureCoordinator.Current.ShouldParkUnfocusedDecorativeAnimations &&
            !_isPointerInsideShellCompositor;

        if (!shouldParkWhenIdle)
        {
            _shellCompositorParkTimer?.Stop();
            if (_isShellParkedForCompositorPressure)
            {
                _isShellParkedForCompositorPressure = false;
                if (resyncIfUnparked && _isCollapsed)
                {
                    QueueCompactMarquee();
                    RestartCompactVisualTimers();
                    if (_compactPresentation is { ShowVinyl: true } presentation)
                    {
                        UpdateCompactVinylRotation(presentation.IsPlaying);
                    }
                }
            }

            return;
        }

        if (_isShellParkedForCompositorPressure)
        {
            return;
        }

        if (_shellCompositorParkTimer is null)
        {
            if (DispatcherQueue is not { } queue)
            {
                return;
            }

            _shellCompositorParkTimer = queue.CreateTimer();
            _shellCompositorParkTimer.IsRepeating = false;
            _shellCompositorParkTimer.Interval = TimeSpan.FromMilliseconds(
                CompositorPressurePolicy.IdleHoverParkDelayMilliseconds);
            _shellCompositorParkTimer.Tick += ShellCompositorParkTimer_Tick;
            PerformanceLogger.RecordTransientUiTimerCreated();
        }

        if (!_shellCompositorParkTimer.IsRunning)
        {
            _shellCompositorParkTimer.Interval = TimeSpan.FromMilliseconds(
                CompositorPressurePolicy.IdleHoverParkDelayMilliseconds);
            _shellCompositorParkTimer.Start();
        }
    }

    private void ReleaseShellCompositorParkTimer()
    {
        DispatcherQueueTimer? timer = _shellCompositorParkTimer;
        if (timer is null)
        {
            return;
        }

        _shellCompositorParkTimer = null;
        if (timer.IsRunning)
        {
            timer.Stop();
        }

        timer.Tick -= ShellCompositorParkTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerReleased();
    }

    private void ShellCompositorParkTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!IsLoaded ||
            !_isHostVisualActivityEnabled ||
            _isPointerInsideShellCompositor ||
            !CompositorPressureCoordinator.Current.ShouldParkUnfocusedDecorativeAnimations)
        {
            return;
        }

        _isShellParkedForCompositorPressure = true;
        if (_isCollapsed)
        {
            StopCompactMarquee();
            StopCompactVinylRotation();
            StopCompactLiveIndeterminate();
        }
    }
}
