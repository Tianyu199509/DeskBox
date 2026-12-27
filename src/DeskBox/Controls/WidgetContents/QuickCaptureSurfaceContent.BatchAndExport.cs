using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private void QuickCaptureItem_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_isDisposed || !Win32Helper.IsKeyPressed(VirtualKey.Menu))
        {
            return;
        }

        if (sender is Border { DataContext: QuickCaptureItemViewModel item })
        {
            e.Handled = true;
            string itemId = item.Id;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isDisposed)
                {
                    App.Current?.OpenQuickCapturePopoutWindow(itemId, startAlwaysOnTop: true);
                }
            });
        }
    }

    private async void DetailPopoutButton_Click(object sender, RoutedEventArgs e)
    {
        await FlushPendingDetailSaveAsync();
        if (_detailItem is { } item)
        {
            App.Current?.OpenQuickCapturePopoutWindow(
                item.Id,
                startAlwaysOnTop: Win32Helper.IsKeyPressed(VirtualKey.Shift));
        }
    }

    private async void DetailMoreButton_Click(object sender, RoutedEventArgs e)
    {
        await FlushPendingDetailSaveAsync();
        if (_detailItem is not { } item)
        {
            MenuFlyout globalFlyout = CreateMirrorOnlyContextFlyout();
            globalFlyout.ShowAt(DetailMoreButton);
            return;
        }

        MenuFlyout flyout = CreateRichItemOrBatchContextFlyout([item], primaryItem: item, includeBasicActions: false);
        flyout.ShowAt(DetailMoreButton);
    }

    private MenuFlyout CreateMirrorOnlyContextFlyout()
    {
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = false };
        flyout.Items.Add(CreateMirrorFolderSubmenu(flyout));
        return flyout;
    }

    private IReadOnlyList<QuickCaptureItemViewModel> ResolveRightTappedTargetItems(
        QuickCaptureItemViewModel clickedItem)
    {
        IReadOnlyList<QuickCaptureItemViewModel> selected = GetSelectedQuickCaptureItemsInVisibleOrder();
        if (selected.Count > 1 &&
            selected.Any(candidate => string.Equals(candidate.Id, clickedItem.Id, StringComparison.Ordinal)))
        {
            return selected;
        }

        ItemsList.SelectedItems.Clear();
        ItemsList.SelectedItem = clickedItem;
        return [clickedItem];
    }

    private MenuFlyout CreateRichItemOrBatchContextFlyout(
        IReadOnlyList<QuickCaptureItemViewModel> targetItems,
        QuickCaptureItemViewModel primaryItem,
        bool includeBasicActions = true)
    {
        var flyout = new MenuFlyout
        {
            ShouldConstrainToRootBounds = false
        };

        bool isBatch = targetItems.Count > 1;

        if (!isBatch)
        {
            ContentActionBar.Command(flyout, T(primaryItem.FullPreview ? "Content.LessText" : "Content.MoreText"), () =>
            {
                primaryItem.FullPreview = !primaryItem.FullPreview;
                RefreshItemMaterialSurfaces();
            });
        }
        if (includeBasicActions)
        {
            if (!isBatch)
            {
                var editItem = CreateContextMenuItem("QuickCapture.Edit", "\uE70F");
                AttachDeferredContextFlyoutAction(flyout, editItem, async () =>
                {
                    await OpenDetailAfterSavingAsync(primaryItem);
                    if (_detailItem is not null)
                    {
                        BeginDetailEditing();
                    }
                });
                flyout.Items.Add(editItem);
            }

            if (!isBatch)
            {
                var popoutItem = CreateContextMenuItem("QuickCapture.Popout", "\uE8A7");
                AttachDeferredContextFlyoutAction(flyout, popoutItem, () =>
                {
                    App.Current?.OpenQuickCapturePopoutWindow(primaryItem.Id, startAlwaysOnTop: false);
                    return Task.CompletedTask;
                });
                flyout.Items.Add(popoutItem);

                var stickyTopItem = CreateContextMenuItem("QuickCapture.PinOnTop", "\uE77A");
                AttachDeferredContextFlyoutAction(flyout, stickyTopItem, () =>
                {
                    App.Current?.OpenQuickCapturePopoutWindow(primaryItem.Id, startAlwaysOnTop: true);
                    return Task.CompletedTask;
                });
                flyout.Items.Add(stickyTopItem);
            }

            bool allPinned = targetItems.All(entry => entry.IsPinned);
            var pinItem = new MenuFlyoutItem
            {
                Text = T(allPinned ? "QuickCapture.Unpin" : "QuickCapture.Pin"),
                Icon = new FontIcon { Glyph = "\uE718" }
            };
            pinItem.Click += async (_, _) =>
            {
                flyout.Hide();
                if (!isBatch)
                {
                    await ToggleItemPinnedWithFeedbackAsync(primaryItem);
                }
                else
                {
                    int changed = await ViewModel.SetPinnedAsync(
                        targetItems.Select(entry => entry.Id),
                        !allPinned);
                    if (changed > 0)
                    {
                        RaiseFeedback(
                            T(!allPinned ? "QuickCapture.PinnedSuccess" : "QuickCapture.UnpinnedSuccess"),
                            WidgetFeedbackSeverity.Success,
                            "quick-batch-pin");
                    }
                }
            };
            flyout.Items.Add(pinItem);

            var copyItem = new MenuFlyoutItem
            {
                Text = isBatch
                    ? _localizationService.Format("QuickCapture.CopySelected", targetItems.Count)
                    : T("Common.Copy"),
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };
            copyItem.Click += async (_, _) =>
            {
                flyout.Hide();
                if (isBatch)
                {
                    await CopySelectedQuickCaptureItemsAsync();
                }
                else
                {
                    await CopyItemWithFeedbackAsync(primaryItem);
                }
            };
            flyout.Items.Add(copyItem);

            flyout.Items.Add(isBatch
                ? CreateBatchAppearanceContextSubmenu(targetItems, flyout)
                : CreateAppearanceContextSubmenu(primaryItem, flyout));
            flyout.Items.Add(new MenuFlyoutSeparator());
        }
        else
        {
            var stickyTopItem = CreateContextMenuItem("QuickCapture.PinOnTop", "\uE77A");
            AttachDeferredContextFlyoutAction(flyout, stickyTopItem, () =>
            {
                App.Current?.OpenQuickCapturePopoutWindow(primaryItem.Id, startAlwaysOnTop: true);
                return Task.CompletedTask;
            });
            flyout.Items.Add(stickyTopItem);
        }

        // Convert to Todo
        var convertTodoItem = CreateContextMenuItem("QuickCapture.ConvertToTodo", "\uE73A");
        convertTodoItem.Click += async (_, _) =>
        {
            flyout.Hide();
            await ConvertItemsToTodoWithFeedbackAsync(targetItems);
        };
        flyout.Items.Add(convertTodoItem);
        if (!isBatch)
        {
            var suggest = CreateContextMenuItem("Content.Extract", "\uE945");
            AttachDeferredContextFlyoutAction(flyout, suggest, () => PrepareActionSuggestionsAsync(primaryItem));
            flyout.Items.Add(suggest);
        }

        // Save to File Widget
        flyout.Items.Add(CreateSaveToFileWidgetSubmenu(targetItems, flyout));

        // Export .md
        var exportMdItem = CreateContextMenuItem("QuickCapture.ExportMarkdown", "\uEDE1");
        AttachDeferredContextFlyoutAction(
            flyout,
            exportMdItem,
            () => ExportItemsAsMarkdownWithPickerAsync(targetItems));
        flyout.Items.Add(exportMdItem);

        // Merge notes (2+ selected)
        if (targetItems.Count >= 2)
        {
            var mergeItem = CreateContextMenuItem("QuickCapture.MergeNotes", "\uEA3C");
            mergeItem.Click += async (_, _) =>
            {
                flyout.Hide();
                await MergeSelectedNotesWithFeedbackAsync(targetItems);
            };
            flyout.Items.Add(mergeItem);
        }

        // Archive / Unarchive
        bool allArchived = targetItems.All(entry => entry.IsArchived);
        var archiveItem = CreateContextMenuItem(
            allArchived ? "QuickCapture.Unarchive" : "QuickCapture.Archive",
            allArchived ? "\uE777" : "\uE7B8");
        archiveItem.Click += (_, _) =>
        {
            flyout.Hide();
            if (!allArchived && targetItems.Any(item => item.IsPinned))
            {
                var hint = new TextBlock { Text = T("Content.ArchivePinned"), TextWrapping = TextWrapping.Wrap };
                var prompt = new ContentChoicePanel(ResponsiveContentGrid, hint, T("QuickCapture.Archive"), T("Common.Cancel"));
                var confirm = new Button { Content = T("QuickCapture.Archive") };
                confirm.Click += (_, _) =>
                {
                    prompt.Hide();
                    _ = RunAsync(() => SetItemsArchivedWithFeedbackAsync(targetItems, true));
                };
                prompt.Present(confirm);
            }
            else _ = RunAsync(() => SetItemsArchivedWithFeedbackAsync(targetItems, !allArchived));
        };
        flyout.Items.Add(archiveItem);

        flyout.Items.Add(CreateMirrorFolderSubmenu(flyout, targetItems.Count == 1 ? targetItems[0] : null));

        if (includeBasicActions)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = CreateContextMenuItem("Common.Delete", "\uE74D");
            deleteItem.Click += async (_, _) =>
            {
                flyout.Hide();
                if (isBatch)
                {
                    await DeleteSelectedQuickCaptureItemsAsync(targetItems);
                }
                else
                {
                    await DeleteQuickCaptureItemAsync(primaryItem);
                }
            };
            flyout.Items.Add(deleteItem);
        }

        return flyout;
    }

    private MenuFlyoutSubItem CreateBatchAppearanceContextSubmenu(
        IReadOnlyList<QuickCaptureItemViewModel> items,
        MenuFlyout owner)
    {
        var submenu = new MenuFlyoutSubItem
        {
            Text = T("QuickCapture.Detail.Appearance"),
            Icon = new FontIcon { Glyph = "\uE790" }
        };

        foreach ((QuickCaptureAppearancePreset preset, string textKey) in new[]
                 {
                     (QuickCaptureAppearancePreset.Default, "QuickCapture.Material.Default"),
                     (QuickCaptureAppearancePreset.Paper, "QuickCapture.Material.Paper"),
                     (QuickCaptureAppearancePreset.StickyYellow, "QuickCapture.Material.Yellow"),
                     (QuickCaptureAppearancePreset.Rose, "QuickCapture.Material.Rose"),
                     (QuickCaptureAppearancePreset.Mint, "QuickCapture.Material.Mint"),
                     (QuickCaptureAppearancePreset.MistBlue, "QuickCapture.Material.Blue")
                 })
        {
            var appearanceItem = new ToggleMenuFlyoutItem
            {
                Text = T(textKey),
                IsChecked = items.All(candidate => candidate.AppearancePreset == preset)
            };
            appearanceItem.Click += async (_, _) =>
            {
                owner.Hide();
                int updated = await ViewModel.SetAppearanceAsync(
                    items.Select(candidate => candidate.Id),
                    preset);
                if (updated > 0)
                {
                    await ViewModel.RefreshItemsAsync();
                }
            };
            submenu.Items.Add(appearanceItem);
        }

        return submenu;
    }

    private MenuFlyoutItemBase CreateSaveToFileWidgetSubmenu(
        IReadOnlyList<QuickCaptureItemViewModel> targetItems,
        MenuFlyout owner)
    {
        WidgetManager? wm = App.Current?.WidgetManager;
        IReadOnlyList<QuickCaptureFileWidgetTarget> targets =
            wm?.GetQuickCaptureFileWidgetTargets() ?? [];
        if (targets.Count == 0)
        {
            return new MenuFlyoutItem
            {
                Text = T("QuickCapture.NoFileWidgetTargets"),
                Icon = new FontIcon { Glyph = "\uE8B7" },
                IsEnabled = false
            };
        }

        var submenu = new MenuFlyoutSubItem
        {
            Text = T("QuickCapture.SaveToFileWidget"),
            Icon = new FontIcon { Glyph = "\uE8B7" }
        };

        QuickCaptureFileWidgetTarget? lastTarget = wm?.GetLastQuickCaptureFileWidgetTarget();
        if (lastTarget is not null)
        {
            var quickLast = new MenuFlyoutItem
            {
                Text = _localizationService.Format("QuickCapture.SaveToLastFileWidget", lastTarget.Name),
                Icon = new FontIcon { Glyph = "\uE8F1" }
            };
            string lastId = lastTarget.WidgetId;
            quickLast.Click += async (_, _) =>
            {
                owner.Hide();
                await SaveItemsToFileWidgetWithFeedbackAsync(targetItems, lastId);
            };
            submenu.Items.Add(quickLast);
            submenu.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (QuickCaptureFileWidgetTarget target in targets)
        {
            var targetMenuItem = new MenuFlyoutItem
            {
                Text = target.Name,
                Icon = new FontIcon { Glyph = "\uE8B7" }
            };
            string targetId = target.WidgetId;
            targetMenuItem.Click += async (_, _) =>
            {
                owner.Hide();
                await SaveItemsToFileWidgetWithFeedbackAsync(targetItems, targetId);
            };
            submenu.Items.Add(targetMenuItem);
        }

        return submenu;
    }

    private QuickCaptureMarkdownMirrorService? LocalMarkdownDirectory => App.Current?.QuickCaptureMirrorService;

    private MenuFlyoutSubItem CreateMirrorFolderSubmenu(
        MenuFlyout owner, QuickCaptureItemViewModel? selected = null)
    {
        var submenu = new MenuFlyoutSubItem
        {
            Text = T("QuickCapture.MirrorFolderMenu"),
            Icon = new FontIcon { Glyph = "\uE8F4" }
        };

        string? activePath = ViewModel.MirrorFolderPath;
        if (!string.IsNullOrWhiteSpace(activePath))
        {
            var currentInfo = new MenuFlyoutItem
            {
                Text = _localizationService.Format(
                    "QuickCapture.MirrorFolderActiveFormat",
                    Path.GetFileName(activePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))),
                IsEnabled = false
            };
            submenu.Items.Add(currentInfo);
            if (LocalMarkdownDirectory?.LastExport is { } status &&
                string.Equals(status.Folder, activePath, StringComparison.OrdinalIgnoreCase))
            {
                var label = status.Succeeded
                    ? T("Content.LastExport") + " · " + status.At.ToLocalTime().ToString("g")
                    : T("Content.ExportIssue");
                submenu.Items.Add(new MenuFlyoutItem { Text = label, IsEnabled = false });
            }
            if (selected is not null)
            {
                var locate = CreateContextMenuItem("Search.Menu.OpenLocation", "\uE8DA");
                AttachDeferredContextFlyoutAction(owner, locate, async () =>
                {
                    try
                    {
                        var file = QuickCaptureMarkdownMirrorService.LocalFilePath(activePath, selected.ToModel());
                        if (await Task.Run(() => File.Exists(file)))
                            await ShellLaunchService.RevealInExplorerAsync(file);
                        else if (!_isDisposed) NoteResult.Show(T("Todo.Detail.FileMissing"));
                    }
                    catch (Exception e)
                    {
                        App.Log($"[QuickCapture] Locate export failed hr=0x{e.HResult:X8}");
                        if (!_isDisposed) NoteResult.Show(T("Content.ExportIssue"));
                    }
                });
                submenu.Items.Add(locate);
            }

            var openFolderItem = CreateContextMenuItem("QuickCapture.OpenMirrorFolder", "\uE8DA");
            openFolderItem.Click += async (_, _) =>
            {
                owner.Hide();
                if (Directory.Exists(activePath))
                {
                    try
                    {
                        await Windows.System.Launcher.LaunchFolderAsync(
                            await Windows.Storage.StorageFolder.GetFolderFromPathAsync(activePath));
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[QuickCaptureSurface] Open mirror folder failed: {ex.Message}");
                    }
                }
            };
            submenu.Items.Add(openFolderItem);
            submenu.Items.Add(new MenuFlyoutSeparator());
        }

        var chooseFolderItem = CreateContextMenuItem("QuickCapture.SetMirrorFolder", "\uE8B7");
        AttachDeferredContextFlyoutAction(
            owner,
            chooseFolderItem,
            PickAndSetMirrorFolderAsync);
        submenu.Items.Add(chooseFolderItem);

        if (!string.IsNullOrWhiteSpace(activePath))
        {
            var clearFolderItem = CreateContextMenuItem("QuickCapture.ClearMirrorFolder", "\uE711");
            clearFolderItem.Click += async (_, _) =>
            {
                owner.Hide();
                await ViewModel.SetMirrorFolderPathAsync(null);
                RaiseFeedback(
                    T("QuickCapture.MirrorFolderCleared"),
                    WidgetFeedbackSeverity.Success,
                    "quick-mirror-cleared");
            };
            submenu.Items.Add(clearFolderItem);
        }

        return submenu;
    }

    private WidgetManager? RelatedManager => App.Current?.WidgetManager;

    private Task ConvertItemsToTodoWithFeedbackAsync(IReadOnlyList<QuickCaptureItemViewModel> targetItems) =>
        RunAsync(() => PreviewTaskLinksAsync(targetItems));

    private async Task SaveItemsToFileWidgetWithFeedbackAsync(
        IReadOnlyList<QuickCaptureItemViewModel> targetItems,
        string targetWidgetId)
    {
        if (App.Current?.WidgetManager is not { } wm)
        {
            return;
        }

        int saved = 0;
        try
        {
            string imgPrefix = T("QuickCapture.ImageExportFileNamePrefix");
            foreach (QuickCaptureItemViewModel entry in targetItems)
            {
                string? dest = await wm.SaveQuickCaptureItemToFileWidgetAsync(
                    entry.ToModel(),
                    targetWidgetId,
                    imgPrefix);
                if (!string.IsNullOrWhiteSpace(dest))
                {
                    saved++;
                }
            }

            RaiseFeedback(
                T(saved > 0 ? "QuickCapture.SavedToFileWidget" : "QuickCapture.SaveToFileWidgetFailed"),
                saved > 0 ? WidgetFeedbackSeverity.Success : WidgetFeedbackSeverity.Error,
                "quick-save-filewidget");
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Save to File Widget failed: {ex.Message}");
            RaiseFeedback(
                T("QuickCapture.SaveToFileWidgetFailed"),
                WidgetFeedbackSeverity.Error,
                "quick-save-filewidget-error");
        }
    }

    private async Task ExportItemsAsMarkdownWithPickerAsync(
        IReadOnlyList<QuickCaptureItemViewModel> targetItems)
    {
        try
        {
            IntPtr owner = ResolveHostOwnerWindowHandle();
            string? folder = await FolderPickerService.PickFolderAsync(owner, "QuickCapture.ExportMarkdown");
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            if (Services.DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(folder))
            {
                RaiseFeedback(
                    T("Widget.DropBlocked.StoreVirtualizedAppData"),
                    WidgetFeedbackSeverity.Warning,
                    "store-virtualized-appdata-export-blocked");
                return;
            }

            QuickCaptureItem[] models = targetItems.Select(entry => entry.ToModel()).ToArray();
            IReadOnlyList<string> written = await QuickCaptureMarkdownMirrorService.ExportItemsToDirectoryAsync(
                models,
                folder,
                T("QuickCapture.Name"));
            if (written.Count > 0)
            {
                RaiseFeedback(
                    _localizationService.Format("QuickCapture.ExportedMarkdownCount", written.Count),
                    WidgetFeedbackSeverity.Success,
                    "quick-export-md");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Export Markdown failed: {ex.Message}");
            RaiseFeedback(
                T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error,
                "quick-export-md-error");
        }
    }

    private async Task PickAndSetMirrorFolderAsync()
    {
        try
        {
            IntPtr owner = ResolveHostOwnerWindowHandle();
            string? folder = await FolderPickerService.PickFolderAsync(owner, "QuickCapture.MirrorFolder");
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            if (Services.DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(folder))
            {
                RaiseFeedback(
                    T("Widget.DropBlocked.StoreVirtualizedAppData"),
                    WidgetFeedbackSeverity.Warning,
                    "store-virtualized-appdata-mirror-blocked");
                return;
            }

            await ViewModel.SetMirrorFolderPathAsync(folder);
            if (LocalMarkdownDirectory is { } mirror)
            {
                await mirror.SyncNowAsync();
                if (mirror.LastExport is not { Succeeded: true })
                {
                    NoteResult.Show(T("Content.ExportIssue"));
                    return;
                }
            }

            RaiseFeedback(
                _localizationService.Format(
                    "QuickCapture.MirrorFolderActiveFormat",
                    Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))),
                WidgetFeedbackSeverity.Success,
                "quick-mirror-set");
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Set mirror folder failed: {ex.Message}");
            RaiseFeedback(
                T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error,
                "quick-mirror-error");
        }
    }

    private async Task MergeSelectedNotesWithFeedbackAsync(
        IReadOnlyList<QuickCaptureItemViewModel> targetItems)
    {
        if (targetItems.Count < 2)
        {
            return;
        }

        string[] ids = targetItems.Select(entry => entry.Id).ToArray();
        QuickCaptureMergeResult mergeResult = await ViewModel.MergeItemsWithSnapshotsAsync(ids);
        QuickCaptureItem? merged = mergeResult.MergedItem;
        if (merged is null)
        {
            return;
        }

        ItemsList.SelectedItems.Clear();
        await ViewModel.RefreshItemsAsync();
        QuickCaptureItemViewModel? mergedVm = ViewModel.Items.FirstOrDefault(
            entry => string.Equals(entry.Id, merged.Id, StringComparison.Ordinal));
        if (mergedVm is not null)
        {
            ItemsList.SelectedItem = mergedVm;
            await OpenDetailAfterSavingAsync(mergedVm);
        }

        string mergedId = merged.Id;
        IReadOnlyList<QuickCaptureDeletedItemSnapshot> sourceSnapshots = mergeResult.SourceSnapshots;
        RaiseFeedback(
            T("QuickCapture.MergedNotesSuccess"),
            WidgetFeedbackSeverity.Success,
            "quick-merge-success",
            sourceSnapshots.Count > 0 ? T("Common.Undo") : null,
            sourceSnapshots.Count > 0
                ? async () =>
                {
                    if (await ViewModel.RestoreMergedItemsAsync(mergedId, sourceSnapshots))
                    {
                        if (_detailItem?.Id == mergedId)
                        {
                            _detailItem = null;
                            _isDetailEditing = false;
                            _detailHasUnsavedChanges = false;
                            _showDetailInSinglePane = false;
                        }

                        await ViewModel.RefreshItemsAsync();
                        ApplyResponsiveLayout();
                        ReconcileDetailSelection();
                    }
                }
                : null);
        if (sourceSnapshots.Count > 0)
        {
            ScheduleDeletedSnapshotsAttachmentRelease(sourceSnapshots);
        }
    }

    private async Task SetItemsArchivedWithFeedbackAsync(
        IReadOnlyList<QuickCaptureItemViewModel> targetItems,
        bool isArchived)
    {
        string[] ids = targetItems.Select(entry => entry.Id).ToArray();
        await FlushPendingDetailSaveAsync();
        if (_isDisposed || _detailHasUnsavedChanges) return;
        var changes = await ViewModel.CaptureService.ChangeArchiveAsync(ids, isArchived);
        if (_isDisposed || changes.Count == 0)
        {
            return;
        }

        if (isArchived &&
            _detailItem is not null &&
            ids.Contains(_detailItem.Id, StringComparer.Ordinal) &&
            !ViewModel.ShowArchived)
        {
            _detailItem = null;
            _isDetailEditing = false;
            _detailHasUnsavedChanges = false;
            _showDetailInSinglePane = false;
        }

        ItemsList.SelectedItems.Clear();
        await ViewModel.RefreshItemsAsync();
        ApplyResponsiveLayout();
        ReconcileDetailSelection();

        var undo = CreateSingleExecutionUndoAction(async () =>
        {
            int restored = await ViewModel.CaptureService.UndoArchiveAsync(changes);
            if (_isDisposed) return;
            await ViewModel.RefreshItemsAsync();
            if (!_isDisposed) NoteResult.Show(T(restored == changes.Count ? "Common.Undone" : "Content.Conflict"));
        });
        _lastUndoAction = undo;
        NoteResult.Show(T(isArchived ? "QuickCapture.ArchivedSuccess" : "QuickCapture.UnarchivedSuccess"),
            T("Common.Undo"), () => _ = RunAsync(undo));
    }

    private void AttachDeferredContextFlyoutAction(
        MenuFlyout rootFlyout,
        MenuFlyoutItem triggerItem,
        Func<Task> actionAfterClose)
    {
        bool pending = false;
        triggerItem.Click += (_, _) =>
        {
            pending = true;
            rootFlyout.Hide();
        };

        rootFlyout.Closed += (_, _) =>
        {
            if (!pending)
            {
                return;
            }

            pending = false;
            DispatcherQueue?.TryEnqueue(async () =>
            {
                if (!_isDisposed)
                {
                    await actionAfterClose();
                }
            });
        };
    }

    internal IntPtr ResolveHostOwnerWindowHandle()
    {
        if (XamlRoot?.ContentIslandEnvironment is { } env && env.AppWindowId.Value != 0)
        {
            IntPtr xamlHwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(env.AppWindowId);
            if (xamlHwnd != IntPtr.Zero && Win32Helper.IsWindow(xamlHwnd))
            {
                return xamlHwnd;
            }
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground == IntPtr.Zero || DeskBox.Helpers.TransientInputFocusGuard.IsCurrentProcessPopupBridge(foreground))
        {
            return IntPtr.Zero;
        }

        IntPtr root = Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOT);
        return root != IntPtr.Zero ? root : foreground;
    }
}
