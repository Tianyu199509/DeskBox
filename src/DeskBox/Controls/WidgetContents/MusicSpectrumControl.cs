using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using DeskBox.Services;
using DeskBox.Services.Audio;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace DeskBox.Controls.WidgetContents;

public enum MusicSpectrumMode
{
    SymmetricWave = 0,
    WaveformScrub = 1,
    PeakHoldBars = 2,
    AuroraSilk = 3,
    MatrixLed = 4,
    VinylRadialHalo = 5,
    MiniBadge = 6
}

/// <summary>
/// Hardware-accelerated WinUI 3 audio spectrum visualizer for the Music widget.
/// Supports 6 low-overhead visual styles:
/// 1. <see cref="MusicSpectrumMode.SymmetricWave"/> — center-anchored pill bars (Composition Scale.Y)
/// 2. <see cref="MusicSpectrumMode.WaveformScrub"/> — played/unplayed progress-split acoustic pills
/// 3. <see cref="MusicSpectrumMode.PeakHoldBars"/> — bottom equalizer + gravity peak-hold glowing caps
/// 4. <see cref="MusicSpectrumMode.AuroraSilk"/> — dual-layer smooth Catmull-Rom Bezier aurora ribbons
/// 5. <see cref="MusicSpectrumMode.MatrixLed"/> — segmented micro-LED dot matrix (Composition Opacity)
/// 6. <see cref="MusicSpectrumMode.VinylRadialHalo"/> — 360-degree pre-rotated radial halo bars
/// </summary>
public sealed partial class MusicSpectrumControl : Grid
{
    private const int FrameIntervalMs = 32; // ~31 fps smooth updates
    private const int SilenceProbeIntervalMs = 250;
    internal const float SustainedSilenceSleepSeconds = 2.5f;
    internal const int MaxSupportedBars = 160;
    private const int LedRowCount = 5;
    internal const int DefaultSilkAnchorCount = 15; // 14 cubic Bezier segments at baseline width
    internal const int MaxSilkAnchorCount = 65;     // Up to 64 cubic Bezier segments on ultra-wide cards
    internal const double SilkTargetAnchorPitchPx = 18.5;
    internal const double SilkMinVirtualWidthPx = 256.0;
    internal const double ViewportEdgeSoftenWidthPx = 15.0;
    private const double BarViewportEdgeSoftenWidthPx = 12.0;

    public static readonly DependencyProperty AccentBrushProperty =
        DependencyProperty.Register(
            nameof(AccentBrush),
            typeof(Brush),
            typeof(MusicSpectrumControl),
            new PropertyMetadata(null, OnAccentBrushChanged));

    private readonly StackPanel _barPanel;
    private readonly Canvas _overlayCanvas;
    private readonly RectangleGeometry _viewportClip = new();
    private readonly List<Border> _barElements = new(MaxSupportedBars);
    private readonly List<Visual> _barVisuals = new(MaxSupportedBars);
    private readonly List<Border> _capElements = new(MaxSupportedBars);
    private readonly List<Visual> _capVisuals = new(MaxSupportedBars);
    private readonly Visual?[,] _ledVisuals = new Visual?[MaxSupportedBars, LedRowCount];
    private readonly List<Border> _ledTopCells = new(MaxSupportedBars);
    private readonly List<Border> _ledBodyCells = new(MaxSupportedBars * (LedRowCount - 1));

    private readonly MusicSpectrumFft _fft = new();
    private readonly float[] _pcmScratch = new float[MusicSpectrumFft.FftSize];
    private readonly float[] _bands24 = new float[MusicSpectrumFft.BandCount];
    private readonly float[] _targetBars = new float[MaxSupportedBars];
    private readonly float[] _smoothedBars = new float[MaxSupportedBars];
    private readonly float[] _secondarySmoothedBars = new float[MaxSilkAnchorCount];
    private readonly float[] _peakLevels = new float[MaxSupportedBars];
    private readonly float[] _peakHoldTimers = new float[MaxSupportedBars];
    private readonly float[] _peakVelocities = new float[MaxSupportedBars];

    private readonly double[] _silkX = new double[MaxSilkAnchorCount];
    private readonly double[] _silkFrontY = new double[MaxSilkAnchorCount];
    private readonly double[] _silkBackY = new double[MaxSilkAnchorCount];
    private readonly float[] _lastCommittedSilkFront = new float[MaxSilkAnchorCount];
    private readonly float[] _lastCommittedSilkBack = new float[MaxSilkAnchorCount];
    private int _activeSilkAnchorCount = DefaultSilkAnchorCount;
    private BezierSegment[]? _silkFrontSegments;
    private BezierSegment[]? _silkBackSegments;
    private BezierSegment[]? _silkCrestSegments;
    private PathFigure? _silkFrontFigure;
    private PathFigure? _silkBackFigure;
    private PathFigure? _silkCrestFigure;
    private XamlPath? _silkBackPath;
    private XamlPath? _silkFrontPath;
    private XamlPath? _silkCrestPath;
    private double _lastAuroraCommitWidth = -1.0;

    private MusicSpectrumMode _mode = MusicSpectrumMode.SymmetricWave;
    private int _barCount = 24;
    private double _barWidth = 3.0;
    private double _barSpacing = 3.0;
    private double _maxBarHeight = 18.0;
    private double _innerRadius = 64.0;
    private double _progressRatio;
    private int _lastPlayheadIndex = -2;
    private double _silkPhase;
    private float _silkShimmerWeight;
    private double _bottomCornerInsetDip;

    private LinearGradientBrush? _barFillBrush;
    private SolidColorBrush? _capFillBrush;
    private SolidColorBrush? _unplayedFillBrush;
    private LinearGradientBrush? _silkFrontFillBrush;
    private LinearGradientBrush? _silkBackFillBrush;
    private LinearGradientBrush? _silkCrestStrokeBrush;

    private Color _lastAccentColor = Color.FromArgb(0xFF, 0x60, 0xCD, 0xFF);
    private DispatcherQueueTimer? _frameTimer;
    private IDisposable? _captureSubscription;
    private string? _sourceAppUserModelId;
    private string? _sourceDisplayName;
    private long _visibilityCallbackToken;
    private bool _visibilityCallbackRegistered;
    private long _lastTickTimestamp;
    private float _matchedSilenceSeconds;
    private bool _isSilenceSleeping;
    private bool _shouldAnimate;
    private bool _enableLiveAudioCapture;
    private bool _isBuilt;
    private bool _isDisposed;

    public MusicSpectrumControl()
    {
        IsHitTestVisible = false;
        _barPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = _barSpacing,
            IsHitTestVisible = false
        };
        _overlayCanvas = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        Children.Add(_barPanel);
        Children.Add(_overlayCanvas);

        Loaded += MusicSpectrumControl_Loaded;
        Unloaded += MusicSpectrumControl_Unloaded;
        SizeChanged += MusicSpectrumControl_SizeChanged;
        _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
        _visibilityCallbackRegistered = true;
    }

    public Brush? AccentBrush
    {
        get => (Brush?)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public MusicSpectrumMode Mode
    {
        get => _mode;
        set
        {
            if (_mode != value)
            {
                _mode = value;
                if (_isBuilt)
                {
                    RebuildVisualTree(force: true);
                }
            }
        }
    }

    public int BarCount
    {
        get => _barCount;
        set
        {
            int clamped = Math.Clamp(value, 2, MaxSupportedBars);
            if (_barCount != clamped)
            {
                _barCount = clamped;
                if (_isBuilt)
                {
                    RebuildVisualTree(force: true);
                }
            }
        }
    }

    public double BarWidth
    {
        get => _barWidth;
        set
        {
            double clamped = Math.Clamp(value, 1.4, 10.0);
            if (Math.Abs(_barWidth - clamped) > 0.01)
            {
                _barWidth = clamped;
                if (_isBuilt)
                {
                    RebuildVisualTree(force: true);
                }
            }
        }
    }

    public double BarSpacing
    {
        get => _barSpacing;
        set
        {
            double clamped = Math.Clamp(value, 1.0, 10.0);
            if (Math.Abs(_barSpacing - clamped) > 0.01)
            {
                _barSpacing = clamped;
                _barPanel.Spacing = clamped;
            }
        }
    }

    public double MaxBarHeight
    {
        get => _maxBarHeight;
        set
        {
            double clamped = Math.Clamp(value, 8.0, 56.0);
            if (Math.Abs(_maxBarHeight - clamped) > 0.05)
            {
                _maxBarHeight = clamped;
                if (_isBuilt)
                {
                    RebuildVisualTree(force: true);
                }
            }
        }
    }

    public double InnerRadius => _innerRadius;

    public double ProgressRatio => _progressRatio;

    public void SetBottomCornerInset(double cornerRadiusDip)
    {
        double clamped = double.IsFinite(cornerRadiusDip) ? Math.Max(0.0, cornerRadiusDip) : 0.0;
        if (Math.Abs(_bottomCornerInsetDip - clamped) <= 0.05)
        {
            return;
        }

        _bottomCornerInsetDip = clamped;
        if (_isBuilt && _mode == MusicSpectrumMode.AuroraSilk)
        {
            UpdateAuroraSilkGeometry(force: true);
        }
    }

    public void SetProgressRatio(double ratio)
    {
        double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
        if (Math.Abs(_progressRatio - clamped) <= 0.002)
        {
            return;
        }

        _progressRatio = clamped;
        if (_mode == MusicSpectrumMode.WaveformScrub && _barElements.Count > 0)
        {
            ApplyWaveformProgressBrushes(force: false);
        }
    }

    public void ConfigureGeometry(
        MusicSpectrumMode mode,
        int barCount,
        double barWidth,
        double barSpacing,
        double maxBarHeight)
    {
        int effectiveCount = mode == MusicSpectrumMode.AuroraSilk
            ? ResolveAuroraAnchorCount(ActualWidth > 16.0 ? ActualWidth : SilkMinVirtualWidthPx)
            : Math.Clamp(barCount, 2, MaxSupportedBars);
        double clampedWidth = Math.Clamp(barWidth, 1.4, 10.0);
        double clampedSpacing = Math.Clamp(barSpacing, 1.0, 10.0);
        double clampedHeight = Math.Clamp(maxBarHeight, 8.0, 56.0);

        bool needsRebuild = !_isBuilt ||
            _mode != mode ||
            (mode != MusicSpectrumMode.AuroraSilk && _barCount != effectiveCount) ||
            Math.Abs(_barWidth - clampedWidth) > 0.01 ||
            Math.Abs(_maxBarHeight - clampedHeight) > 0.05 ||
            !double.IsNaN(Width);

        _mode = mode;
        _barCount = effectiveCount;
        _barWidth = clampedWidth;
        _barSpacing = clampedSpacing;
        _maxBarHeight = clampedHeight;
        _barPanel.Spacing = clampedSpacing;
        Width = double.NaN;
        Height = clampedHeight;
        UpdateViewportClip();

        if (needsRebuild)
        {
            RebuildVisualTree(force: true);
        }
        else if (mode == MusicSpectrumMode.AuroraSilk)
        {
            UpdateAuroraSilkGeometry(force: true);
        }
    }

    public void ConfigureRadialGeometry(
        int barCount,
        double barWidth,
        double maxBarHeight,
        double innerRadius)
    {
        int clampedCount = Math.Clamp(barCount, 16, MaxSupportedBars);
        double clampedWidth = Math.Clamp(barWidth, 1.4, 6.0);
        double clampedHeight = Math.Clamp(maxBarHeight, 6.0, 32.0);
        double clampedRadius = Math.Clamp(innerRadius, 18.0, 260.0);

        bool needsRebuild = !_isBuilt ||
            _mode != MusicSpectrumMode.VinylRadialHalo ||
            _barCount != clampedCount ||
            Math.Abs(_barWidth - clampedWidth) > 0.01 ||
            Math.Abs(_maxBarHeight - clampedHeight) > 0.05 ||
            Math.Abs(_innerRadius - clampedRadius) > 0.1;

        _mode = MusicSpectrumMode.VinylRadialHalo;
        _barCount = clampedCount;
        _barWidth = clampedWidth;
        _maxBarHeight = clampedHeight;
        _innerRadius = clampedRadius;

        double outerDiameter = (clampedRadius + clampedHeight + 2.0) * 2.0;
        Width = outerDiameter;
        Height = outerDiameter;
        UpdateViewportClip();

        if (needsRebuild)
        {
            RebuildVisualTree(force: true);
        }
    }

    internal static bool ShouldAcquireCapture(
        bool isDisposed,
        bool isLoaded,
        bool isVisible,
        bool shouldAnimate,
        bool enableLiveAudioCapture = true) =>
        !isDisposed && isLoaded && isVisible && shouldAnimate && enableLiveAudioCapture;

    public void SetPlaybackState(
        bool shouldAnimate,
        string? sourceAppUserModelId,
        string? sourceDisplayName,
        bool immediate = false,
        bool enableLiveAudioCapture = false)
    {
        if (_isDisposed)
        {
            return;
        }

        bool playbackChanged = _shouldAnimate != shouldAnimate || _enableLiveAudioCapture != enableLiveAudioCapture ||
            _sourceAppUserModelId != sourceAppUserModelId || _sourceDisplayName != sourceDisplayName;
        _shouldAnimate = shouldAnimate;
        _enableLiveAudioCapture = enableLiveAudioCapture;
        _sourceAppUserModelId = sourceAppUserModelId;
        _sourceDisplayName = sourceDisplayName;
        if (playbackChanged)
        {
            _matchedSilenceSeconds = 0.0f;
            _isSilenceSleeping = false;
            SetFrameTimerInterval(FrameIntervalMs);
        }

        bool canAnimate = !_isDisposed && IsLoaded && Visibility == Visibility.Visible && shouldAnimate;
        bool canCapture = ShouldAcquireCapture(
            _isDisposed,
            IsLoaded,
            Visibility == Visibility.Visible,
            shouldAnimate,
            enableLiveAudioCapture);
        if (canAnimate)
        {
            EnsureVisualTreeInitialized();
            if (canCapture)
            {
                if (_captureSubscription is null)
                {
                    _captureSubscription = MusicSpectrumService.Shared.AcquireSubscription(
                        sourceAppUserModelId,
                        sourceDisplayName);
                }
                else
                {
                    MusicSpectrumService.Shared.UpdateSubscriptionSource(
                        _captureSubscription,
                        sourceAppUserModelId,
                        sourceDisplayName);
                }
            }
            else
            {
                ReleaseCaptureSubscription();
            }

            StartFrameTimer();
            return;
        }

        ReleaseCaptureSubscription();
        if (!shouldAnimate)
        {
            _fft.Reset();
        }

        if (!_isBuilt)
        {
            StopFrameTimer();
            return;
        }

        if (immediate || !IsLoaded || Visibility != Visibility.Visible)
        {
            StopFrameTimer();
            if (!shouldAnimate)
            {
                SnapToIdle();
            }
        }
    }

    public void ReleaseVisualResources()
    {
        _isDisposed = true;
        _shouldAnimate = false;
        Loaded -= MusicSpectrumControl_Loaded;
        Unloaded -= MusicSpectrumControl_Unloaded;
        SizeChanged -= MusicSpectrumControl_SizeChanged;
        if (_visibilityCallbackRegistered)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackRegistered = false;
        }

        ReleaseCaptureSubscription();
        DestroyFrameTimer();
        ClearModeChildren();
        _barFillBrush = null;
        _capFillBrush = null;
        _unplayedFillBrush = null;
        _silkFrontFillBrush = null;
        _silkBackFillBrush = null;
        _silkCrestStrokeBrush = null;
    }

    private static void OnAccentBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MusicSpectrumControl control && !control._isDisposed && control._isBuilt)
        {
            control.SyncBrushes();
        }
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_isDisposed)
        {
            return;
        }

        if (Visibility != Visibility.Visible)
        {
            ReleaseCaptureSubscription();
            StopFrameTimer();
            return;
        }

        EnsureVisualTreeInitialized();
        SyncBrushes();
        if (!_isDisposed && IsLoaded && _shouldAnimate)
        {
            if (ShouldAcquireCapture(_isDisposed, IsLoaded, isVisible: true, _shouldAnimate, _enableLiveAudioCapture))
            {
                if (_captureSubscription is null)
                {
                    _captureSubscription = MusicSpectrumService.Shared.AcquireSubscription(
                        _sourceAppUserModelId,
                        _sourceDisplayName);
                }
            }
            else
            {
                ReleaseCaptureSubscription();
            }

            StartFrameTimer();
        }
        else if (!_shouldAnimate)
        {
            SnapToIdle();
        }
    }

    private void MusicSpectrumControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_shouldAnimate || Visibility == Visibility.Visible)
        {
            EnsureVisualTreeInitialized();
            SyncBrushes();
        }

        if (!_isDisposed && IsLoaded && Visibility == Visibility.Visible && _shouldAnimate)
        {
            if (ShouldAcquireCapture(_isDisposed, IsLoaded, Visibility == Visibility.Visible, _shouldAnimate, _enableLiveAudioCapture))
            {
                if (_captureSubscription is null)
                {
                    _captureSubscription = MusicSpectrumService.Shared.AcquireSubscription(
                        _sourceAppUserModelId,
                        _sourceDisplayName);
                }
            }
            else
            {
                ReleaseCaptureSubscription();
            }

            StartFrameTimer();
        }
        else if (_isBuilt)
        {
            SnapToIdle();
        }
    }

    private void MusicSpectrumControl_Unloaded(object sender, RoutedEventArgs e)
    {
        ReleaseCaptureSubscription();
        DestroyFrameTimer();
    }

    private void MusicSpectrumControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        UpdateViewportClip();
        if (!_isBuilt)
        {
            return;
        }

        if (_mode == MusicSpectrumMode.AuroraSilk)
        {
            UpdateAuroraSilkGeometry(force: true);
        }
        else if (!_shouldAnimate && _mode != MusicSpectrumMode.VinylRadialHalo)
        {
            SnapToIdle();
        }
    }

    private void UpdateViewportClip()
    {
        if (_mode == MusicSpectrumMode.VinylRadialHalo)
        {
            Clip = null;
            return;
        }

        double clipWidth = ActualWidth > 0 ? ActualWidth : 4096.0;
        double clipHeight = ActualHeight > 0 ? ActualHeight : Math.Max(64.0, _maxBarHeight + 8.0);
        _viewportClip.Rect = new Rect(0, -4, clipWidth, clipHeight + 8.0);
        if (!ReferenceEquals(Clip, _viewportClip))
        {
            Clip = _viewportClip;
        }
    }

    private void EnsureVisualTreeInitialized()
    {
        if (!_isBuilt)
        {
            RebuildVisualTree(force: true);
        }
    }

    private void ClearModeChildren()
    {
        _barPanel.Children.Clear();
        _overlayCanvas.Children.Clear();
        _barElements.Clear();
        _barVisuals.Clear();
        _capElements.Clear();
        _capVisuals.Clear();
        _ledTopCells.Clear();
        _ledBodyCells.Clear();
        Array.Clear(_ledVisuals, 0, _ledVisuals.Length);

        _silkFrontSegments = null;
        _silkBackSegments = null;
        _silkCrestSegments = null;
        _silkFrontFigure = null;
        _silkBackFigure = null;
        _silkCrestFigure = null;
        _silkBackPath = null;
        _silkFrontPath = null;
        _silkCrestPath = null;
        _lastPlayheadIndex = -2;
        _isBuilt = false;
    }

    private void RebuildVisualTree(bool force)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!force && _isBuilt)
        {
            return;
        }

        ClearModeChildren();
        SyncBrushes();

        switch (_mode)
        {
            case MusicSpectrumMode.AuroraSilk:
                BuildAuroraSilkTree();
                break;

            case MusicSpectrumMode.MatrixLed:
                BuildMatrixLedTree();
                break;

            case MusicSpectrumMode.PeakHoldBars:
                BuildPeakHoldBarsTree();
                break;

            case MusicSpectrumMode.VinylRadialHalo:
                BuildRadialHaloTree();
                break;

            case MusicSpectrumMode.WaveformScrub:
            case MusicSpectrumMode.MiniBadge:
            case MusicSpectrumMode.SymmetricWave:
            default:
                BuildStandardBarsTree();
                break;
        }

        _isBuilt = true;
    }

    private void BuildStandardBarsTree()
    {
        _overlayCanvas.Visibility = Visibility.Collapsed;
        _barPanel.Visibility = Visibility.Visible;
        _barPanel.Spacing = _barSpacing;
        _barPanel.VerticalAlignment = _mode == MusicSpectrumMode.MiniBadge
            ? VerticalAlignment.Bottom
            : VerticalAlignment.Center;

        double cornerRadius = _barWidth * 0.5;
        float centerX = (float)(_barWidth * 0.5);
        float centerY = _mode == MusicSpectrumMode.MiniBadge
            ? (float)_maxBarHeight
            : (float)(_maxBarHeight * 0.5);

        for (int i = 0; i < _barCount; i++)
        {
            var bar = new Border
            {
                Width = _barWidth,
                Height = _maxBarHeight,
                CornerRadius = new CornerRadius(cornerRadius),
                Background = _barFillBrush,
                VerticalAlignment = _mode == MusicSpectrumMode.MiniBadge
                    ? VerticalAlignment.Bottom
                    : VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            Visual visual = ElementCompositionPreview.GetElementVisual(bar);
            visual.CenterPoint = new Vector3(centerX, centerY, 0.0f);
            visual.RotationAngleInDegrees = 0.0f;

            float idleLevel = GetIdleScale(i, _barCount, _mode);
            _smoothedBars[i] = idleLevel;
            visual.Scale = new Vector3(1.0f, idleLevel, 1.0f);
            visual.Opacity = GetIdleOpacity(_mode);

            _barPanel.Children.Add(bar);
            _barElements.Add(bar);
            _barVisuals.Add(visual);
        }

        if (_mode == MusicSpectrumMode.WaveformScrub)
        {
            ApplyWaveformProgressBrushes(force: true);
        }
    }

    private void BuildPeakHoldBarsTree()
    {
        _overlayCanvas.Visibility = Visibility.Collapsed;
        _barPanel.Visibility = Visibility.Visible;
        _barPanel.Spacing = _barSpacing;
        _barPanel.VerticalAlignment = VerticalAlignment.Bottom;

        const double capHeight = 2.2;
        double barMaxH = Math.Max(6.0, _maxBarHeight - 3.2);
        double cornerRadius = Math.Min(2.0, _barWidth * 0.45);
        float centerX = (float)(_barWidth * 0.5);
        float centerY = (float)barMaxH;

        for (int i = 0; i < _barCount; i++)
        {
            var col = new Grid
            {
                Width = _barWidth,
                Height = _maxBarHeight,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false
            };

            var bar = new Border
            {
                Width = _barWidth,
                Height = barMaxH,
                CornerRadius = new CornerRadius(cornerRadius, cornerRadius, 1.0, 1.0),
                Background = _barFillBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false
            };

            var cap = new Border
            {
                Width = _barWidth,
                Height = capHeight,
                CornerRadius = new CornerRadius(capHeight * 0.5),
                Background = _capFillBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false
            };

            Visual barVisual = ElementCompositionPreview.GetElementVisual(bar);
            barVisual.CenterPoint = new Vector3(centerX, centerY, 0.0f);
            ElementCompositionPreview.SetIsTranslationEnabled(cap, true);
            Visual capVisual = ElementCompositionPreview.GetElementVisual(cap);

            float idleLevel = GetIdleScale(i, _barCount, _mode);
            _smoothedBars[i] = idleLevel;
            _peakLevels[i] = idleLevel;
            _peakHoldTimers[i] = 0.0f;
            _peakVelocities[i] = 0.0f;

            barVisual.Scale = new Vector3(1.0f, idleLevel, 1.0f);
            barVisual.Opacity = 0.36f;

            float capOffset = (float)((idleLevel * barMaxH) + 1.2);
            capVisual.Properties.InsertVector3("Translation", new Vector3(0.0f, -capOffset, 0.0f));
            capVisual.Opacity = 0.48f;

            col.Children.Add(bar);
            col.Children.Add(cap);
            _barPanel.Children.Add(col);

            _barElements.Add(bar);
            _barVisuals.Add(barVisual);
            _capElements.Add(cap);
            _capVisuals.Add(capVisual);
        }
    }

    private void BuildMatrixLedTree()
    {
        _overlayCanvas.Visibility = Visibility.Collapsed;
        _barPanel.Visibility = Visibility.Visible;
        _barPanel.Spacing = _barSpacing;
        _barPanel.VerticalAlignment = VerticalAlignment.Bottom;

        const double rowGap = 1.6;
        double cellHeight = Math.Max(2.0, (_maxBarHeight - ((LedRowCount - 1) * rowGap)) / LedRowCount);
        double cellRadius = Math.Min(1.5, Math.Min(_barWidth, cellHeight) * 0.38);

        for (int i = 0; i < _barCount; i++)
        {
            var col = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = rowGap,
                Width = _barWidth,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false
            };

            float idleLevel = GetIdleScale(i, _barCount, _mode);
            _smoothedBars[i] = idleLevel;

            // Stack top-down in XAML, store bottom-up [0 = bottom .. LedRowCount-1 = top]
            for (int topDown = 0; topDown < LedRowCount; topDown++)
            {
                int rowFromBottom = (LedRowCount - 1) - topDown;
                bool isTopRow = rowFromBottom == LedRowCount - 1;
                var cell = new Border
                {
                    Width = _barWidth,
                    Height = cellHeight,
                    CornerRadius = new CornerRadius(cellRadius),
                    Background = isTopRow ? _capFillBrush : _barFillBrush,
                    IsHitTestVisible = false
                };

                Visual cellVisual = ElementCompositionPreview.GetElementVisual(cell);
                cellVisual.Opacity = rowFromBottom == 0 ? 0.36f : 0.12f;

                _ledVisuals[i, rowFromBottom] = cellVisual;
                if (isTopRow)
                {
                    _ledTopCells.Add(cell);
                }
                else
                {
                    _ledBodyCells.Add(cell);
                }

                col.Children.Add(cell);
            }

            _barPanel.Children.Add(col);
        }
    }

    private void BuildRadialHaloTree()
    {
        _barPanel.Visibility = Visibility.Collapsed;
        _overlayCanvas.Visibility = Visibility.Visible;

        double outerRadius = _innerRadius + _maxBarHeight + 2.0;
        double outerDiameter = outerRadius * 2.0;
        _overlayCanvas.Width = outerDiameter;
        _overlayCanvas.Height = outerDiameter;
        _overlayCanvas.HorizontalAlignment = HorizontalAlignment.Center;
        _overlayCanvas.VerticalAlignment = VerticalAlignment.Center;

        double cornerRadius = _barWidth * 0.5;
        float centerX = (float)(_barWidth * 0.5);
        float centerY = (float)_maxBarHeight;

        for (int i = 0; i < _barCount; i++)
        {
            double angleDeg = i * (360.0 / _barCount);
            double angleRad = (angleDeg - 90.0) * (Math.PI / 180.0);

            double anchorX = outerRadius + (_innerRadius * Math.Cos(angleRad));
            double anchorY = outerRadius + (_innerRadius * Math.Sin(angleRad));

            var bar = new Border
            {
                Width = _barWidth,
                Height = _maxBarHeight,
                CornerRadius = new CornerRadius(cornerRadius),
                Background = _barFillBrush,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(bar, anchorX - (_barWidth * 0.5));
            Canvas.SetTop(bar, anchorY - _maxBarHeight);

            Visual visual = ElementCompositionPreview.GetElementVisual(bar);
            visual.CenterPoint = new Vector3(centerX, centerY, 0.0f);
            visual.RotationAngleInDegrees = (float)angleDeg;

            float idleLevel = GetIdleScale(i, _barCount, _mode);
            _smoothedBars[i] = idleLevel;
            visual.Scale = new Vector3(1.0f, idleLevel, 1.0f);
            visual.Opacity = GetIdleOpacity(_mode);

            _overlayCanvas.Children.Add(bar);
            _barElements.Add(bar);
            _barVisuals.Add(visual);
        }
    }

    internal static int ResolveAuroraAnchorCount(double viewportWidth)
    {
        double virtualWidth = Math.Max(SilkMinVirtualWidthPx, double.IsFinite(viewportWidth) ? viewportWidth : SilkMinVirtualWidthPx);
        int raw = (int)Math.Round(virtualWidth / SilkTargetAnchorPitchPx) + 1;
        int clamped = Math.Clamp(raw, DefaultSilkAnchorCount, MaxSilkAnchorCount);
        if ((clamped & 1) == 0)
        {
            clamped = clamped < MaxSilkAnchorCount ? clamped + 1 : clamped - 1;
        }

        return clamped;
    }

    internal static double ComputeAuroraEnvelope(double normX, double x, double viewportWidth)
    {
        if (viewportWidth <= 0.0 || x <= 0.0 || x >= viewportWidth)
        {
            return 0.0;
        }

        double ribbonEnvelope = Math.Sin(Math.Clamp(normX, 0.0, 1.0) * Math.PI);
        double distFromEdge = Math.Min(x, viewportWidth - x);
        if (distFromEdge >= ViewportEdgeSoftenWidthPx)
        {
            return ribbonEnvelope;
        }

        double edgeRamp = Math.Sin((distFromEdge / ViewportEdgeSoftenWidthPx) * (Math.PI * 0.5));
        return ribbonEnvelope * edgeRamp;
    }

    private void BuildAuroraSilkTree()
    {
        _barPanel.Visibility = Visibility.Collapsed;
        _overlayCanvas.Visibility = Visibility.Visible;
        _overlayCanvas.Width = double.NaN;
        _overlayCanvas.Height = double.NaN;
        _overlayCanvas.HorizontalAlignment = HorizontalAlignment.Stretch;
        _overlayCanvas.VerticalAlignment = VerticalAlignment.Stretch;

        double initialWidth = ActualWidth > 16.0 ? ActualWidth : SilkMinVirtualWidthPx;
        int initialAnchors = ResolveAuroraAnchorCount(initialWidth);
        _activeSilkAnchorCount = initialAnchors;
        _barCount = initialAnchors;

        int maxSegCount = MaxSilkAnchorCount - 1;
        _silkBackSegments = new BezierSegment[maxSegCount];
        _silkFrontSegments = new BezierSegment[maxSegCount];
        _silkCrestSegments = new BezierSegment[maxSegCount];

        for (int i = 0; i < maxSegCount; i++)
        {
            _silkBackSegments[i] = new BezierSegment();
            _silkFrontSegments[i] = new BezierSegment();
            _silkCrestSegments[i] = new BezierSegment();
        }

        _silkBackFigure = new PathFigure { IsClosed = true, IsFilled = true };
        _silkFrontFigure = new PathFigure { IsClosed = true, IsFilled = true };
        _silkCrestFigure = new PathFigure { IsClosed = false, IsFilled = false };
        PopulateAuroraFigureSegments(initialAnchors - 1);

        var backGeom = new PathGeometry();
        backGeom.Figures.Add(_silkBackFigure);
        var frontGeom = new PathGeometry();
        frontGeom.Figures.Add(_silkFrontFigure);
        var crestGeom = new PathGeometry();
        crestGeom.Figures.Add(_silkCrestFigure);

        _silkBackPath = new XamlPath
        {
            Data = backGeom,
            Fill = _silkBackFillBrush,
            IsHitTestVisible = false
        };
        _silkFrontPath = new XamlPath
        {
            Data = frontGeom,
            Fill = _silkFrontFillBrush,
            IsHitTestVisible = false
        };
        _silkCrestPath = new XamlPath
        {
            Data = crestGeom,
            Stroke = _silkCrestStrokeBrush,
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };

        _overlayCanvas.Children.Add(_silkBackPath);
        _overlayCanvas.Children.Add(_silkFrontPath);
        _overlayCanvas.Children.Add(_silkCrestPath);

        for (int i = 0; i < initialAnchors; i++)
        {
            float idle = GetIdleScale(i, initialAnchors, _mode);
            _smoothedBars[i] = idle;
            _secondarySmoothedBars[i] = idle * 0.85f;
        }

        _lastAuroraCommitWidth = -1.0;
        UpdateAuroraSilkGeometry(force: true);
    }

    private void PopulateAuroraFigureSegments(int activeSegCount)
    {
        if (_silkBackFigure is null ||
            _silkFrontFigure is null ||
            _silkCrestFigure is null ||
            _silkBackSegments is null ||
            _silkFrontSegments is null ||
            _silkCrestSegments is null)
        {
            return;
        }

        _silkBackFigure.Segments.Clear();
        _silkFrontFigure.Segments.Clear();
        _silkCrestFigure.Segments.Clear();

        for (int i = 0; i < activeSegCount; i++)
        {
            _silkBackFigure.Segments.Add(_silkBackSegments[i]);
            _silkFrontFigure.Segments.Add(_silkFrontSegments[i]);
            _silkCrestFigure.Segments.Add(_silkCrestSegments[i]);
        }

        // Closing bottom edges for filled ribbons
        _silkBackFigure.Segments.Add(new LineSegment());
        _silkBackFigure.Segments.Add(new LineSegment());
        _silkFrontFigure.Segments.Add(new LineSegment());
        _silkFrontFigure.Segments.Add(new LineSegment());
    }

    private void EnsureAuroraAnchorCountForWidth(double viewportWidth)
    {
        int desired = ResolveAuroraAnchorCount(viewportWidth);
        if (desired == _activeSilkAnchorCount)
        {
            return;
        }

        int prevCount = Math.Max(2, _activeSilkAnchorCount);
        Span<float> prevFront = stackalloc float[prevCount];
        Span<float> prevBack = stackalloc float[prevCount];
        _smoothedBars.AsSpan(0, prevCount).CopyTo(prevFront);
        _secondarySmoothedBars.AsSpan(0, prevCount).CopyTo(prevBack);

        for (int i = 0; i < desired; i++)
        {
            double t = i / (double)(desired - 1);
            double srcPos = t * (prevCount - 1);
            int idx0 = Math.Clamp((int)Math.Floor(srcPos), 0, prevCount - 1);
            int idx1 = Math.Clamp(idx0 + 1, 0, prevCount - 1);
            float frac = (float)(srcPos - idx0);
            _smoothedBars[i] = prevFront[idx0] + ((prevFront[idx1] - prevFront[idx0]) * frac);
            _secondarySmoothedBars[i] = prevBack[idx0] + ((prevBack[idx1] - prevBack[idx0]) * frac);
            _lastCommittedSilkFront[i] = -1.0f;
            _lastCommittedSilkBack[i] = -1.0f;
        }

        _activeSilkAnchorCount = desired;
        _barCount = desired;
        PopulateAuroraFigureSegments(desired - 1);
    }

    private void UpdateAuroraSilkGeometry(bool force = false)
    {
        if (_silkFrontFigure is null ||
            _silkBackFigure is null ||
            _silkCrestFigure is null ||
            _silkFrontSegments is null ||
            _silkBackSegments is null ||
            _silkCrestSegments is null)
        {
            return;
        }

        double viewportWidth = ActualWidth > 16.0 ? ActualWidth : SilkMinVirtualWidthPx;
        EnsureAuroraAnchorCountForWidth(viewportWidth);
        int anchorCount = _activeSilkAnchorCount;

        if (!force && Math.Abs(viewportWidth - _lastAuroraCommitWidth) < 0.25)
        {
            float maxDelta = 0.0f;
            for (int i = 0; i < anchorCount; i++)
            {
                float frontDelta = MathF.Abs(_smoothedBars[i] - _lastCommittedSilkFront[i]);
                float backDelta = MathF.Abs(_secondarySmoothedBars[i] - _lastCommittedSilkBack[i]);
                if (frontDelta > maxDelta)
                {
                    maxDelta = frontDelta;
                }

                if (backDelta > maxDelta)
                {
                    maxDelta = backDelta;
                }
            }

            if (maxDelta < 0.0018f)
            {
                return;
            }
        }

        _lastAuroraCommitWidth = viewportWidth;
        double cornerInset = Math.Min(_bottomCornerInsetDip, viewportWidth * 0.28);
        double activeSpan = Math.Max(16.0, viewportWidth - (cornerInset * 2.0));
        double virtualWidth = Math.Max(SilkMinVirtualWidthPx, activeSpan);
        double offsetX = cornerInset + ((activeSpan - virtualWidth) * 0.5);
        double leftBound = cornerInset;
        double rightBound = Math.Max(leftBound + 1.0, viewportWidth - cornerInset);
        double height = _maxBarHeight;
        double baseline = height;

        for (int i = 0; i < anchorCount; i++)
        {
            _lastCommittedSilkFront[i] = _smoothedBars[i];
            _lastCommittedSilkBack[i] = _secondarySmoothedBars[i];

            double normX = i / (double)(anchorCount - 1);
            double rawX = offsetX + (normX * virtualWidth);
            double x = Math.Clamp(rawX, leftBound, rightBound);
            _silkX[i] = x;

            // Keep physical wavelength uncompressed when narrow (center-cropped virtual ribbon)
            // while tapering smoothly to baseline before reaching the bottom rounded corners.
            double edgeTaper = ComputeAuroraEnvelope(normX, x - leftBound, rightBound - leftBound);
            double frontAmp = _smoothedBars[i] * edgeTaper * (height - 2.0);
            double backAmp = _secondarySmoothedBars[i] * edgeTaper * (height - 3.0);

            _silkFrontY[i] = Math.Clamp(baseline - frontAmp, 1.0, baseline);
            _silkBackY[i] = Math.Clamp(baseline - backAmp, 1.5, baseline);
        }

        WriteCatmullRomToBezier(_silkX, _silkBackY, anchorCount, baseline, _silkBackFigure, _silkBackSegments, closeBottom: true);
        WriteCatmullRomToBezier(_silkX, _silkFrontY, anchorCount, baseline, _silkFrontFigure, _silkFrontSegments, closeBottom: true);
        WriteCatmullRomToBezier(_silkX, _silkFrontY, anchorCount, baseline, _silkCrestFigure, _silkCrestSegments, closeBottom: false);
    }

    private static void WriteCatmullRomToBezier(
        double[] xs,
        double[] ys,
        int n,
        double baseline,
        PathFigure figure,
        BezierSegment[] segments,
        bool closeBottom)
    {
        figure.StartPoint = new Point(xs[0], ys[0]);

        for (int i = 0; i < n - 1; i++)
        {
            int i0 = Math.Max(0, i - 1);
            int i1 = i;
            int i2 = i + 1;
            int i3 = Math.Min(n - 1, i + 2);

            double cp1X = xs[i1] + ((xs[i2] - xs[i0]) / 6.0);
            double cp1Y = Math.Clamp(ys[i1] + ((ys[i2] - ys[i0]) / 6.0), 0.5, baseline);
            double cp2X = xs[i2] - ((xs[i3] - xs[i1]) / 6.0);
            double cp2Y = Math.Clamp(ys[i2] - ((ys[i3] - ys[i1]) / 6.0), 0.5, baseline);

            BezierSegment seg = segments[i];
            seg.Point1 = new Point(cp1X, cp1Y);
            seg.Point2 = new Point(cp2X, cp2Y);
            seg.Point3 = new Point(xs[i2], ys[i2]);
        }

        if (closeBottom && figure.Segments.Count >= (n - 1) + 2)
        {
            if (figure.Segments[n - 1] is LineSegment bottomRight)
            {
                bottomRight.Point = new Point(xs[n - 1], baseline);
            }

            if (figure.Segments[n] is LineSegment bottomLeft)
            {
                bottomLeft.Point = new Point(xs[0], baseline);
            }
        }
    }

    private void SyncBrushes()
    {
        Color accent = ExtractColor(AccentBrush) ?? _lastAccentColor;
        _lastAccentColor = accent;

        Color tipHighlight = MixWithWhite(accent, 0.36f);
        Color capGlow = MixWithWhite(accent, 0.72f);
        Color unplayedColor = Color.FromArgb(0x4C, accent.R, accent.G, accent.B);
        Color secondaryAurora = ShiftHueLightly(accent);

        if (_barFillBrush is null)
        {
            _barFillBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            _barFillBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = tipHighlight });
            _barFillBrush.GradientStops.Add(new GradientStop { Offset = 0.55, Color = accent });
            _barFillBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = accent });
        }
        else if (_barFillBrush.GradientStops.Count == 3)
        {
            _barFillBrush.GradientStops[0].Color = tipHighlight;
            _barFillBrush.GradientStops[1].Color = accent;
            _barFillBrush.GradientStops[2].Color =
                _mode is MusicSpectrumMode.SymmetricWave or MusicSpectrumMode.WaveformScrub
                    ? tipHighlight
                    : accent;
        }

        if (_barFillBrush.GradientStops.Count == 3)
        {
            _barFillBrush.GradientStops[2].Color =
                _mode is MusicSpectrumMode.SymmetricWave or MusicSpectrumMode.WaveformScrub
                    ? tipHighlight
                    : accent;
        }

        if (_capFillBrush is null)
        {
            _capFillBrush = new SolidColorBrush(capGlow);
        }
        else
        {
            _capFillBrush.Color = capGlow;
        }

        if (_unplayedFillBrush is null)
        {
            _unplayedFillBrush = new SolidColorBrush(unplayedColor);
        }
        else
        {
            _unplayedFillBrush.Color = unplayedColor;
        }

        if (_silkFrontFillBrush is null)
        {
            _silkFrontFillBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            _silkFrontFillBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0xB8, tipHighlight.R, tipHighlight.G, tipHighlight.B) });
            _silkFrontFillBrush.GradientStops.Add(new GradientStop { Offset = 0.55, Color = Color.FromArgb(0x5C, accent.R, accent.G, accent.B) });
            _silkFrontFillBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x05, accent.R, accent.G, accent.B) });
        }
        else if (_silkFrontFillBrush.GradientStops.Count == 3)
        {
            _silkFrontFillBrush.GradientStops[0].Color = Color.FromArgb(0xB8, tipHighlight.R, tipHighlight.G, tipHighlight.B);
            _silkFrontFillBrush.GradientStops[1].Color = Color.FromArgb(0x5C, accent.R, accent.G, accent.B);
            _silkFrontFillBrush.GradientStops[2].Color = Color.FromArgb(0x05, accent.R, accent.G, accent.B);
        }

        if (_silkBackFillBrush is null)
        {
            _silkBackFillBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            _silkBackFillBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x6E, secondaryAurora.R, secondaryAurora.G, secondaryAurora.B) });
            _silkBackFillBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x00, secondaryAurora.R, secondaryAurora.G, secondaryAurora.B) });
        }
        else if (_silkBackFillBrush.GradientStops.Count == 2)
        {
            _silkBackFillBrush.GradientStops[0].Color = Color.FromArgb(0x6E, secondaryAurora.R, secondaryAurora.G, secondaryAurora.B);
            _silkBackFillBrush.GradientStops[1].Color = Color.FromArgb(0x00, secondaryAurora.R, secondaryAurora.G, secondaryAurora.B);
        }

        if (_silkCrestStrokeBrush is null)
        {
            _silkCrestStrokeBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0.0, 0.5),
                EndPoint = new Point(1.0, 0.5)
            };
            _silkCrestStrokeBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0x00, capGlow.R, capGlow.G, capGlow.B) });
            _silkCrestStrokeBrush.GradientStops.Add(new GradientStop { Offset = 0.18, Color = Color.FromArgb(0xDC, capGlow.R, capGlow.G, capGlow.B) });
            _silkCrestStrokeBrush.GradientStops.Add(new GradientStop { Offset = 0.50, Color = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) });
            _silkCrestStrokeBrush.GradientStops.Add(new GradientStop { Offset = 0.82, Color = Color.FromArgb(0xDC, capGlow.R, capGlow.G, capGlow.B) });
            _silkCrestStrokeBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0x00, capGlow.R, capGlow.G, capGlow.B) });
        }
        else if (_silkCrestStrokeBrush.GradientStops.Count == 5)
        {
            _silkCrestStrokeBrush.GradientStops[0].Color = Color.FromArgb(0x00, capGlow.R, capGlow.G, capGlow.B);
            _silkCrestStrokeBrush.GradientStops[1].Color = Color.FromArgb(0xDC, capGlow.R, capGlow.G, capGlow.B);
            _silkCrestStrokeBrush.GradientStops[3].Color = Color.FromArgb(0xDC, capGlow.R, capGlow.G, capGlow.B);
            _silkCrestStrokeBrush.GradientStops[4].Color = Color.FromArgb(0x00, capGlow.R, capGlow.G, capGlow.B);
        }

        if (_mode == MusicSpectrumMode.WaveformScrub)
        {
            ApplyWaveformProgressBrushes(force: true);
        }
    }

    private void ApplyWaveformProgressBrushes(bool force)
    {
        int count = _barElements.Count;
        if (count == 0)
        {
            return;
        }

        int playheadIdx = _progressRatio <= 0.001
            ? -1
            : Math.Clamp((int)Math.Floor(_progressRatio * count), 0, count - 1);

        if (!force && playheadIdx == _lastPlayheadIndex)
        {
            return;
        }

        _lastPlayheadIndex = playheadIdx;
        for (int i = 0; i < count; i++)
        {
            if (i == playheadIdx)
            {
                _barElements[i].Background = _capFillBrush;
            }
            else if (i < playheadIdx)
            {
                _barElements[i].Background = _barFillBrush;
            }
            else
            {
                _barElements[i].Background = _unplayedFillBrush;
            }
        }
    }

    private void StartFrameTimer()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_frameTimer is null)
        {
            DispatcherQueue? queue = DispatcherQueue;
            if (queue is null)
            {
                return;
            }

            _frameTimer = queue.CreateTimer();
            _frameTimer.Interval = TimeSpan.FromMilliseconds(FrameIntervalMs);
            _frameTimer.IsRepeating = true;
            _frameTimer.Tick += FrameTimer_Tick;
            PerformanceLogger.RecordTransientUiTimerCreated();
        }

        if (!_frameTimer.IsRunning)
        {
            _lastTickTimestamp = Stopwatch.GetTimestamp();
            _frameTimer.Start();
            MusicPlaybackDiagnostics.FrameTimerStarted();
        }
    }

    private void SetFrameTimerInterval(int intervalMs)
    {
        if (_frameTimer is not null &&
            Math.Abs(_frameTimer.Interval.TotalMilliseconds - intervalMs) > 0.5)
        {
            _frameTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        }
    }

    private void StopFrameTimer()
    {
        if (_frameTimer is { IsRunning: true })
        {
            _frameTimer.Stop();
            MusicPlaybackDiagnostics.FrameTimerStopped();
        }
    }

    private void DestroyFrameTimer()
    {
        DispatcherQueueTimer? timer = _frameTimer;
        if (timer is null)
        {
            return;
        }

        StopFrameTimer();
        _frameTimer = null;

        timer.Tick -= FrameTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerReleased();
    }

    private void ReleaseCaptureSubscription()
    {
        IDisposable? sub = _captureSubscription;
        _captureSubscription = null;
        sub?.Dispose();
    }

    private void FrameTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_isDisposed || !_isBuilt)
        {
            StopFrameTimer();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        float dt = (float)((now - _lastTickTimestamp) / (double)Stopwatch.Frequency);
        _lastTickTimestamp = now;
        dt = Math.Clamp(dt, 0.008f, 0.10f);

        if (_shouldAnimate)
        {
            if (!_enableLiveAudioCapture)
            {
                _matchedSilenceSeconds = 0.0f;
                if (_isSilenceSleeping)
                {
                    _isSilenceSleeping = false;
                    SetFrameTimerInterval(FrameIntervalMs);
                }

                _fft.ComputeBands(
                    ReadOnlySpan<float>.Empty,
                    48000,
                    isPlaying: true,
                    captureAvailable: false,
                    deltaTimeSeconds: dt,
                    outputBands24: _bands24);

                TickActiveFrame(dt);
                return;
            }

            _ = MusicSpectrumService.Shared.ReadLatestSamples(
                _pcmScratch,
                out int sampleRate,
                out bool captureAvailable);

            if (captureAvailable && MusicSpectrumService.Shared.IsMatchedSessionSilent)
            {
                _matchedSilenceSeconds = Math.Min(10.0f, _matchedSilenceSeconds + dt);
                if (_matchedSilenceSeconds >= SustainedSilenceSleepSeconds)
                {
                    if (!_isSilenceSleeping)
                    {
                        if (TickSettlingFrame(dt))
                        {
                            SnapToIdle();
                            _isSilenceSleeping = true;
                            SetFrameTimerInterval(SilenceProbeIntervalMs);
                        }
                    }

                    return;
                }
            }
            else
            {
                _matchedSilenceSeconds = 0.0f;
                if (_isSilenceSleeping)
                {
                    _isSilenceSleeping = false;
                    SetFrameTimerInterval(FrameIntervalMs);
                }
            }

            _fft.ComputeBands(
                _pcmScratch,
                sampleRate,
                isPlaying: true,
                captureAvailable: captureAvailable,
                deltaTimeSeconds: dt,
                outputBands24: _bands24);

            TickActiveFrame(dt);
            return;
        }

        if (TickSettlingFrame(dt))
        {
            SnapToIdle();
            StopFrameTimer();
        }
    }

    private void TickActiveFrame(float dt)
    {
        if (_mode == MusicSpectrumMode.AuroraSilk)
        {
            EnsureAuroraAnchorCountForWidth(ActualWidth > 16.0 ? ActualWidth : SilkMinVirtualWidthPx);
        }

        int count = _mode == MusicSpectrumMode.AuroraSilk ? _activeSilkAnchorCount : _barCount;
        Span<float> targetSlice = _targetBars.AsSpan(0, count);

        switch (_mode)
        {
            case MusicSpectrumMode.MiniBadge:
                MusicSpectrumFft.MapMiniBadgeBars(_bands24, targetSlice);
                break;

            case MusicSpectrumMode.PeakHoldBars:
            case MusicSpectrumMode.MatrixLed:
                MusicSpectrumFft.MapLinearEqualizerBars(_bands24, targetSlice);
                break;

            case MusicSpectrumMode.VinylRadialHalo:
                MusicSpectrumFft.MapRadialHaloBars(_bands24, targetSlice);
                break;

            case MusicSpectrumMode.AuroraSilk:
            case MusicSpectrumMode.WaveformScrub:
            case MusicSpectrumMode.SymmetricWave:
            default:
                MusicSpectrumFft.MapSymmetricWaveBars(_bands24, targetSlice);
                break;
        }

        float attack = 1.0f - MathF.Exp(-dt * 24.0f);
        float release = 1.0f - MathF.Exp(-dt * 7.4f);

        if (_mode == MusicSpectrumMode.AuroraSilk)
        {
            bool hasSignal = false;
            for (int i = 0; i < count; i++)
            {
                if (targetSlice[i] >= 0.002f)
                {
                    hasSignal = true;
                    break;
                }
            }

            float backAttack = 1.0f - MathF.Exp(-dt * 14.0f);
            float backRelease = 1.0f - MathF.Exp(-dt * 5.0f);
            if (hasSignal)
            {
                _silkPhase += dt * 2.6;
                _silkShimmerWeight += (1.0f - _silkShimmerWeight) * backAttack;
            }
            else
            {
                _silkShimmerWeight += (0.0f - _silkShimmerWeight) * backRelease;
                if (_silkShimmerWeight < 0.002f)
                {
                    _silkShimmerWeight = 0.0f;
                }
            }

            for (int i = 0; i < count; i++)
            {
                float desired = 0.10f + (0.90f * targetSlice[i]);
                float prev = _smoothedBars[i];
                float next = prev + ((desired - prev) * (desired > prev ? attack : release));
                _smoothedBars[i] = next;

                int mirrored = (count - 1) - i;
                float shimmer = _silkShimmerWeight > 0.0f
                    ? (0.06f * _silkShimmerWeight * MathF.Sin((float)_silkPhase + (i * 0.55f)))
                    : 0.0f;
                float backDesired = Math.Clamp(0.08f + (0.78f * targetSlice[mirrored]) + shimmer, 0.05f, 1.0f);
                float backPrev = _secondarySmoothedBars[i];
                _secondarySmoothedBars[i] = backPrev + ((backDesired - backPrev) * (backDesired > backPrev ? backAttack : backRelease));
            }

            UpdateAuroraSilkGeometry();
            return;
        }

        if (_mode == MusicSpectrumMode.MatrixLed)
        {
            for (int i = 0; i < count; i++)
            {
                float edgeFactor = ComputeBarViewportEdgeFactor(i);
                float desired = (0.12f + (0.88f * targetSlice[i])) * edgeFactor;
                float prev = _smoothedBars[i];
                float next = prev + ((desired - prev) * (desired > prev ? attack : release));
                _smoothedBars[i] = next;
                ApplyLedColumnOpacity(i, next, edgeFactor);
            }

            return;
        }

        if (_mode == MusicSpectrumMode.PeakHoldBars)
        {
            double barMaxH = Math.Max(6.0, _maxBarHeight - 3.2);
            for (int i = 0; i < _barVisuals.Count; i++)
            {
                float edgeFactor = ComputeBarViewportEdgeFactor(i);
                float desired = (0.13f + (0.87f * targetSlice[i])) * edgeFactor;
                float prev = _smoothedBars[i];
                float next = prev + ((desired - prev) * (desired > prev ? attack : release));
                _smoothedBars[i] = next;

                if (next >= _peakLevels[i])
                {
                    _peakLevels[i] = next;
                    _peakHoldTimers[i] = 0.18f;
                    _peakVelocities[i] = 0.0f;
                }
                else if (_peakHoldTimers[i] > 0.0f)
                {
                    _peakHoldTimers[i] -= dt;
                }
                else
                {
                    _peakVelocities[i] += 1.75f * dt;
                    _peakLevels[i] = Math.Max(next, _peakLevels[i] - (_peakVelocities[i] * dt));
                }

                Visual barVis = _barVisuals[i];
                barVis.Scale = new Vector3(1.0f, next, 1.0f);
                barVis.Opacity = Math.Clamp(0.48f + (0.52f * targetSlice[i]), 0.42f, 1.0f) * edgeFactor;

                Visual capVis = _capVisuals[i];
                float capOffset = (float)((_peakLevels[i] * barMaxH) + 1.2);
                capVis.Properties.InsertVector3("Translation", new Vector3(0.0f, -capOffset, 0.0f));
                capVis.Opacity = Math.Clamp(0.68f + (0.32f * _peakLevels[i]), 0.58f, 1.0f) * edgeFactor;
            }

            return;
        }

        float minFloor = _mode switch
        {
            MusicSpectrumMode.WaveformScrub => 0.22f,
            MusicSpectrumMode.VinylRadialHalo => 0.18f,
            MusicSpectrumMode.MiniBadge => 0.20f,
            _ => 0.16f
        };

        int playheadIdx = _mode == MusicSpectrumMode.WaveformScrub ? _lastPlayheadIndex : -2;

        for (int i = 0; i < _barVisuals.Count; i++)
        {
            float edgeFactor = _mode is MusicSpectrumMode.VinylRadialHalo or MusicSpectrumMode.MiniBadge
                ? 1.0f
                : ComputeBarViewportEdgeFactor(i);
            float boost = i == playheadIdx ? 0.10f : 0.0f;
            float desired = Math.Clamp(minFloor + ((1.0f - minFloor) * targetSlice[i]) + boost, 0.0f, 1.0f) * edgeFactor;
            float prev = _smoothedBars[i];
            float coeff = desired > prev ? attack : release;
            float next = prev + ((desired - prev) * coeff);
            _smoothedBars[i] = next;

            Visual visual = _barVisuals[i];
            visual.Scale = new Vector3(1.0f, next, 1.0f);

            float baseOpacity;
            if (_mode == MusicSpectrumMode.WaveformScrub)
            {
                baseOpacity = i <= playheadIdx
                    ? Math.Clamp(0.82f + (0.18f * targetSlice[i]), 0.80f, 1.0f)
                    : Math.Clamp(0.54f + (0.30f * targetSlice[i]), 0.50f, 0.85f);
            }
            else if (_mode == MusicSpectrumMode.VinylRadialHalo)
            {
                baseOpacity = Math.Clamp(0.38f + (0.62f * targetSlice[i]), 0.34f, 1.0f);
            }
            else if (_mode == MusicSpectrumMode.MiniBadge)
            {
                baseOpacity = Math.Clamp(0.62f + (0.38f * targetSlice[i]), 0.55f, 1.0f);
            }
            else
            {
                baseOpacity = Math.Clamp(0.42f + (0.58f * targetSlice[i]), 0.38f, 1.0f);
            }

            visual.Opacity = baseOpacity * edgeFactor;
        }
    }

    private bool TickSettlingFrame(float dt)
    {
        float settleRate = 1.0f - MathF.Exp(-dt * 11.0f);
        bool allSettled = true;

        if (_mode == MusicSpectrumMode.AuroraSilk)
        {
            int anchorCount = _activeSilkAnchorCount;
            for (int i = 0; i < anchorCount; i++)
            {
                float idle = GetIdleScale(i, anchorCount, _mode);
                float next = _smoothedBars[i] + ((idle - _smoothedBars[i]) * settleRate);
                float nextBack = _secondarySmoothedBars[i] + (((idle * 0.85f) - _secondarySmoothedBars[i]) * settleRate);
                if (MathF.Abs(next - idle) > 0.008f)
                {
                    allSettled = false;
                }

                _smoothedBars[i] = next;
                _secondarySmoothedBars[i] = nextBack;
            }

            UpdateAuroraSilkGeometry();
            return allSettled;
        }

        if (_mode == MusicSpectrumMode.MatrixLed)
        {
            for (int i = 0; i < _barCount; i++)
            {
                float edgeFactor = ComputeBarViewportEdgeFactor(i);
                float idle = GetIdleScale(i, _barCount, _mode) * edgeFactor;
                float next = _smoothedBars[i] + ((idle - _smoothedBars[i]) * settleRate);
                if (MathF.Abs(next - idle) > 0.008f)
                {
                    allSettled = false;
                }

                _smoothedBars[i] = next;
                ApplyLedColumnOpacity(i, next, edgeFactor);
            }

            return allSettled;
        }

        if (_mode == MusicSpectrumMode.PeakHoldBars)
        {
            double barMaxH = Math.Max(6.0, _maxBarHeight - 3.2);
            for (int i = 0; i < _barVisuals.Count; i++)
            {
                float edgeFactor = ComputeBarViewportEdgeFactor(i);
                float idle = GetIdleScale(i, _barCount, _mode) * edgeFactor;
                float next = _smoothedBars[i] + ((idle - _smoothedBars[i]) * settleRate);
                float nextPeak = _peakLevels[i] + ((idle - _peakLevels[i]) * settleRate);
                if (MathF.Abs(next - idle) > 0.008f || MathF.Abs(nextPeak - idle) > 0.008f)
                {
                    allSettled = false;
                }

                _smoothedBars[i] = next;
                _peakLevels[i] = nextPeak;

                Visual barVis = _barVisuals[i];
                barVis.Scale = new Vector3(1.0f, next, 1.0f);
                barVis.Opacity += ((0.36f * edgeFactor) - barVis.Opacity) * settleRate;

                Visual capVis = _capVisuals[i];
                float capOffset = (float)((nextPeak * barMaxH) + 1.2);
                capVis.Properties.InsertVector3("Translation", new Vector3(0.0f, -capOffset, 0.0f));
                capVis.Opacity += ((0.48f * edgeFactor) - capVis.Opacity) * settleRate;
            }

            return allSettled;
        }

        float idleOpacity = GetIdleOpacity(_mode);
        int count = _barVisuals.Count;
        for (int i = 0; i < count; i++)
        {
            float edgeFactor = _mode is MusicSpectrumMode.VinylRadialHalo or MusicSpectrumMode.MiniBadge
                ? 1.0f
                : ComputeBarViewportEdgeFactor(i);
            float idleScale = GetIdleScale(i, count, _mode) * edgeFactor;
            float prev = _smoothedBars[i];
            float next = prev + ((idleScale - prev) * settleRate);
            if (MathF.Abs(next - idleScale) > 0.008f)
            {
                allSettled = false;
            }
            else
            {
                next = idleScale;
            }

            _smoothedBars[i] = next;
            Visual visual = _barVisuals[i];
            visual.Scale = new Vector3(1.0f, next, 1.0f);
            visual.Opacity += ((idleOpacity * edgeFactor) - visual.Opacity) * settleRate;
        }

        return allSettled;
    }

    private void SnapToIdle()
    {
        if (_mode == MusicSpectrumMode.AuroraSilk)
        {
            EnsureAuroraAnchorCountForWidth(ActualWidth > 16.0 ? ActualWidth : SilkMinVirtualWidthPx);
            int anchorCount = _activeSilkAnchorCount;
            for (int i = 0; i < anchorCount; i++)
            {
                float idle = GetIdleScale(i, anchorCount, _mode);
                _smoothedBars[i] = idle;
                _secondarySmoothedBars[i] = idle * 0.85f;
            }

            UpdateAuroraSilkGeometry(force: true);
            return;
        }

        if (_mode == MusicSpectrumMode.MatrixLed)
        {
            for (int i = 0; i < _barCount; i++)
            {
                float edgeFactor = ComputeBarViewportEdgeFactor(i);
                float idle = GetIdleScale(i, _barCount, _mode) * edgeFactor;
                _smoothedBars[i] = idle;
                ApplyLedColumnOpacity(i, idle, edgeFactor);
            }

            return;
        }

        if (_mode == MusicSpectrumMode.PeakHoldBars)
        {
            double barMaxH = Math.Max(6.0, _maxBarHeight - 3.2);
            for (int i = 0; i < _barVisuals.Count; i++)
            {
                float edgeFactor = ComputeBarViewportEdgeFactor(i);
                float idle = GetIdleScale(i, _barCount, _mode) * edgeFactor;
                _smoothedBars[i] = idle;
                _peakLevels[i] = idle;
                _peakHoldTimers[i] = 0.0f;
                _peakVelocities[i] = 0.0f;

                Visual barVis = _barVisuals[i];
                barVis.Scale = new Vector3(1.0f, idle, 1.0f);
                barVis.Opacity = 0.36f * edgeFactor;

                Visual capVis = _capVisuals[i];
                float capOffset = (float)((idle * barMaxH) + 1.2);
                capVis.Properties.InsertVector3("Translation", new Vector3(0.0f, -capOffset, 0.0f));
                capVis.Opacity = 0.48f * edgeFactor;
            }

            return;
        }

        int count = _barVisuals.Count;
        float idleOpacity = GetIdleOpacity(_mode);
        for (int i = 0; i < count; i++)
        {
            float edgeFactor = _mode is MusicSpectrumMode.VinylRadialHalo or MusicSpectrumMode.MiniBadge
                ? 1.0f
                : ComputeBarViewportEdgeFactor(i);
            float idleScale = GetIdleScale(i, count, _mode) * edgeFactor;
            _smoothedBars[i] = idleScale;
            Visual visual = _barVisuals[i];
            visual.Scale = new Vector3(1.0f, idleScale, 1.0f);
            float baseIdle = _mode == MusicSpectrumMode.WaveformScrub && i <= _lastPlayheadIndex
                ? 0.78f
                : idleOpacity;
            visual.Opacity = baseIdle * edgeFactor;
        }
    }

    private float ComputeBarViewportEdgeFactor(int barIndex)
    {
        double viewportWidth = ActualWidth;
        if (viewportWidth <= 0.0 || _barCount <= 0)
        {
            return 1.0f;
        }

        double totalStripWidth = (_barCount * _barWidth) + (Math.Max(0, _barCount - 1) * _barSpacing);
        if (_bottomCornerInsetDip <= 0.05 && viewportWidth >= totalStripWidth - 1.0)
        {
            return 1.0f;
        }

        double leftOrigin = (viewportWidth - totalStripWidth) * 0.5;
        double barCenterX = leftOrigin + (barIndex * (_barWidth + _barSpacing)) + (_barWidth * 0.5);
        double distFromEdge = Math.Min(barCenterX, viewportWidth - barCenterX);
        double cornerClearance = _bottomCornerInsetDip * 0.7;
        if (distFromEdge <= Math.Max(-(_barWidth * 0.5), cornerClearance))
        {
            return 0.0f;
        }

        double effectiveSoften = Math.Max(BarViewportEdgeSoftenWidthPx, _bottomCornerInsetDip + 3.0);
        if (distFromEdge >= effectiveSoften)
        {
            return 1.0f;
        }

        double adjustedSpan = Math.Max(1.0, effectiveSoften - cornerClearance);
        double normalized = Math.Clamp(
            (distFromEdge - cornerClearance) / adjustedSpan,
            0.0,
            1.0);
        return (float)Math.Sin(normalized * (Math.PI * 0.5));
    }

    private void ApplyLedColumnOpacity(int colIndex, float level, float edgeFactor = 1.0f)
    {
        float lit = Math.Clamp(level, 0.0f, 1.0f) * LedRowCount;
        for (int r = 0; r < LedRowCount; r++)
        {
            Visual? cellVis = _ledVisuals[colIndex, r];
            if (cellVis is null)
            {
                continue;
            }

            float rawOpacity;
            if (r + 1 <= lit)
            {
                rawOpacity = 0.96f;
            }
            else if (r < lit)
            {
                float frac = lit - r;
                rawOpacity = 0.12f + (0.84f * frac);
            }
            else
            {
                rawOpacity = 0.12f;
            }

            cellVis.Opacity = rawOpacity * edgeFactor;
        }
    }

    private static float GetIdleScale(int index, int count, MusicSpectrumMode mode)
    {
        if (mode == MusicSpectrumMode.MiniBadge)
        {
            return (index & 3) switch
            {
                0 => 0.26f,
                1 => 0.40f,
                2 => 0.22f,
                _ => 0.32f
            };
        }

        if (mode == MusicSpectrumMode.AuroraSilk)
        {
            return 0.09f;
        }

        if (mode == MusicSpectrumMode.VinylRadialHalo)
        {
            return 0.15f;
        }

        if (mode == MusicSpectrumMode.MatrixLed)
        {
            return 0.18f;
        }

        if (mode == MusicSpectrumMode.WaveformScrub)
        {
            // Subtle organic static waveform silhouette even when paused
            float wave = 0.22f + (0.14f * MathF.Abs(MathF.Sin((index * 0.65f) + 0.4f)));
            return Math.Clamp(wave, 0.18f, 0.40f);
        }

        if (count <= 1)
        {
            return 0.18f;
        }

        float center = (count - 1) * 0.5f;
        float dist = MathF.Abs(index - center) / Math.Max(1.0f, center);
        float bell = MathF.Cos(dist * MathF.PI * 0.5f);
        return 0.14f + (0.09f * bell);
    }

    private static float GetIdleOpacity(MusicSpectrumMode mode) => mode switch
    {
        MusicSpectrumMode.MiniBadge => 0.42f,
        MusicSpectrumMode.VinylRadialHalo => 0.28f,
        MusicSpectrumMode.WaveformScrub => 0.52f,
        _ => 0.34f
    };

    private static Color? ExtractColor(Brush? brush) =>
        brush is SolidColorBrush solid ? solid.Color : null;

    private static Color MixWithWhite(Color color, float amount)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(color.R + ((255 - color.R) * amount)), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(color.G + ((255 - color.G) * amount)), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(color.B + ((255 - color.B) * amount)), 0, 255);
        return Color.FromArgb(color.A == 0 ? (byte)0xFF : color.A, r, g, b);
    }

    private static Color ShiftHueLightly(Color color)
    {
        // Subtle iridescent aurora shift towards cyan/violet without HSV overhead
        byte r = (byte)Math.Clamp((int)((color.R * 0.72f) + (color.B * 0.28f) + 24), 0, 255);
        byte g = (byte)Math.Clamp((int)((color.G * 0.82f) + (color.R * 0.18f) + 12), 0, 255);
        byte b = (byte)Math.Clamp((int)((color.B * 0.85f) + 38), 0, 255);
        return Color.FromArgb(0xFF, r, g, b);
    }
}
