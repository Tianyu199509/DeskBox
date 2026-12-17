using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using static DeskBox.Models.FileMenuPreferences;
using static DeskBox.Helpers.ShellContextMenuProxy;

namespace DeskBox.Controls;

internal static class FileMenuPresentation
{
    internal sealed record Command(string Key, string Glyph, Func<Task> Run);

    private static string Key(MenuFlyoutItemBase item) =>
        item.Tag switch
        {
            Command command => command.Key,
            ArchiveMenuPlan archive => archive.Key,
            string key => key,
            _ => ""
        };

    internal static void Arrange(MenuFlyout menu, FileItemMenuActions actions, IReadOnlyList<WidgetItem> selection)
    {
        var preferences = actions.Preferences ?? Normalize(null, null);
        var available = menu.Items.ToDictionary(Key);
        menu.Items.Clear();
        var tools = Toolbar.Where(available.ContainsKey).Select(id => (MenuFlyoutItem)available[id]).ToArray();
        var main = preferences.Ordered(available.Values.Where(row => Commands.Contains(Key(row))), Key, Main).ToList();
        var more = Submenu(actions.Localize("Widget.MoreSystemOperations"), "\uE712");
        foreach (var item in preferences.Ordered(available.Values, Key, More)) more.Items.Add(item);
        int systemIndex = more.Items.Count;
        if (available.TryGetValue("Widget.Menu.Classic", out var classic))
        {
            if (more.Items.Count > 0) more.Items.Add(new MenuFlyoutSeparator());
            more.Items.Add(classic);
        }

        bool query = actions.CanInvokeExtension is not null && selection.Count is > 0 and <= 32;
        bool below = false;
        if (Win32Helper.GetCursorPos(out var pt) &&
            Win32Helper.TryGetMonitorWorkArea(pt.X, pt.Y, out _, out var work))
        {
            double height = (36 * (main.Count + actions.AdditionalCommands.Count + 1 + (query ? 1 : 0) + (more.Items.Count > 0 ? 1 : 0)) +
                (preferences.Layout == List ? 36 * tools.Length : 56) + 40) * Win32Helper.GetDpiScaleForPoint(pt.X, pt.Y);
            below = work.Bottom - pt.Y < height && pt.Y - work.Top > work.Bottom - pt.Y;
        }

        void AddToolbar()
        {
            if (preferences.Layout == List)
            {
                foreach (var row in tools) menu.Items.Add(row);
                return;
            }
            var strip = CreateToolbar(tools, preferences.Layout, menu);
            var host = new MenuFlyoutItem
            {
                Style = (Style)Application.Current.Resources["FileMenuToolbarStyle"],
                Tag = strip
            };
            host.GettingFocus += (_, args) =>
            {
                if (args.NewFocusedElement == host && args.FocusState == FocusState.Keyboard &&
                    strip.Children.OfType<Button>().FirstOrDefault(b => b.IsEnabled) is { } first)
                    args.TrySetNewFocusedElement(first);
            };
            // The presenter may have already focused the host programmatically
            // before the first keyboard event, bypassing GettingFocus.
            host.PreviewKeyDown += (_, args) =>
            {
                if (!ReferenceEquals(args.OriginalSource, host) || args.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
                var enabled = strip.Children.OfType<Button>().Where(b => b.IsEnabled);
                bool first = (args.Key == VirtualKey.Right) != (host.FlowDirection == FlowDirection.RightToLeft);
                args.Handled = (first ? enabled.FirstOrDefault() : enabled.LastOrDefault())?.Focus(FocusState.Keyboard) == true;
            };
            menu.Items.Add(host);
        }

        if (!below)
        {
            AddToolbar();
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        menu.Items.Add(available["Widget.Open"]);
        foreach (var row in actions.AdditionalCommands) menu.Items.Add(row);
        bool separated = false;
        foreach (var row in main)
        {
            if (!separated && Key(row) is "Widget.Stack.Start" or "Widget.Stack.RemoveItem" or
                "Widget.MoveBackToDesktop" or "Common.Properties")
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                separated = true;
            }
            menu.Items.Add(row);
        }

        var divider = new MenuFlyoutSeparator();
        var apps = Submenu(actions.Localize("Widget.Menu.Apps"), "\uE74C");
        if (query || more.Items.Count > 0) menu.Items.Add(divider);
        if (query)
        {
            apps.Items.Add(new MenuFlyoutItem { Text = actions.Localize("Widget.Menu.Loading"), IsEnabled = false });
            menu.Items.Add(apps);
        }
        if (more.Items.Count > 0) menu.Items.Add(more);
        if (below)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            AddToolbar();
        }
        if (query)
            ConnectExtensions(menu, actions, preferences, selection, divider, apps, more, systemIndex,
                available.Values.OfType<MenuFlyoutSubItem>().FirstOrDefault(row =>
                    row.Tag is ArchiveMenuPlan plan && preferences.PlacementOf(plan.Key) != Hidden));
    }

    private static MenuFlyoutSubItem Submenu(string name, string glyph) =>
        new() { Text = name, Icon = new FontIcon { Glyph = glyph } };

    internal static Grid CreateToolbar(MenuFlyoutItem[] tools, string layout, MenuFlyout? menu)
    {
        var grid = new Grid { Margin = new Thickness(2, 2, 2, 0) };
        for (int i = 0; i < tools.Length; i++)
        {
            var row = tools[i];
            var command = (Command)row.Tag;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var content = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            var icon = new FontIcon { Glyph = command.Glyph, FontSize = 16 };
            if (row.IsEnabled && command.Key != "Widget.MoveToRecycleBin")
                icon.Style = (Style)Application.Current.Resources["FileMenuAccentIcon"];
            content.Children.Add(icon);
            if (layout != Icons)
                content.Children.Add(new TextBlock { Text = row.Text, FontSize = 12, MaxWidth = 84,
                    TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button
            {
                Content = content, IsEnabled = row.IsEnabled,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = layout == Icons ? 38 : 52, Padding = new Thickness(4, 7, 4, 6)
            };
            AutomationProperties.SetName(button, row.Text);
            ToolTipService.SetToolTip(button, (row.Text + "  " + row.KeyboardAcceleratorTextOverride).Trim());
            Grid.SetColumn(button, i);
            grid.Children.Add(button);
            if (menu is null) continue;
            button.Click += async (_, _) =>
            {
                try
                {
                    // Rename acquires the popover handoff before Closed fires.
                    var task = command.Run();
                    menu.Hide();
                    await task;
                }
                catch (Exception ex) { App.Log($"[FileMenu] {command.Key} failed: {ex.Message}"); }
            };
            button.PreviewKeyDown += (_, e) =>
            {
                if (e.Key is VirtualKey.Up or VirtualKey.Down)
                {
                    var rows = menu.Items.Where(r => r.IsEnabled && !ReferenceEquals(r.Tag, grid) && r is not MenuFlyoutSeparator);
                    var nextRow = e.Key == VirtualKey.Up ? rows.LastOrDefault() : rows.FirstOrDefault();
                    e.Handled = nextRow?.Focus(FocusState.Keyboard) == true;
                    return;
                }
                if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
                int delta = e.Key == VirtualKey.Left ? -1 : 1;
                if (button.FlowDirection == FlowDirection.RightToLeft) delta = -delta;
                for (int j = 1; j <= tools.Length; j++)
                {
                    int next = (Grid.GetColumn(button) + j * delta + tools.Length) % tools.Length;
                    if (grid.Children[next] is Button { IsEnabled: true } target && target.Focus(FocusState.Keyboard)) break;
                }
                e.Handled = true;
            };
        }
        return grid;
    }

    private static void ConnectExtensions(MenuFlyout menu, FileItemMenuActions actions, FileMenuPreferences prefs,
        IReadOnlyList<WidgetItem> selection, MenuFlyoutSeparator divider, MenuFlyoutSubItem apps,
        MenuFlyoutSubItem more, int systemIndex, MenuFlyoutSubItem? archiveMenu)
    {
        var lifetime = new CancellationTokenSource();
        CancellationToken token = lifetime.Token;
        ExtensionSession? active = null;
        menu.Closed += (_, _) =>
        {
            lifetime.Cancel();
            active?.Dispose();
            lifetime.Dispose();
        };
        menu.Opened += async (_, _) =>
        {
            try
            {
                string[] paths = selection.Select(item => StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(item.Path)).ToArray();
                var session = await QueryExtensionsAsync(paths, token);
                if (token.IsCancellationRequested)
                {
                    session?.Dispose();
                    return;
                }
                active = session;
                if (session is null) return;

                // Share the decoded image, never a parented XAML IconElement.
                // A child can supply a more specific bitmap than its application.
                MenuFlyoutItemBase Build(ExtensionCommand command, Task<BitmapImage?>? inherited = null)
                {
                    Task<BitmapImage?>? icon = command.Icon is { } bytes
                        ? DecodeIconAsync(menu.DispatcherQueue, bytes, inherited, token)
                        : inherited;
                    MenuFlyoutItemBase row;
                    if (command.Children.Count > 0)
                    {
                        var sub = new MenuFlyoutSubItem { Text = command.Label };
                        foreach (var child in command.Children) sub.Items.Add(Build(child, icon));
                        row = sub;
                    }
                    else
                    {
                        var leaf = new MenuFlyoutItem { Text = command.Label };
                        leaf.Click += async (_, _) =>
                        {
                            if (token.IsCancellationRequested || actions.CanInvokeExtension?.Invoke(selection) != true) return;
                            if (!paths.SequenceEqual(selection.Select(item =>
                                    StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(item.Path))) ||
                                !await session.InvokeAsync(command.Token))
                                actions.OnShellFailure?.Invoke();
                        };
                        row = leaf;
                    }
                    if (command.SystemGlyph is { } glyph)
                    {
                        var symbol = new FontIcon { Glyph = glyph };
                        if (command.Verb == "rotate270")
                        {
                            symbol.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
                            symbol.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = -1 };
                        }
                        SetIcon(row, symbol);
                    }
                    if (icon is not null) _ = SetIconAsync(row, icon, token);
                    return row;
                }

                var extensions = session.Items.Where(item => !item.IsSystem).ToList();
                if (archiveMenu?.Tag is ArchiveMenuPlan plan)
                {
                    foreach (var group in extensions.Where(item =>
                                 plan.Tool.MatchesExtension(item.Verb, item.Label)).ToArray())
                    {
                        if (group.Children.Count == 0) continue;
                        FileArchiveMenuBuilder.MergeExtension(archiveMenu, plan, group, child => Build(child));
                        if (group.Children.Count == 0) extensions.Remove(group);
                    }
                }
                foreach (var item in prefs.Ordered(extensions, item => item.Id, Main))
                    menu.Items.Insert(menu.Items.IndexOf(divider), Build(item));
                foreach (var item in prefs.Ordered(extensions, item => item.Id, Apps))
                    apps.Items.Add(Build(item));
                apps.Items.RemoveAt(0); // Keep the submenu alive while replacing the loading row.
                foreach (var item in session.Items.Where(item => item.IsSystem))
                {
                    if (systemIndex == 0 && more.Items.Count > 0)
                        more.Items.Insert(0, new MenuFlyoutSeparator());
                    more.Items.Insert(systemIndex++, Build(item));
                }
                if (more.Items.Count > 0 && !menu.Items.Contains(more))
                    menu.Items.Insert(menu.Items.IndexOf(apps) + 1, more);
            }
            catch (Exception ex) { App.Log($"[FileMenu] Extensions unavailable: {ex.Message}"); }
            finally
            {
                if (!token.IsCancellationRequested && (active is null || apps.Items.Count == 0))
                {
                    menu.Items.Remove(apps);
                    if (!menu.Items.Contains(more)) menu.Items.Remove(divider);
                }
            }
        };
    }

    private static async Task<BitmapImage?> DecodeIconAsync(Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        byte[] data, Task<BitmapImage?>? inherited, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested) return null;
            var image = await IconHelper.CreateBitmapImageAsync(dispatcher, data, 20);
            if (image is not null) return image;
        }
        catch (Exception ex) { App.Log($"[FileMenu] Cannot decode extension icon: {ex.Message}"); }
        return inherited is null ? null : await inherited;
    }

    private static async Task SetIconAsync(MenuFlyoutItemBase row, Task<BitmapImage?> icon, CancellationToken token)
    {
        var image = await icon;
        if (image is null || token.IsCancellationRequested) return;
        try { SetIcon(row, new ImageIcon { Source = image }); }
        catch (Exception ex) { App.Log($"[FileMenu] Cannot display extension icon: {ex.Message}"); }
    }

    private static void SetIcon(MenuFlyoutItemBase row, IconElement icon)
    {
        if (row is MenuFlyoutItem item) item.Icon = icon;
        if (row is MenuFlyoutSubItem sub) sub.Icon = icon;
    }
}
