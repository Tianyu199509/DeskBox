using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class WidgetViewModel
{
    private double _systemTextScaleFactor =
        WindowsCompatibilityService.MinSystemTextScaleFactor;
    private double _iconCellWidth;
    private double _iconCellHeight;
    private bool _folderUnavailable;

    internal bool OpensFilesWithSingleClick => !_settingsService.Settings.FileWidget.DoubleClickToOpen;

    /// <summary>
    /// Uniform slot dimensions consumed by the main ItemsWrapGrid. They
    /// include the item's outer margin so the panel never derives its global
    /// cell size from whichever file happens to be realized first.
    /// </summary>
    public double IconCellWidth
    {
        get => _iconCellWidth;
        private set => SetProperty(ref _iconCellWidth, value);
    }

    public double IconCellHeight
    {
        get => _iconCellHeight;
        private set => SetProperty(ref _iconCellHeight, value);
    }

    internal void UpdateSystemTextScaleFactor(double textScaleFactor)
    {
        double normalized =
            WindowsCompatibilityService.NormalizeSystemTextScaleFactor(
                textScaleFactor);
        if (Math.Abs(normalized - _systemTextScaleFactor) < 0.001)
        {
            return;
        }

        _systemTextScaleFactor = normalized;
        ApplyLayoutSettings();
    }

    private void UpdateDependentProperties()
    {
        bool isManagedStorage = FollowsDefaultStoragePath;

        IconGlyph = isManagedStorage ? "\uE8B7" : "\uE71B";
        TitleIconKind = WidgetTitleIconKindNames.FromFileWidget(isManagedStorage);
        TopAddButtonVisibility = Visibility.Visible;
        IconViewVisibility = ViewMode == ViewMode.Icon ? Visibility.Visible : Visibility.Collapsed;
        ListViewVisibility = ViewMode == ViewMode.List ? Visibility.Visible : Visibility.Collapsed;
        IsIconMode = ViewMode == ViewMode.Icon;
        IsListMode = ViewMode == ViewMode.List;
        LoadingVisibility = IsLoading ? Visibility.Visible : Visibility.Collapsed;
        ModeLabel = isManagedStorage
            ? _localizationService.T("Widget.Mode.Managed")
            : _localizationService.T("Widget.Mode.Mapped");
        ModeDescription = isManagedStorage
            ? _localizationService.T("Widget.Mode.ManagedDescription")
            : _localizationService.T("Widget.Mode.MappedDescription");
        UpdateFolderEmptyTitle();
        OnPropertyChanged(nameof(SortModeLabel));
        UpdateFolderNavigationPresentation();
    }

    private void UpdateFolderEmptyTitle() =>
        EmptyStateTitle = ResolveEmptyStateTitle(
            _localizationService,
            DragDropPermissionService.IsCurrentProcessElevatedAboveShellCached(),
            _folderUnavailable);

    private void SetFolderUnavailable(string path, bool unavailable)
    {
        // A failed navigation leaves the previous directory on screen.
        if (_folderUnavailable == unavailable || !PathsEqual(path, CurrentFolderPath))
        {
            return;
        }

        _folderUnavailable = unavailable;
        UpdateFolderEmptyTitle();
    }

    internal static string ResolveEmptyStateTitle(
        LocalizationService localizationService,
        bool isElevatedAboveShell,
        bool folderUnavailable = false)
    {
        if (folderUnavailable)
        {
            return localizationService.T("Widget.Empty.FolderUnavailable");
        }

        return isElevatedAboveShell
            ? localizationService.T("Widget.Empty.ElevatedWarning")
            : localizationService.T("Widget.Empty.FolderEmpty");
    }

    private void ApplyLayoutSettings()
    {
        var settings = _settingsService.Settings;
        double textSize = Math.Clamp(settings.TextSize, SettingsService.MinTextSize, SettingsService.MaxTextSize);
        double densityScale = Math.Clamp(
            settings.LayoutDensityScale,
            SettingsService.MinLayoutDensityScale,
            SettingsService.MaxLayoutDensityScale);
        double horizontalScale = Math.Clamp(
            settings.HorizontalSpacingScale,
            SettingsService.MinSpacingScale,
            SettingsService.MaxSpacingScale);
        double verticalScale = Math.Clamp(
            settings.VerticalSpacingScale,
            SettingsService.MinSpacingScale,
            SettingsService.MaxSpacingScale);
        double horizontalT = NormalizeScale(horizontalScale, SettingsService.MinSpacingScale, SettingsService.MaxSpacingScale);
        double verticalT = NormalizeScale(verticalScale, SettingsService.MinSpacingScale, SettingsService.MaxSpacingScale);
        double densityT = NormalizeScale(
            densityScale,
            SettingsService.MinLayoutDensityScale,
            SettingsService.MaxLayoutDensityScale);

        FileWidgetIconLayout iconLayout = FileWidgetIconLayout.Calculate(
            settings, Config.IconSizeOverride, _systemTextScaleFactor, _iconRasterizationScale);
        IconLabelMaxWidth = iconLayout.LabelMaxWidth;
        IconTileWidth = iconLayout.TileWidth;
        IconTileMargin = iconLayout.TileMargin;
        IconTilePadding = iconLayout.TilePadding;
        IconContentSpacing = iconLayout.ContentSpacing;
        IconImageSize = iconLayout.ImageSize;
        IconLabelFontSize = iconLayout.LabelFontSize;
        IconLabelMaxLines = iconLayout.LabelMaxLines;
        IconLabelVisibility = iconLayout.ShowLabel ? Visibility.Visible : Visibility.Collapsed;
        IconTileHeight = iconLayout.TileHeight;
        IconCellWidth = iconLayout.CellWidth;
        IconCellHeight = iconLayout.CellHeight;

        double listScale = Lerp(0.68, 0.90, densityT);
        double listItemMarginY = Lerp(0, 2, verticalT);
        ListItemMargin = new Thickness(0, listItemMarginY * listScale, 0, listItemMarginY * listScale);
        ListItemPadding = new Thickness(
            Lerp(4, 12, horizontalT) * listScale,
            Lerp(2, 9, verticalT) * listScale,
            Lerp(4, 12, horizontalT) * listScale,
            Lerp(2, 9, verticalT) * listScale);
        ListIconSize = DisplayMode switch
        {
            ExplorerView.Tiles => Math.Max(36, IconImageSize),
            ExplorerView.Content => Math.Max(48, IconImageSize),
            ExplorerView.Details => Math.Clamp(Math.Round(18 * listScale), 16, 26),
            _ => Math.Clamp(Math.Round(IconImageSize * 0.72 * listScale), 16, 32)
        };
        _iconDecodePixelWidth = ResolveItemDecodeWidth();
        ListLabelFontSize = textSize;
    }

    private static double Lerp(double min, double max, double t)
    {
        return min + ((max - min) * t);
    }

    private static double NormalizeScale(double value, double min, double max)
    {
        return Math.Abs(max - min) < 0.0001
            ? 0
            : (value - min) / (max - min);
    }

    internal static double ResolveIconTileHeight(
        double iconSize,
        double textSize,
        int fileNameLineCount,
        double verticalScale,
        double systemTextScaleFactor) => FileWidgetIconLayout.ResolveTileHeight(
            iconSize, textSize, fileNameLineCount, verticalScale, systemTextScaleFactor);

    private double _iconRasterizationScale = 1;

    // The same bitmap is also used by stack previews. Keep the preset as a
    // floor, but cover the larger image host in Tiles and Content at this DPI.
    private int ResolveItemDecodeWidth() =>
        FileWidgetIconLayout.ResolveDecodePixelWidth(Math.Max(IconImageSize, ListIconSize), _iconRasterizationScale);

    internal void SetIconRasterizationScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0 || scale == _iconRasterizationScale) return;
        _iconRasterizationScale = scale;
        int width = ResolveItemDecodeWidth();
        if (width == _iconDecodePixelWidth) return;
        _iconDecodePixelWidth = width;
        if (!_isIconHydrationDormant) StartItemHydration();
    }

    public double EffectiveIconSize => SettingsService.NormalizeIconSize(
        Config.IconSizeOverride ?? _settingsService.Settings.FileWidget.FileIconProfile?.IconSize ?? _settingsService.Settings.IconSize);

    public bool SetIconSizeOverride(double? value)
    {
        double? normalized = value is null
            ? null
            : SettingsService.NormalizeIconSize(value.Value);
        if (Nullable.Equals(Config.IconSizeOverride, normalized))
        {
            return false;
        }

        int previousIconDecodePixelWidth = _iconDecodePixelWidth;
        Config.IconSizeOverride = normalized;
        ApplyLayoutSettings();
        RefreshStackLayoutMetrics();
        OnPropertyChanged(nameof(EffectiveIconSize));
        if (previousIconDecodePixelWidth != _iconDecodePixelWidth)
        {
            RefreshAllIcons();
        }

        _settingsService.SaveDebounced();
        return true;
    }

    private void OnSettingsChanged()
    {
        bool appearanceOnly =
            _settingsService.LastNotifiedChangeKind == SettingsChangeKind.Appearance;
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            ApplySettingsChanges(appearanceOnly);
            return;
        }

        _dispatcherQueue.TryEnqueue(() => ApplySettingsChanges(appearanceOnly));
    }

    private void ApplySettingsChanges(bool appearanceOnly)
    {
        if (appearanceOnly)
        {
            // Window visuals are handled by the appearance preview channel;
            // keep only the VM-level opacity mirror in sync.
            WidgetOpacity = Math.Clamp(
                _settingsService.Settings.WidgetOpacity,
                SettingsService.MinWidgetOpacity,
                SettingsService.MaxWidgetOpacity);
            return;
        }

        _ = ApplySettingsChangesAsync();
    }

    private void OnLanguageChanged()
    {
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            UpdateDependentProperties();
            RebuildStackDisplayItems();
            return;
        }

        _dispatcherQueue.TryEnqueue(() =>
        {
            UpdateDependentProperties();
            RebuildStackDisplayItems();
        });
    }

    private async Task ApplySettingsChangesAsync()
    {
        await RefreshFolderOpenBehaviorAsync();
        int previousIconDecodePixelWidth = _iconDecodePixelWidth;
        WidgetOpacity = Math.Clamp(
            _settingsService.Settings.WidgetOpacity,
            SettingsService.MinWidgetOpacity,
            SettingsService.MaxWidgetOpacity);
        ShowListItemDetails = _settingsService.Settings.ShowListItemDetails;
        ShowFileItemPathTooltips = _settingsService.Settings.ShowFileItemPathTooltips;
        ApplyLayoutSettings();
        UpdateDependentProperties();
        ApplyStackSettings();

        bool showFileExtensions = _settingsService.Settings.ShowFileExtensions;
        bool hideShortcutExtensionWhenShowingFileExtensions =
            _settingsService.Settings.HideShortcutExtensionWhenShowingFileExtensions;
        if (_showFileExtensions != showFileExtensions ||
            _hideShortcutExtensionWhenShowingFileExtensions != hideShortcutExtensionWhenShowingFileExtensions)
        {
            _showFileExtensions = showFileExtensions;
            _hideShortcutExtensionWhenShowingFileExtensions = hideShortcutExtensionWhenShowingFileExtensions;
            RefreshItemDisplayNames();
        }

        bool hideShortcutArrowOverlay = _settingsService.Settings.HideShortcutArrowOverlay;
        bool showImageFilesAsIcons = _settingsService.Settings.ShowImageFilesAsIcons;
        bool hideExistingPreviews = !_showImageFilesAsIcons && showImageFilesAsIcons;
        bool shouldRefreshAllIcons =
            _showImageFilesAsIcons != showImageFilesAsIcons ||
            previousIconDecodePixelWidth != _iconDecodePixelWidth;
        bool shouldRefreshShortcutIcons = _hideShortcutArrowOverlay != hideShortcutArrowOverlay;

        if (!shouldRefreshAllIcons && !shouldRefreshShortcutIcons)
        {
            return;
        }

        _hideShortcutArrowOverlay = hideShortcutArrowOverlay;
        _showImageFilesAsIcons = showImageFilesAsIcons;

        if (shouldRefreshAllIcons)
        {
            RefreshAllIcons(hideExistingPreviews);
            return;
        }

        RefreshShortcutIcons();
    }

    public void ApplyAppearancePreview()
    {
        int previousIconDecodePixelWidth = _iconDecodePixelWidth;
        WidgetOpacity = Math.Clamp(
            _settingsService.Settings.WidgetOpacity,
            SettingsService.MinWidgetOpacity,
            SettingsService.MaxWidgetOpacity);
        ApplyLayoutSettings();
        RefreshStackLayoutMetrics();
        if (previousIconDecodePixelWidth != _iconDecodePixelWidth)
        {
            RefreshAllIcons();
        }
    }

    /// <summary>
    /// Initialize the widget by loading its current content.
    /// </summary>
}
