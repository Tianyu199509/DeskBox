using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;

namespace DeskBox.Controls.WidgetContents;

public sealed class MusicWidgetContentAdapter :
    WidgetContentAdapterBase,
    IWidgetResponsiveLayoutContent,
    IWidgetPerformanceAwareContent,
    IWidgetFullBleedCornerContent
{
    private bool _isWindowVisible = true;
    private bool _isCompactCollapsed;
    private CornerRadius? _hostContentCornerRadius;

    public event Action? OuterCornerFillOpacityChanged;

    public bool HasOpaqueOuterCornerFill =>
        MaterializedView is MusicWidgetContent { HasOpaqueOuterCornerFill: true };

    public void ApplyHostContentCornerRadius(CornerRadius contentCornerRadius)
    {
        _hostContentCornerRadius = contentCornerRadius;
        (MaterializedView as MusicWidgetContent)?.ApplyHostContentCornerRadius(contentCornerRadius);
    }

    public MusicWidgetContentAdapter(
        WidgetConfig config,
        LocalizationService localizationService,
        SettingsService? settingsService = null,
        MusicSessionService? musicSessionService = null,
        Func<MusicWidgetViewModel, FrameworkElement>? viewFactory = null)
        : this(
            config,
            new MusicWidgetViewModel(
                config,
                musicSessionService ?? new MusicSessionService(),
                localizationService,
                settingsService),
            viewFactory)
    {
    }

    private MusicWidgetContentAdapter(
        WidgetConfig config,
        MusicWidgetViewModel viewModel,
        Func<MusicWidgetViewModel, FrameworkElement>? viewFactory)
        : base(
            config,
            () => (viewFactory ?? (vm => new MusicWidgetContent(vm)))(viewModel))
    {
        if (config.WidgetKind != WidgetKind.Music)
        {
            throw new ArgumentException("Music content requires a Music widget config.", nameof(config));
        }

        ViewModel = viewModel;
    }

    public MusicWidgetViewModel ViewModel { get; }

    internal bool HasActiveInternalPointerInteraction =>
        MaterializedView is MusicWidgetContent { HasActiveInternalPointerInteraction: true };

    protected override void OnViewMaterialized(FrameworkElement view)
    {
        base.OnViewMaterialized(view);
        if (view is MusicWidgetContent content)
        {
            content.OuterCornerFillOpacityChanged += OnContentOuterCornerFillOpacityChanged;
            if (_hostContentCornerRadius is { } cornerRadius)
            {
                content.ApplyHostContentCornerRadius(cornerRadius);
            }

            content.OnWindowVisibilityChanged(_isWindowVisible);
            content.OnCompactStateChanged(_isCompactCollapsed);
            content.ApplyPerformanceSettings();
            OuterCornerFillOpacityChanged?.Invoke();
        }

        if (_isWindowVisible)
        {
            _ = ViewModel.InitializeAsync();
        }
    }

    protected override void OnHibernatingView(FrameworkElement view)
    {
        if (view is MusicWidgetContent musicContent)
        {
            musicContent.OuterCornerFillOpacityChanged -= OnContentOuterCornerFillOpacityChanged;
            musicContent.Dispose();
        }

        ViewModel.OnHostHibernating();
        OuterCornerFillOpacityChanged?.Invoke();
    }

    private void OnContentOuterCornerFillOpacityChanged()
    {
        OuterCornerFillOpacityChanged?.Invoke();
    }

    public override void OnWindowLongHidden()
    {
        base.OnWindowLongHidden();
        ViewModel.OnWindowLongHidden();
    }

    public override Task InitializeAsync()
    {
        return ViewModel.InitializeAsync();
    }

    public override Task RefreshAsync()
    {
        return ViewModel.RefreshAsync();
    }

    public override void ApplyAppearance()
    {
        ViewModel.ApplyAppearance();
    }

    public override void OnActivated()
    {
        ViewModel.OnActivated();
    }

    public override void OnDeactivated()
    {
        ViewModel.OnDeactivated();
    }

    public override void OnWindowVisibilityChanged(bool visible)
    {
        _isWindowVisible = visible;
        ViewModel.OnWindowVisibilityChanged(visible);
        if (MaterializedView is MusicWidgetContent content)
        {
            content.OnWindowVisibilityChanged(visible);
        }
    }

    public override void OnWindowRevealCompleted()
    {
        ViewModel.OnWindowRevealCompleted();
    }

    public override void OnCompactStateChanged(bool collapsed)
    {
        _isCompactCollapsed = collapsed;
        ViewModel.OnCompactStateChanged(collapsed);
        if (MaterializedView is MusicWidgetContent content)
        {
            content.OnCompactStateChanged(collapsed);
        }
    }

    public void ApplyPerformanceSettings()
    {
        if (MaterializedView is MusicWidgetContent content)
        {
            content.ApplyPerformanceSettings();
        }
    }

    public void BeginResponsiveLayoutTransition(
        double targetContentWidth,
        double targetContentHeight,
        bool isCollapsing)
    {
        if (MaterializedView is MusicWidgetContent content)
        {
            content.BeginResponsiveLayoutTransition(
                targetContentWidth,
                targetContentHeight,
                isCollapsing);
        }
    }

    public void CompleteResponsiveLayoutTransition(
        double finalContentWidth,
        double finalContentHeight)
    {
        if (MaterializedView is MusicWidgetContent content)
        {
            content.CompleteResponsiveLayoutTransition(finalContentWidth, finalContentHeight);
        }
    }

    public void CancelResponsiveLayoutTransition()
    {
        if (MaterializedView is MusicWidgetContent content)
        {
            content.CancelResponsiveLayoutTransition();
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Detach the View's PropertyChanged subscription by clearing the
        // ViewModel reference. The setter removes the event handler.
        if (MaterializedView is MusicWidgetContent musicContent)
        {
            musicContent.OuterCornerFillOpacityChanged -= OnContentOuterCornerFillOpacityChanged;
            musicContent.Dispose();
        }

        // Dispose the ViewModel first (stops timers, detaches service events).
        ViewModel.Dispose();
    }
}
