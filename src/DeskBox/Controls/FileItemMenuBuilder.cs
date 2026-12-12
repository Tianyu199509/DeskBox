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
    Func<string, string, MenuFlyoutItem> CreateMenuItem,
    Func<string, string> Localize,
    Func<WidgetItem, Task> OpenItemAsync,
    Func<bool, Task> CopySelectionToClipboardAsync,
    Func<WidgetItem, Task> RenameItemAsync,
    Action CopySelectedPathsToClipboard,
    Action<WidgetItem> ShowInExplorer,
    Action<WidgetItem> ShowProperties,
    Func<bool> CanMoveItemsBackToDesktop,
    Func<IReadOnlyList<WidgetItem>, Task> MoveItemsBackToDesktopAsync,
    Func<IReadOnlyList<WidgetItem>, Task> DeleteItemsAsync,
    Func<IReadOnlyList<WidgetItem>> GetSelectedItems,
    bool CanCreateManualStack,
    Action<IReadOnlyList<WidgetItem>> CreateManualStack,
    Func<WidgetItem, bool> CanRemoveFromStack,
    Action<WidgetItem> RemoveFromStack,
    Action ClearSelection,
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
    Action? OnShellFailure = null);

/// <summary>
/// Build only applicable commands. FileMenuPresentation places them inside a
/// single MenuFlyout, preserving the native backdrop and submenu navigation.
/// </summary>
public static class FileItemMenuBuilder
{
    internal static string ArchiveGlyph => WindowsCompatibilityService.IsWindows11OrLater ? "\uF012" : "\uE7B8";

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
                "\uE7EF",
                null,
                async () => await actions.RunAsAdministratorAsync!(item)));
        }

        if (actions.CanExtractArchive?.Invoke(item) == true &&
            actions.ExtractArchiveAsync is not null)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.ExtractAll",
                ArchiveGlyph,
                null,
                async () => await actions.ExtractArchiveAsync!(item)));
        }

        if (namespaceKind == NamespaceShortcutKind.RecycleBin &&
            actions.EmptyRecycleBinAsync is not null)
        {
            AddEmptyRecycleBinRow(flyout, actions);
        }

        if (!isNamespaceShortcut)
        {
            AddCompressToZipRow(flyout, actions);
        }

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.CopyPath",
            "\uE8C8",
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

        if (actions.CanRemoveFromStack(item))
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.Stack.RemoveItem",
                "\uE8FB",
                null,
                () =>
                {
                    actions.RemoveFromStack(item);
                    return Task.CompletedTask;
                }));
        }

        if (actions.CanMoveItemsBackToDesktop())
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.MoveBackToDesktop",
                "\uE74A",
                null,
                async () => await actions.MoveItemsBackToDesktopAsync(
                    actions.GetSelectedItems())));
        }

        flyout.Items.Add(CreateRow(
            actions,
            "Common.Properties",
            "\uE946",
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
            "\uE8E5",
            null,
            async () =>
            {
                foreach (WidgetItem item in actions.GetSelectedItems())
                {
                    await actions.OpenItemAsync(item);
                }
            }));

        AddCutCopyRows(flyout, actions);
        AddDeleteRow(flyout, actions);

        AddCompressToZipRow(flyout, actions);

        flyout.Items.Add(CreateRow(
            actions,
            "Widget.CopyPath",
            "\uE8C8",
            "Ctrl+Shift+C",
            () =>
            {
                actions.CopySelectedPathsToClipboard();
                return Task.CompletedTask;
            }));

        if (actions.CanCreateManualStack)
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.Stack.Start",
                "\uE8B7",
                null,
                () =>
                {
                    actions.CreateManualStack(actions.GetSelectedItems());
                    actions.ClearSelection();
                    return Task.CompletedTask;
                }));
        }

        if (actions.CanMoveItemsBackToDesktop())
        {
            flyout.Items.Add(CreateRow(
                actions,
                "Widget.MoveBackToDesktop",
                "\uE74A",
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
            var row = CreateRow(actions, "Common.Paste", "\uE77F", "Ctrl+V", () => paste(folder));
            row.IsEnabled = actions.CanPasteFiles?.Invoke() == true;
            flyout.Items.Add(row);
        }
        if (realItems && selection.All(item => !item.IsFolder) && actions.ShareAsync is { } share)
        {
            flyout.Items.Add(CreateRow(actions, "Widget.Menu.Share", "\uE72D", null, () => share(selection)));
        }
        FileMenuPresentation.Arrange(flyout, actions, realItems ? selection : []);
    }

    private static void AddCutCopyRows(
        MenuFlyout flyout,
        FileItemMenuActions actions)
    {
        flyout.Items.Add(CreateRow(
            actions,
            "Common.Cut",
            "\uE8C6",
            "Ctrl+X",
            async () => await actions.CopySelectionToClipboardAsync(true)));

        flyout.Items.Add(CreateRow(
            actions,
            "Common.Copy",
            "\uE8C8",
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
            "\uE74D",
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
            "\uE71B",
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
            "\uE8AC",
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
        flyout.Items.Add(CreateRow(
            actions,
            "Widget.Open",
            item.IsFolder ? "\uE8B7" : "\uE8E5",
            "Enter",
            async () => await actions.OpenItemAsync(item)));
    }

    private static void AddShowInExplorerRow(
        MenuFlyout flyout,
        WidgetItem item,
        FileItemMenuActions actions)
    {
        flyout.Items.Add(CreateRow(
            actions,
            "Widget.ShowInExplorer",
            "\uE838",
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
            "\uE74D",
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
        if (actions.GetOpenWithMenuItems is null)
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
            "\uE8AF",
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
        string glyph,
        IReadOnlyList<MenuFlyoutItemBase> submenuItems,
        Action? submenuClosed = null)
    {
        var row = new MenuFlyoutSubItem
        {
            Tag = localizationKey,
            Text = actions.Localize(localizationKey),
            Icon = new FontIcon { Glyph = glyph }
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

        // 7z needs the LZMA SDK (no BCL writer) — registered as batch debt
        // pending a go; the native format dialog has no public API.
        AddSubmenuRow(
            flyout,
            actions,
            "Widget.CompressTo",
            ArchiveGlyph,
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
            "\uE712",
            "Shift + " + actions.Localize("Widget.Menu.RightClick"),
            async () => await actions.ShowSystemContextMenuAsync(item)));
    }

    private static MenuFlyoutItem CreateRow(
        FileItemMenuActions actions,
        string localizationKey,
        string glyph,
        string? acceleratorText,
        Func<Task> onClick)
    {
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
