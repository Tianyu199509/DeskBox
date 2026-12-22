using CommunityToolkit.WinUI.Controls;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Color = Windows.UI.Color;
using Microsoft.UI.Xaml.Media;
using WidgetSurfaceRow = DeskBox.Services.WidgetSurfacePreviewItem;

namespace DeskBox.Views.SettingsSections;

/// <summary>
/// Displays Windows' monitor arrangement and edits DeskBox placement only.
/// Selection is local to this view and never changes display bindings.
/// </summary>
public sealed partial class DisplaySettingsSection : UserControl
{
    private const string FilterTagAll = "all";
    private const string FilterTagSelected = "selected";
    private const string FilterTagBorrowed = "borrowed";

    private IReadOnlyList<WidgetScreenInfo> _screens = [];
    private WidgetScreenInfo? _selectedScreen;
    private string _widgetFilterTag = FilterTagAll;
    private bool _isRefreshing;
    private ISettingsWidgetActions _widgetActions = null!;
    private ISettingsAppActions _appActions = null!;

    public DisplaySettingsSection()
    {
        InitializeComponent();
        Loaded += OnSectionLoaded;
        Unloaded += OnSectionUnloaded;
        ActualThemeChanged += (_, _) => RenderDisplays();
    }

    public static string BuildEntrySummary(
        LocalizationService localization,
        int connectedCount,
        string? primaryDisplayName)
    {
        ArgumentNullException.ThrowIfNull(localization);
        string? trimmedPrimary = string.IsNullOrWhiteSpace(primaryDisplayName)
            ? null
            : primaryDisplayName.Trim();
        if (connectedCount >= 2)
        {
            return trimmedPrimary is not null
                ? localization.Format(
                    "Settings.Displays.EntrySummary.MultipleWithPrimary",
                    connectedCount,
                    trimmedPrimary)
                : localization.Format(
                    "Settings.Displays.EntrySummary.Multiple",
                    connectedCount);
        }

        if (connectedCount == 1)
        {
            return localization.T("Settings.Displays.EntrySummary.Single");
        }

        return localization.T("Settings.Displays.EntrySummary.None");
    }

    /// <summary>
    /// Injected by the settings window when the deferred section is created,
    /// before the first Loaded (host commands and the host-raised events).
    /// </summary>
    public void Configure(ISettingsWidgetActions widgetActions, ISettingsAppActions appActions)
    {
        _widgetActions = widgetActions;
        _appActions = appActions;
    }

    // H5: the app raises this when the display topology changes outside the
    // settings page (hot-plug, resolution change), so the preview and combos
    // do not keep showing a stale arrangement.
    private void OnSectionLoaded(object sender, RoutedEventArgs e)
    {
        SettingsWindow.EnsureInformationalSeverityPinned(DisplaysStatusInfo);
        SettingsWindow.ApplyNoticeMessageTypography(DisplaysStatusInfo);
        _appActions.DisplayTopologyChanged += OnExternalDisplayTopologyChanged;
        _appActions.ScreenHomeChanged += OnExternalScreenHomeChanged;
        Refresh();
    }

    private void OnSectionUnloaded(object sender, RoutedEventArgs e)
    {
        _appActions.DisplayTopologyChanged -= OnExternalDisplayTopologyChanged;
        _appActions.ScreenHomeChanged -= OnExternalScreenHomeChanged;
        _refreshDebounce?.Stop();
    }

    private void OnExternalDisplayTopologyChanged()
    {
        // Topology changes arrive in bursts while Windows re-enumerates
        // monitors (a primary switch fires several signature flips); the
        // debounce also skips the transient mid-states whose rasterization
        // scale mismatch crashed the XAML layout pass.
        ScheduleRefresh();
    }

    private void OnExternalScreenHomeChanged() => ScheduleRefresh();

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _refreshDebounce;

    /// <summary>
    /// Coalesced UI refresh: screen-home changes arrive in bursts (move-all
    /// fires one per surface) and topology changes flip through transient
    /// states, so every external trigger funnels into one short debounce
    /// instead of rebuilding the page back-to-back mid-layout.
    /// </summary>
    private void ScheduleRefresh()
    {
        _refreshDebounce ??= DispatcherQueue.CreateTimer();
        _refreshDebounce.Interval = TimeSpan.FromMilliseconds(300);
        _refreshDebounce.IsRepeating = false;
        _refreshDebounce.Tick -= DebouncedRefresh;
        _refreshDebounce.Tick += DebouncedRefresh;
        _refreshDebounce.Stop();
        _refreshDebounce.Start();
    }

    private void DebouncedRefresh(
        Microsoft.UI.Dispatching.DispatcherQueueTimer sender,
        object args)
    {
        if (!_isRefreshing)
        {
            Refresh();
        }
    }

    public void Refresh()
    {
        if (global::DeskBox.App.Current?.SettingsService is null)
        {
            return;
        }

        // try/finally + single reset point: the flag guards the combo
        // SelectionChanged handlers, and a rebuild can raise those events
        // after the sub-builders finish — resetting inside them re-armed the
        // page for re-entrant rebuilds during layout (the primary-switch
        // crash family).
        _isRefreshing = true;
        try
        {
            _screens = WidgetScreenCatalog.Capture();
            _selectedScreen = DisplayPreviewLayout.Select(_screens, _chosenDisplayId);
            PreviewHint.Visibility = _screens.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            PreviewArea.Visibility = _screens.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DisplayPreviewCanvas.Height = _screens.Count == 1 ? 180 : 222;
            RecalibrateLayoutButton.IsEnabled = _widgetActions is not null && _widgetActions.IsHostAvailable;

            List<WidgetSurfaceRow> surfaces = EnumerateSurfaces();
            bool showMultiDisplayControls = _screens.Count >= 2 || HasOfflineDisplayBindings(surfaces);
            NewWidgetsCard.Visibility = showMultiDisplayControls ? Visibility.Visible : Visibility.Collapsed;
            WidgetListPanel.Visibility = showMultiDisplayControls ? Visibility.Visible : Visibility.Collapsed;

            _previewSurfaces = surfaces;
            ShowPositions.Visibility = surfaces.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderDisplays();
            UpdateScreenDetailCard(surfaces);
            RefreshPlacementCombos();
            RefreshWidgetFilterCombo(surfaces);
            RefreshWidgetCards(surfaces);
        }
        catch (Exception ex)
        {
            // A topology change can land mid-rebuild (rasterization scale
            // moving, monitors re-enumerating); losing one refresh beats a
            // stowed-exception crash. The next event re-runs a full refresh.
            global::DeskBox.App.Log($"[Displays] Refresh failed: {ex.Message}");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private bool HasOfflineDisplayBindings(IReadOnlyList<WidgetSurfaceRow> surfaces)
    {
        WidgetLayoutSettingsSlice layoutSlice = global::DeskBox.App.Current.SettingsService.Settings.WidgetLayout;
        bool hasOfflineDefaultPlacement =
            SettingsService.NormalizeWidgetNewPlacementTarget(layoutSlice.WidgetNewPlacementTarget) ==
                SettingsService.WidgetNewPlacementSpecificDisplay &&
            WidgetScreenCatalog.TryFindScreen(_screens, layoutSlice.WidgetDefaultBoundScreenId) is null;
        if (hasOfflineDefaultPlacement)
        {
            return true;
        }

        return surfaces.Any(surface =>
            surface.IsBorrowedFallback ||
            (surface.Mode == WidgetScreenBindingMode.Pinned &&
             WidgetScreenCatalog.TryFindScreen(_screens, surface.BoundScreenId) is null));
    }

    // The arrangement uses Windows desktop bounds. Only the explicit
    // binding actions below may move widgets or change stored preferences.
    private IReadOnlyList<WidgetSurfaceRow> _previewSurfaces = [];
    private string? _chosenDisplayId;

    private static SolidColorBrush Paint(Color color) => new(color);

    private void DisplayPreviewCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 565;
        Grid.SetColumn(MonitorButtons, narrow ? 0 : 1);
        Grid.SetColumnSpan(MonitorButtons, narrow ? 2 : 1);
        Grid.SetRow(MonitorButtons, narrow ? 1 : 0);
        Grid.SetColumnSpan(ShowPositions, narrow ? 2 : 1);
        DisplayActions.RowSpacing = narrow && ShowPositions.Visibility == Visibility.Visible ? 6 : 0;
        RenderDisplays();
    }

    private void ShowPositions_Click(object sender, RoutedEventArgs e) => RenderDisplays();

    private async void OpenDisplaySettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:display"))) return;
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Cannot launch Windows display settings: {ex.Message}");
        }
        ShowStatus(InfoBarSeverity.Warning, T("Settings.Displays.OpenSystem"), T("Common.Failed"));
    }

    private void RenderDisplays()
    {
        var canvas = DisplayPreviewCanvas;
        if (canvas is null) return;
        var tiles = DisplayPreviewLayout.Fit(_screens, canvas.ActualWidth, canvas.ActualHeight);
        bool dark = NeutralInteractionBrush.IsDarkTheme(this);
        bool highContrast = WindowsCompatibilityService.IsHighContrast;
        var colors = new Windows.UI.ViewManagement.UISettings();
        Color accent = highContrast
            ? colors.UIElementColor(Windows.UI.ViewManagement.UIElementType.Highlight)
            : colors.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
        Color card = highContrast
            ? colors.UIElementColor(Windows.UI.ViewManagement.UIElementType.Window)
            : dark ? Color.FromArgb(255, 45, 45, 45) : Colors.White;
        Color text = highContrast
            ? colors.UIElementColor(Windows.UI.ViewManagement.UIElementType.WindowText)
            : dark ? Colors.White : Colors.Black;
        Color onAccent = highContrast
            ? colors.UIElementColor(Windows.UI.ViewManagement.UIElementType.HighlightText)
            : AccentColorHelper.GetRelativeLuminance(accent) > .24 ? Colors.Black : Colors.White;
        PreviewArea.Background = Paint(highContrast ? card :
            dark ? Color.FromArgb(255, 25, 25, 25) : Color.FromArgb(255, 243, 243, 243));
        PreviewArea.BorderBrush = Paint(highContrast ? text :
            dark ? Color.FromArgb(255, 74, 74, 74) : Color.FromArgb(255, 207, 207, 207));

        bool allHidden = _previewSurfaces.All(item => !item.IsVisible);
        while (canvas.Children.Count > tiles.Length) canvas.Children.RemoveAt(canvas.Children.Count - 1);
        for (int i = 0; i < tiles.Length; i++)
        {
            var tile = tiles[i];
            var screen = tile.Screen;
            bool selected = ReferenceEquals(_selectedScreen, screen);
            if (canvas.Children.Count == i)
            {
                var button = new Button
                {
                    Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    CornerRadius = new CornerRadius(5)
                };
                button.Click += ScreenCard_Click;
                canvas.Children.Add(button);
            }

            // Reuse the button so a selection does not discard keyboard focus.
            var item = (Button)canvas.Children[i];
            item.Tag = screen;
            item.Width = tile.Width;
            item.Height = tile.Height;
            Canvas.SetLeft(item, tile.X);
            Canvas.SetTop(item, tile.Y);
            var bg = Paint(selected ? accent : card);
            var fg = Paint(selected ? onAccent : text);
            item.Background = bg;
            item.Foreground = fg;
            item.BorderThickness = new Thickness(highContrast || (!dark && !selected) ? 1 : 0);
            item.BorderBrush = highContrast ? fg : Paint(Color.FromArgb(30, 0, 0, 0));
            item.Resources["ButtonBackground"] = bg;
            item.Resources["ButtonBackgroundPointerOver"] = Paint(Blend(bg.Color, fg.Color, .08));
            item.Resources["ButtonBackgroundPressed"] = Paint(Blend(bg.Color, fg.Color, .14));
            item.Resources["ButtonBorderBrushPointerOver"] = fg;
            item.Resources["ButtonBorderBrushPressed"] = fg;
            var face = new Grid { IsHitTestVisible = false };
            if (ShowPositions.IsChecked == true)
                DrawWidgetPositions(face, tile, fg.Color, allHidden);
            face.Children.Add(new TextBlock
            {
                Text = screen.Number.ToString(), Foreground = fg,
                FontSize = Math.Max(1, Math.Min(27, Math.Min(tile.Height, tile.Width) * .36)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            });
            item.Content = face;
            string name = ScreenTitle(screen);
            ToolTipService.SetToolTip(item, name);
            AutomationProperties.SetName(item, name);
            AutomationProperties.SetItemStatus(item, selected ? T("Settings.Displays.Selected") : "");
        }
    }

    private void DrawWidgetPositions(Grid face, DisplayPreviewLayout.Tile tile, Color color, bool allHidden)
    {
        var layer = new Canvas { IsHitTestVisible = false };
        face.Children.Add(layer);
        var monitor = tile.Screen.Monitor;
        double scaleX = tile.Width / monitor.Width;
        double scaleY = tile.Height / monitor.Height;
        const double pad = 3;
        if (tile.Width <= pad * 2 || tile.Height <= pad * 2) return;
        foreach (var surface in _previewSurfaces)
        {
            if (!OnScreen(surface, tile.Screen) || surface.PreviewBounds is not { Width: > 0, Height: > 0 } bounds) continue;
            double w = Math.Min(bounds.Width * scaleX, tile.Width - 2 * pad);
            double h = Math.Min(bounds.Height * scaleY, tile.Height - 2 * pad);
            var fill = surface.IsBorrowedFallback ? Colors.Orange : color;
            var block = new Border
            {
                Width = w, Height = h,
                CornerRadius = new CornerRadius(surface.IsCompact ? h / 2 : 2),
                Background = Paint(fill),
                Opacity = !surface.IsVisible && !allHidden ? .10 : surface.IsBorrowedFallback ? .56 : .23
            };
            Canvas.SetLeft(block, Math.Clamp((bounds.X - monitor.X) * scaleX, pad, Math.Max(pad, tile.Width - w - pad)));
            Canvas.SetTop(block, Math.Clamp((bounds.Y - monitor.Y) * scaleY, pad, Math.Max(pad, tile.Height - h - pad)));
            layer.Children.Add(block);
        }
    }

    private static bool OnScreen(WidgetSurfaceRow row, WidgetScreenInfo screen) =>
        row.ActualScreen is { } current && string.Equals(current.StableId.Trim(),
            screen.StableId.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string ScreenTitle(WidgetScreenInfo screen)
    {
        string title = string.IsNullOrWhiteSpace(screen.FriendlyName)
            ? Format("Settings.Displays.Number", screen.Number)
            : Format("Widget.ScreenBinding.MonitorFormat", screen.Number, screen.DisplayName);
        return screen.IsPrimary ? title + T("Widget.ScreenBinding.PrimarySuffix") : title;
    }

    private static Color Blend(Color source, Color overlay, double amount) => Color.FromArgb(
        255, (byte)Math.Round(source.R + (overlay.R - source.R) * amount),
        (byte)Math.Round(source.G + (overlay.G - source.G) * amount),
        (byte)Math.Round(source.B + (overlay.B - source.B) * amount));

    private void ScreenCard_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || sender is not Button { Tag: WidgetScreenInfo screen }) return;
        _chosenDisplayId = screen.StableId;
        _selectedScreen = screen;
        _isRefreshing = true;
        try
        {
            RenderDisplays();
            UpdateScreenDetailCard(_previewSurfaces);
            RefreshWidgetFilterCombo(_previewSurfaces);
            if (_widgetFilterTag == FilterTagSelected) RefreshWidgetCards(_previewSurfaces);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void UpdateScreenDetailCard(IReadOnlyList<WidgetSurfaceRow> surfaces)
    {
        if (_selectedScreen is not { } screen)
        {
            SelectedScreenCard.Visibility = Visibility.Collapsed;
            return;
        }

        SelectedScreenCard.Visibility = Visibility.Visible;
        MoveAllWidgetsButton.Visibility = _screens.Count > 1 && surfaces.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        int here = surfaces.Count(row => OnScreen(row, screen));
        int borrowed = surfaces.Count(row => row.IsBorrowedFallback && OnScreen(row, screen));
        string title = ScreenTitle(screen);
        string summary = FormatWithMiddleDots(borrowed > 0
                ? "Settings.Displays.ScreenSummaryWithBorrowed" : "Settings.Displays.ScreenSummary",
            screen.PhysicalSizeText, Math.Round(screen.EffectiveDpiScale * 100), here, borrowed);
        UpdateAdaptiveTools();
        SelectedScreenCard.Header = title;
        SelectedScreenCard.Description = summary;
        AutomationProperties.SetName(SelectedScreenCard, title);
        AutomationProperties.SetHelpText(SelectedScreenCard, summary);
    }

    private async void RecalibrateLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_widgetActions.IsHostAvailable)
        {
            return;
        }

        RecalibrateLayoutButton.IsEnabled = false;
        try
        {
            int recalibrated = await _widgetActions.RecalibrateDisplayLayoutAsync();
            ShowStatus(
                InfoBarSeverity.Success,
                Format("Settings.Displays.Recalibrate.Done", recalibrated),
                string.Empty);
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Recalibrate layout failed: {ex}");
            ShowStatus(
                InfoBarSeverity.Error,
                T("Settings.Displays.Recalibrate.Failed"),
                string.Empty);
        }
        finally
        {
            RecalibrateLayoutButton.IsEnabled = _widgetActions.IsHostAvailable;
            Refresh();
        }
    }

    private WidgetMoveAllUndoToken? _lastMoveAllToken;

    private async void MoveAllWidgetsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedScreen is not { } screen ||
            !_widgetActions.IsHostAvailable)
        {
            return;
        }

        // Confirm dialog (spec 6.3/6.4): counts how many widgets sit on other
        // displays right now.
        List<WidgetSurfaceRow> surfaces = EnumerateSurfaces();
        int elsewhere = surfaces.Count(surface =>
            surface.ActualScreen is { } actual
                ? !string.Equals(
                    actual.StableId.Trim(),
                    screen.StableId.Trim(),
                    StringComparison.OrdinalIgnoreCase)
                : surface.Mode == WidgetScreenBindingMode.Pinned &&
                  !string.Equals(
                      surface.BoundScreenId?.Trim(),
                      screen.StableId.Trim(),
                      StringComparison.OrdinalIgnoreCase));
        var dialog = new ContentDialog
        {
            Title = Format("Settings.Displays.MoveAll.ConfirmTitle", screen.Number),
            Content = elsewhere == 0
                ? Format("Settings.Displays.MoveAll.ConfirmBodyAllHere", surfaces.Count)
                : Format("Settings.Displays.MoveAll.ConfirmBody", surfaces.Count, elsewhere),
            PrimaryButtonText = T("Settings.Displays.MoveAll.ConfirmButton"),
            CloseButtonText = T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(this)
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        MoveAllWidgetsButton.IsEnabled = false;
        try
        {
            (int moved, WidgetMoveAllUndoToken token) =
                await _widgetActions.MoveAllWidgetSurfacesToDisplayAsync(screen.StableId);
            _lastMoveAllToken = token;
            ShowMoveAllDone(moved, screen.Number, token);
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Move-all failed: {ex}");
            ShowStatus(
                InfoBarSeverity.Error,
                T("Settings.Displays.MoveAll.Failed"),
                string.Empty);
        }
        finally
        {
            MoveAllWidgetsButton.IsEnabled = true;
            Refresh();
        }
    }

    private void ShowMoveAllDone(int moved, int displayNumber, WidgetMoveAllUndoToken token)
    {
        var undoButton = new Button { Content = T("Settings.Displays.MoveAll.Undo") };
        undoButton.Click += async (_, _) =>
        {
            undoButton.IsEnabled = false;
            try
            {
                if (_widgetActions.IsHostAvailable)
                {
                    // New signature: false means the snapshot went stale
                    // (widgets moved again after the move-all) and nothing
                    // was restored.
                    bool undone = await _widgetActions.UndoMoveAllWidgetSurfacesAsync(token);
                    _lastMoveAllToken = null;
                    ShowStatus(
                        undone ? InfoBarSeverity.Informational : InfoBarSeverity.Warning,
                        undone
                            ? T("Settings.Displays.MoveAll.Undone")
                            : T("Settings.Displays.MoveAll.Stale"),
                        string.Empty);
                }
            }
            catch (Exception ex)
            {
                global::DeskBox.App.Log($"[Displays] Move-all undo failed: {ex}");
            }
            finally
            {
                Refresh();
            }
        };
        DisplaysStatusInfo.ActionButton = undoButton;
        // token.Persisted=false: the batch's single physical save failed.
        // Every binding already applied in memory and the undo token is
        // valid, so the undo button stays, but the InfoBar downgrades to an
        // error with the dedicated failure wording instead of claiming done.
        ShowStatus(
            token.Persisted ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            token.Persisted
                ? Format("Settings.Displays.MoveAll.Done", moved, displayNumber)
                : T("Settings.Displays.MoveAll.Failed"),
            string.Empty);
    }

    private void IdentifyButton_Click(object sender, RoutedEventArgs e)
    {
        DisplayIdentifyOverlayWindow.IdentifyAll(_screens);
    }

    // ── 新格子出现在 / 屏幕缩放 / 显示器断开时 (spec 6.3) ────────

    private AppSettings DisplaySettings => global::DeskBox.App.Current.SettingsService.Settings;

    private void RefreshPlacementCombos()
    {
        var settings = DisplaySettings;
        _isRefreshing = true;

        // 新格子出现在: cursor / main / per-display (+ offline "specific"
        // display keeps selection with a disabled marker row).
        NewPlacementCombo.Items.Clear();
        NewPlacementCombo.Items.Add(new ComboBoxItem
        {
            Content = T("Settings.Displays.NewWidgets.Cursor"),
            Tag = SettingsService.WidgetNewPlacementCursorDisplay
        });
        NewPlacementCombo.Items.Add(new ComboBoxItem
        {
            Content = T("Settings.Displays.NewWidgets.Main"),
            Tag = SettingsService.WidgetNewPlacementMainDisplay
        });
        string currentTarget = SettingsService.NormalizeWidgetNewPlacementTarget(
            settings.WidgetLayout.WidgetNewPlacementTarget);
        int selectedIndex = currentTarget switch
        {
            SettingsService.WidgetNewPlacementMainDisplay => 1,
            SettingsService.WidgetNewPlacementSpecificDisplay => -1,
            _ => 0
        };
        foreach (WidgetScreenInfo screen in _screens)
        {
            bool isSpecific = currentTarget == SettingsService.WidgetNewPlacementSpecificDisplay &&
                string.Equals(
                    settings.WidgetLayout.WidgetDefaultBoundScreenId?.Trim(),
                    screen.StableId.Trim(),
                    StringComparison.OrdinalIgnoreCase);
            var item = new ComboBoxItem
            {
                Content = Format(
                    "Widget.ScreenBinding.MonitorFormat",
                    screen.Number,
                    screen.DisplayName),
                Tag = screen.StableId
            };
            NewPlacementCombo.Items.Add(item);
            if (isSpecific)
            {
                selectedIndex = NewPlacementCombo.Items.Count - 1;
            }
        }

        if (selectedIndex < 0)
        {
            // Specific display offline: keep a disabled marker selected. The
            // default-screen id has no stored label, so the compact generic
            // name fills {0} in the NewWidgets.Offline wording.
            var offline = new ComboBoxItem
            {
                Content = FormatWithMiddleDots(
                    "Settings.Displays.NewWidgets.Offline",
                    T("Widget.ScreenBinding.HomeOfflineFallbackName")),
                IsEnabled = false,
                Tag = "offline-specific"
            };
            NewPlacementCombo.Items.Add(offline);
            selectedIndex = NewPlacementCombo.Items.Count - 1;
        }

        NewPlacementCombo.SelectedIndex = selectedIndex;

        // 屏幕尺寸或缩放变化时: fixed size / proportional elastic scale.
        LearnToggle.IsOn = settings.WidgetLayout.LayoutLearningEnabled;
        SuggestToggle.IsOn = settings.WidgetLayout.LayoutReferenceSuggestions;
        AdaptiveToggle.IsOn = settings.WidgetLayout.AdaptiveDisplayLayout;
        if (AdaptiveToggle.IsOn && SuggestToggle.IsOn && !_initialPolicyShown)
        {
            PolicyExpander.IsExpanded = true;
            _initialPolicyShown = true;
        }
        AdaptiveToggle.IsEnabled = _widgetActions.IsHostAvailable;
        UpdateAdaptiveTools();
        ScalingModeCombo.Items.Clear();
        ScalingModeCombo.Items.Add(new ComboBoxItem
        {
            Content = T("Settings.Displays.ScalingMode.FixedSize"),
            Tag = SettingsService.WidgetDisplayScalingFixedSize
        });
        ScalingModeCombo.Items.Add(new ComboBoxItem
        {
            Content = T("Settings.Displays.ScalingMode.ElasticScale"),
            Tag = SettingsService.WidgetDisplayScalingElasticScale
        });
        ScalingModeCombo.SelectedIndex = string.Equals(
            SettingsService.NormalizeWidgetDisplayScalingMode(
                settings.WidgetLayout.WidgetDisplayScalingMode),
            SettingsService.WidgetDisplayScalingElasticScale,
            StringComparison.Ordinal)
            ? 1
            : 0;

        // 显示器断开时: move / collapse.
        DisconnectBehaviorCombo.Items.Clear();
        DisconnectBehaviorCombo.Items.Add(new ComboBoxItem
        {
            Content = T("Settings.Displays.Disconnect.Move"),
            Tag = SettingsService.WidgetDisplayDisconnectMoveToRemaining
        });
        DisconnectBehaviorCombo.Items.Add(new ComboBoxItem
        {
            Content = T("Settings.Displays.Disconnect.Collapse"),
            Tag = SettingsService.WidgetDisplayDisconnectCollapseToCapsule
        });
        DisconnectBehaviorCombo.SelectedIndex = string.Equals(
            SettingsService.NormalizeWidgetDisplayDisconnectBehavior(
                settings.WidgetLayout.WidgetDisplayDisconnectBehavior),
            SettingsService.WidgetDisplayDisconnectCollapseToCapsule,
            StringComparison.Ordinal)
            ? 1
            : 0;
        // _isRefreshing stays held: only the outer Refresh() releases it, so
        // deferred SelectionChanged events from these rebuilds cannot trigger
        // re-entrant page rebuilds during layout.
    }

    private void NewPlacementCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            NewPlacementCombo.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            string.Equals(tag, "offline-specific", StringComparison.Ordinal))
        {
            return;
        }

        var service = global::DeskBox.App.Current.SettingsService;
        string newPlacementTarget;
        string? defaultBoundScreenId = null;
        bool setDefaultBoundScreenId = false;
        if (tag is SettingsService.WidgetNewPlacementCursorDisplay or
            SettingsService.WidgetNewPlacementMainDisplay)
        {
            newPlacementTarget = tag;
        }
        else
        {
            newPlacementTarget = SettingsService.WidgetNewPlacementSpecificDisplay;
            defaultBoundScreenId = tag;
            setDefaultBoundScreenId = true;
        }

        service.Settings.WidgetLayout.WidgetNewPlacementTarget = newPlacementTarget;
        // Mirror the pre-split behavior exactly: the bound screen id only
        // changes when the specific-display mode is chosen; cursor/main
        // leave the previous value (the payload's null = untouched matches
        // this on the main-process side).
        if (setDefaultBoundScreenId)
        {
            service.Settings.WidgetLayout.WidgetDefaultBoundScreenId = defaultBoundScreenId;
        }

        // The layout domain never rides snapshots: the preference write
        // travels as its own command and the response merges the
        // authoritative slice (batch R2).
        _ = _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(
            NewPlacementTarget: newPlacementTarget,
            DefaultBoundScreenId: defaultBoundScreenId));
        // Rebuilding the selector inside SelectionChanged can reenter the handler.
        ScheduleRefresh();
    }

    private bool _initialPolicyShown;
    private string? _adaptiveUndoFrame;
    private bool _adaptiveBusy;

    private void UpdateAdaptiveTools()
    {
        var screen = _selectedScreen;
        AdaptiveTools.Visibility = AdaptiveToggle.IsOn && screen is not null ? Visibility.Visible : Visibility.Collapsed;
        AdaptiveTools.IsEnabled = !_adaptiveBusy && _widgetActions.IsHostAvailable;
        LearnCard.IsEnabled = SuggestCard.IsEnabled = AdaptiveTools.IsEnabled && AdaptiveToggle.IsOn;
        ClearLearning.IsEnabled = AdaptiveTools.IsEnabled && screen is not null;
        RememberLayout.Visibility = BasicLayout.Visibility = LearnToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        if (screen is null) return;
        AdaptiveTools.Description = ScreenTitle(screen) + " · " + screen.PhysicalSizeText;
        UndoAdaptive.Visibility = _adaptiveUndoFrame == screen.StableId + WidgetTopologyLayoutService.AdaptiveMode(screen)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AdaptiveToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _adaptiveBusy || !IsLoaded || _widgetActions is null) return;
        _adaptiveBusy = true;
        AdaptiveToggle.IsEnabled = AdaptiveTools.IsEnabled = false;
        try
        {
            bool enabled = AdaptiveToggle.IsOn;
            await _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(AdaptiveDisplayLayout: enabled));
            DisplaySettings.WidgetLayout.AdaptiveDisplayLayout = enabled;
            _adaptiveUndoFrame = null;
            _ = await _widgetActions.RecalibrateDisplayLayoutAsync();
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Adaptive mode failed: {ex.Message}");
            ShowStatus(InfoBarSeverity.Error, T("Settings.Displays.Recalibrate.Failed"), string.Empty);
        }
        finally { _adaptiveBusy = false; Refresh(); }
    }

    private async void AdaptiveAction_Click(object sender, RoutedEventArgs args)
    {
        if (_adaptiveBusy || _selectedScreen is not { } screen || sender is not Button { Tag: string action }) return;
        string frame = WidgetTopologyLayoutService.AdaptiveMode(screen);
        _adaptiveBusy = true;
        AdaptiveToggle.IsEnabled = AdaptiveTools.IsEnabled = false;
        try
        {
            if (action != "undo")
            {
                string key = action switch
                {
                    "clear-learning" => "Settings.Displays.Learn.Clear",
                    "basic" => "Settings.Displays.Learn.Basic",
                    "remember" => "Settings.Displays.Learn.Remember",
                    "reset" => "Settings.Displays.Adaptive.Reset",
                    _ => "Settings.Displays.Adaptive.Reference"
                };
                var dialog = new ContentDialog
                {
                    Title = T(key),
                    Content = LayoutActionPreview(action, screen, T(key + "Hint")),
                    PrimaryButtonText = T(key),
                    CloseButtonText = T("Common.Cancel"),
                    XamlRoot = XamlRoot,
                    RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(this)
                };
                if (action == "reference" && SuggestToggle.IsOn)
                {
                    dialog.SecondaryButtonText = T("Settings.Displays.Learn.NoPrompt");
                    dialog.CloseButtonText = T("Settings.Displays.Learn.OnlyHere");
                }
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Secondary) await SetLearningOptionAsync(false, false);
                if (result != ContentDialogResult.Primary) return;
            }
            await _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(
                DisplayLayoutAction: action, DisplayId: screen.StableId, ExpectedFrame: frame));
            _adaptiveUndoFrame = action is "undo" or "clear-learning" ? null : screen.StableId + frame;
            ShowStatus(InfoBarSeverity.Success, T(action == "undo" ? "Common.Undone" : "Settings.Displays.Adaptive.Done"), string.Empty);
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Layout action failed: {ex.Message}");
            if (action == "undo") _adaptiveUndoFrame = null;
            ShowStatus(InfoBarSeverity.Warning, T("Settings.Displays.Adaptive.Stale"), string.Empty);
        }
        finally { _adaptiveBusy = false; Refresh(); }
    }

    private void ScalingModeCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            ScalingModeCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        var service = global::DeskBox.App.Current.SettingsService;
        string normalizedScaling = SettingsService.NormalizeWidgetDisplayScalingMode(tag);
        service.Settings.WidgetLayout.WidgetDisplayScalingMode = normalizedScaling;
        _ = ApplyScalingModeAndRefreshAsync(normalizedScaling);
    }

    private async Task ApplyScalingModeAndRefreshAsync(string normalizedScaling)
    {
        try
        {
            await _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(
                DisplayScalingMode: normalizedScaling));
            if (_widgetActions.IsHostAvailable)
            {
                _ = await _widgetActions.RecalibrateDisplayLayoutAsync();
            }
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Apply scaling mode failed: {ex}");
        }

        ScheduleRefresh();
    }

    private void DisconnectBehaviorCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            DisconnectBehaviorCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        var service = global::DeskBox.App.Current.SettingsService;
        string normalizedDisconnect =
            SettingsService.NormalizeWidgetDisplayDisconnectBehavior(tag);
        service.Settings.WidgetLayout.WidgetDisplayDisconnectBehavior = normalizedDisconnect;
        _ = _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(
            DisconnectBehavior: normalizedDisconnect));
    }

    // ── Widget rows with filter & inline "show on" combos ──────

    private void RefreshWidgetFilterCombo(IReadOnlyList<WidgetSurfaceRow> surfaces)
    {
        _isRefreshing = true;
        WidgetFilterCombo.Items.Clear();

        WidgetFilterCombo.Items.Add(new ComboBoxItem
        {
            Content = FormatWithMiddleDots("Settings.Displays.Filter.All", surfaces.Count),
            Tag = FilterTagAll
        });

        if (_selectedScreen is { } selected && _screens.Count > 1)
        {
            int onSelected = surfaces.Count(surface =>
                surface.ActualScreen is { } actual &&
                string.Equals(actual.StableId, selected.StableId, StringComparison.OrdinalIgnoreCase));
            WidgetFilterCombo.Items.Add(new ComboBoxItem
            {
                Content = FormatWithMiddleDots("Settings.Displays.Filter.SelectedScreen", selected.Number, onSelected),
                Tag = FilterTagSelected
            });
        }

        int borrowedCount = surfaces.Count(surface => surface.IsBorrowedFallback);
        if (borrowedCount > 0)
        {
            WidgetFilterCombo.Items.Add(new ComboBoxItem
            {
                Content = FormatWithMiddleDots("Settings.Displays.Filter.Borrowed", borrowedCount),
                Tag = FilterTagBorrowed
            });
        }

        int selectedFilterIndex = 0;
        for (int i = 0; i < WidgetFilterCombo.Items.Count; i++)
        {
            if (WidgetFilterCombo.Items[i] is ComboBoxItem { Tag: string itemTag } &&
                string.Equals(itemTag, _widgetFilterTag, StringComparison.Ordinal))
            {
                selectedFilterIndex = i;
                break;
            }
        }

        if (selectedFilterIndex == 0)
        {
            _widgetFilterTag = FilterTagAll;
        }

        WidgetFilterCombo.SelectedIndex = selectedFilterIndex;
        WidgetFilterCombo.Visibility = WidgetFilterCombo.Items.Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void WidgetFilterCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            WidgetFilterCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        _widgetFilterTag = tag;
        ScheduleRefresh();
    }

    private void RefreshWidgetCards(IReadOnlyList<WidgetSurfaceRow> surfaces)
    {
        WidgetBindingCards.Children.Clear();
        foreach (WidgetSurfaceRow surface in FilterSurfaces(surfaces))
        {
            WidgetBindingCards.Children.Add(CreateWidgetRow(surface));
        }

        if (WidgetBindingCards.Children.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = T("Settings.Displays.Widgets.Empty"),
                Margin = new Thickness(8, 12, 8, 4)
            };
            if (Resources.TryGetValue("SettingDescriptionTextStyle", out object? styleObj) &&
                styleObj is Style descriptionStyle)
            {
                emptyText.Style = descriptionStyle;
            }

            if (Helpers.NeutralInteractionBrush.ResolveThemedResource(
                    "TextFillColorSecondaryBrush",
                    this) is Brush secondaryBrush)
            {
                emptyText.Foreground = secondaryBrush;
            }

            WidgetBindingCards.Children.Add(emptyText);
        }
    }

    private IEnumerable<WidgetSurfaceRow> FilterSurfaces(IReadOnlyList<WidgetSurfaceRow> surfaces)
    {
        if (string.Equals(_widgetFilterTag, FilterTagBorrowed, StringComparison.Ordinal))
        {
            return surfaces.Where(surface => surface.IsBorrowedFallback);
        }

        if (string.Equals(_widgetFilterTag, FilterTagSelected, StringComparison.Ordinal) &&
            _selectedScreen is { } selected)
        {
            return surfaces.Where(surface =>
                surface.ActualScreen is { } actual &&
                string.Equals(actual.StableId, selected.StableId, StringComparison.OrdinalIgnoreCase));
        }

        return surfaces;
    }

    private double ResolveControlMinWidth() =>
        Resources.TryGetValue("SettingsControlMinWidth", out object? rawWidth) && rawWidth is double minWidth
            ? minWidth
            : 176d;

    private double ResolveControlMaxWidth() =>
        Resources.TryGetValue("SettingsControlMaxWidth", out object? rawWidth) && rawWidth is double maxWidth
            ? maxWidth
            : 260d;

    private FrameworkElement CreateWidgetRow(WidgetSurfaceRow surface)
    {
        var combo = new ComboBox
        {
            MinWidth = ResolveControlMinWidth(),
            MaxWidth = ResolveControlMaxWidth(),
            Tag = surface.ApplyWidgetId
        };
        _isRefreshing = true;
        int selectedIndex = surface.Mode == WidgetScreenBindingMode.FollowPrimary ? 0 : -1;
        combo.Items.Add(new ComboBoxItem
        {
            Content = T("Widget.ScreenBinding.FollowPrimary"),
            Tag = "follow"
        });
        foreach (WidgetScreenInfo screen in _screens)
        {
            string label = Format(
                "Widget.ScreenBinding.MonitorFormat",
                screen.Number,
                screen.DisplayName);
            if (screen.IsPrimary)
            {
                label += T("Widget.ScreenBinding.PrimarySuffix");
            }

            combo.Items.Add(new ComboBoxItem { Content = label, Tag = screen.StableId });
            if (surface.Mode == WidgetScreenBindingMode.Pinned &&
                string.Equals(
                    surface.BoundScreenId?.Trim(),
                    screen.StableId.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = combo.Items.Count - 1;
            }
        }

        if (surface.Mode == WidgetScreenBindingMode.Unbound)
        {
            // Showing the current screen as a selected item would prevent
            // the user from explicitly pinning the widget to that screen.
            string unbound = T("Settings.Displays.Unbound");
            combo.PlaceholderText = surface.ActualScreen is { } current
                ? Format("Settings.Displays.Number", current.Number) + " · " + unbound
                : unbound;
        }
        else if (selectedIndex < 0)
        {
            // Pinned to a monitor that is not attached right now: the combo
            // item stays compact ("DELL U2720Q · 未连接"); the explanatory
            // "returns when reconnected" sentence lives in the row
            // description instead of bloating the dropdown.
            string homeLabel = OfflineHomeDisplayName(surface.BoundScreenLabel);
            const string labelToken = "\uE000";
            var offline = new ComboBoxItem
            {
                Content = NormalizeParentheticalToMiddleDot(
                    Format("Widget.ScreenBinding.HomeOfflineCompact", labelToken))
                    .Replace(labelToken, homeLabel, StringComparison.Ordinal),
                IsEnabled = false,
                Tag = "offline"
            };
            combo.Items.Add(offline);
            selectedIndex = combo.Items.Count - 1;
        }

        combo.SelectedIndex = selectedIndex;
        AutomationProperties.SetName(combo, surface.DisplayName);
        // SelectionChanged is wired only after the initial selection, and
        // _isRefreshing stays held for the same reason as the placement
        // combos: the outer Refresh() is the single release point.
        combo.SelectionChanged += WidgetBindingCombo_SelectionChanged;

        string description = BuildRowDescription(surface);
        return new SettingsCard
        {
            HeaderIcon = new FontIcon { Glyph = string.IsNullOrWhiteSpace(surface.MembersText) ? "\uE8FD" : "\uF246" },
            Header = surface.DisplayName,
            Description = string.IsNullOrWhiteSpace(description) ? null! : description,
            HorizontalContentAlignment = HorizontalAlignment.Right,
            Content = combo
        };
    }

    private void WidgetBindingCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } } combo ||
            !_widgetActions.IsHostAvailable)
        {
            return;
        }

        string widgetId = (combo.Tag as string)!;
        (WidgetScreenBindingMode mode, string? boundId) = string.Equals(tag, "follow", StringComparison.Ordinal)
            ? (WidgetScreenBindingMode.FollowPrimary, null)
            : (WidgetScreenBindingMode.Pinned, tag);

        _ = ApplyBindingAndRefreshAsync(widgetId, mode, boundId);
    }

    private async Task ApplyBindingAndRefreshAsync(
        string widgetId,
        WidgetScreenBindingMode mode,
        string? boundId)
    {
        try
        {
            await _widgetActions.ApplyScreenBindingAsync(widgetId, mode, boundId);
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Apply binding failed: {ex}");
        }

        Refresh();
    }

    private string BuildRowDescription(WidgetSurfaceRow surface)
    {
        var parts = new List<string>(4);
        string bindingSummary = BuildBindingSummary(surface);
        if (!string.IsNullOrWhiteSpace(bindingSummary))
        {
            parts.Add(bindingSummary);
        }

        if (surface.IsBorrowedFallback && surface.ActualScreen is { } borrowedOn)
        {
            parts.Add(Format("Settings.Displays.Widgets.BorrowedOnFormat", borrowedOn.Number));
        }

        if (surface.IsSizeLocked)
        {
            parts.Add(T("Settings.Displays.Widgets.SizeLockedSuffix"));
        }

        if (!string.IsNullOrWhiteSpace(surface.MembersText))
        {
            parts.Add(surface.MembersText);
        }

        return string.Join(" · ", parts);
    }

    private string BuildBindingSummary(WidgetSurfaceRow surface)
    {
        // Connected FollowPrimary / Pinned monitor bindings are already shown
        // directly in the row's right-hand ComboBox; only surface offline home
        // status notes here so the left description never repeats the combo.
        if (surface.Mode != WidgetScreenBindingMode.Pinned ||
            WidgetScreenCatalog.TryFindScreen(_screens, surface.BoundScreenId) is not null)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(surface.BoundScreenLabel))
        {
            const string labelToken = "\uE000";
            return NormalizeParentheticalToMiddleDot(
                Format("Widget.ScreenBinding.HomeOffline", labelToken))
                .Replace(labelToken, surface.BoundScreenLabel, StringComparison.Ordinal);
        }

        return NormalizeParentheticalToMiddleDot(T("Widget.ScreenBinding.HomeOfflineUnnamed"));
    }

    /// <summary>
    /// Compact display name for a detached home: the friendly label captured
    /// at bind time, or the generic "原显示器" fallback — never the raw
    /// stable id, never a full sentence (that belongs to the description).
    /// </summary>
    private static string OfflineHomeDisplayName(string? storedLabel) =>
        string.IsNullOrWhiteSpace(storedLabel)
            ? T("Widget.ScreenBinding.HomeOfflineFallbackName")
            : storedLabel;

    private static string FormatWithMiddleDots(string key, params object[] values) =>
        NormalizeParentheticalToMiddleDot(Format(key, values));

    private static string NormalizeParentheticalToMiddleDot(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string normalized = text
            .Replace("（", " · ", StringComparison.Ordinal)
            .Replace(" (", " · ", StringComparison.Ordinal)
            .Replace("(", " · ", StringComparison.Ordinal)
            .Replace("），", "，", StringComparison.Ordinal)
            .Replace(")，", "，", StringComparison.Ordinal)
            .Replace("）", string.Empty, StringComparison.Ordinal)
            .Replace(")", string.Empty, StringComparison.Ordinal);
        while (normalized.Contains("  ", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);
        }

        return normalized.Replace(" · · ", " · ", StringComparison.Ordinal).Trim();
    }

    // ── Shared helpers ─────────────────────────────────────────

    /// <summary>
    /// Every placeable surface: standalone widgets plus one row per group,
    /// filtered by session availability and resolved with exact expanded vs
    /// capsule geometry via <see cref="WidgetPlacementPreviewResolver"/>.
    /// </summary>
    private List<WidgetSurfaceRow> EnumerateSurfaces() =>
        WidgetPlacementPreviewResolver.ResolveSurfaces(
            global::DeskBox.App.Current.SettingsService.Settings,
            _screens,
            count => FormatWithMiddleDots("Settings.Displays.GroupHeader", count),
            names => Format("Settings.Displays.GroupMembers", names));

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        // Every status switch drops the action button: the undo affordance is
        // only (re)attached right after a successful move-all.
        DisplaysStatusInfo.ActionButton = null;
        DisplaysStatusInfo.Severity = severity;
        DisplaysStatusInfo.Title = title;
        DisplaysStatusInfo.Message = message;
        DisplaysStatusInfo.IsOpen = true;
    }

    private static string T(string key) =>
        global::DeskBox.App.Current.LocalizationService.T(key);

    private static string Format(string key, params object[] values) =>
        global::DeskBox.App.Current.LocalizationService.Format(key, values);
}
