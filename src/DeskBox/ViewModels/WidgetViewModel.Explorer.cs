using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    private const string FileViewKey = "ExplorerView";
    private readonly Dictionary<string, (string Key, string Title)> _filterSelections = new(StringComparer.OrdinalIgnoreCase);
    private string GroupScope => "FileGroup:" + (GetCurrentFolderScopeKey() ?? ".");
    private string SectionScope => GroupScope + "|" + GroupBy;
    internal ExplorerView DisplayMode => ViewMode == ViewMode.Icon ? ExplorerView.Icons :
        Config.Metadata.TryGetValue(FileViewKey, out var value) && Enum.TryParse<ExplorerView>(value, out var mode)
        && mode is ExplorerView.Content or ExplorerView.Details or ExplorerView.Tiles ? mode : ExplorerView.List;

    internal FileGrouping GroupBy => ReadGrouping(GroupScope);
    private FileGrouping ReadGrouping(string scope) => Config.Metadata.TryGetValue(scope, out var raw) &&
        Enum.TryParse<FileGrouping>(raw, out var mode) && Enum.IsDefined(mode) ? mode : FileGrouping.None;
    internal bool GroupDescending => Config.Metadata.GetValueOrDefault("Descending:" + GroupScope) == "1";
    // The preference belongs to the widget. A folder visit only changes its
    // effective layout, never the saved preference or another folder's filter.
    internal bool AutoStacking => CanAutoStackIn(CurrentFolderPath);

    private bool CanAutoStackIn(string? path) =>
        FileStacksEnabled && IsMappedRootPath(path) &&
        ReadGrouping("FileGroup:.") == FileGrouping.None &&
        (Config.Metadata.GetValueOrDefault("ExplorerAutoStack") switch
        {
            "1" => true, "0" => false, _ => _settingsService.Settings.FileWidget.FileStackAutoStacking
        });

    internal void SetExplorerView(ExplorerView mode, double? size = null)
    {
        Config.Metadata[FileViewKey] = mode.ToString();
        ApplyFileView(mode == ExplorerView.Icons ? ViewMode.Icon : ViewMode.List, size);
    }

    private void ApplyFileView(ViewMode view, double? size = null)
    {
        int previousWidth = _iconDecodePixelWidth;
        double? previousSize = Config.IconSizeOverride;
        if (size is double preset) Config.IconSizeOverride = SettingsService.NormalizeIconSize(preset);
        ViewMode = view;
        Config.ViewMode = ViewMode;
        ApplyLayoutSettings();
        RefreshStackLayoutMetrics();
        if (previousSize != Config.IconSizeOverride) OnPropertyChanged(nameof(EffectiveIconSize));
        OnPropertyChanged(nameof(DisplayMode));
        OnPropertyChanged(nameof(ListItemDetailVisibility));
        // Size is part of the request signature. Reuse cached variants and
        // keep the old image visible until the new generation is ready.
        if (previousWidth != _iconDecodePixelWidth && !_isIconHydrationDormant) StartItemHydration();
        // UpdateWidget already schedules a save. A second SaveDebounced()
        // would broadcast this widget's preview to all settings subscribers.
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
    }

    internal void SetAutoStacking(bool? enabled)
    {
        if (!IsAtMappedRoot) return;
        if (enabled is null) Config.Metadata.Remove("ExplorerAutoStack");
        else Config.Metadata["ExplorerAutoStack"] = enabled.Value ? "1" : "0";
        if (enabled == true)
        {
            SetFileStacksEnabledOverride(true);
            SetGrouping(FileGrouping.None);
        }
        RefreshGrouping();
    }

    internal void SetGrouping(FileGrouping mode, bool descending = false)
    {
        using var history = BeginInlineLayoutUndoScope();
        if (mode != FileGrouping.None && EffectiveSortMode == WidgetSortMode.Manual)
            SetSortMode(WidgetSortMode.Name, false);
        bool changed = GroupBy != mode;
        StoreGrouping(mode, descending, GetCurrentFolderScopeKey());
        if (changed) _filterSelections.Remove(SectionScope);
        RefreshGrouping();
    }

    private void StoreGrouping(FileGrouping mode, bool descending, string? key)
    {
        string scope = "FileGroup:" + (key ?? ".");
        if (mode == FileGrouping.None)
        {
            Config.Metadata.Remove(scope);
            Config.Metadata.Remove("Descending:" + scope);
        }
        else
        {
            Config.Metadata[scope] = mode.ToString();
            Config.Metadata["Descending:" + scope] = descending ? "1" : "0";
        }
    }

    private void RefreshGrouping()
    {
        InvalidateClassification();
        RebuildStackDisplayItems();
        ScheduleClassification();
        ScheduleStackDateBoundaryRefresh();
        OnPropertyChanged(nameof(GroupBy));
        OnPropertyChanged(nameof(VisibleItems));
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
        _settingsService.SaveDebounced();
    }

    internal IReadOnlyList<FileSectionData> Sections { get; private set; } = [];
    internal string? ActiveFilter => GroupBy == FileGrouping.None ? null : _filterSelections.GetValueOrDefault(SectionScope).Key;
    internal bool IsFiltered => ActiveFilter is not null;
    internal IEnumerable<WidgetItem> DisplayedItems => _filteredItems ?? VisibleItems;
    private WidgetItem[]? _filteredItems;

    internal void SelectFilter(string? key)
    {
        if (GroupBy == FileGrouping.None || key == ActiveFilter) return;
        if (key is null) _filterSelections.Remove(SectionScope);
        else if (Sections.FirstOrDefault(section => section.Key == key) is { } selected)
            _filterSelections[SectionScope] = (key, selected.Title);
        else return;
        RefreshFilterResults();
    }

    private void RefreshFilterResults()
    {
        ReconcileRenderWindow();
        RenderWindowSourceChanged?.Invoke();
        StartItemHydration();
    }

    // Only the projection changes. The file collection, stack definitions and
    // manual order stay intact. A filter can find files inside a manual stack.
    private IEnumerable<WidgetItem> ProjectSections()
    {
        var mode = GroupBy;
        bool wasEnabled = Sections.Count != 0 || _filteredItems is not null;
        _filteredItems = null;
        if (mode == FileGrouping.None)
        {
            Sections = [];
            if (wasEnabled) OnPropertyChanged(nameof(Sections));
            return VisibleItems;
        }

        if (mode == FileGrouping.Tags)
        {
            var catalog = Tags;
            EnsureTagIndex(catalog);
            Sections = catalog.Classify(Items, item => FileTagCatalog.Resolve(Config, item.TagIdentity),
                _localizationService.T("FileFilter.Untagged"));
        }
        else
        {
            Sections = ExplorerGrouping.Partition(Items, mode, GroupDescending,
                DateTime.Today, _localizationService.T);
        }

        if (ActiveFilter is { } key)
        {
            var section = Sections.FirstOrDefault(group => group.Key == key);
            if (section is not null) _filteredItems = section.Members;
            else if (mode == FileGrouping.Tags) _filterSelections.Remove(SectionScope);
            else
            {
                // Keep the empty filter visible after the last result leaves.
                // A second delete must never act on a newly exposed category.
                _filteredItems = [];
                Sections = [.. Sections, new(key, _filterSelections[SectionScope].Title, [])];
            }
        }
        return DisplayedItems;
    }

    private double _detailViewport;
    public bool ShowDetailDate => DisplayMode == ExplorerView.Details && _detailViewport >= 315;
    public bool ShowDetailSize => DisplayMode == ExplorerView.Details && _detailViewport >= 235;
    public bool ShowDetailType => DisplayMode == ExplorerView.Details && _detailViewport >= 475;
    public bool ShowContentMetadata => DisplayMode == ExplorerView.Content;
    public GridLength DateColumnWidth => new(ShowDetailDate ? 132 : 0);
    public GridLength TypeColumnWidth => new(ShowDetailType ? 82 : 0);
    public GridLength SizeColumnWidth => new(ShowDetailSize ? 76 : 0);

    internal void UpdateDetailViewport(double width)
    {
        _detailViewport = width;
        OnPropertyChanged(nameof(DateColumnWidth));
        OnPropertyChanged(nameof(TypeColumnWidth));
        OnPropertyChanged(nameof(SizeColumnWidth));
        OnPropertyChanged(nameof(ShowDetailDate));
        OnPropertyChanged(nameof(ShowDetailType));
        OnPropertyChanged(nameof(ShowDetailSize));
        OnPropertyChanged(nameof(ShowContentMetadata));
        OnPropertyChanged(nameof(ListItemDetailVisibility));
    }
}
