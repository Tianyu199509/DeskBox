using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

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
            bool enabled = true)
        {
            var option = new RadioMenuFlyoutItem
            {
                Text = T(label), GroupName = token + group, IsEnabled = enabled, IsChecked = enabled && selected
            };
            if (label == "Widget.Sort.Manual")
            {
                string hint = string.Format(T("Widget.Sort.ManualHint"), T("Settings.DragDropPermission.Title"));
                ToolTipService.SetToolTip(option, hint);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(option, hint);
            }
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
            double scale = i switch { 1 => 13, 2 => 10, _ => 16 } / 16d;
            view.Items.Add(new ViewChoice(() => Current() && ChooseExplorerView(slot))
            {
                Text = T(ViewKeys[i]), GroupName = token + "view", IsChecked = active,
                KeyboardAcceleratorTextOverride = $"Ctrl+Shift+{i + 1}",
                Icon = new FontIcon
                {
                    Glyph = ViewGlyphs[i], FontSize = 16,
                    RenderTransformOrigin = new Windows.Foundation.Point(.5, .5),
                    RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = scale, ScaleY = scale }
                }
            });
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

        var groups = Sub(T("ExplorerMenu.GroupBy"), "\uE71C");
        var grouping = ViewModel.GroupBy;
        foreach (var key in new[] { FileGrouping.None }.Concat(FilterModes))
        {
            Radio(groups, ModeLabel(key), "group", grouping == key, () => ChangeFilterMode(key));
        }
        if (grouping is not (FileGrouping.None or FileGrouping.Tags))
        {
            groups.Items.Add(new MenuFlyoutSeparator());
            foreach (bool descending in new[] { false, true })
                Radio(groups, descending ? "ExplorerMenu.Desc" : "ExplorerMenu.Asc", "groupOrder",
                    ViewModel.GroupDescending == descending,
                    () => ApplyStackProjectionChange(() => ViewModel.SetGrouping(grouping, descending)));
        }
        if (host.OpenStackOptions is not null)
        {
            groups.Items.Add(new MenuFlyoutSeparator());
            groups.Items.Add(WidgetMenuPanels.Link(T("FileFilter.Manage"), "\uE8EC", () =>
            {
                if (Current()) host.OpenStackOptions(CreateTagPanel([]));
            }));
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
        if (ViewModel.IsAtMappedRoot && host.OpenStackOptions is not null)
            deskBox.Items.Add(WidgetMenuPanels.Link(T("Widget.Stack.Menu"), "\uE8B7",
                () => { if (Current()) host.OpenStackOptions(CreateStackSettingsPanel()); }));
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
            if (ShellLaunchService.CanOpenTerminal(directory))
                menu.Items.Add(Command("ExplorerMenu.Terminal", "\uE756", () => _ = RunAsync(() => ShellLaunchService.OpenTerminalAsync(directory))));

            if (File.Exists(Path.Combine(AppContext.BaseDirectory, ShellThumbnailProxy.ExecutableName)))
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                Win32Helper.GetCursorPos(out var cursor);
                menu.Items.Add(Command("Widget.MoreSystemOperations", "\uE712", () =>
                    _ = RunAsync(() => ShowFolderBackgroundAsync(directory, cursor))));
            }
        }
    }

    // MenuFlyoutItem's default pointer/key invocation closes the entire menu
    // chain after Click. Preview in place and leave outside dismissal to WinUI.
    private sealed partial class ViewChoice : RadioMenuFlyoutItem
    {
        private readonly Func<bool> _choose;

        internal ViewChoice(Func<bool> choose)
        {
            _choose = choose;
            Click += (_, _) => Preview(); // Automation invocation.
        }

        private void Preview()
        {
            if (_choose()) IsChecked = true;
        }

        protected override void OnPointerPressed(PointerRoutedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                e.Handled = true;
            else
                base.OnPointerPressed(e);
        }

        protected override void OnTapped(TappedRoutedEventArgs e)
        {
            e.Handled = true;
            Focus(FocusState.Pointer);
            Preview();
        }

        protected override void OnKeyDown(KeyRoutedEventArgs e)
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space)
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown) Preview();
            }
            else base.OnKeyDown(e);
        }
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
        if (ShellLaunchService.CanOpenTerminal(path))
        {
            var terminal = CreateMenuItem("ExplorerMenu.Terminal", "\uE756");
            terminal.Click += (_, _) => { if (Current()) _ = RunAsync(() => ShellLaunchService.OpenTerminalAsync(path)); };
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
