using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Performance;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class MusicWidgetContent
{
    private bool _isPointerInsideCompositorHost;
    private bool _isParkedForCompositorPressure;
    private bool _isCompositorPressureTrackingAttached;
    private DispatcherQueueTimer? _compositorParkTimer;

    internal bool IsParkedForCompositorPressure =>
        _isParkedForCompositorPressure &&
        !_isPointerInsideCompositorHost &&
        CompositorPressureCoordinator.Current.ShouldParkUnfocusedDecorativeAnimations;

    /// <summary>
    /// Under <see cref="PerformanceSettingsPolicy.ModeResourceSaver"/>, "Auto"
    /// spectrum in the standard controls layout resolves to <c>SymmetricWave</c>
    /// (compositor <c>Visual.Scale</c> bars with zero XAML layout passes) rather
    /// than <c>AuroraSilk</c> (per-frame XAML <c>BezierSegment</c> mutation).
    /// Explicit <c>AuroraSilk</c> selection and <c>Balanced</c> mode still use
    /// <c>AuroraSilk</c>.
    /// </summary>
    internal static string ResolveStandardControlsAutoSpectrumFallback(string? performanceMode = null)
    {
        string? effectiveMode = performanceMode;
        if (string.IsNullOrWhiteSpace(effectiveMode) &&
            Application.Current is App { SettingsService: { } settingsService })
        {
            effectiveMode = PerformanceSettingsPolicy.Resolve(settingsService.Settings).Mode;
        }

        return string.Equals(
            effectiveMode,
            PerformanceSettingsPolicy.ModeResourceSaver,
            StringComparison.OrdinalIgnoreCase)
            ? SettingsService.MusicSpectrumStyleSymmetricWave
            : SettingsService.MusicSpectrumStyleAuroraSilk;
    }

    private bool CanRunMusicTextMarqueeAnimations() =>
        !IsParkedForCompositorPressure &&
        (Application.Current is not App app ||
         app.SettingsService is null ||
         PerformanceSettingsPolicy.Resolve(app.SettingsService.Settings)
             .AllowTextMarqueeAnimations);

    private bool CanRunMusicVinylRotationAnimations() =>
        !IsParkedForCompositorPressure &&
        (Application.Current is not App app ||
         app.SettingsService is null ||
         PerformanceSettingsPolicy.Resolve(app.SettingsService.Settings)
             .AllowVinylRotationAnimations);

    private void AttachCompositorPressureTracking()
    {
        if (_isDisposed || _isCompositorPressureTrackingAttached)
        {
            return;
        }

        _isCompositorPressureTrackingAttached = true;
        PointerEntered += OnCompositorHostPointerEntered;
        PointerMoved += OnCompositorHostPointerMoved;
        PointerExited += OnCompositorHostPointerExited;
        CompositorPressureCoordinator.StateChanged += OnCompositorPressureStateChanged;
        ReconcileCompositorPressureState(resyncVisualsIfUnparked: false);
    }

    private void DetachCompositorPressureTracking()
    {
        if (_isCompositorPressureTrackingAttached)
        {
            _isCompositorPressureTrackingAttached = false;
            PointerEntered -= OnCompositorHostPointerEntered;
            PointerMoved -= OnCompositorHostPointerMoved;
            PointerExited -= OnCompositorHostPointerExited;
            CompositorPressureCoordinator.StateChanged -= OnCompositorPressureStateChanged;
        }

        _isPointerInsideCompositorHost = false;
        _isParkedForCompositorPressure = false;
        ReleaseCompositorParkTimer();
    }

    private void OnCompositorHostPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInsideCompositorHost = true;
        ReconcileCompositorPressureState(resyncVisualsIfUnparked: true);
    }

    private void OnCompositorHostPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerInsideCompositorHost)
        {
            _isPointerInsideCompositorHost = true;
            ReconcileCompositorPressureState(resyncVisualsIfUnparked: true);
        }
    }

    private void OnCompositorHostPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInsideCompositorHost = false;
        ReconcileCompositorPressureState(resyncVisualsIfUnparked: false);
    }

    private void OnCompositorPressureStateChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (DispatcherQueue is { } queue && !queue.HasThreadAccess)
        {
            _ = queue.TryEnqueue(() =>
            {
                if (!_isDisposed)
                {
                    ReconcileCompositorPressureState(resyncVisualsIfUnparked: true);
                }
            });
            return;
        }

        ReconcileCompositorPressureState(resyncVisualsIfUnparked: true);
    }

    private void ReconcileCompositorPressureState(bool resyncVisualsIfUnparked)
    {
        if (_isDisposed || !IsLoaded || !_isHostWindowVisible || _isHostCompactCollapsed)
        {
            _compositorParkTimer?.Stop();
            _isParkedForCompositorPressure = false;
            return;
        }

        bool shouldParkWhenIdle =
            CompositorPressureCoordinator.Current.ShouldParkUnfocusedDecorativeAnimations &&
            !_isPointerInsideCompositorHost;

        if (!shouldParkWhenIdle)
        {
            _compositorParkTimer?.Stop();
            if (_isParkedForCompositorPressure)
            {
                _isParkedForCompositorPressure = false;
                if (resyncVisualsIfUnparked)
                {
                    ResumeFromCompositorPressurePark();
                }
            }

            return;
        }

        if (_isParkedForCompositorPressure)
        {
            return;
        }

        ArmCompositorParkTimer();
    }

    private void ArmCompositorParkTimer()
    {
        if (_compositorParkTimer is null)
        {
            if (DispatcherQueue is not { } queue)
            {
                return;
            }

            _compositorParkTimer = queue.CreateTimer();
            _compositorParkTimer.IsRepeating = false;
            _compositorParkTimer.Interval = TimeSpan.FromMilliseconds(
                CompositorPressurePolicy.IdleHoverParkDelayMilliseconds);
            _compositorParkTimer.Tick += CompositorParkTimer_Tick;
            PerformanceLogger.RecordTransientUiTimerCreated();
        }

        if (!_compositorParkTimer.IsRunning)
        {
            _compositorParkTimer.Interval = TimeSpan.FromMilliseconds(
                CompositorPressurePolicy.IdleHoverParkDelayMilliseconds);
            _compositorParkTimer.Start();
        }
    }

    private void ReleaseCompositorParkTimer()
    {
        DispatcherQueueTimer? timer = _compositorParkTimer;
        if (timer is null)
        {
            return;
        }

        _compositorParkTimer = null;
        if (timer.IsRunning)
        {
            timer.Stop();
        }

        timer.Tick -= CompositorParkTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerReleased();
    }

    private void CompositorParkTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_isDisposed ||
            !IsLoaded ||
            !_isHostWindowVisible ||
            _isHostCompactCollapsed ||
            _isPointerInsideCompositorHost ||
            !CompositorPressureCoordinator.Current.ShouldParkUnfocusedDecorativeAnimations)
        {
            return;
        }

        _isParkedForCompositorPressure = true;
        StopAllTextMarquees();
        UpdateRecordVinylRotation();
        UpdateRecordHorizontalVinylRotation();
        UpdateSpectrumVisuals(immediate: false);
    }

    private void ResumeFromCompositorPressurePark()
    {
        if (_isDisposed || !IsLoaded || !_isHostWindowVisible || _isHostCompactCollapsed)
        {
            return;
        }

        UpdateRecordVinylRotation();
        UpdateRecordHorizontalVinylRotation();
        UpdateSpectrumVisuals(immediate: false);
        if (ViewModel?.IsPlaying == true)
        {
            QueueAllTextMarquees();
        }
    }
}
