using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DeskBox.Models.FileMenuPreferences;

namespace DeskBox.Views.SettingsSections;

public sealed partial class FileWidgetSettingsSection
{
    private static readonly string[] Layouts = [Labels, Icons, FileMenuPreferences.List];
    private FileMenuPreferences _menu = Normalize(null, null);
    private Dictionary<string, string> _menuApps = [];
    private bool _buildingMenu;
    private CancellationTokenSource? _discovery;
    private string MenuText(string key) => Interaction?.LocalizeMenu(key) ?? key;
    private bool ShowingApps => MenuCategory.SelectedIndex == 1;
    private string[] _archiveToolIds = [];

    private void PopulateArchiveTools()
    {
        var tools = ArchiveToolCatalog.Installed;
        var ids = new List<string> { ArchiveToolIds.Auto, ArchiveToolIds.BuiltIn };
        var names = new List<string> { MenuText("Settings.FileMenu.ArchiveAuto"),
            MenuText("Settings.FileMenu.ArchiveBuiltIn") };
        if (tools.Count != 0) names[0] += $" ({tools[0].Id})";
        foreach (var tool in tools)
        {
            ids.Add(tool.Id);
            names.Add(tool.Id);
        }
        if (!ids.Contains(_menu.ArchiveTool))
        {
            // Preserve a temporarily unavailable preferred tool across restarts.
            ids.Add(_menu.ArchiveTool);
            names.Add($"{_menu.ArchiveTool} ({MenuText("Settings.FileMenu.ArchiveUnavailable")})");
        }
        _archiveToolIds = ids.ToArray();
        MenuArchiveTool.ItemsSource = names.ToArray();
        MenuArchiveTool.SelectedIndex = ids.IndexOf(_menu.ArchiveTool);
    }

    private async Task RefreshArchiveToolsAsync()
    {
        try
        {
            await ArchiveToolCatalog.RefreshAsync(force: true);
            if (!IsFileMenuSubPageOpen) return;
            _buildingMenu = true;
            PopulateArchiveTools();
            RenderPreview();
        }
        catch (Exception ex) { App.Log($"[FileMenu] Archive discovery failed: {ex.Message}"); }
        finally { _buildingMenu = false; }
    }

    private void MenuArchiveTool_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_buildingMenu || (uint)MenuArchiveTool.SelectedIndex >= (uint)_archiveToolIds.Length) return;
        string id = _archiveToolIds[MenuArchiveTool.SelectedIndex];
        if (id != _menu.ArchiveTool) SaveMenu(_menu with { ArchiveTool = id });
    }

    private void FileMenuEntryCard_Click(object sender, RoutedEventArgs e) => OpenFileMenuSubPage();

    public void OpenFileMenuSubPage(bool animate = true)
    {
        if (Interaction is null) return;
        bool alreadyOpen = IsFileMenuSubPageOpen;
        DesktopOrganizationPart.CloseAllSubPages(animate: false);
        FileDisplaySubPagePanel.Visibility = Visibility.Collapsed;
        FileMenuSubPagePanel.Visibility = Visibility.Visible;
        SyncSubPageVisibility();
        _menu = Interaction.ReadFileMenu();
        _menuApps = ShellContextMenuProxy.ReadExtensionNames();
        _buildingMenu = true;
        MenuLayout.ItemsSource = new[] { MenuText("Settings.FileMenu.Labels"), MenuText("Settings.FileMenu.Icons"),
            MenuText("Settings.FileMenu.List") };
        MenuLayout.SelectedIndex = Array.IndexOf(Layouts, _menu.Layout);
        PopulateArchiveTools();
        MenuCategory.ItemsSource = new[] { MenuText("Settings.FileMenu.BuiltIn"), MenuText("Widget.Menu.Apps") };
        MenuCategory.SelectedIndex = 0;
        MenuExample.ItemsSource = new[] { MenuText("FileInfo.File"), MenuText("FileInfo.Folder"),
            MenuText("Settings.FileMenu.Multiple") };
        MenuExample.SelectedIndex = 1;
        _buildingMenu = false;
        _ = RefreshArchiveToolsAsync();
        BuildMenuRows();
        ResetHostScrollToTop();
        SubPageChanged?.Invoke(this, EventArgs.Empty);
        if (animate && !alreadyOpen && IsLoaded)
            DetailPageTransitionHelper.PlayNavigationEnter(FileMenuSubPagePanel, 40f);
    }

    private void HideFileMenuEditor()
    {
        _discovery?.Cancel();
        _discovery = null;
        FileMenuSubPagePanel.Visibility = Visibility.Collapsed;
        MenuRows.Items.Clear();
        MenuPreview.Children.Clear();
    }

    private void MenuEditor_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 752;
        Grid.SetColumn(MenuPreviewPanel, wide ? 1 : 0);
        Grid.SetRow(MenuPreviewPanel, wide ? 0 : 1);
        Grid.SetColumnSpan(MenuOptions, wide ? 1 : 2);
        Grid.SetColumnSpan(MenuPreviewPanel, wide ? 1 : 2);
    }

    private void MenuLayout_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_buildingMenu || MenuLayout.SelectedIndex < 0) return;
        SaveMenu(_menu with { Layout = Layouts[MenuLayout.SelectedIndex] });
    }

    private void MenuExample_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_buildingMenu) RenderPreview();
    }

    private async void MenuCategory_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_buildingMenu) return;
        _discovery?.Cancel();
        BuildMenuRows();
        if (!ShowingApps) return;

        // Discover common registrations even before the first right-click.
        // File type specific extensions are added by actual item menus.
        using var discovery = new CancellationTokenSource();
        _discovery = discovery;
        try
        {
            foreach (string sample in new[] { Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                         Path.Combine(AppContext.BaseDirectory, "Strings", "en-US.json") })
            {
                using var session = await ShellContextMenuProxy.QueryExtensionsAsync([sample], discovery.Token);
                if (discovery.IsCancellationRequested) return;
            }
            var names = ShellContextMenuProxy.ReadExtensionNames();
            if (names.Keys.Except(_menuApps.Keys).Any())
            {
                _menuApps = names;
                BuildMenuRows();
            }
        }
        catch (Exception ex) { App.Log($"[FileMenu] Discovery failed: {ex.Message}"); }
        finally { if (_discovery == discovery) _discovery = null; }
    }

    private void MenuReset_Click(object sender, RoutedEventArgs e)
    {
        if (Interaction is null) return;
        Interaction.FileItemContextMenuEnabled = false;
        _buildingMenu = true;
        MenuLayout.SelectedIndex = 0;
        MenuArchiveTool.SelectedIndex = 0;
        _buildingMenu = false;
        SaveMenu(Normalize(null, null));
        BuildMenuRows();
    }

    private void SaveMenu(FileMenuPreferences preferences)
    {
        _menu = Normalize(preferences.Layout, preferences.Entries, preferences.ArchiveTool);
        Interaction?.SetFileMenu(_menu);
        RenderPreview();
    }

    private IEnumerable<string> OrderedApps() => _menu.Entries.Select(e => e.Id).Where(_menuApps.ContainsKey)
        .Concat(_menuApps.Keys).Distinct();

    private void BuildMenuRows()
    {
        MenuRows.Items.Clear();
        bool apps = ShowingApps;
        MenuHint.Text = MenuText(apps ? "Settings.FileMenu.AppsHint" : "Settings.FileMenu.OrderHint");
        var positions = new[] { Main, apps ? Apps : More, Hidden };
        var options = new[] { MenuText("Settings.FileMenu.Main"),
            MenuText(apps ? "Widget.Menu.Apps" : "Widget.MoreSystemOperations"), MenuText("Settings.FileMenu.Hidden") };
        string[] keys = (apps ? OrderedApps() : _menu.Entries.Select(e => e.Id).Where(id => !IsExtension(id))).ToArray();
        foreach (string id in keys)
        {
            string label = apps ? _menuApps[id] : MenuText(id == "Widget.ExtractAll" ? "Widget.Archive.ExtractTo" : id);
            var row = new Grid { Tag = id, ColumnSpacing = 4, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new FontIcon { Glyph = "\uE700", FontSize = 12, Opacity = .6 });
            var title = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 0, 0) };
            ToolTipService.SetToolTip(title, label);
            Grid.SetColumn(title, 1);
            row.Children.Add(title);
            var select = new ComboBox { ItemsSource = options, MinWidth = 112, MaxWidth = 170,
                SelectedIndex = Array.IndexOf(positions, _menu.PlacementOf(id)), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(select, label);
            select.SelectionChanged += (_, _) =>
            {
                if (select.SelectedIndex < 0) return;
                SaveOrder(id, positions[select.SelectedIndex]);
            };
            Grid.SetColumn(select, 2);
            row.Children.Add(select);
            foreach (int delta in new[] { -1, 1 })
            {
                var button = new Button { Content = new FontIcon { Glyph = delta < 0 ? "\uE70E" : "\uE70D", FontSize = 12 },
                    Padding = new Thickness(6), Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
                string name = MenuText(delta < 0 ? "Settings.FileMenu.Up" : "Settings.FileMenu.Down") + " " + label;
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, name);
                button.Click += (_, _) =>
                {
                    int index = MenuRows.Items.IndexOf(row);
                    int next = index + delta;
                    if (index < 0 || next < 0 || next >= MenuRows.Items.Count) return;
                    MenuRows.Items.RemoveAt(index);
                    MenuRows.Items.Insert(next, row);
                    SaveOrder();
                    button.Focus(FocusState.Keyboard);
                };
                Grid.SetColumn(button, delta < 0 ? 3 : 4);
                row.Children.Add(button);
            }
            MenuRows.Items.Add(row);
        }
        RenderPreview();
    }

    private void MenuRows_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => SaveOrder();

    private void SaveOrder(string? changed = null, string? placement = null)
    {
        var ids = MenuRows.Items.OfType<Grid>().Select(row => (string)row.Tag).ToArray();
        if (ids.Length == 0) return;
        var updated = ids.Select(id => new FileMenuEntrySetting { Id = id,
            Placement = id == changed ? placement! : _menu.PlacementOf(id) });
        SaveMenu(_menu with { Entries = updated.Concat(_menu.Entries.Where(e => !ids.Contains(e.Id))).ToArray() });
    }

    private void RenderPreview()
    {
        if (!IsFileMenuSubPageOpen) return;
        bool folder = MenuExample.SelectedIndex == 1, multiple = MenuExample.SelectedIndex == 2;
        var panel = MenuPreview;
        panel.Children.Clear();
        void Line() => panel.Children.Add(new Border { Height = 1, Margin = new Thickness(4),
            Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] });
        var previewTool = ArchiveToolCatalog.Resolve(_menu.ArchiveTool, ArchiveToolCatalog.Installed);
        void Add(string id, string[]? children = null)
        {
            if (id == "Widget.CompressTo")
            {
                var choices = new List<string> { "Widget.CompressTo.Zip" };
                if (previewTool is null) choices.Add("Widget.CompressTo.Tar");
                else
                {
                    choices.Add(previewTool.AlternateFormat == "rar" ? "RAR" : "7z");
                    if (multiple) choices.Add("Widget.Archive.Separate");
                    if (previewTool.Id != ArchiveToolIds.WinRar) choices.Add("Widget.Archive.Create");
                }
                children = [.. choices];
            }
            string name = _menuApps.GetValueOrDefault(id) ?? MenuText(id);
            var line = new Grid { Padding = new Thickness(8, 6, 8, 6) };
            var glyph = FileItemMenuBuilder.GlyphFor(id, folder);
            line.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Left });
            line.Children.Add(new TextBlock { Text = name, Margin = new Thickness(28, 0, 24, 0),
                TextTrimming = TextTrimming.CharacterEllipsis });
            if (children is not null || id is "Widget.OpenWith" or "Widget.CompressTo")
                line.Children.Add(new FontIcon { Glyph = "\uE76C", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right });
            if (children is null) { panel.Children.Add(line); return; }
            var button = new Button { Content = line, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
            var details = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(36, 0, 10, 6), Spacing = 6 };
            foreach (string child in children)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(new FontIcon { Glyph = FileItemMenuBuilder.GlyphFor(child), FontSize = 14 });
                string text = child is "RAR" or "7z" ? child : _menuApps.GetValueOrDefault(child) ?? MenuText(child);
                if (child == "Widget.Archive.Create" && previewTool is not null) text += $"  {previewTool.Id}";
                var childName = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(childName, 1);
                row.Children.Add(childName);
                details.Children.Add(row);
            }
            button.Click += (_, _) => details.Visibility = details.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            panel.Children.Add(button);
            panel.Children.Add(details);
        }

        string[] tools = Toolbar.Where(id => id switch
        {
            "Common.Rename" => !multiple, "Common.Paste" => folder, "Widget.Menu.Share" => !folder, _ => true
        }).ToArray();
        if (_menu.Layout == FileMenuPreferences.List)
        {
            foreach (var tool in tools) Add(tool);
        }
        else
        {
            var grid = FileMenuPresentation.CreateToolbar(tools.Select(id => new MenuFlyoutItem
            {
                Text = MenuText(id), Tag = new FileMenuPresentation.Command(id, FileItemMenuBuilder.GlyphFor(id), () => Task.CompletedTask)
            }).ToArray(), _menu.Layout, null);
            grid.IsHitTestVisible = false;
            foreach (var button in grid.Children.OfType<Button>()) button.IsTabStop = false;
            panel.Children.Add(grid);
        }
        Line();
        Add("Widget.Open");
        var applicable = _menu.Entries.Select(e => e.Id).Where(id => id switch
        {
            "Widget.OpenWith" => !multiple && !folder, "Widget.Stack.Start" => multiple,
            "Widget.ShowInExplorer" or "Widget.CreateShortcut" or "Common.Properties" => !multiple,
            "Widget.CompressTo" or "Widget.CopyPath" or "Widget.MoveBackToDesktop" => true, _ => false
        }).ToList();
        bool separated = false;
        foreach (string id in _menu.Ordered(applicable, id => id, Main))
        {
            if (!separated && id is "Widget.Stack.Start" or "Widget.MoveBackToDesktop" or "Common.Properties")
            {
                separated = true;
                Line();
            }
            Add(id);
        }
        foreach (string app in OrderedApps().Where(id => _menu.PlacementOf(id) == Main)) Add(app);
        var apps = OrderedApps().Where(id => _menu.PlacementOf(id) == Apps).ToArray();
        var more = _menu.Ordered(applicable, id => id, More).ToList();
        if (!multiple) more.Add("Widget.Menu.Classic");
        if (apps.Length > 0 || more.Count > 0) Line();
        if (apps.Length > 0) Add("Widget.Menu.Apps", apps);
        if (more.Count > 0) Add("Widget.MoreSystemOperations", [.. more]);
    }
}
