using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Features.FileStack;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class TodoAndQuickCaptureReorderRegressionTests
{
    [Fact]
    public void NativeDropHostBridge_ReservesChildBridgeForWinUiOnWin10_WhileRegisteringOnWin11AndDiagnosticShell()
    {
        // Windows 10 defaults to WinUI XAML drag-drop, whose DataExchange!CDropTargetAdapter
        // requires the single ole32!RegisterDragDrop slot on DesktopChildSiteBridge.
        Assert.False(NativeDropHostBridge.ShouldRegisterChildBridgeDropTarget(
            isWindows11OrLaterOverride: false,
            useWin10NativeShellOverride: false));

        // Diagnostic Win10 native shell drag opts into replacing the child bridge target.
        Assert.True(NativeDropHostBridge.ShouldRegisterChildBridgeDropTarget(
            isWindows11OrLaterOverride: false,
            useWin10NativeShellOverride: true));

        // Windows 11+ routes XAML drag-drop via DWM visual targets, coexisting with NativeDropTarget.
        Assert.True(NativeDropHostBridge.ShouldRegisterChildBridgeDropTarget(
            isWindows11OrLaterOverride: true,
            useWin10NativeShellOverride: false));
    }

    [Fact]
    public async Task TodoTodayFilter_MoveItemAsync_ReordersThreeNonMonotonicPartitionsWithoutBounceBack()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxTodoTodayReorder_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var fixedNow = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8));
            DateTimeOffset yesterdayDue = TodoWidgetStore.NormalizeAllDayDueDate(fixedNow.AddDays(-1));
            DateTimeOffset todayDue = TodoWidgetStore.NormalizeAllDayDueDate(fixedNow);

            var store = new TodoWidgetStore(tempRoot, "todo-today-3p");
            var settingsService = new SettingsService();
            settingsService.Settings.TodoShowCompletedTasks = true;
            settingsService.Settings.TodoNewTaskPosition = SettingsService.TodoNewTaskPositionTop;
            var localization = new LocalizationService(settingsService);
            var config = new WidgetConfig
            {
                Id = "todo-today-3p",
                Name = "Todo",
                WidgetKind = WidgetKind.Todo
            };

            var vm = new TodoWidgetViewModel(
                store,
                localization,
                config,
                settingsService,
                clock: () => fixedNow);
            await vm.InitializeAsync();

            // Create overdue tasks first (so they end up at higher indices in Items when new tasks insert at Top).
            TodoItemViewModel? overdue2 = await vm.AddItemAsync("Overdue 2", dueDate: yesterdayDue);
            TodoItemViewModel? overdue1 = await vm.AddItemAsync("Overdue 1", dueDate: yesterdayDue);
            // Create today tasks afterwards -> inserted at Items[0..1] ahead of Overdue 1/2!
            TodoItemViewModel? todayB = await vm.AddItemAsync("Today B", dueDate: todayDue);
            TodoItemViewModel? todayA = await vm.AddItemAsync("Today A", dueDate: todayDue);
            TodoItemViewModel? doneX = await vm.AddItemAsync("Done X", dueDate: todayDue);

            Assert.NotNull(overdue1);
            Assert.NotNull(overdue2);
            Assert.NotNull(todayA);
            Assert.NotNull(todayB);
            Assert.NotNull(doneX);

            await vm.SetCompletedAsync(doneX.Id, true);
            vm.SetFilter(TodoFilter.Today);

            // Verify underlying Items is non-monotonic relative to Today's 3-partition VisibleItems.
            Assert.True(vm.Items.IndexOf(todayA) < vm.Items.IndexOf(overdue1));
            Assert.Equal(
                new[] { "Overdue 1", "Overdue 2", "Today A", "Today B", "Done X" },
                vm.VisibleItems.Select(x => x.Text).ToArray());

            // Partition compatibility rules in Today vs All filters.
            Assert.True(vm.CanReorderItemsTogether(overdue1, overdue2, TodoFilter.Today));
            Assert.True(vm.CanReorderItemsTogether(todayA, todayB, TodoFilter.Today));
            Assert.False(vm.CanReorderItemsTogether(overdue1, todayA, TodoFilter.Today));
            Assert.False(vm.CanReorderItemsTogether(todayA, doneX, TodoFilter.Today));
            Assert.True(vm.CanReorderItemsTogether(overdue1, todayA, TodoFilter.All));

            // Drag "Overdue 1" below "Overdue 2" (targetVisibleIndex = 1) in Today view.
            Assert.True(await vm.MoveItemAsync(overdue1.Id, targetVisibleIndex: 1));
            Assert.Equal(
                new[] { "Overdue 2", "Overdue 1", "Today A", "Today B", "Done X" },
                vm.VisibleItems.Select(x => x.Text).ToArray());

            // Drag "Today A" below "Today B" (targetVisibleIndex = 3) in Today view.
            int targetTodayIndex = TodoDragPackage.ResolveManualDropTargetIndex(
                vm.VisibleItems,
                todayA.Id,
                todayB.Id,
                insertAfter: true);
            Assert.Equal(3, targetTodayIndex);
            Assert.True(await vm.MoveItemAsync(todayA.Id, targetTodayIndex));
            Assert.Equal(
                new[] { "Overdue 2", "Overdue 1", "Today B", "Today A", "Done X" },
                vm.VisibleItems.Select(x => x.Text).ToArray());

            // Reload from disk to verify SortOrder persistence under Schema v4.
            var reloadedVm = new TodoWidgetViewModel(
                store,
                localization,
                config,
                settingsService,
                clock: () => fixedNow);
            await reloadedVm.InitializeAsync();
            reloadedVm.SetFilter(TodoFilter.Today);
            Assert.Equal(
                new[] { "Overdue 2", "Overdue 1", "Today B", "Today A", "Done X" },
                reloadedVm.VisibleItems.Select(x => x.Text).ToArray());
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task TodoMoveItemAsync_ResolvesDuplicateZeroSortOrdersOnFirstDrag()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxTodoZeroSort_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var baseTime = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
            var store = new TodoWidgetStore(tempRoot, "todo-zero-sort");
            await store.SaveAsync(new TodoWidgetData
            {
                Version = 4,
                Items =
                [
                    new TodoItem
                    {
                        Id = "older",
                        Text = "Older Task",
                        SortOrder = 0,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    },
                    new TodoItem
                    {
                        Id = "newer",
                        Text = "Newer Task",
                        SortOrder = 0,
                        CreatedAt = baseTime.AddMinutes(5),
                        UpdatedAt = baseTime.AddMinutes(5)
                    }
                ]
            });

            var settingsService = new SettingsService();
            var localization = new LocalizationService(settingsService);
            var config = new WidgetConfig
            {
                Id = "todo-zero-sort",
                Name = "Todo",
                WidgetKind = WidgetKind.Todo
            };
            var vm = new TodoWidgetViewModel(store, localization, config, settingsService);
            await vm.InitializeAsync();
            vm.SetFilter(TodoFilter.All);

            // Both items had SortOrder=0, so VisibleItems puts Newer Task first by UpdatedAt tie-breaker
            // even though Older Task sits at Items[0] and Newer Task sits at Items[1].
            Assert.Equal(
                new[] { "Newer Task", "Older Task" },
                vm.VisibleItems.Select(x => x.Text).ToArray());

            int dropTarget = TodoDragPackage.ResolveManualDropTargetIndex(
                vm.VisibleItems,
                "newer",
                "older",
                insertAfter: true);
            Assert.Equal(1, dropTarget);
            Assert.True(await vm.MoveItemAsync("newer", dropTarget));

            Assert.Equal(
                new[] { "Older Task", "Newer Task" },
                vm.VisibleItems.Select(x => x.Text).ToArray());
            Assert.True(vm.VisibleItems[0].SortOrder < vm.VisibleItems[1].SortOrder);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void ListReorderGeometry_SnapsAcrossRowSeamsSectionHeadersAndTrailingBlankSpace()
    {
        // Layout in Today view:
        // Row 0 (Overdue): [4..54]
        // Row 1 (Overdue): [58..108]
        // ("今天" divider occupies [110..136])
        // Row 2 (Today):   [138..188]
        // Row 3 (Today):   [192..242]
        ListReorderGeometry.RowBounds[] draggingOverdueRows =
        [
            new(0, 4, 54, CanReorderWithDragged: true),
            new(1, 58, 108, CanReorderWithDragged: true),
            new(2, 138, 188, CanReorderWithDragged: false),
            new(3, 192, 242, CanReorderWithDragged: false),
        ];

        // Above first row -> snap before Row 0
        Assert.True(ListReorderGeometry.TryResolveNearestTarget(
            draggingOverdueRows,
            pointerY: 0,
            out ListReorderGeometry.ReorderSnapTarget topSnap));
        Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(0, InsertAfter: false), topSnap);

        // In 4px seam [54..58] closer to Row 0 -> Row 0 InsertAfter
        Assert.True(ListReorderGeometry.TryResolveNearestTarget(
            draggingOverdueRows,
            pointerY: 55,
            out ListReorderGeometry.ReorderSnapTarget seamUpperSnap));
        Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(0, InsertAfter: true), seamUpperSnap);

        // In 4px seam [54..58] closer to Row 1 -> Row 1 !InsertAfter
        Assert.True(ListReorderGeometry.TryResolveNearestTarget(
            draggingOverdueRows,
            pointerY: 57,
            out ListReorderGeometry.ReorderSnapTarget seamLowerSnap));
        Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(1, InsertAfter: false), seamLowerSnap);

        // Over "今天" header (Y = 122, 14px below Row 1) while dragging Overdue -> snaps after Row 1
        Assert.True(ListReorderGeometry.TryResolveNearestTarget(
            draggingOverdueRows,
            pointerY: 122,
            out ListReorderGeometry.ReorderSnapTarget headerOverdueSnap));
        Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(1, InsertAfter: true), headerOverdueSnap);

        // Deep inside Today partition seam (Y = 190, 82px below Overdue) while dragging Overdue -> rejected!
        Assert.False(ListReorderGeometry.TryResolveNearestTarget(
            draggingOverdueRows,
            pointerY: 190,
            out _));

        // Now dragging a Today item: Row 2 & Row 3 are valid and sit at the bottom of the list.
        ListReorderGeometry.RowBounds[] draggingTodayRows =
        [
            new(0, 4, 54, CanReorderWithDragged: false),
            new(1, 58, 108, CanReorderWithDragged: false),
            new(2, 138, 188, CanReorderWithDragged: true),
            new(3, 192, 242, CanReorderWithDragged: true),
        ];

        // Over "今天" header (Y = 122, 16px above Row 2) while dragging Today -> snaps before Row 2
        Assert.True(ListReorderGeometry.TryResolveNearestTarget(
            draggingTodayRows,
            pointerY: 122,
            out ListReorderGeometry.ReorderSnapTarget headerTodaySnap));
        Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(2, InsertAfter: false), headerTodaySnap);

        // Far in trailing empty space below list (Y = 420) -> snaps after Row 3!
        Assert.True(ListReorderGeometry.TryResolveNearestTarget(
            draggingTodayRows,
            pointerY: 420,
            out ListReorderGeometry.ReorderSnapTarget bottomBlankSnap));
        Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(3, InsertAfter: true), bottomBlankSnap);
    }

    [Fact]
    public void ElevatedPointerReorderAndCapsuleCollapseGuards_StayWiredAcrossSurfaces()
    {
        string todoXaml = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/TodoWidgetContent.xaml"));
        string todoCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/TodoWidgetContent.xaml.cs"));
        string qcXaml = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/QuickCaptureSurfaceContent.xaml"));
        string qcCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/QuickCaptureSurfaceContent.xaml.cs"));
        string hostWindowCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.xaml.cs"));

        Assert.Contains("Drop=\"TodoListView_Drop\"", todoXaml, StringComparison.Ordinal);
        Assert.Contains("ElevatedListPointerReorderController<TodoItemViewModel>", todoCode, StringComparison.Ordinal);
        Assert.Contains("Drop=\"ItemsList_Drop\"", qcXaml, StringComparison.Ordinal);
        Assert.Contains("ElevatedListPointerReorderController<QuickCaptureItemViewModel>", qcCode, StringComparison.Ordinal);
        Assert.Contains("HasActiveReorderDrag: true", hostWindowCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuickCaptureService_MoveItemAndPinnedReorder_IgnoresArchivedItemsAndPermutesTagSlots()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxQuickCaptureReorder_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var baseTime = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
            var store = new QuickCaptureStore(tempRoot);
            await store.SaveAsync(new QuickCaptureStoreData
            {
                Version = 4,
                Items =
                [
                    new QuickCaptureItem
                    {
                        Id = "arch-1",
                        Body = "Archived #work",
                        Tags = ["work"],
                        IsPinned = true,
                        ArchivedAt = baseTime.AddHours(-2),
                        SortOrder = 1,
                        PinnedSortOrder = 1,
                        CreatedAt = baseTime.AddHours(-3),
                        UpdatedAt = baseTime.AddHours(-2)
                    },
                    new QuickCaptureItem
                    {
                        Id = "work-1",
                        Body = "First #work",
                        Tags = ["work"],
                        IsPinned = true,
                        SortOrder = 10,
                        PinnedSortOrder = 10,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    },
                    new QuickCaptureItem
                    {
                        Id = "home-mid",
                        Body = "Middle #home",
                        Tags = ["home"],
                        IsPinned = true,
                        SortOrder = 20,
                        PinnedSortOrder = 20,
                        CreatedAt = baseTime.AddMinutes(1),
                        UpdatedAt = baseTime.AddMinutes(1)
                    },
                    new QuickCaptureItem
                    {
                        Id = "work-2",
                        Body = "Second #work",
                        Tags = ["work"],
                        IsPinned = true,
                        SortOrder = 30,
                        PinnedSortOrder = 30,
                        CreatedAt = baseTime.AddMinutes(2),
                        UpdatedAt = baseTime.AddMinutes(2)
                    }
                ]
            });

            var service = new QuickCaptureService(store);

            // Under #work tag filter, moving "work-1" to index 1 swaps only the #work slots
            // while ignoring archived items and keeping "home-mid" anchored in the middle!
            Assert.True(await service.MoveItemAsync("work-1", targetIndex: 1, tagFilter: "work"));

            QuickCaptureStoreData afterRecentMove = await service.GetDataAsync();
            string[] activeAllOrder = afterRecentMove.Items
                .Where(item => !item.IsDeleted && !item.ArchivedAt.HasValue)
                .OrderBy(item => item.SortOrder)
                .Select(item => item.Id)
                .ToArray();
            Assert.Equal(["work-2", "home-mid", "work-1"], activeAllOrder);

            // Same slot-permutation guarantee for Pinned reorder under #work filter.
            Assert.True(await service.MovePinnedItemToIndexAsync("work-1", targetIndex: 1, tagFilter: "work"));
            QuickCaptureStoreData afterPinnedMove = await service.GetDataAsync();
            string[] pinnedAllOrder = afterPinnedMove.Items
                .Where(item => !item.IsDeleted && !item.ArchivedAt.HasValue && item.IsPinned)
                .OrderBy(item => item.PinnedSortOrder)
                .Select(item => item.Id)
                .ToArray();
            Assert.Equal(["work-2", "home-mid", "work-1"], pinnedAllOrder);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TodoRecurringHistoryGroup_MoveAndToggle_TreatsSeriesAtomicallyAndSupportsNullSeriesId()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxTodoRecurringGroup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var baseTime = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
            var store = new TodoWidgetStore(tempRoot, "todo-recurring-group");
            await store.SaveAsync(new TodoWidgetData
            {
                Version = 4,
                Items =
                [
                    new TodoItem
                    {
                        Id = "series-latest",
                        Text = "Daily Standup",
                        DueDate = baseTime.AddDays(-1),
                        IsCompleted = true,
                        CompletedAt = baseTime.AddDays(-1),
                        Recurrence = new TodoRecurrence
                        {
                            Mode = TodoRecurrenceMode.Daily,
                            AnchorDueDate = baseTime.AddDays(-7)
                        },
                        RecurrenceSeriesId = null, // Legacy pre-v4 item without series ID
                        SortOrder = 1,
                        CreatedAt = baseTime.AddDays(-1),
                        UpdatedAt = baseTime.AddDays(-1)
                    },
                    new TodoItem
                    {
                        Id = "series-older",
                        Text = "Daily Standup",
                        DueDate = baseTime.AddDays(-2),
                        IsCompleted = true,
                        CompletedAt = baseTime.AddDays(-2),
                        Recurrence = new TodoRecurrence
                        {
                            Mode = TodoRecurrenceMode.Daily,
                            AnchorDueDate = baseTime.AddDays(-7)
                        },
                        RecurrenceSeriesId = null,
                        GeneratedNextItemId = "series-latest",
                        SortOrder = 2,
                        CreatedAt = baseTime.AddDays(-2),
                        UpdatedAt = baseTime.AddDays(-2)
                    },
                    new TodoItem
                    {
                        Id = "standalone-done",
                        Text = "Ship Release Notes",
                        IsCompleted = true,
                        CompletedAt = baseTime,
                        SortOrder = 3,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    }
                ]
            });

            var settingsService = new SettingsService();
            settingsService.Settings.Todo.TodoShowCompletedTasks = true;
            settingsService.Settings.Todo.TodoNewTaskPosition = SettingsService.TodoNewTaskPositionTop;
            var localization = new LocalizationService(settingsService);
            var config = new WidgetConfig
            {
                Id = "todo-recurring-group",
                Name = "Todo",
                WidgetKind = WidgetKind.Todo
            };
            var vm = new TodoWidgetViewModel(store, localization, config, settingsService);
            await vm.InitializeAsync();
            // Also simulate pre-backfill in-memory items where RecurrenceSeriesId is null.
            foreach (TodoItemViewModel candidate in vm.Items.Where(i => i.Recurrence is not null))
            {
                candidate.Item.RecurrenceSeriesId = null;
            }
            vm.SetFilter(TodoFilter.Completed);

            // Collapsed: 2 visible rows ("series-latest" with badge +1, then "standalone-done").
            Assert.Equal(["series-latest", "standalone-done"], vm.VisibleItems.Select(x => x.Id).ToArray());

            // Dragging collapsed "series-latest" below "standalone-done" moves ALL hidden occurrences together!
            Assert.True(await vm.MoveItemAsync("series-latest", targetVisibleIndex: 1));
            Assert.Equal(["standalone-done", "series-latest"], vm.VisibleItems.Select(x => x.Id).ToArray());

            // Clicking toggle on legacy null-RecurrenceSeriesId row expands its history children!
            vm.ToggleRecurringHistoryGroup(vm.VisibleItems[1]);
            Assert.Equal(
                ["standalone-done", "series-latest", "series-older"],
                vm.VisibleItems.Select(x => x.Id).ToArray());

            // Single-writer external linked-file insert respects TodoNewTaskPositionTop.
            string linkedFile = Path.Combine(tempRoot, "spec.md");
            await File.WriteAllTextAsync(linkedFile, "# Spec");
            string? createdLinkedId = await vm.AddExternalLinkedFileItemAsync(linkedFile);
            Assert.False(string.IsNullOrWhiteSpace(createdLinkedId));
            vm.SetFilter(TodoFilter.All);
            Assert.Equal("spec.md", vm.VisibleItems[0].Text);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WidgetViewModel_DetachStackItemsToVisibleIndex_LandsAtExactSlotEvenWhenTwoItemStackDissolves()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxStackDetach_" + Guid.NewGuid().ToString("N"));
        string settingsRoot = Path.Combine(tempRoot, "settings");
        string folderPath = Path.Combine(tempRoot, "files");
        Directory.CreateDirectory(folderPath);
        try
        {
            string fileA = Path.Combine(folderPath, "a.txt");
            string fileB = Path.Combine(folderPath, "b.txt");
            string fileC = Path.Combine(folderPath, "c.txt");
            string fileD = Path.Combine(folderPath, "d.txt");
            await File.WriteAllTextAsync(fileA, "a");
            await File.WriteAllTextAsync(fileB, "b");
            await File.WriteAllTextAsync(fileC, "c");
            await File.WriteAllTextAsync(fileD, "d");

            var settings = new SettingsService(settingsRoot);
            await settings.LoadAsync();
            settings.Settings.FileWidget.FileStacksEnabled = true;
            settings.Settings.FileWidget.FileStackAutoStacking = false;
            settings.Settings.FileWidget.FileStackOpenMode = SettingsService.FileStackOpenModePopover;

            var fileService = new FileService();
            var organizer = TestOrganizerServices.Create(settings, fileService);
            var config = new WidgetConfig
            {
                Name = "StackDetachTest",
                MappedFolderPath = folderPath,
                FollowsDefaultStoragePath = false,
                SortMode = WidgetSortMode.Name
            };
            settings.Settings.WidgetLayout.Widgets.Add(config);

            var vm = new WidgetViewModel(
                config,
                fileService,
                organizer,
                settings,
                dispatcherQueue: null);
            await vm.InitializeAsync();

            WidgetItem itemA = vm.Items.Single(i => string.Equals(i.Path, fileA, StringComparison.OrdinalIgnoreCase));
            WidgetItem itemB = vm.Items.Single(i => string.Equals(i.Path, fileB, StringComparison.OrdinalIgnoreCase));
            Assert.True(vm.CreateManualStack([itemA, itemB]));

            // Before detach: VisibleItems = [Stack(a,b), c, d] (indices 0, 1, 2).
            // Dragging "a" out of the 2-item stack and dropping after "c" (preDetachVisibleInsertionIndex = 2)
            // dissolves the 2-item stack and must land "a" right after "c": [b, c, a, d].
            WidgetItem[] preDetachVisible = vm.VisibleItems.ToArray();
            Assert.Equal(3, preDetachVisible.Length);
            WidgetStackItem createdStack = Assert.IsType<WidgetStackItem>(preDetachVisible[0]);

            Assert.True(vm.DetachStackItemsToVisibleIndex(
                createdStack.StackKey,
                [itemA],
                preDetachVisibleInsertionIndex: 2));
            Assert.Empty(vm.VisibleItems.OfType<WidgetStackItem>());
            Assert.Equal(
                [fileB, fileC, fileA, fileD],
                vm.VisibleItems.Select(i => i.Path).ToArray());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SearchRecommendationLayoutService_FolderMutations_PruneStaleUninstalledAppKeys()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxSearchLayoutPrune_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string storePath = Path.Combine(tempRoot, "search-recommendations.json");
            var service = new SearchRecommendationLayoutService(storePath);

            SearchResultItem appA = new() { Title = "Alpha.exe", DetailPath = @"C:\Apps\Alpha.exe", Kind = SearchResultKind.File };
            SearchResultItem appStale = new() { Title = "Ghost.exe", DetailPath = @"C:\Apps\Ghost.exe", Kind = SearchResultKind.File };
            SearchResultItem appB = new() { Title = "Beta.exe", DetailPath = @"C:\Apps\Beta.exe", Kind = SearchResultKind.File };
            SearchResultItem appC = new() { Title = "Gamma.exe", DetailPath = @"C:\Apps\Gamma.exe", Kind = SearchResultKind.File };

            string keyA = AppRecommendationIdentity.GetCanonicalKey(appA);
            string keyStale = AppRecommendationIdentity.GetCanonicalKey(appStale);
            string keyB = AppRecommendationIdentity.GetCanonicalKey(appB);
            string keyC = AppRecommendationIdentity.GetCanonicalKey(appC);

            string? folderId = service.MergeAppsIntoFolder(
                [keyStale, keyB, keyC],
                "app:" + keyA,
                "Folder",
                [keyA, keyStale, keyB, keyC]);
            Assert.NotNull(folderId);

            // Now Ghost.exe was uninstalled: currentVisibleAppKeys = [keyA, keyB, keyC].
            // Reordering keyA to targetIndex 1 (between keyB and keyC) must prune keyStale first so keyA lands after keyB!
            Assert.True(service.ReorderInsideFolder(
                folderId!,
                keyA,
                targetIndex: 1,
                currentVisibleAppKeys: [keyA, keyB, keyC]));

            SearchRecommendationProjection projected = service.BuildProjection([appA, appB, appC], "Folder");
            RecommendedGridEntry folderEntry = Assert.Single(projected.VisibleEntries);
            Assert.True(folderEntry.IsFolder);
            Assert.Equal(["Beta.exe", "Alpha.exe", "Gamma.exe"], folderEntry.FolderItems.Select(i => i.Title).ToArray());

            // Removing Beta and Gamma leaves only Alpha (not Alpha + Ghost!), so the 1-item folder auto-dissolves!
            Assert.True(service.RemoveFromFolder(folderId!, keyB, [keyA, keyB, keyC], out bool stillExistsAfterB));
            Assert.True(stillExistsAfterB);
            Assert.True(service.RemoveFromFolder(folderId!, keyC, [keyA, keyB, keyC], out bool stillExistsAfterC));
            Assert.False(stillExistsAfterC);
            SearchRecommendationProjection dissolved = service.BuildProjection([appA, appB, appC], "Folder");
            Assert.DoesNotContain(dissolved.VisibleEntries, e => e.IsFolder);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FileStackRuleReorder_GroupAotProjection_AndOutOfProcessSavePickerContracts_StayHealthy()
    {
        // 1. FileStackSettingsViewModel.BeginRuleOrder + CommitRuleOrder suppresses N-1 intermediate broadcasts.
        string tempSettingsRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxFileStackRules_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempSettingsRoot);
        try
        {
            var settingsService = new SettingsService(tempSettingsRoot);
            settingsService.Settings.FileWidget.FileStackAutoStacking = true;
            var observedRuleCounts = new List<int>();
            var fakeSettings = new RecordingFileStackSettings(
                new FileStackSettingsCoordinator(settingsService),
                rules => observedRuleCounts.Add(rules.Count));

            var vm = new FileStackSettingsViewModel(
                fakeSettings,
                static key => key,
                static (key, _) => key);
            vm.AddRule();
            vm.AddRule();
            vm.AddRule();
            observedRuleCounts.Clear();

            // Simulate WinUI ListView drag-reorder: BeginRuleOrder -> RemoveAt(0) -> Insert(2, item) -> CommitRuleOrder.
            vm.BeginRuleOrder();
            FileStackCustomRuleEditor moved = vm.CustomRules[0];
            vm.CustomRules.RemoveAt(0);
            vm.CustomRules.Insert(2, moved);
            Assert.Empty(observedRuleCounts);
            vm.CommitRuleOrder();

            Assert.Equal([3], observedRuleCounts);
        }
        finally
        {
            try { Directory.Delete(tempSettingsRoot, recursive: true); } catch { }
        }

        // 2. Native AOT binding contract: WidgetGroupSettingsItem.Members is object[].
        Assert.Equal(
            typeof(object[]),
            typeof(WidgetGroupSettingsItem).GetProperty(nameof(WidgetGroupSettingsItem.Members))?.PropertyType);

        // 3. Out-of-process Save Picker contract: normalize choices & retire in-proc FileSavePicker on XAML UI thread.
        (string Label, string Spec)[] normalizedChoices = NativeFileOpenDialog.NormalizeSaveFilterChoices(
        [
            new NativeFileOpenDialog.FileSaveTypeChoice("Excel Workbook", [".xlsx"]),
            new NativeFileOpenDialog.FileSaveTypeChoice("CSV", ["csv"])
        ]);
        Assert.Equal(
            [("Excel Workbook", "*.xlsx"), ("CSV", "*.csv")],
            normalizedChoices);

        string todoExportCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/Todo/TodoExportWorkflow.cs"));
        string clipboardCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/ClipboardWidgetContent.xaml.cs"));
        string rustProxyCode = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-thumbnail-proxy/src/main.rs"));

        Assert.DoesNotContain("new FileSavePicker(", todoExportCode, StringComparison.Ordinal);
        Assert.DoesNotContain("new FileSavePicker(", clipboardCode, StringComparison.Ordinal);
        Assert.Contains("FileOpenPickerService.PickSaveFileAsync(", todoExportCode, StringComparison.Ordinal);
        Assert.Contains("FileOpenPickerService.PickSaveFileAsync(", clipboardCode, StringComparison.Ordinal);
        Assert.Contains("\"--pick-save\"", rustProxyCode, StringComparison.Ordinal);
        Assert.Contains("IFileSaveDialog", rustProxyCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TodoExpandedRecurringHistoryGroup_CoalescesMultiRowReorderAndPreservesHiddenFilterSlots()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxTodoExpandedRecurring_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var baseTime = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
            var store = new TodoWidgetStore(tempRoot, "todo-expanded-recurring");
            await store.SaveAsync(new TodoWidgetData
            {
                Version = 4,
                Items =
                [
                    new TodoItem
                    {
                        Id = "done-top",
                        Text = "Top Done",
                        IsCompleted = true,
                        CompletedAt = baseTime,
                        SortOrder = 10,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    },
                    new TodoItem
                    {
                        Id = "rec-lead",
                        Text = "Weekly Sync",
                        DueDate = baseTime.AddDays(-1),
                        IsCompleted = true,
                        CompletedAt = baseTime.AddDays(-1),
                        ColorMarker = "blue",
                        Recurrence = new TodoRecurrence
                        {
                            Mode = TodoRecurrenceMode.Weekly,
                            AnchorDueDate = baseTime.AddDays(-21)
                        },
                        RecurrenceSeriesId = "series-weekly",
                        SortOrder = 20,
                        CreatedAt = baseTime.AddDays(-1),
                        UpdatedAt = baseTime.AddDays(-1)
                    },
                    new TodoItem
                    {
                        Id = "rec-child-1",
                        Text = "Weekly Sync",
                        DueDate = baseTime.AddDays(-8),
                        IsCompleted = true,
                        CompletedAt = baseTime.AddDays(-8),
                        ColorMarker = "blue",
                        Recurrence = new TodoRecurrence
                        {
                            Mode = TodoRecurrenceMode.Weekly,
                            AnchorDueDate = baseTime.AddDays(-21)
                        },
                        RecurrenceSeriesId = "series-weekly",
                        GeneratedNextItemId = "rec-lead",
                        SortOrder = 30,
                        CreatedAt = baseTime.AddDays(-8),
                        UpdatedAt = baseTime.AddDays(-8)
                    },
                    new TodoItem
                    {
                        Id = "other-uncompleted-top",
                        Text = "Uncompleted Top",
                        IsCompleted = false,
                        SortOrder = 35,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    },
                    new TodoItem
                    {
                        Id = "rec-active-uncompleted",
                        Text = "Weekly Sync",
                        DueDate = baseTime.AddDays(6),
                        IsCompleted = false,
                        ColorMarker = "blue",
                        Recurrence = new TodoRecurrence
                        {
                            Mode = TodoRecurrenceMode.Weekly,
                            AnchorDueDate = baseTime.AddDays(-21)
                        },
                        RecurrenceSeriesId = "series-weekly",
                        SortOrder = 36, // Active occurrence hidden in Completed filter must keep its relative uncompleted slot!
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    },
                    new TodoItem
                    {
                        Id = "done-bottom",
                        Text = "Bottom Done",
                        IsCompleted = true,
                        CompletedAt = baseTime.AddHours(-2),
                        ColorMarker = "blue",
                        SortOrder = 40,
                        CreatedAt = baseTime.AddHours(-2),
                        UpdatedAt = baseTime.AddHours(-2)
                    }
                ]
            });

            var settingsService = new SettingsService();
            settingsService.Settings.Todo.TodoShowCompletedTasks = true;
            var localization = new LocalizationService(settingsService);
            var config = new WidgetConfig
            {
                Id = "todo-expanded-recurring",
                Name = "Todo",
                WidgetKind = WidgetKind.Todo
            };
            var vm = new TodoWidgetViewModel(store, localization, config, settingsService);
            await vm.InitializeAsync();
            vm.SetFilter(TodoFilter.Completed);

            // Expand the recurring history group: VisibleItems = [done-top, rec-lead, rec-child-1, done-bottom].
            TodoItemViewModel leadVm = vm.VisibleItems.Single(x => x.Id == "rec-lead");
            vm.ToggleRecurringHistoryGroup(leadVm);
            Assert.Equal(
                ["done-top", "rec-lead", "rec-child-1", "done-bottom"],
                vm.VisibleItems.Select(x => x.Id).ToArray());

            TodoItemViewModel topVm = vm.VisibleItems[0];
            leadVm = vm.VisibleItems[1];
            TodoItemViewModel childVm = vm.VisibleItems[2];
            TodoItemViewModel bottomVm = vm.VisibleItems[3];

            // 1. CanReorderItemsTogether rejects IsRecurringHistoryChild as target or source, while allowing the lead row.
            Assert.True(vm.CanReorderItemsTogether(bottomVm, leadVm));
            Assert.False(vm.CanReorderItemsTogether(bottomVm, childVm));
            Assert.False(vm.CanReorderItemsTogether(childVm, bottomVm));

            // 2. ListReorderGeometry coalesces contiguous GroupKey rows [54..104] + [108..158] -> [54..158] (midpoint = 106).
            ListReorderGeometry.RowBounds[] expandedRows =
            [
                new(0, 0, 50, CanReorderWithDragged: true),
                new(1, 54, 104, CanReorderWithDragged: true, GroupKey: "series:series-weekly"),
                new(2, 108, 158, CanReorderWithDragged: true, GroupKey: "series:series-weekly"),
                new(3, 162, 212, CanReorderWithDragged: true),
            ];
            Assert.True(ListReorderGeometry.TryResolveNearestTarget(expandedRows, pointerY: 100, out var upperGroupSnap));
            Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(1, InsertAfter: false), upperGroupSnap);
            Assert.True(ListReorderGeometry.TryResolveNearestTarget(expandedRows, pointerY: 112, out var lowerGroupSnap));
            Assert.Equal(new ListReorderGeometry.ReorderSnapTarget(2, InsertAfter: true), lowerGroupSnap);

            // 3. Dragging "done-bottom" (currently at index 3) UPWARD onto the lower half of the expanded group
            // (insertAfter: true on "rec-lead" [1..2]) resolves to post-removal index 3 (its own slot -> order unchanged!)
            // rather than jumping to index 2! Dragging onto upper half (insertAfter: false) lands at index 1!
            int upwardAfterGroupIndex = TodoDragPackage.ResolveManualDropTargetIndex(
                vm.VisibleItems,
                draggedItemId: "done-bottom",
                targetItemId: "rec-lead",
                insertAfter: true);
            Assert.Equal(3, upwardAfterGroupIndex);
            Assert.True(await vm.MoveItemAsync("done-bottom", upwardAfterGroupIndex));
            Assert.Equal(
                ["done-top", "rec-lead", "rec-child-1", "done-bottom"],
                vm.VisibleItems.Select(x => x.Id).ToArray());

            int upwardBeforeGroupIndex = TodoDragPackage.ResolveManualDropTargetIndex(
                vm.VisibleItems,
                draggedItemId: "done-bottom",
                targetItemId: "rec-lead",
                insertAfter: false);
            Assert.Equal(1, upwardBeforeGroupIndex);

            Assert.True(await vm.MoveItemAsync("done-bottom", upwardBeforeGroupIndex));
            Assert.Equal(
                ["done-top", "done-bottom", "rec-lead", "rec-child-1"],
                vm.VisibleItems.Select(x => x.Id).ToArray());

            // 4. Hidden active uncompleted occurrence in the same series kept its uncompleted slot untouched!
            vm.SetFilter(TodoFilter.Active);
            Assert.Equal(
                ["other-uncompleted-top", "rec-active-uncompleted"],
                vm.VisibleItems.Select(x => x.Id).ToArray());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CustomWidgetDropZoneCoordinator_MultiDropZoneAcceptFilter_EnforcesFileWhitelistWhenFirstZoneIsTextOnly()
    {
        string widgetId = "test-multi-dropzone-" + Guid.NewGuid().ToString("N")[..8];
        var store = new CustomWidgetDataStore(widgetId, createDirectory: true);
        string tempFilesDir = Path.Combine(Path.GetTempPath(), "DeskBoxMultiDrop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFilesDir);
        try
        {
            string exePath = Path.Combine(tempFilesDir, "payload.exe");
            string mdPath = Path.Combine(tempFilesDir, "notes.md");
            await File.WriteAllTextAsync(exePath, "MZ");
            await File.WriteAllTextAsync(mdPath, "# Hello Markdown");

            const string manifestJson = """
                {
                  "schemaVersion": 1,
                  "id": "custom.multi-zone-test",
                  "name": "Multi Zone",
                  "state": { "lastDrop": "" },
                  "root": "main",
                  "elements": {
                    "main": {
                      "type": "Stack",
                      "children": ["text_zone", "md_zone"]
                    },
                    "text_zone": {
                      "type": "DropZone",
                      "accept": "text",
                      "title": "Text Zone",
                      "onDrop": [
                        { "type": "state.set", "key": "lastDrop", "value": "text:${event.text}" }
                      ]
                    },
                    "md_zone": {
                      "type": "DropZone",
                      "accept": ".md",
                      "title": "Markdown Zone",
                      "onDrop": [
                        { "type": "state.set", "key": "lastDrop", "value": "md:${$drop.name}" }
                      ]
                    }
                  }
                }
                """;
            await File.WriteAllTextAsync(store.ManifestPath, manifestJson);

            var settingsService = new SettingsService();
            var localization = new LocalizationService(settingsService);
            var config = new WidgetConfig
            {
                Id = widgetId,
                Name = "Multi Zone",
                WidgetKind = WidgetKind.Custom
            };
            using var vm = new CustomWidgetViewModel(config, localization, store);
            await vm.InitializeAsync();

            Assert.True(vm.AcceptsDrops);
            Assert.True(vm.AcceptsFileDrops);
            Assert.True(vm.AllowsAnyTextDrop());

            // Dropping .exe at widget/capsule level MUST be rejected instead of falling through to the "text" DropZone!
            Assert.False(await vm.ImportDroppedFilesAsync([exePath]));
            Assert.Equal(string.Empty, vm.StateInternal.GetValueOrDefault("lastDrop", string.Empty));

            // Dropping .md routes to the ".md" DropZone and succeeds!
            Assert.True(await vm.ImportDroppedFilesAsync([mdPath]));
            Assert.Equal("md:notes.md", vm.StateInternal.GetValueOrDefault("lastDrop"));

            // Dropping text at widget/capsule level routes to the "text" DropZone!
            Assert.True(await vm.ImportDefaultDroppedTextAsync("https://example.com/docs", isUrl: true));
            Assert.Equal("text:https://example.com/docs", vm.StateInternal.GetValueOrDefault("lastDrop"));
        }
        finally
        {
            try { Directory.Delete(store.WidgetDirectory, recursive: true); } catch { }
            try { Directory.Delete(tempFilesDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task QuickCaptureService_PinningWithLegacyMinusOnePinnedSortOrder_KeepsNewPinFirst()
    {
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxQuickCaptureMinusOnePin_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var baseTime = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero);
            var store = new QuickCaptureStore(tempRoot);
            await store.SaveAsync(new QuickCaptureStoreData
            {
                Version = 4,
                Items =
                [
                    new QuickCaptureItem
                    {
                        Id = "legacy-pinned",
                        Body = "Legacy Pinned With -1",
                        IsPinned = true,
                        SortOrder = 0,
                        PinnedSortOrder = -1,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime.AddHours(5) // Newer UpdatedAt would win a tie at PinnedSortOrder == 0!
                    },
                    new QuickCaptureItem
                    {
                        Id = "unpinned-candidate",
                        Body = "Newly Pinned",
                        IsPinned = false,
                        SortOrder = 1,
                        PinnedSortOrder = -1,
                        CreatedAt = baseTime,
                        UpdatedAt = baseTime
                    }
                ]
            });

            var service = new QuickCaptureService(store);
            Assert.True(await service.SetPinnedAsync("unpinned-candidate", isPinned: true));

            QuickCaptureStoreData afterPin = await service.GetDataAsync();
            string[] pinnedOrder = afterPin.Items
                .Where(item => item.IsPinned)
                .OrderBy(item => item.PinnedSortOrder)
                .Select(item => item.Id)
                .ToArray();
            Assert.Equal(["unpinned-candidate", "legacy-pinned"], pinnedOrder);
            Assert.Equal(0, afterPin.Items.Single(i => i.Id == "unpinned-candidate").PinnedSortOrder);
            Assert.Equal(1, afterPin.Items.Single(i => i.Id == "legacy-pinned").PinnedSortOrder);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Round3OutwardAuditContracts_TopMostPicker_NativeTextDrop_AndDetachedDragWatchdogs_StayWired()
    {
        string nativeDialogCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Platform/NativeFileOpenDialog.cs"));
        string rustProxyCode = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-thumbnail-proxy/src/main.rs"));
        string nativeTextDropCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.NativeTextDrop.cs"));
        string elevatedDragCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.ElevatedPointerDrag.cs"));
        string watchdogCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/DetachedOutboundDragWatchdog.cs"));

        Assert.Contains("\"--topmost\"", nativeDialogCode, StringComparison.Ordinal);
        Assert.Contains("ShouldUseTopMostDialogOwner", nativeDialogCode, StringComparison.Ordinal);
        Assert.Contains("\"--topmost\"", rustProxyCode, StringComparison.Ordinal);
        Assert.Contains("WS_EX_TOPMOST", rustProxyCode, StringComparison.Ordinal);
        Assert.Contains("AllowSetForegroundWindow(ASFW_ANY)", rustProxyCode, StringComparison.Ordinal);
        Assert.Contains("NativeFileDropTarget_TextDropEvent", nativeTextDropCode, StringComparison.Ordinal);
        // Capture the release target before changing tabs. A cached hover
        // must never authorize recycling after a menu or delayed dispatch.
        int capture = elevatedDragCode.IndexOf("var recycleTarget = CaptureRecycleTarget(screenX, screenY);", StringComparison.Ordinal);
        int switchTab = elevatedDragCode.IndexOf("await TryEnsureGroupTabDropTargetAsync(screenX, screenY)", StringComparison.Ordinal);
        Assert.True(capture >= 0 && switchTab > capture);
        Assert.Contains("!recycleTarget.Matches(CaptureRecycleTarget(screenX, screenY))", elevatedDragCode, StringComparison.Ordinal);
        Assert.Contains("recycleTarget: recycleTarget", elevatedDragCode, StringComparison.Ordinal);
        string dispatch = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.NativeDragDrop.cs"));
        Assert.Contains("!recycleTarget.Matches(CaptureRecycleTarget(screenX, screenY))", dispatch, StringComparison.Ordinal);
        Assert.DoesNotContain("droppedOnCustomRecycleBin = _nativeCustomRecycleBinHovered", dispatch, StringComparison.Ordinal);
        Assert.Contains("DetachedOutboundDragWatchdog", watchdogCode, StringComparison.Ordinal);
    }

    private sealed class RecordingFileStackSettings(
        IFileStackSettings inner,
        Action<IReadOnlyList<FileStackCustomRule>> onSetCustomRules) : IFileStackSettings
    {
        public FileStackSettingsSnapshot ReadAll() => inner.ReadAll();
        public void SetFileStackAutoStacking(bool enabled) => inner.SetFileStackAutoStacking(enabled);
        public void SetFileStackGroupBy(string? groupBy) => inner.SetFileStackGroupBy(groupBy);
        public void SetFileStackThreshold(int threshold) => inner.SetFileStackThreshold(threshold);
        public void SetFileStackOrderBy(string? orderBy) => inner.SetFileStackOrderBy(orderBy);
        public void SetFileStackOpenMode(string? openMode) => inner.SetFileStackOpenMode(openMode);
        public void SetFileStackPopoverLayout(string? layout) => inner.SetFileStackPopoverLayout(layout);
        public void SetFileStackPopoverStyle(string? style) => inner.SetFileStackPopoverStyle(style);
        public void SetFileStackUnmatchedBehavior(string? behavior) => inner.SetFileStackUnmatchedBehavior(behavior);
        public void SetFileStackCustomRules(IReadOnlyList<FileStackCustomRule>? rules)
        {
            onSetCustomRules(rules ?? []);
            inner.SetFileStackCustomRules(rules);
        }
    }
}
