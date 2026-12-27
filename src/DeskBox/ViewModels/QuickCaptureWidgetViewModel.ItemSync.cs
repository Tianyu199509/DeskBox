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
    internal IReadOnlyList<string> AvailableTags { get; private set; } = [];
    private Task RefreshFromDataAsync(QuickCaptureStoreData data)
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        MirrorFolderPath = data.MirrorFolderPath;

        bool newData = !ReferenceEquals(_lastProjectedData, data);
        if (newData || _noteIndex is null) _noteIndex = NoteIndex.Build(data);
        var activeItems = _noteIndex.Records;
        var archivedItems = _noteIndex.Archived;
        RecordCount = activeItems.Count;
        PinnedCount = _noteIndex.Pinned.Count;
        ArchivedCount = archivedItems.Count;
        OnPropertyChanged(nameof(RecordsTabText));
        OnPropertyChanged(nameof(PinnedTabText));
        OnPropertyChanged(nameof(RecordsTabCountVisibility));
        OnPropertyChanged(nameof(PinnedTabCountVisibility));

        var sourcePoolForTags = ShowArchived ? archivedItems : IsPinnedView ? _noteIndex.Pinned : activeItems;
        var tagCounts = ShowArchived ? _noteIndex.ArchiveTags : IsPinnedView ? _noteIndex.PinTags : _noteIndex.RecordTags;
        // An empty intersection stays empty until the user clears the filter.
        // A view switch must not silently broaden a previous tag selection.
        AvailableTags = _noteIndex.TagsFor(tagCounts);
        var chips = new List<QuickCaptureFilterChipDescriptor>(tagCounts.Count + 1);
        foreach (var pair in tagCounts
                     .OrderByDescending(entry => entry.Value)
                     .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                     .Take(16))
        {
            bool selected = ActiveTagFilter is not null &&
                string.Equals(
                    SettingsSearchMatcher.FoldTurkishI(ActiveTagFilter),
                    SettingsSearchMatcher.FoldTurkishI(pair.Key),
                    StringComparison.OrdinalIgnoreCase);
            chips.Add(new QuickCaptureFilterChipDescriptor(
                pair.Key,
                $"#{pair.Key}",
                pair.Value,
                selected,
                IsArchiveChip: false));
        }

        if (!string.IsNullOrEmpty(ActiveTagFilter) &&
            !chips.Any(chip => chip.IsSelected))
            chips.Insert(0, new QuickCaptureFilterChipDescriptor(ActiveTagFilter, "#" + ActiveTagFilter,
                sourcePoolForTags.Count(row => ItemMatchesTagFilter(row, ActiveTagFilter)), true));
        if (ArchivedCount > 0 || ShowArchived)
        {
            chips.Add(new QuickCaptureFilterChipDescriptor(
                "__archived__",
                _localizationService.T("QuickCapture.ArchivedFilter"),
                ArchivedCount,
                ShowArchived,
                IsArchiveChip: true));
        }

        if (!AreFilterChipsEqual(FilterChips, chips))
        {
            FilterChips = chips;
        }

        bool canShowPinnedSortControls =
            SelectedView == QuickCaptureViewMode.Pinned &&
            !HasSearchText &&
            !ShowArchived;

        List<QuickCaptureItem> baseItems = sourcePoolForTags;
        var visibleItems = baseItems;
        if (HasSearchText)
        {
            visibleItems = baseItems
                .Where(item => MatchesSearch(item, SearchText))
                .OrderByDescending(item => item.UpdatedAt)
                .ThenBy(item => item.SortOrder)
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(ActiveTagFilter))
        {
            visibleItems = visibleItems
                .Where(item => ItemMatchesTagFilter(item, ActiveTagFilter))
                .ToList();
        }

        bool changedPresentation = newData || _lastProjectedView != SelectedView ||
            _lastProjectedFilterSignature != BuildProjectionFilterSignature();
        bool rowsChanged = SyncVisibleItems(visibleItems, canShowPinnedSortControls);
        _lastProjectedData = data;
        _lastProjectedView = SelectedView;
        _lastProjectedFilterSignature = BuildProjectionFilterSignature();
        if (rowsChanged)
        {
            _cachedVisibleItemsSource = null;
            OnPropertyChanged(nameof(VisibleItemsSource));
        }

        UpdateEmptyStateText();
        bool hasItems = Items.Count > 0;
        bool showEmptyAddSurface = !HasSearchText;
        EmptyStateVisibility = hasItems
            ? Visibility.Collapsed
            : Visibility.Visible;
        ListVisibility = hasItems || showEmptyAddSurface
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetViewSwitchLoading(false);
        if (rowsChanged || changedPresentation) ItemsViewTransitionToken++;
        return Task.CompletedTask;
    }

    private bool SyncVisibleItems(IReadOnlyList<QuickCaptureItem> visibleItems, bool canShowPinnedSortControls)
    {
        if (!ReferenceEquals(_cachedData, _lastProjectedData)) PruneItemViewModelCache(visibleItems);
        var desired = new List<QuickCaptureItemViewModel>(visibleItems.Count);
        for (int i = 0; i < visibleItems.Count; i++)
            desired.Add(GetOrCreateVisibleItemViewModel(visibleItems[i], i, visibleItems.Count, canShowPinnedSortControls));
        if (Items.Any(row => row.IsCopySelected))
        {
            var retained = desired.ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var old in Items)
                if (!retained.Contains(old)) old.IsCopySelected = false;
        }
        return _visibleRows.Apply(desired);
    }

    private QuickCaptureItemViewModel GetOrCreateVisibleItemViewModel(
        QuickCaptureItem model,
        int index,
        int totalCount,
        bool canShowPinnedSortControls)
    {
        bool canMoveUp = canShowPinnedSortControls && index > 0;
        bool canMoveDown = canShowPinnedSortControls && index < totalCount - 1;

        if (!_itemViewModelCache.TryGetValue(model.Id, out var viewModel))
        {
            viewModel = new QuickCaptureItemViewModel(
                model,
                _localizationService,
                TextSize,
                IconSize,
                SearchText,
                contentTextSize: ContentTextSize,
                showPinnedSortControls: canShowPinnedSortControls,
                canMovePinnedUp: canMoveUp,
                canMovePinnedDown: canMoveDown);
            _itemViewModelCache[model.Id] = viewModel;
        }

        viewModel.SetTaskLinks(_taskLinks.GetValueOrDefault(model.Id));
        viewModel.Update(model);
        viewModel.UpdateAppearance(TextSize, IconSize, ContentTextSize);
        viewModel.UpdateSearchText(SearchText);
        viewModel.UpdatePinnedSortState(canShowPinnedSortControls, canMoveUp, canMoveDown);
        return viewModel;
    }

    private void PruneItemViewModelCache(IReadOnlyList<QuickCaptureItem> visibleItems)
    {
        if (_cachedData is null && _itemViewModelCache.Count == 0)
        {
            return;
        }

        HashSet<string> retainedIds = _cachedData is { } data
            ? data.Items
                .Where(item => !item.IsDeleted)
                .Select(item => item.Id)
                .ToHashSet(StringComparer.Ordinal)
            : visibleItems
                .Select(item => item.Id)
                .ToHashSet(StringComparer.Ordinal);

        foreach (string id in _itemViewModelCache.Keys.Where(id => !retainedIds.Contains(id)).ToList())
        {
            _itemViewModelCache.Remove(id);
        }
    }

    public string EmptyActionText => _localizationService.T(
        HasSearchText || HasActiveFilter ? "Content.ClearFilter" : RecordCount == 0 ? "Content.FirstUse" : "QuickCapture.Name");

    private void UpdateEmptyStateText()
    {
        OnPropertyChanged(nameof(EmptyActionText));
        if (HasSearchText || HasActiveFilter)
        {
            EmptyStateTitle = _localizationService.T("QuickCapture.Empty.SearchTitle");
            return;
        }

        if (SelectedView == QuickCaptureViewMode.Pinned)
        {
            EmptyStateTitle = _localizationService.T("QuickCapture.Empty.PinnedTitle");
            return;
        }

        EmptyStateTitle = _localizationService.T("QuickCapture.Empty.RecordsTitle");
    }

    private bool MatchesSearch(QuickCaptureItem item, string searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            return true;
        }

        string keyword = SettingsSearchMatcher.FoldTurkishI(searchText.Trim());
        if (string.IsNullOrEmpty(keyword))
        {
            return true;
        }

        if (keyword.StartsWith('#') && keyword.Length > 1)
        {
            string tagQuery = keyword[1..];
            if ((item.Tags ?? []).Any(tag => SettingsSearchMatcher.FoldTurkishI(tag).Contains(tagQuery, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        bool matchesMetadata = (!string.IsNullOrWhiteSpace(item.Title) &&
                                SettingsSearchMatcher.FoldTurkishI(item.Title).Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                               (item.Tags ?? []).Any(tag => SettingsSearchMatcher.FoldTurkishI(tag).Contains(keyword, StringComparison.OrdinalIgnoreCase));

        if (item.Type == QuickCaptureItemType.Image)
        {
            return matchesMetadata ||
                   SettingsSearchMatcher.FoldTurkishI(item.Body).Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                   "Image".Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                   SettingsSearchMatcher.FoldTurkishI(_localizationService.T("QuickCapture.ImageItem")).Contains(keyword, StringComparison.OrdinalIgnoreCase);
        }

        return matchesMetadata ||
               SettingsSearchMatcher.FoldTurkishI(item.Body).Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
               (item.Url is not null && SettingsSearchMatcher.FoldTurkishI(item.Url).Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanSkipImmediateRestoreProjection(
        QuickCaptureStoreData data,
        QuickCaptureViewMode targetView) =>
        ReferenceEquals(_lastProjectedData, data) &&
        _lastProjectedView == targetView &&
        Volatile.Read(ref _windowRefreshDirty) == 0 &&
        string.Equals(
            _lastProjectedFilterSignature,
            BuildProjectionFilterSignature(),
            StringComparison.Ordinal);

    private string BuildProjectionFilterSignature() =>
        $"{_showArchived}\0{_activeTagFilter ?? string.Empty}\0{_searchText}";

    private static bool AreFilterChipsEqual(
        IReadOnlyList<QuickCaptureFilterChipDescriptor> left,
        IReadOnlyList<QuickCaptureFilterChipDescriptor> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!EqualityComparer<QuickCaptureFilterChipDescriptor>.Default.Equals(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }
}
