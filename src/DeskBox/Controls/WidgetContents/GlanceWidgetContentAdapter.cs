using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Controls.WidgetContents;

public sealed class GlanceWidgetContentAdapter :
    WidgetContentAdapterBase,
    IWidgetResponsiveLayoutContent,
    IWidgetPerformanceAwareContent,
    IWidgetFullBleedCornerContent
{
    private readonly GlanceCompactBackgroundState _compactBackgroundState = new();
    private long _compactBackgroundEstimatedBytes;
    private bool _isWindowVisible = true;
    private bool _isCompactCollapsed;
    private bool _shellCustomBackgroundActive;
    private CornerRadius? _hostContentCornerRadius;

    public event Action? OuterCornerFillOpacityChanged;

    public bool HasOpaqueOuterCornerFill =>
        !_shellCustomBackgroundActive &&
        ViewModel.HasVisibleCurrentImage &&
        ViewModel.BackgroundImageOpacity >= 0.98;

    public void ApplyHostContentCornerRadius(CornerRadius contentCornerRadius)
    {
        _hostContentCornerRadius = contentCornerRadius;
        (MaterializedView as GlanceWidgetContent)?.ApplyHostContentCornerRadius(contentCornerRadius);
    }

    protected override void OnViewMaterialized(FrameworkElement view)
    {
        base.OnViewMaterialized(view);
        if (view is GlanceWidgetContent glanceView)
        {
            if (_hostContentCornerRadius is { } cornerRadius)
            {
                glanceView.ApplyHostContentCornerRadius(cornerRadius);
            }

            glanceView.SetShellCustomBackgroundActive(_shellCustomBackgroundActive);
            glanceView.OnWindowVisibilityChanged(_isWindowVisible);
            glanceView.OnCompactStateChanged(_isCompactCollapsed);
        }
    }

    internal void SetShellCustomBackgroundActive(bool active)
    {
        if (_shellCustomBackgroundActive == active)
        {
            return;
        }

        _shellCustomBackgroundActive = active;
        (MaterializedView as GlanceWidgetContent)?.SetShellCustomBackgroundActive(active);
        OuterCornerFillOpacityChanged?.Invoke();
    }

    private void ClearCompactBackgroundCache()
    {
        _compactBackgroundState.Clear();
        SetCompactBackgroundEstimatedBytes(0);
    }

    public GlanceWidgetContentAdapter(
        WidgetConfig config,
        LocalizationService localizationService,
        GlanceWidgetStore? store = null,
        GlanceImageService? imageService = null,
        ICalendarPresentationSource? calendarSource = null,
        Func<GlanceWidgetViewModel, FrameworkElement>? viewFactory = null,
        SettingsService? settingsService = null)
        : this(
            config,
            new GlanceWidgetViewModel(
                config,
                localizationService,
                store,
                imageService,
                calendarSource,
                settingsService: settingsService),
            viewFactory)
    {
    }

    private GlanceWidgetContentAdapter(
        WidgetConfig config,
        GlanceWidgetViewModel viewModel,
        Func<GlanceWidgetViewModel, FrameworkElement>? viewFactory)
        : base(
            config,
            () => (viewFactory ?? (vm => new GlanceWidgetContent(vm)))(viewModel))
    {
        ViewModel = viewModel;
        _shellCustomBackgroundActive = WidgetBackgroundCustomization.HasCustomBackground(config);
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(GlanceWidgetViewModel.HasVisibleCurrentImage) or
                nameof(GlanceWidgetViewModel.BackgroundImageOpacity) or
                nameof(GlanceWidgetViewModel.AppearanceRevision))
        {
            OuterCornerFillOpacityChanged?.Invoke();
        }
    }

    public GlanceWidgetViewModel ViewModel { get; }

    public override Task InitializeAsync() => ViewModel.InitializeAsync();

    public override Task RefreshAsync() => ViewModel.RefreshAsync();

    public override void ApplyAppearance() => ViewModel.ApplyAppearance();

    public override void OnActivated() => ViewModel.OnActivated();

    public override void OnDeactivated() => ViewModel.OnDeactivated();

    public override void OnWindowVisibilityChanged(bool visible)
    {
        _isWindowVisible = visible;
        ViewModel.OnWindowVisibilityChanged(visible);
        (MaterializedView as GlanceWidgetContent)?.OnWindowVisibilityChanged(visible);
        if (!visible)
        {
            ClearCompactBackgroundCache();
        }
    }

    public override void OnWindowRevealCompleted() => ViewModel.OnWindowRevealCompleted();

    public override void OnCompactStateChanged(bool collapsed)
    {
        _isCompactCollapsed = collapsed;
        ViewModel.OnCompactStateChanged(collapsed);
        (MaterializedView as GlanceWidgetContent)?.OnCompactStateChanged(collapsed);
        if (!collapsed)
        {
            ClearCompactBackgroundCache();
        }
    }

    public void BeginResponsiveLayoutTransition(double targetContentWidth, double targetContentHeight, bool isCollapsing)
        => ViewModel.UpdateAvailableSize(targetContentWidth, targetContentHeight);

    public void CompleteResponsiveLayoutTransition(double finalContentWidth, double finalContentHeight)
        => ViewModel.UpdateAvailableSize(finalContentWidth, finalContentHeight);

    public void CancelResponsiveLayoutTransition()
    {
    }

    public void ApplyPerformanceSettings()
    {
        (MaterializedView as GlanceWidgetContent)?.ApplyPerformanceSettings();
    }

    public ImageSource? GetCompactBackgroundImage(int decodePixelWidth)
    {
        if (!_isCompactCollapsed || !_isWindowVisible)
        {
            ClearCompactBackgroundCache();
            return null;
        }

        string? path = ViewModel.CurrentImagePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            ClearCompactBackgroundCache();
            return null;
        }

        GlanceCompactBackgroundRequest? pendingRequest;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                ClearCompactBackgroundCache();
                return null;
            }
            pendingRequest = _compactBackgroundState.BeginRequest(path, decodePixelWidth, file.LastWriteTimeUtc.Ticks);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return _compactBackgroundState.ActiveImage as ImageSource;
        }
        if (pendingRequest is not { } request)
        {
            return _compactBackgroundState.ActiveImage as ImageSource;
        }

        try
        {
            var bitmap = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Physical,
                DecodePixelWidth = Math.Max(1, decodePixelWidth)
            };
            _compactBackgroundState.AttachStartedLoad(request, bitmap);
            if (!request.IsInitialImmediateLoad)
            {
                bitmap.ImageOpened += (_, _) =>
                {
                    if (!_isCompactCollapsed || !_isWindowVisible)
                    {
                        return;
                    }

                    if (_compactBackgroundState.TryCompletePending(request.Token))
                    {
                        SetCompactBackgroundEstimatedBytes((long)request.DecodePixelWidth * request.DecodePixelWidth * 4);
                        ViewModel.NotifyCompactBackgroundReady();
                    }
                };
            }
            else
            {
                SetCompactBackgroundEstimatedBytes((long)decodePixelWidth * decodePixelWidth * 4);
            }

            // Streamed like the expanded surface: URI loads would accumulate
            // one un-evictable framework cache entry per rotation step the
            // capsule has shown. On subsequent image switches we keep returning
            // the previous decoded bitmap until ImageOpened promotes the new
            // frame, avoiding blank flashes mid-decode.
            _ = StartCompactImageAsync(bitmap, path, request.Token);
            PerformanceLogger.RecordGlanceCompactBackgroundDecode();
        }
        catch (Exception ex)
        {
            OnCompactImageFailed(request.Token);
            App.LogVerbose($"[GlanceWidget] Compact background failed for '{path}': {ex.Message}");
        }

        return _compactBackgroundState.ActiveImage as ImageSource;
    }

    private async Task StartCompactImageAsync(BitmapImage bitmap, string path, int token)
    {
        // A failed stream can still use the URI fallback. Retire the request
        // only when both attempts fail, including an asynchronous URI error.
        bitmap.ImageFailed += (_, _) =>
        {
            if (bitmap.UriSource is not null) OnCompactImageFailed(token);
        };
        if (!await GlanceImageStreamLoader.LoadAsync(bitmap, path)) OnCompactImageFailed(token);
    }

    private void OnCompactImageFailed(int token)
    {
        if (!_compactBackgroundState.OnFailed(token)) return;
        SetCompactBackgroundEstimatedBytes(0);
        if (_isCompactCollapsed && _isWindowVisible) ViewModel.NotifyCompactBackgroundReady();
    }

    private void SetCompactBackgroundEstimatedBytes(long estimatedBytes)
    {
        long normalizedBytes = Math.Max(0, estimatedBytes);
        long delta = normalizedBytes - _compactBackgroundEstimatedBytes;
        _compactBackgroundEstimatedBytes = normalizedBytes;
        if (delta != 0)
        {
            PerformanceLogger.AdjustGlanceCompactBackgroundEstimatedBytes(
                delta);
        }
    }

    protected override void OnHibernatingView(FrameworkElement view)
    {
        (view as GlanceWidgetContent)?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        _compactBackgroundState.Clear();
        SetCompactBackgroundEstimatedBytes(0);
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        (MaterializedView as GlanceWidgetContent)?.Dispose();
        ViewModel.Dispose();
    }
}
