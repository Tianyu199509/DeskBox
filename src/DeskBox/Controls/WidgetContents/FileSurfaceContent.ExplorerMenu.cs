using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private static readonly string[] ViewKeys =
    [
        "ExplorerMenu.XL", "ExplorerMenu.Large", "ExplorerMenu.Medium", "ExplorerMenu.Small",
        "Widget.ListView", "ExplorerMenu.Details", "ExplorerMenu.Tiles", "ExplorerMenu.Content"
    ];
    private static readonly string[] ViewGlyphs =
        ["\uE7F4", "\uE7F4", "\uE7F4", "\uECA5", "\uEA37", "\uE8FD", "\uE8A9", "\uE8A5"];
    private static readonly WidgetSortMode[] ExplorerSortKeys =
        [WidgetSortMode.Name, WidgetSortMode.DateModified, WidgetSortMode.Type, WidgetSortMode.Size, WidgetSortMode.Manual];

    private void PopulateExplorerMenu(MenuFlyout menu, WidgetHostContextMenuOpeningEventArgs host,
        string? path, bool hasPath)
    {
        // Freeze the directory when the menu opens. A deferred picker must not
        // silently switch its action to the next folder or another group tab.
        string directory = path ?? "";
        bool Current() => !_isDisposed && IsLoaded && FolderNavigationPathPolicy.ArePathsEqual(directory, ViewModel.CurrentFolderPath);
        string token = Guid.NewGuid().ToString("N");
        MenuFlyoutSubItem Sub(string label, string glyph) =>
            new() { Text = label, Icon = new FontIcon { Glyph = glyph, FontSize = 16 } };
        MenuFlyoutItem Command(string label, string glyph, Action run, string? key = null)
        {
            var item = CreateMenuItem(label, glyph);
            if (key is not null) item.KeyboardAcceleratorTextOverride = key;
            item.Click += (_, _) => { if (Current()) run(); };
            return item;
        }
        void Radio(MenuFlyoutSubItem parent, string label, string group, bool selected, Action change,
            bool enabled = true, string? glyph = null, string? shortcut = null, int glyphSize = 16)
        {
            var option = new RadioMenuFlyoutItem
            {
                Text = T(label), GroupName = token + group, IsEnabled = enabled, IsChecked = enabled && selected
            };
            if (glyph is not null)
            {
                // The menu presenter normalizes the icon slot. Keep the slot fixed
                // while differentiating the three monitor glyphs inside it.
                double scale = glyphSize / 16d;
                option.Icon = new FontIcon
                {
                    Glyph = glyph, FontSize = 16,
                    RenderTransformOrigin = new Windows.Foundation.Point(.5, .5),
                    RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = scale, ScaleY = scale }
                };
            }
            if (shortcut is not null) option.KeyboardAcceleratorTextOverride = shortcut;
            option.Click += (_, _) => { if (Current()) change(); };
            parent.Items.Add(option);
        }
        var view = Sub(T("Widget.View"), "\uECA5");
        for (int i = 0; i < ViewKeys.Length; i++)
        {
            int slot = i;
            bool active = i < 4 ? ViewModel.IsIconMode &&
                Math.Abs(ViewModel.EffectiveIconSize - ExplorerGrouping.Presets[i]) < 0.01 :
                ViewModel.DisplayMode == (ExplorerView)(i - 3);
            Radio(view, ViewKeys[i], "view", active, () => ChooseExplorerView(slot),
                glyph: ViewGlyphs[i], shortcut: $"Ctrl+Shift+{i + 1}", glyphSize: i switch { 1 => 13, 2 => 10, _ => 16 });
        }
        view.Items.Add(new MenuFlyoutSeparator());
        view.Items.Add(WidgetMenuPanels.Link(T("Settings.IconSize.Title"), "\uE9E9",
            () => host.OpenStackOptions?.Invoke(WidgetMenuPanels.Detach(CreateIconSizeMenu()))));
        menu.Items.Add(view);

        var sort = Sub(T("Widget.SortBy"), "\uE8CB");
        var mode = ViewModel.EffectiveSortMode;
        foreach (var key in ExplorerSortKeys)
        {
            Radio(sort, "Widget.Sort." + key, "sort", mode == key,
                () => ApplyExplorerSort(key, key != WidgetSortMode.Manual && ViewModel.EffectiveSortDescending));
        }
        sort.Items.Add(new MenuFlyoutSeparator());
        foreach (bool descending in new[] { false, true })
            Radio(sort, descending ? "ExplorerMenu.Desc" : "ExplorerMenu.Asc", "sortOrder",
                ViewModel.EffectiveSortDescending == descending, () => ApplyExplorerSort(mode, descending),
                mode != WidgetSortMode.Manual);
        menu.Items.Add(sort);

        var groups = Sub(T("ExplorerMenu.GroupBy"), "\uE8FD");
        var grouping = ViewModel.GroupBy;
        foreach (var key in Enum.GetValues<FileGrouping>())
        {
            Radio(groups, key == FileGrouping.None ? "ExplorerMenu.None" : "Widget.Sort." + key,
                "group", grouping == key, () => ApplyStackProjectionChange(() =>
                    ViewModel.SetGrouping(key, ViewModel.GroupDescending)));
        }
        groups.Items.Add(new MenuFlyoutSeparator());
        foreach (bool descending in new[] { false, true })
            Radio(groups, descending ? "ExplorerMenu.Desc" : "ExplorerMenu.Asc", "groupOrder",
                ViewModel.GroupDescending == descending, () => ViewModel.SetGrouping(grouping, descending),
                grouping != FileGrouping.None);
        if (grouping != FileGrouping.None)
        {
            groups.Items.Add(new MenuFlyoutSeparator());
            groups.Items.Add(Command("ExplorerMenu.ExpandAll", "\uE70D", () => ViewModel.FoldSections(null, false)));
            groups.Items.Add(Command("ExplorerMenu.FoldAll", "\uE70E", () => ViewModel.FoldSections(null, true)));
        }
        menu.Items.Add(groups);

        menu.Items.Add(new MenuFlyoutSeparator());
        if (hasPath && CanPasteFromClipboard())
            menu.Items.Add(Command("Common.Paste", "\uE77F", () => _ = RunAsync(PasteFromClipboardAsync), "Ctrl+V"));
        AddHistoryCommands(menu);
        menu.Items.Add(CreateNewSubMenu(hasPath));
        if (hasPath) menu.Items.Add(Command("Common.Properties", "\uE90F", () => ShowDirectoryProperties(directory), "Alt+Enter"));
        menu.Items.Add(new MenuFlyoutSeparator());

        var deskBox = Sub("DeskBox", "\uE8A9");
        deskBox.Icon = new ImageIcon
        {
            Source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri("ms-appx:///Assets/deskbox.svg"))
        };
        deskBox.Items.Add(Command("ExplorerMenu.Refresh", "\uE72C", () => _ = RunAsync(RefreshAsync), "F5"));
        if (hasPath) deskBox.Items.Add(Command("ExplorerMenu.CopyFolder", "\uE8C8",
            () => _ = RunAsync(() => CopyPathsToClipboardAsync([DirectoryItem(directory)]))));
        deskBox.Items.Add(new MenuFlyoutSeparator());
        if (host.OpenFileOptions is not null)
            deskBox.Items.Add(WidgetMenuPanels.Link(T("Widget.FolderNavigation.MenuTitle"), "\uE838", host.OpenFileOptions));
        if (host.OpenStackOptions is not null)
            deskBox.Items.Add(WidgetMenuPanels.Link(T("Widget.Stack.Menu"), "\uE8B7",
                () => host.OpenStackOptions(WidgetMenuPanels.Detach(CreateStackSettingsMenu()))));
        if (host.OpenFileSettings is not null)
            deskBox.Items.Add(WidgetMenuPanels.Link(T("ExplorerMenu.GlobalFiles"), "\uE713", host.OpenFileSettings));
        if (host.OpenWidgetActions is not null)
            deskBox.Items.Add(WidgetMenuPanels.Link(T("ExplorerMenu.Widget"), "\uE8A1", host.OpenWidgetActions));
        menu.Items.Add(deskBox);

        if (hasPath)
        {
            menu.Items.Add(Command("Settings.ManagedStorage.OpenTooltip", "\uE838", () =>
            {
                string resolved = FileService.TryResolveExistingPathForTraversal(directory, out var physical)
                    ? physical : directory;
                ShellLaunchService.FireAndForgetOpenPath(resolved, _hostWindowHandle);
            }));
            if (CanOpenTerminal(directory))
                menu.Items.Add(Command("ExplorerMenu.Terminal", "\uE756", () => _ = RunAsync(() => OpenTerminalAsync(directory))));

            if (File.Exists(Path.Combine(AppContext.BaseDirectory, ShellThumbnailProxy.ExecutableName)))
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                Win32Helper.GetCursorPos(out var cursor);
                menu.Items.Add(Command("Widget.MoreSystemOperations", "\uE712", () =>
                    _ = RunAsync(() => ShowFolderBackgroundAsync(directory, cursor))));
            }
        }
    }

    private static string TerminalPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "WindowsApps", "wt.exe");

    private static bool CanOpenTerminal(string directory) =>
        !directory.StartsWith(@"\\", StringComparison.Ordinal) && File.Exists(TerminalPath);

    private static Task OpenTerminalAsync(string directory)
    {
        var info = new ProcessStartInfo(TerminalPath) { WorkingDirectory = directory, UseShellExecute = false };
        info.ArgumentList.Add("-d");
        info.ArgumentList.Add(".");
        Process.Start(info)?.Dispose();
        return Task.CompletedTask;
    }

    private IReadOnlyList<MenuFlyoutItemBase> FolderCommands(WidgetItem folder)
    {
        var items = new List<MenuFlyoutItemBase>();
        string path = folder.Path;
        bool Current() => !_isDisposed && ViewModel.Items.Contains(folder) && folder.Path == path &&
            !TryBlockTransferOpen(folder);
        bool embedded = ViewModel.IsEmbeddedFolderNavigationEnabled;
        var other = CreateMenuItem(embedded ? "Settings.ManagedStorage.OpenTooltip" : "ExplorerMenu.Here", "\uE838");
        other.Click += (_, _) =>
        {
            if (!Current()) return;
            if (embedded)
                _ = RunAsync(() => OpenFileItemAsync(folder));
            else
                _ = RunAsync(() => NavigateFromSurfaceAsync(
                    prepare => ViewModel.BrowseFolderOnceAsync(folder, prepare), navigatingUp: false));
        };
        items.Add(other);
        if (CanOpenTerminal(path))
        {
            var terminal = CreateMenuItem("ExplorerMenu.Terminal", "\uE756");
            terminal.Click += (_, _) => { if (Current()) _ = RunAsync(() => OpenTerminalAsync(path)); };
            items.Add(terminal);
        }
        return items;
    }

    private static WidgetItem DirectoryItem(string path) =>
        new() { Name = new DirectoryInfo(path).Name, Path = path, IsFolder = true };

    private void ShowDirectoryProperties(string path) => ShowFileProperties(DirectoryItem(path));

    private async Task ShowFolderBackgroundAsync(string path, Win32Helper.POINT point)
    {
        _systemContextMenuInFlightDepth++;
        try
        {
            var result = await ShellContextMenuProxy.ShowAsync(
                StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(path),
                point.X, point.Y, folderBackground: true);
            if (result == ShellContextMenuProxy.MenuResult.Invoked) await RefreshAsync();
            else if (result != ShellContextMenuProxy.MenuResult.Cancelled)
                ShowFeedback(new(SystemMenuFailureText(result), WidgetFeedbackSeverity.Warning, "folder-background"));
        }
        finally
        {
            _systemContextMenuInFlightDepth--;
        }
    }
}
