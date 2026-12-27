using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.ViewModels;

public sealed partial class QuickCaptureWidgetViewModel
{
    private void OnQuickCaptureChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (!_isWindowRefreshEnabled)
        {
            Interlocked.Exchange(ref _windowRefreshDirty, 1);
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(OnQuickCaptureChanged);
            return;
        }

        RefreshVisibleItemsImmediately();
    }

    private void OnLanguageChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        UpdateEmptyStateText();
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(RecordsTabLabelText));
        OnPropertyChanged(nameof(PinnedTabLabelText));
        OnPropertyChanged(nameof(RecordsTabText));
        OnPropertyChanged(nameof(PinnedTabText));
        OnPropertyChanged(nameof(SearchPlaceholderText));
        OnPropertyChanged(nameof(CloseSearchText));
        OnPropertyChanged(nameof(SearchCancelText));
        OnPropertyChanged(nameof(InputPlaceholderText));
        OnPropertyChanged(nameof(AddNoteText));
        OnPropertyChanged(nameof(ExpandInputTooltipText));
        OnPropertyChanged(nameof(DetailBackText));
        OnPropertyChanged(nameof(AddFileText));
        OnPropertyChanged(nameof(DetailRemoveAttachmentText));
        OnPropertyChanged(nameof(DetailTitlePlaceholderText));
        OnPropertyChanged(nameof(DetailBodyPlaceholderText));
        OnPropertyChanged(nameof(DetailAppearanceText));
        OnPropertyChanged(nameof(DetailCopyText));
        OnPropertyChanged(nameof(DetailPinText));
        OnPropertyChanged(nameof(DetailPopoutText));
        OnPropertyChanged(nameof(DetailCopyImageText));
        OnPropertyChanged(nameof(DetailReplaceImageText));
        OnPropertyChanged(nameof(DetailDeleteText));
        OnPropertyChanged(nameof(DetailEditText));
        OnPropertyChanged(nameof(DetailDoneText));
        OnPropertyChanged(nameof(DetailReadOnlyText));
        OnPropertyChanged(nameof(DetailNoSelectionText));
        OnPropertyChanged(nameof(DetailSplitterText));
        OnPropertyChanged(nameof(MaterialDefaultText));
        OnPropertyChanged(nameof(MaterialPaperText));
        OnPropertyChanged(nameof(MaterialYellowText));
        OnPropertyChanged(nameof(MaterialRoseText));
        OnPropertyChanged(nameof(MaterialMintText));
        OnPropertyChanged(nameof(MaterialBlueText));
        OnPropertyChanged(nameof(SearchScopeText));
        OnPropertyChanged(nameof(SearchScopeVisibility));
        var refreshed = new HashSet<QuickCaptureItemViewModel>(ReferenceEqualityComparer.Instance);
        foreach (QuickCaptureItemViewModel item in Items)
        {
            if (refreshed.Add(item))
            {
                item.RefreshLocalization();
                item.UpdateSearchText(SearchText);
            }
        }

        foreach (QuickCaptureItemViewModel cached in _itemViewModelCache.Values)
        {
            if (refreshed.Add(cached))
            {
                cached.RefreshLocalization();
                cached.UpdateSearchText(SearchText);
            }
        }
    }

    private void OnSettingsChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(OnSettingsChanged);
            return;
        }

        UpdateEmptyStateText();
        RefreshAppearanceFromSettings();
        ApplyTabVisibilityFromSettings();
        OnPropertyChanged(nameof(ItemPreviewLineCount));
        OnPropertyChanged(nameof(EditorEnterBehavior));
        OnPropertyChanged(nameof(EditorContentFormat));
        OnPropertyChanged(nameof(CreatedTimeVisibility));
    }

    private void RefreshAppearanceFromSettings()
    {
        var settings = _settingsService.Settings;
        WidgetOpacity = settings.WidgetOpacity;
        TabStyle = settings.QuickCaptureTabStyle;
        TextSize = SettingsService.NormalizeTextSize(
            (settings.QuickCaptureListTextSize > 0 ? settings.QuickCaptureListTextSize : settings.TextSize));
        ContentTextSize = SettingsService.NormalizeTextSize(
            (settings.QuickCaptureContentTextSize > 0 ? settings.QuickCaptureContentTextSize : settings.TextSize));
        IconSize = SettingsService.NormalizeIconSize(settings.IconSize);
        LayoutDensityScale = NormalizeDensity(settings.LayoutDensityScale);
        OnPropertyChanged(nameof(TitleIconSize));
        OnPropertyChanged(nameof(ActionIconSize));
        OnPropertyChanged(nameof(EmptyIconSize));

        foreach (var item in Items)
        {
            item.UpdateAppearance(TextSize, IconSize, ContentTextSize);
            item.UpdateSearchText(SearchText);
        }
    }

    private void ApplyTabVisibilityFromSettings()
    {
        var settings = _settingsService.Settings;
        _showTabBar = settings.QuickCaptureShowTabBar;
        _showRecordsTab = settings.QuickCaptureShowRecordsTab;
        _showPinnedTab = settings.QuickCaptureShowPinnedTab;
        OnPropertyChanged(nameof(TabBarVisibility));
        OnPropertyChanged(nameof(RecordsTabVisibility));
        OnPropertyChanged(nameof(PinnedTabVisibility));
        OnPropertyChanged(nameof(VisibleTabCount));

        if (!IsViewVisible(SelectedView))
        {
            SelectedView = MapDefaultView(SettingsService.GetFirstVisibleQuickCaptureTab(settings));
        }
    }

    private bool IsViewVisible(QuickCaptureViewMode view) => view switch
    {
        QuickCaptureViewMode.Pinned => _showPinnedTab,
        QuickCaptureViewMode.Records => _showRecordsTab,
        _ => false
    };

    private static double NormalizeDensity(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, SettingsService.MinLayoutDensityScale, SettingsService.MaxLayoutDensityScale)
            : SettingsService.DefaultLayoutDensityScale;

    private double DensityMetric(double compact, double standard, double relaxed)
    {
        const double standardPoint = SettingsService.DefaultLayoutDensityScale;
        double value = LayoutDensityScale <= standardPoint
            ? Lerp(compact, standard, LayoutDensityScale / standardPoint)
            : Lerp(standard, relaxed, (LayoutDensityScale - standardPoint) / (1 - standardPoint));
        return Math.Round(value, 2);
    }

    private static double Lerp(double min, double max, double t) =>
        min + ((max - min) * Math.Clamp(t, 0, 1));

    private long _startedRefreshSequence;
    private Task? _inFlightVisibleRefreshTask;

    internal long CurrentRefreshSequence => Volatile.Read(ref _startedRefreshSequence);

    internal Task EnsureRefreshedSinceAsync(long sequenceBeforeWrite)
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        if (Volatile.Read(ref _startedRefreshSequence) > sequenceBeforeWrite &&
            _inFlightVisibleRefreshTask is { } triggeredTask)
        {
            return triggeredTask;
        }

        Interlocked.Exchange(ref _windowRefreshDirty, 0);
        return RefreshVisibleItemsAsync();
    }

    private Task RefreshVisibleItemsAsync()
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        Interlocked.Increment(ref _startedRefreshSequence);
        Task task = RefreshVisibleItemsCoreAsync();
        _inFlightVisibleRefreshTask = task;
        return task;
    }

    private async Task RefreshVisibleItemsCoreAsync()
    {
        int generation = System.Threading.Interlocked.Increment(ref _visibleItemsRefreshGeneration);
        var data = await _quickCaptureService.GetDataAsync();
        if (_isDisposed || generation != System.Threading.Volatile.Read(ref _visibleItemsRefreshGeneration))
        {
            return;
        }

        _cachedData = data;
        await RefreshFromDataAsync(data);
    }

    private void ScheduleVisibleItemsRefresh()
    {
        if (_isDisposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(ScheduleVisibleItemsRefresh);
            return;
        }

        _searchRefreshTimer.Stop();
        _searchRefreshTimer.Start();
    }

    private void RefreshVisibleItemsImmediately()
    {
        if (_isDisposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(RefreshVisibleItemsImmediately);
            return;
        }

        _searchRefreshTimer.Stop();
        RefreshVisibleItemsAsync().LogQuickCaptureFailure();
    }

    private void SearchRefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_isDisposed)
        {
            return;
        }

        sender.Stop();
        // Local filter changes do not require cloning the store. A change event
        // always requests a fresh revision and wins over an older async load.
        if (_cachedData is { } snapshot)
            RefreshFromDataAsync(snapshot).LogQuickCaptureFailure();
        else
            RefreshVisibleItemsAsync().LogQuickCaptureFailure();
    }
}
