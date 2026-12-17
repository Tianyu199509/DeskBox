using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

/// <summary>
/// The Open With app list handed to the menu builder. The entries ride in a
/// dedicated MenuFlyout opened beside the row; Dispose releases the live
/// Shell association handlers once the submenu round is over.
/// </summary>
public sealed record OpenWithMenuPayload(
    IReadOnlyList<MenuFlyoutItemBase> Items,
    Action Dispose);

/// <summary>
/// Host operations used by the shared file-item context menus.
/// The menu shape lives here; each surface only supplies its host-specific
/// actions and selection state.
/// </summary>
public sealed record FileItemMenuActions(
    Func<string, string> Localize,
    Func<WidgetItem, Task> OpenItemAsync,
    Func<bool, Task> CopySelectionToClipboardAsync,
    Func<WidgetItem, Task> RenameItemAsync,
    Action CopySelectedPathsToClipboard,
    Action<WidgetItem> ShowInExplorer,
    Action<WidgetItem> ShowProperties,
    Func<IReadOnlyList<WidgetItem>, Task> DeleteItemsAsync,
    Func<IReadOnlyList<WidgetItem>> GetSelectedItems,
    Func<bool>? CanMoveItemsBackToDesktop = null,
    Func<IReadOnlyList<WidgetItem>, Task>? MoveItemsBackToDesktopAsync = null,
    bool CanCreateManualStack = false,
    Action<IReadOnlyList<WidgetItem>>? CreateManualStack = null,
    Func<WidgetItem, bool>? CanRemoveFromStack = null,
    Action<WidgetItem>? RemoveFromStack = null,
    Action? ClearSelection = null,
    Func<WidgetItem, Task>? ShowSystemContextMenuAsync = null,
    Func<WidgetItem, bool>? CanRunAsAdministrator = null,
    Func<WidgetItem, Task>? RunAsAdministratorAsync = null,
    Func<WidgetItem, OpenWithMenuPayload?>? GetOpenWithMenuItems = null,
    Func<WidgetItem, bool>? CanExtractArchive = null,
    Func<WidgetItem, Task>? ExtractArchiveAsync = null,
    Func<IReadOnlyList<WidgetItem>, bool>? CanCompressSelection = null,
    Func<IReadOnlyList<WidgetItem>, ArchiveCompressionFormat, Task>? CompressSelectionAsync = null,
    Func<WidgetItem, Task>? CreateItemShortcutAsync = null,
    Func<Task>? EmptyRecycleBinAsync = null,
    Func<IDisposable?>? AcquireMenuCloseRenameHandoff = null,
    FileMenuPreferences? Preferences = null,
    Func<bool>? CanPasteFiles = null,
    Func<WidgetItem, Task>? PasteIntoFolderAsync = null,
    Func<IReadOnlyList<WidgetItem>, Task>? ShareAsync = null,
    Func<IReadOnlyList<WidgetItem>, bool>? CanInvokeExtension = null,
    Action? OnShellFailure = null)
{
    internal Func<ArchiveMenuPlan, ArchiveAction, IReadOnlyList<WidgetItem>, Task>? RunArchiveCommandAsync { get; init; }
    internal Func<Task>? OpenSelectionAsync { get; init; }
    internal IReadOnlyList<MenuFlyoutItemBase> AdditionalCommands { get; init; } = [];
}

/// <summary>
/// Build only applicable commands. FileMenuPresentation places them inside a
/// single MenuFlyout, preserving the native backdrop and submenu navigation.
/// </summary>
public static class FileItemMenuBuilder
{
    internal static string ArchiveGlyph => WindowsCompatibilityService.IsWindows11OrLater ? "\uF012" : "\uE7B8";

    // The editor and the live menu use the same Fluent glyphs.
    internal static string GlyphFor(string key, bool folder = false) => key switch
    {
        "Common.Cut" => "\uE8C6",
        "Common.Copy" => "\uE8C8",
        "Common.Paste" => "\uE77F",
        "Common.Rename" => "\uE8AC",
        "Widget.Menu.Share" => "\uE72D",
        "Widget.MoveToRecycleBin" or "Widget.EmptyRecycleBin" => "\uE74D",
        "Widget.Open" => folder ? "\uE8B7" : "\uE8A7",
        "Widget.OpenWith" => "\uE7AC",
        "Widget.ShowInExplorer" => "\uE8DA",
        "Widget.RunAsAdministrator" => "\uEA18",
        "Widget.CompressTo" or "Widget.CompressTo.Zip" or "Widget.CompressTo.Tar" or
            "Widget.ExtractAll" or "7z" or "RAR" => ArchiveGlyph,
        "Widget.Archive.Create" => "\uE710",
        "Widget.Archive.Separate" => "\uE8A9",
        "Widget.CopyPath" => "\uE71B",
        "Widget.CreateShortcut" => "\uE8E5",
        "Widget.Stack.Start" => "\uE8A9",
        "Widget.Stack.RemoveItem" => "\uE8BB",
        "Widget.MoveBackToDesktop" => "\uE7F4",
        "Common.Properties" => "\uE90F",
        "Widget.MoreSystemOperations" or "Widget.Menu.Classic" => "\uE712",
        _ => "\uE74C"
    };

    public static MenuFlyout CreateItemFlyout(
        WidgetItem item,
        FileItemMenuActions actions)
    {
        var flyout = CreateMenu();

        NamespaceShortcutKind namespaceKind =
            NamespaceShortcutHelper.ResolveKind(item);
        bool isNamespaceShortcut = namespaceKind != NamespaceShortcutKind.None;

        AddOpenRow(flyout, item, actions);
        AddOpenWithRow(flyout, item, actions);

        if (!isNamespaceShortcut)
        {
            AddShowInExplorerRow(flyout, item, actions);
        }

        if (actions.CanRunAsAdministrator?.Invoke(item) == true &&
            actions.RunAsAdministratorAsync is not null)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.RunAsAdministrator",
                null,
                async () => await actions.RunAsAdministratorAsync!(item)));
        }

        if (namespaceKind == NamespaceShortcutKind.RecycleBin &&
            actions.EmptyRecycleBinAsync is not null)
        {
            AddEmptyRecycleBinRow(flyout, actions);
        }

        if (!isNamespaceShortcut)
        {
            if (!FileArchiveMenuBuilder.TryAdd(flyout, actions, [item]))
            {
                if (actions.CanExtractArchive?.Invoke(item) == true && actions.ExtractArchiveAsync is not null)
                {
                    flyout.Items.Add(CreateRow(
                        actions, "Widget.ExtractAll", null, () => actions.ExtractArchiveAsync(item)));
                }
                AddCompressToZipRow(flyout, actions);
            }
        }

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.CopyPath",
            "Ctrl+Shift+C",
            () =>
            {
                actions.CopySelectedPathsToClipboard();
                return Task.CompletedTask;
            }));

        AddCutCopyRows(flyout, actions);

        AddCreateShortcutRow(flyout, item, actions);
        AddDeleteRow(flyout, actions);
        AddRenameRow(flyout, item, actions);

        if (actions.CanRemoveFromStack?.Invoke(item) == true && actions.RemoveFromStack is not null)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.Stack.RemoveItem",
                null,
                () =>
                {
                    actions.RemoveFromStack(item);
                    return Task.CompletedTask;
                }));
        }

        if (actions.CanMoveItemsBackToDesktop?.Invoke() == true && actions.MoveItemsBackToDesktopAsync is not null)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.MoveBackToDesktop",
                null,
                async () => await actions.MoveItemsBackToDesktopAsync(
                    actions.GetSelectedItems())));
        }

        flyout.Items.Add(CreateRow(
            actions,
            "Common.Properties",
            "Alt+Enter",
            () =>
            {
                actions.ShowProperties(item);
                return Task.CompletedTask;
            }));

        AddShowMoreOptionsRow(flyout, item, actions);

        AddContextActions(flyout, actions, [item], isNamespaceShortcut);
        return flyout;
    }

    public static MenuFlyout CreateMultiSelectionFlyout(
        FileItemMenuActions actions)
    {
        var flyout = CreateMenu();

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.Open",
            null,
            async () =>
            {
                if (actions.OpenSelectionAsync is not null)
                {
                    await actions.OpenSelectionAsync();
                    return;
                }

                foreach (WidgetItem item in actions.GetSelectedItems())
                {
                    await actions.OpenItemAsync(item);
                }
            }));

        AddCutCopyRows(flyout, actions);
        AddDeleteRow(flyout, actions);

        if (!FileArchiveMenuBuilder.TryAdd(flyout, actions, actions.GetSelectedItems().ToArray()))
            AddCompressToZipRow(flyout, actions);

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.CopyPath",
            "Ctrl+Shift+C",
            () =>
            {
                actions.CopySelectedPathsToClipboard();
                return Task.CompletedTask;
            }));

        if (actions.CanCreateManualStack && actions.CreateManualStack is not null)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.Stack.Start",
                null,
                () =>
                {
                    actions.CreateManualStack(actions.GetSelectedItems());
                    actions.ClearSelection?.Invoke();
                    return Task.CompletedTask;
                }));
        }

        if (actions.CanMoveItemsBackToDesktop?.Invoke() == true && actions.MoveItemsBackToDesktopAsync is not null)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.MoveBackToDesktop",
                null,
                async () => await actions.MoveItemsBackToDesktopAsync(
                    actions.GetSelectedItems())));
        }

        AddContextActions(flyout, actions, actions.GetSelectedItems().ToArray(), false);
        return flyout;
    }

    private static void AddContextActions(MenuFlyout flyout, FileItemMenuActions actions,
        IReadOnlyList<WidgetItem> selection, bool isNamespaceShortcut)
    {
        bool realItems = !isNamespaceShortcut && selection.Count > 0 &&
            selection.All(item => item is not WidgetStackItem && !string.IsNullOrEmpty(item.Path) &&
                NamespaceShortcutHelper.ResolveKind(item) == NamespaceShortcutKind.None);
        if (realItems && selection is [{ IsFolder: true, IsShortcut: false } folder] &&
            actions.PasteIntoFolderAsync is { } paste)
        {
            var row = CreateRow(actions, "Common.Paste", "Ctrl+V", () => paste(folder));
            row.IsEnabled = actions.CanPasteFiles?.Invoke() == true;
            flyout.Items.Add(row);
        }
        // The Shell enumerates wildcard file verbs on .lnk/.url as well.
        // Keep a shortcut selection on the built-in commands and the classic escape.
        bool directItems = realItems && !selection.Any(item =>
            item.IsShortcut || (!item.IsFolder && ShortcutHelper.IsShortcutPath(item.Path)));
        if (directItems && selection.All(item => !item.IsFolder) && actions.ShareAsync is { } share)
        {
            flyout.Items.Add(CreateRow(actions, "Widget.Menu.Share", null, () => share(selection)));
        }
        FileMenuPresentation.Arrange(flyout, actions, directItems ? selection : []);
    }

    private static void AddCutCopyRows(
        MenuFlyout flyout,
        FileItemMenuActions actions)
    {
        flyout.Items.Add(CreateRow(
            actions,
            "Common.Cut",
            "Ctrl+X",
            async () => await actions.CopySelectionToClipboardAsync(true)));

        flyout.Items.Add(CreateRow(
            actions,
            "Common.Copy",
            "Ctrl+C",
            async () => await actions.CopySelectionToClipboardAsync(false)));
    }

    private static void AddDeleteRow(
        MenuFlyout flyout,
        FileItemMenuActions actions)
    {
        flyout.Items.Add(CreateRow(
            actions,
            "Widget.MoveToRecycleBin",
            "Delete",
            async () => await actions.DeleteItemsAsync(
                actions.GetSelectedItems())));
    }

    private static void AddCreateShortcutRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        if (actions.CreateItemShortcutAsync is null)
        {
            return;
        }

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.CreateShortcut",
            null,
            async () => await actions.CreateItemShortcutAsync!(item)));
    }

    private static void AddRenameRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        bool startRenameWhenClosed = false;
        IDisposable? renameHandoff = null;

        MenuFlyoutItem row = CreateRow(
            actions,
            "Common.Rename",
            "F2",
            () =>
            {
                startRenameWhenClosed = true;
                renameHandoff ??= actions.AcquireMenuCloseRenameHandoff?.Invoke();
                return Task.CompletedTask;
            });

        flyout.Closed += (_, _) =>
        {
            if (!startRenameWhenClosed)
            {
                renameHandoff?.Dispose();
                renameHandoff = null;
                return;
            }

            startRenameWhenClosed = false;
            IDisposable? heldHandoff = renameHandoff;
            renameHandoff = null;
            DispatcherQueue? dq = DispatcherQueue.GetForCurrentThread();
            if (dq is not null &&
                dq.TryEnqueue(async () =>
                {
                    try
                    {
                        await actions.RenameItemAsync(item);
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[FileItemMenu] Deferred rename failed: {ex}");
                    }
                    finally
                    {
                        heldHandoff?.Dispose();
                    }
                }))
            {
                return;
            }

            heldHandoff?.Dispose();
        };

        flyout.Items.Add(row);
    }

    private static void AddOpenRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        var open = CreateRow(
            actions,
            "Widget.Open",
            "Enter",
            async () => await actions.OpenItemAsync(item));
        if (item.Icon is { } image) open.Icon = new ImageIcon { Source = image };
        else if (item.IsFolder) open.Icon = new FontIcon { Glyph = GlyphFor("Widget.Open", folder: true) };
        flyout.Items.Add(open);
    }

    private static void AddShowInExplorerRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        flyout.Items.Add(CreateRow(
            actions,
            "Widget.ShowInExplorer",
            null,
            () =>
            {
                actions.ShowInExplorer(item);
                return Task.CompletedTask;
            }));
    }

    /// <summary>
    /// Empty Recycle Bin for the bin's namespace shortcut — the target
    /// desktop icon's own verb, kept in its native slot right after the
    /// open family. Native grays the verb for an empty bin; the state is read
    /// synchronously in memory from <see cref="RecycleBinEmptyStateCache"/>
    /// BEFORE <c>ShowAt</c> (never calling <c>SHQueryRecycleBinW</c> on the UI
    /// STA thread and never mutating <c>MenuFlyoutItem.IsEnabled</c> while the
    /// popup window bridge is open or closing). When the cache is still cold,
    /// the row stays enabled and the click path re-checks off the UI thread.
    /// </summary>
    private static void AddEmptyRecycleBinRow(
        MenuFlyout flyout,
        FileItemMenuActions actions)
    {
        RecycleBinEmptyStateCache.Shared.EnsureWarm(
            DispatcherQueue.GetForCurrentThread());
        bool disableRow =
            RecycleBinEmptyStateCache.Shared.TryGetKnownEmptyState(out bool isEmpty) &&
            isEmpty;

        MenuFlyoutItem row = CreateRow(
            actions,
            "Widget.EmptyRecycleBin",
            null,
            async () => await actions.EmptyRecycleBinAsync!());
        row.IsEnabled = !disableRow;
        flyout.Items.Add(row);
    }

    private static void AddOpenWithRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        if (actions.GetOpenWithMenuItems is null ||
            actions.Preferences?.PlacementOf("Widget.OpenWith") == FileMenuPreferences.Hidden)
        {
            return;
        }

        OpenWithMenuPayload? payload;
        try
        {
            payload = actions.GetOpenWithMenuItems(item);
        }
        catch
        {
            payload = null;
        }

        if (payload is null || payload.Items.Count == 0)
        {
            return;
        }

        AddSubmenuRow(
            flyout,
            actions,
            "Widget.OpenWith",
            payload.Items,
            payload.Dispose);
    }

    /// <summary>
    /// A row with a native MenuFlyoutSubItem submenu: the platform draws the
    /// chevron, opens on hover with its own timing, and dismisses the whole
    /// menu round on selection. The retired two-window flyout shape needed
    /// a container-wrapper hack, a chevron resource hack, and a manual
    /// hover debounce here — all gone with the migration.
    /// </summary>
    private static void AddSubmenuRow(
        MenuFlyout flyout,
        FileItemMenuActions actions,
        string localizationKey,
        IReadOnlyList<MenuFlyoutItemBase> submenuItems,
        Action? submenuClosed = null)
    {
        var row = new MenuFlyoutSubItem
        {
            Tag = localizationKey,
            Text = actions.Localize(localizationKey),
            Icon = new FontIcon { Glyph = GlyphFor(localizationKey) }
        };

        foreach (MenuFlyoutItemBase entry in submenuItems)
        {
            row.Items.Add(entry);
        }

        if (submenuClosed is not null)
        {
            flyout.Closed += (_, _) => submenuClosed();
        }

        flyout.Items.Add(row);
    }

    private static MenuFlyout CreateMenu() => new()
    {
        // Grid widgets are small windows; the default root-bounds
        // constraint shoves the menu far away when the item sits near the
        // widget edge. Like the native Shell menu, only the monitor bounds
        // should matter (flip at screen edges, glued to the click point).
        ShouldConstrainToRootBounds = false
    };

    private static void AddCompressToZipRow(
        MenuFlyout flyout,
        FileItemMenuActions actions)
    {
        if (actions.CanCompressSelection?.Invoke(
                actions.GetSelectedItems()) != true ||
            actions.CompressSelectionAsync is null)
        {
            return;
        }

        var zipItem = new MenuFlyoutItem
        {
            Text = actions.Localize("Widget.CompressTo.Zip"),
            Icon = new FontIcon { Glyph = ArchiveGlyph }
        };
        zipItem.Click += async (_, _) =>
        {
            await actions.CompressSelectionAsync(
                actions.GetSelectedItems(),
                ArchiveCompressionFormat.Zip);
        };

        var tarItem = new MenuFlyoutItem
        {
            Text = actions.Localize("Widget.CompressTo.Tar"),
            Icon = new FontIcon { Glyph = ArchiveGlyph }
        };
        tarItem.Click += async (_, _) =>
        {
            await actions.CompressSelectionAsync(
                actions.GetSelectedItems(),
                ArchiveCompressionFormat.Tar);
        };

        AddSubmenuRow(
            flyout,
            actions,
            "Widget.CompressTo",
            [zipItem, tarItem]);
    }

    private static void AddShowMoreOptionsRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        if (actions.ShowSystemContextMenuAsync is null)
        {
            return;
        }

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.Menu.Classic",
            "Shift + " + actions.Localize("Widget.Menu.RightClick"),
            async () => await actions.ShowSystemContextMenuAsync(item)));
    }

    private static MenuFlyoutItem CreateRow(
        FileItemMenuActions actions,
        string localizationKey,
        string? acceleratorText,
        Func<Task> onClick)
    {
        string glyph = GlyphFor(localizationKey);
        var row = new MenuFlyoutItem
        {
            Tag = new FileMenuPresentation.Command(localizationKey, glyph, onClick),
            Text = actions.Localize(localizationKey),
            Icon = new FontIcon { Glyph = glyph }
        };
        if (!string.IsNullOrEmpty(acceleratorText))
        {
            row.KeyboardAcceleratorTextOverride = acceleratorText;
        }

        // MenuFlyout closes itself on selection; the retired strip-plus-rows
        // rows needed an explicit Hide on every command.
        row.Click += async (_, _) =>
        {
            try
            {
                await onClick();
            }
            catch (Exception ex)
            {
                App.Log($"[FileItemMenu] Menu action '{localizationKey}' failed: {ex}");
            }
        };
        return row;
    }
}
