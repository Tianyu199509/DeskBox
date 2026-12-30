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
    private IReadOnlyList<WidgetScreenInfo> _screens = [];
    private WidgetScreenInfo? _selectedScreen;
    private bool _displayBusy;
    private int _readVersion;
    private HashSet<string> _temporary = new(StringComparer.Ordinal);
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
        _ = ReadPresenceAsync();
        Refresh();
    }

    private void OnSectionUnloaded(object sender, RoutedEventArgs e)
    {
        _appActions.DisplayTopologyChanged -= OnExternalDisplayTopologyChanged;
        _appActions.ScreenHomeChanged -= OnExternalScreenHomeChanged;
        _readVersion++;
        _refreshDebounce?.Stop();
    }

    private void OnExternalDisplayTopologyChanged()
    {
        // Topology changes arrive in bursts while Windows re-enumerates
        // monitors (a primary switch fires several signature flips); the
        // debounce also skips the transient mid-states whose rasterization
        // scale mismatch crashed the XAML layout pass.
        OnExternalScreenHomeChanged();
    }

    private void OnExternalScreenHomeChanged()
    {
        ScheduleRefresh();
        _ = ReadPresenceAsync();
    }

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

            List<WidgetSurfaceRow> surfaces = EnumerateSurfaces();
            bool showMultiDisplayControls = _screens.Count >= 2 || HasOfflineDisplayBindings(surfaces) || surfaces.Any(Offline);
            IdentifyMonitorsButton.Visibility = PreviewHint.Visibility;
            LegacyLayout.Title = T("DisplayScope.Legacy");
            LegacyLayout.IsOpen = !DisplaySettings.WidgetLayout.AdaptiveDisplayLayout;
            EnableAdaptive.IsEnabled = EnableAuto.IsEnabled = !_displayBusy && _widgetActions.IsHostAvailable;
            LegacyDisconnect.Title = T("DisplayScope.OldCollapse");
            LegacyDisconnect.IsOpen = showMultiDisplayControls &&
                DisplaySettings.WidgetLayout.WidgetDisplayDisconnectBehavior == SettingsService.WidgetDisplayDisconnectCollapseToCapsule;
            NewWidgetsCard.Visibility = showMultiDisplayControls ? Visibility.Visible : Visibility.Collapsed;
            NewPlacementCombo.IsEnabled = _widgetActions.IsHostAvailable && !_displayBusy;
            WidgetListPanel.Visibility = _selectedScreen is not null ? Visibility.Visible : Visibility.Collapsed;

            _previewSurfaces = surfaces.Where(r => !Blocked(r)).ToList();
            RenderDisplays();
            UpdateScreenDetailCard(surfaces);
            RefreshPlacementCombos();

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
        RenderDisplays();
    }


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
                button.KeyDown += ScreenKeyDown;
                canvas.Children.Add(button);
            }

            // Reuse the button so a selection does not discard keyboard focus.
            var item = (Button)canvas.Children[i];
            item.Tag = screen;
            item.IsTabStop = _screens.Count > 1;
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
            DrawWidgetPositions(face, tile, fg.Color, allHidden);
            face.Children.Add(new TextBlock
            {
                Text = screen.Number.ToString() + (selected && _screens.Count > 1 ? "  ✓" : string.Empty), Foreground = fg,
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

    private void ScreenKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (sender is not Button button || _screens.Count < 2) return;
        int delta = args.Key switch
        {
            Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Up => -1,
            Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Down => 1,
            _ => 0
        };
        if (delta == 0) return;
        int next = (DisplayPreviewCanvas.Children.IndexOf(button) + _screens.Count + delta) % _screens.Count;
        if (DisplayPreviewCanvas.Children[next] is Button target)
        {
            args.Handled = true;
            ScreenCard_Click(target,args);
            target.Focus(FocusState.Keyboard);
        }
    }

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
            RefreshWidgetCards(EnumerateSurfaces());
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
        int here = surfaces.Count(row => !Blocked(row) && OnScreen(row, screen));
        MoveAllCommand.Text = Format("DisplayScope.MoveAll",screen.Number);
        MoveAllWidgetsButton.IsEnabled = !_displayBusy && _widgetActions.IsHostAvailable;
        MoveAllWidgetsButton.Visibility = _screens.Count > 1 && surfaces.Any(r => !Blocked(r) &&
            (r.Mode != WidgetScreenBindingMode.Pinned || r.BoundScreenId != screen.StableId))
                ? Visibility.Visible : Visibility.Collapsed;
        int borrowed = surfaces.Count(row => !Blocked(row) && row.IsBorrowedFallback && OnScreen(row, screen));
        string title = ScreenTitle(screen);
        string summary = FormatWithMiddleDots(borrowed > 0
                ? "Settings.Displays.ScreenSummaryWithBorrowed" : "Settings.Displays.ScreenSummary",
            screen.PhysicalSizeText, Math.Round(screen.EffectiveDpiScale * 100), here, borrowed);
        SelectedScreenCard.Header = title;
        SelectedScreenCard.Description = summary;
        AutomationProperties.SetName(SelectedScreenCard, title);
        AutomationProperties.SetHelpText(SelectedScreenCard, summary);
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
        List<WidgetSurfaceRow> surfaces = EnumerateSurfaces().Where(x => !Blocked(x)).ToList();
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
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(this)
        };
        int follow = surfaces.Count(x=>x.Mode == WidgetScreenBindingMode.FollowPrimary);
        if (follow > 0) dialog.Content = dialog.Content + "\n" + Format("DisplayScope.StopFollowing",follow);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary ||
            WidgetScreenCatalog.TryFindScreen(WidgetScreenCatalog.Capture(),screen.StableId) is null)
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
        DisplaysStatusInfo.ActionButton = undoButton;
        DisplaysStatusInfo.StartBringIntoView();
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

        NewWidgetsCard.Description = selectedIndex == NewPlacementCombo.Items.Count - 1 &&
            NewPlacementCombo.SelectedItem is ComboBoxItem { IsEnabled: false }
            ? T("DisplayScope.DefaultOffline") : T("Settings.Displays.NewWidgets.Description");
    }

    private async void NewPlacementCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            NewPlacementCombo.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            string.Equals(tag, "offline-specific", StringComparison.Ordinal))
        {
            return;
        }

        string newPlacementTarget;
        string? defaultBoundScreenId = null;

        if (tag is SettingsService.WidgetNewPlacementCursorDisplay or
            SettingsService.WidgetNewPlacementMainDisplay)
        {
            newPlacementTarget = tag;
        }
        else
        {
            newPlacementTarget = SettingsService.WidgetNewPlacementSpecificDisplay;
            defaultBoundScreenId = tag;

        }

        if (_displayBusy || !_widgetActions.IsHostAvailable) return;
        _displayBusy = true;
        NewPlacementCombo.IsEnabled = false;
        try
        {
            await _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(
                NewPlacementTarget: newPlacementTarget, DefaultBoundScreenId: defaultBoundScreenId));
        }
        catch (Exception) { ShowStatus(InfoBarSeverity.Error,T("Common.Failed"),string.Empty); }
        finally { _displayBusy = false; ScheduleRefresh(); }
    }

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
            names => Format("Settings.Displays.GroupMembers", names), includeDisconnected: true);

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

    private static LocalizationService DisplayStrings => global::DeskBox.App.Current.LocalizationService;
    private static string T(string key) => DisplayStrings.T(key);

    private static string Format(string key, params object[] values) =>
        DisplayStrings.Format(key, values);
}
