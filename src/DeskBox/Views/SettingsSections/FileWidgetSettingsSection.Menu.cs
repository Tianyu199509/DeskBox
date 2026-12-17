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
    private FileMenuExample CurrentExample => MenuExample.SelectedIndex >= 0
        ? (FileMenuExample)MenuExample.SelectedIndex : FileMenuExample.Folder;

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
            if (CurrentExample == FileMenuExample.Archive) BuildMenuRows();
            else RenderPreview();
        }
        catch (Exception ex) { App.Log($"[FileMenu] Archive discovery failed: {ex.Message}"); }
        finally { _buildingMenu = false; }
    }

    private void MenuArchiveTool_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_buildingMenu || (uint)MenuArchiveTool.SelectedIndex >= (uint)_archiveToolIds.Length) return;
        string id = _archiveToolIds[MenuArchiveTool.SelectedIndex];
        if (id == _menu.ArchiveTool) return;
        SaveMenu(_menu with { ArchiveTool = id });
        if (CurrentExample == FileMenuExample.Archive) BuildMenuRows();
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
        MenuArchiveIcon.Glyph = FileItemMenuBuilder.ArchiveGlyph;
        _buildingMenu = true;
        MenuLayout.ItemsSource = new[] { MenuText("Settings.FileMenu.Labels"), MenuText("Settings.FileMenu.Icons"),
            MenuText("Settings.FileMenu.List") };
        MenuLayout.SelectedIndex = Array.IndexOf(Layouts, _menu.Layout);
        PopulateArchiveTools();
        MenuCategory.ItemsSource = new[] { MenuText("Settings.FileMenu.BuiltIn"), MenuText("Widget.Menu.Apps") };
        MenuCategory.SelectedIndex = 0;
        MenuExample.ItemsSource = Enum.GetValues<FileMenuExample>()
            .Select(example => MenuText(FileMenuExamples.LabelKey(example))).ToArray();
        MenuExample.SelectedIndex = (int)FileMenuExample.Folder;
        _menuApps = ShellContextMenuProxy.ReadExtensionNames(CurrentExample);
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

    private void MenuExample_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshMenuExample();

    private void MenuCategory_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshMenuExample();

    private async void RefreshMenuExample()
    {
        if (_buildingMenu || !IsFileMenuSubPageOpen || MenuExample.SelectedIndex < 0) return;
        _discovery?.Cancel();
        var example = CurrentExample;
        _menuApps = ShellContextMenuProxy.ReadExtensionNames(example);
        BuildMenuRows();
        if (!ShowingApps) return;

        // Only probe app-owned samples. Other types populate when the user
        // actually opens a context menu for that kind of item.
        string directory = AppContext.BaseDirectory;
        string file = Path.Combine(directory, "Strings", "en-US.json");
        string[] samples = example switch
        {
            FileMenuExample.Folder => [Path.TrimEndingDirectorySeparator(directory)],
            FileMenuExample.File or FileMenuExample.StackMember => [file],
            FileMenuExample.Multiple => [file, Path.Combine(directory, "Strings", "zh-CN.json")],
            FileMenuExample.Application => [Path.Combine(directory, "DeskBox.exe")],
            _ => []
        };
        if (samples.Length == 0) return;
        using var discovery = new CancellationTokenSource();
        _discovery = discovery;
        try
        {
            using var session = await ShellContextMenuProxy.QueryExtensionsAsync(samples, discovery.Token);
            if (discovery.IsCancellationRequested || !IsFileMenuSubPageOpen || example != CurrentExample) return;
            _menuApps = ShellContextMenuProxy.ReadExtensionNames(example);
            BuildMenuRows();
        }
        catch (OperationCanceledException) when (discovery.IsCancellationRequested) { }
        catch (Exception ex) { App.Log($"[FileMenu] Discovery failed: {ex.Message}"); }
        finally { if (_discovery == discovery) _discovery = null; }
    }

    private IEnumerable<string> ApplicableCommands()
    {
        bool external = ArchiveToolCatalog.Resolve(_menu.ArchiveTool, ArchiveToolCatalog.Installed) is not null;
        return _menu.Entries.Select(e => e.Id).Where(id => FileMenuExamples.Includes(CurrentExample, id, external));
    }

    private void MenuReset_Click(object sender, RoutedEventArgs e)
    {
        if (Interaction is null) return;
        var ids = ShowingApps ? _menuApps.Keys.ToArray() : Commands.Intersect(ApplicableCommands()).ToArray();
        SaveMenu(_menu.UpdateRows(ids, reset: true));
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

    private string CommandName(string id) => MenuText(id == "Widget.ExtractAll" &&
        ArchiveToolCatalog.Resolve(_menu.ArchiveTool, ArchiveToolCatalog.Installed) is not null
            ? "Widget.Archive.ExtractTo" : id);

    private void BuildMenuRows()
    {
        MenuRows.Items.Clear();
        bool apps = ShowingApps;
        MenuHint.Text = MenuText(apps ? "Settings.FileMenu.AppsHint" : "Settings.FileMenu.OrderHint");
        var positions = new[] { Main, apps ? Apps : More, Hidden };
        var options = new[] { MenuText("Settings.FileMenu.Main"),
            MenuText(apps ? "Widget.Menu.Apps" : "Widget.MoreSystemOperations"), MenuText("Settings.FileMenu.Hidden") };
        string[] keys = (apps ? OrderedApps() : ApplicableCommands()).ToArray();
        MenuReset.IsEnabled = keys.Length > 0;
        foreach (string id in keys)
        {
            string label = apps ? _menuApps[id] : CommandName(id);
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
            var select = new ComboBox { ItemsSource = options, Width = 138, MinWidth = 0,
                SelectedIndex = Array.IndexOf(positions, _menu.PlacementOf(id)), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(select, label);
            select.SelectionChanged += (_, _) =>
            {
                if (select.SelectedIndex < 0) return;
                if (MenuRows.Items.Contains(row)) SaveOrder(id, positions[select.SelectedIndex]);
            };
            Grid.SetColumn(select, 2);
            row.Children.Add(select);
            foreach (int delta in new[] { -1, 1 })
            {
                var button = new Button { Width = 30, Height = 32, MinWidth = 0, Content = new FontIcon { Glyph = delta < 0 ? "\uE70E" : "\uE70D", FontSize = 12 },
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
        SaveMenu(_menu.UpdateRows(ids, changed, placement));
    }

    private void RenderPreview()
    {
        if (!IsFileMenuSubPageOpen) return;
        bool folder = CurrentExample == FileMenuExample.Folder;
        bool multiple = CurrentExample == FileMenuExample.Multiple;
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
            if (id == "Widget.ExtractAll" && previewTool is not null)
                children = ["Widget.Archive.Here", "Widget.Archive.Choose"];
            string name = _menuApps.GetValueOrDefault(id) ?? CommandName(id);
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

        string[] tools = Toolbar.Where(id => FileMenuExamples.Includes(CurrentExample, id, previewTool is not null)).ToArray();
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
        var applicable = ApplicableCommands().ToArray();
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
