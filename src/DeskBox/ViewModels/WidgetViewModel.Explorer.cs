using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    private const string FileViewKey = "ExplorerView";
    private readonly Dictionary<string, HashSet<string>> _foldedSections = new(StringComparer.OrdinalIgnoreCase);
    private string GroupScope => "FileGroup:" + (GetCurrentFolderScopeKey() ?? ".");
    private string SectionScope => GroupScope + "|" + GroupBy;
    internal ExplorerView DisplayMode => ViewMode == ViewMode.Icon ? ExplorerView.Icons :
        Config.Metadata.TryGetValue(FileViewKey, out var value) && Enum.TryParse<ExplorerView>(value, out var mode)
        && mode is ExplorerView.Content or ExplorerView.Details or ExplorerView.Tiles ? mode : ExplorerView.List;

    internal FileGrouping GroupBy => Config.Metadata.TryGetValue(GroupScope, out var raw) &&
        Enum.TryParse<FileGrouping>(raw, out var mode) && Enum.IsDefined(mode) ? mode : FileGrouping.None;
    internal bool GroupDescending => Config.Metadata.GetValueOrDefault("Descending:" + GroupScope) == "1";
    internal bool AutoStacking => GroupBy == FileGrouping.None &&
        (Config.Metadata.GetValueOrDefault("ExplorerAutoStack") switch
        {
            "1" => true, "0" => false, _ => _settingsService.Settings.FileWidget.FileStackAutoStacking
        });

    internal void SetExplorerView(ExplorerView mode, double? size = null)
    {
        if (size is not null) SetIconSizeOverride(size);
        Config.Metadata[FileViewKey] = mode.ToString();
        ViewMode = mode == ExplorerView.Icons ? ViewMode.Icon : ViewMode.List;
        Config.ViewMode = ViewMode;
        ApplyLayoutSettings();
        RefreshStackLayoutMetrics();
        OnPropertyChanged(nameof(DisplayMode));
        OnPropertyChanged(nameof(ListItemDetailVisibility));
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
        _settingsService.SaveDebounced();
    }

    internal void SetAutoStacking(bool? enabled)
    {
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
        StoreGrouping(mode, descending, GetCurrentFolderScopeKey());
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
        RebuildStackDisplayItems();
        OnPropertyChanged(nameof(GroupBy));
        OnPropertyChanged(nameof(VisibleItems));
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
        _settingsService.SaveDebounced();
    }

    internal IReadOnlyList<FileSectionData> Sections { get; private set; } = [];
    internal bool SectionFolded(string key) =>
        _foldedSections.TryGetValue(SectionScope, out var rows) && rows.Contains(key);

    internal void FoldSections(string? key, bool fold)
    {
        if (!_foldedSections.TryGetValue(SectionScope, out var rows))
            _foldedSections[SectionScope] = rows = new(StringComparer.Ordinal);
        foreach (var section in Sections)
        {
            if (key is not null && section.Key != key) continue;
            if (fold) rows.Add(section.Key); else rows.Remove(section.Key);
        }
        ReconcileRenderWindow();
        RenderWindowSourceChanged?.Invoke();
        StartItemHydration();
    }

    private int? _groupedVisibleCount;
    private IEnumerable<WidgetItem> ProjectSections()
    {
        var grouping = GroupBy;
        if (grouping == FileGrouping.None)
        {
            Sections = [];
            _groupedVisibleCount = null;
            return VisibleItems;
        }
        Sections = ExplorerGrouping.Partition(VisibleItems, grouping, GroupDescending,
            DateTime.Today, key => _localizationService.T(key));
        var visible = Sections.Where(group => !SectionFolded(group.Key)).ToArray();
        _groupedVisibleCount = visible.Sum(group => group.Members.Length);
        return visible.SelectMany(group => group.Members);
    }

    private double _detailViewport;
    public bool ShowDetailDate => DisplayMode == ExplorerView.Details && _detailViewport >= 315;
    public bool ShowDetailSize => DisplayMode == ExplorerView.Details && _detailViewport >= 235;
    public bool ShowDetailType => DisplayMode == ExplorerView.Details && _detailViewport >= 475;
    public Visibility DateColumnVisibility => ShowDetailDate ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeColumnVisibility => ShowDetailSize ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TypeColumnVisibility => ShowDetailType ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ContentMetadataVisibility => DisplayMode == ExplorerView.Content ? Visibility.Visible : Visibility.Collapsed;
    public GridLength DateColumnWidth => new(ShowDetailDate ? 132 : 0);
    public GridLength TypeColumnWidth => new(ShowDetailType ? 82 : 0);
    public GridLength SizeColumnWidth => new(ShowDetailSize ? 76 : 0);

    internal void UpdateDetailViewport(double width)
    {
        _detailViewport = width;
        OnPropertyChanged(nameof(DateColumnWidth));
        OnPropertyChanged(nameof(TypeColumnWidth));
        OnPropertyChanged(nameof(SizeColumnWidth));
        OnPropertyChanged(nameof(DateColumnVisibility));
        OnPropertyChanged(nameof(TypeColumnVisibility));
        OnPropertyChanged(nameof(SizeColumnVisibility));
        OnPropertyChanged(nameof(ContentMetadataVisibility));
        OnPropertyChanged(nameof(ListItemDetailVisibility));
    }
}
