using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed partial class ExplorerMenuTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Scope_ExcludesSiblingsOtherWidgetsAndMultiTargetBatches()
    {
        var entry = new OrganizationHistoryEntry
        {
            CanUndo = true, WidgetId = "work",
            Items = [new OrganizationHistoryItem { DestinationPath = @"C:\Work\Photo\a.jpg" }]
        };
        Assert.True(FileHistoryScope.Includes(entry, "work", @"c:\work\photo"));
        Assert.False(FileHistoryScope.Includes(entry, "work", @"C:\Work"));
        Assert.False(FileHistoryScope.Includes(entry, "notes", @"C:\Work\Photo"));
        entry.Items.Add(new OrganizationHistoryItem { DestinationPath = @"C:\Work\Photo2\b.jpg" });
        Assert.False(FileHistoryScope.Includes(entry, "work", @"C:\Work\Photo"));
        entry.Items.RemoveAt(1);
        entry.IsUndone = true;
        Assert.False(FileHistoryScope.Includes(entry, "work", @"C:\Work\Photo"));
    }

    [Fact]
    public void Groups_PreserveOrderWithinBucketsAndReorderOnlySections()
    {
        var now = new DateTime(2026, 12, 17);
        WidgetItem[] items = [
            new() { Name = "B", Path = "B.txt", FileSize = 52, LastModified = now },
            new() { Name = "C", Path = "C.csv", FileSize = 1024 * 1024, LastModified = now.AddDays(-1) },
            new() { Name = "A", Path = "A.TXT", FileSize = 0, LastModified = now.AddYears(-1) }];
        var groups = ExplorerGrouping.Partition(items, FileGrouping.Type, true, now, k => k);
        Assert.Equal("Widget.Stack.Category.Documents", Assert.Single(groups).Title);
        Assert.Equal(["B", "C", "A"], groups[0].Members.Select(item => item.Name));
        Assert.Equal(["A", "B", "C"], ExplorerGrouping.Partition(items, FileGrouping.Name, false,
            now, k => k).Select(g => g.Title));
        Assert.Equal(3, ExplorerGrouping.Partition(items, FileGrouping.Size, false, now, k => k).Count);
        Assert.Equal(["ExplorerMenu.Today", "ExplorerMenu.Yesterday", "ExplorerMenu.Older"],
            ExplorerGrouping.Partition(items, FileGrouping.DateModified, false, now, k => k).Select(g => g.Title));
    }

    [Fact]
    public async Task SortAndGrouping_AreExplicitAndPerFolder()
    {
        using var vm = await CreateAsync();
        vm.SetSortMode(WidgetSortMode.Name, true);
        vm.SetSortMode(WidgetSortMode.Name, true);
        Assert.True(vm.EffectiveSortDescending);
        vm.SetGrouping(FileGrouping.Type, true);
        Assert.False(vm.AutoStacking);
        Assert.NotEmpty(vm.Sections);
        var folders = vm.Sections.Single(part => part.Members.All(item => item.IsFolder));
        vm.SelectFilter(folders.Key);
        Assert.True(Assert.Single(vm.RenderedItems).IsFolder);
        vm.SelectFilter(null);
        Assert.Equal(vm.VisibleItems.Count(), vm.RenderedItems.Count);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
        Assert.Equal(FileGrouping.None, vm.GroupBy);
        vm.SetGrouping(FileGrouping.Size);
        Assert.True(await vm.NavigateUpAsync());
        Assert.Equal(FileGrouping.Type, vm.GroupBy);
        Assert.True(vm.GroupDescending);
        vm.SetSortMode(WidgetSortMode.Manual);
        Assert.Equal(FileGrouping.None, vm.GroupBy);
    }

    [Fact]
    public async Task AllDisplayModes_KeepExistingIconOverridesAndAdaptToWidth()
    {
        using var vm = await CreateAsync();
        foreach (var size in ExplorerGrouping.Presets)
        {
            vm.SetExplorerView(ExplorerView.Icons, size);
            Assert.Equal(size, vm.EffectiveIconSize);
        }
        foreach (var type in Enum.GetValues<ExplorerView>())
        {
            vm.SetExplorerView(type);
            Assert.Equal(type, vm.DisplayMode);
            Assert.Equal(type == ExplorerView.Icons, vm.IsIconMode);
        }
        vm.SetExplorerView(ExplorerView.Details);
        vm.UpdateDetailViewport(170);
        Assert.False(vm.ShowDetailSize);
        vm.UpdateDetailViewport(540);
        Assert.True(vm.ShowDetailDate && vm.ShowDetailType && vm.ShowDetailSize);
    }

    [Fact]
    public async Task ViewChanges_UseEnoughPixelsForTilesAndContentWithoutChangingTheIconPreset()
    {
        var settings = new SettingsService(Path.Combine(_temp, "settings"));
        using var vm = await CreateAsync(settings);
        int globalNotifications = 0;
        settings.SettingsChanged += () => globalNotifications++;
        vm.SetExplorerView(ExplorerView.Icons, 24);
        int small = vm.ComputeCurrentIconRequestSignature();
        vm.SetExplorerView(ExplorerView.List);
        vm.SetExplorerView(ExplorerView.Details);
        vm.SetExplorerView(ExplorerView.Tiles);
        Assert.Equal(36, vm.ListIconSize);
        Assert.NotEqual(small, vm.ComputeCurrentIconRequestSignature());
        vm.SetExplorerView(ExplorerView.Content);
        Assert.Equal(48, vm.ListIconSize);
        int content = vm.ComputeCurrentIconRequestSignature();
        Assert.Equal(24, vm.EffectiveIconSize);
        vm.SetIconRasterizationScale(1.5);
        int scaledContent = vm.ComputeCurrentIconRequestSignature();
        Assert.NotEqual(content, scaledContent);
        vm.ToggleViewMode();
        Assert.Equal(ExplorerView.Icons, vm.DisplayMode);
        Assert.NotEqual(scaledContent, vm.ComputeCurrentIconRequestSignature());
        vm.ToggleViewMode();
        Assert.Equal(ExplorerView.Content, vm.DisplayMode);
        Assert.Equal(scaledContent, vm.ComputeCurrentIconRequestSignature());
        vm.SetExplorerView(ExplorerView.Icons, 48);
        Assert.Equal(scaledContent, vm.ComputeCurrentIconRequestSignature());
        vm.SetIconRasterizationScale(1);
        Assert.Equal(content, vm.ComputeCurrentIconRequestSignature());
        vm.SetExplorerView(ExplorerView.Icons, 24);
        Assert.Equal(small, vm.ComputeCurrentIconRequestSignature());
        Assert.Equal(0, globalNotifications);
    }

    [Fact]
    public async Task LayoutAndRename_SupportUndoRedoAndFailClosedOnReplacement()
    {
        using var vm = await CreateAsync();
        vm.SetSortMode(WidgetSortMode.Size, false);
        var sort = vm.NextFolderEdit(false)!;
        Assert.Equal(FolderEditKind.Layout, sort.Kind);
        Assert.True(await vm.ReplayFolderEditAsync(sort, false, IntPtr.Zero));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.Equal(WidgetSortMode.Size, vm.EffectiveSortMode);
        var item = vm.Items.First(x => !x.IsFolder);
        var old = item.Path;
        await vm.RenameItemAsync(item, "renamed.txt");
        var renamed = item.Path;
        var undo = vm.NextFolderEdit(false)!;
        Assert.Equal(FolderEditKind.Rename, undo.Kind);
        Assert.True(await vm.ReplayFolderEditAsync(undo, false, IntPtr.Zero));
        Assert.True(File.Exists(old));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.True(File.Exists(renamed));
        File.Move(renamed, Path.Combine(_temp, "original"));
        File.WriteAllText(renamed, "replacement");
        Assert.False(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        Assert.Equal("replacement", File.ReadAllText(renamed));
    }

    [Fact]
    public async Task Moves_AreScopedAndReplayOnlyAfterExactUndo()
    {
        using var vm = await CreateAsync();
        var input = Path.Combine(_temp, "source.txt");
        File.WriteAllText(input, "sample");
        await vm.ImportPathsAsync([input], moveWhenMapped: true);
        var entry = vm.NextFolderEdit(false)!;
        Assert.Equal(FolderEditKind.Move, entry.Kind);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
        Assert.Null(vm.GetLatestUndoableHistory());
        Assert.False(await vm.ReplayFolderEditAsync(entry, false, IntPtr.Zero));
        Assert.True(await vm.NavigateUpAsync());
        Assert.True(await vm.ReplayFolderEditAsync(entry, false, IntPtr.Zero));
        Assert.True(File.Exists(input));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.False(File.Exists(input));
        Assert.Equal("sample", File.ReadAllText(Path.Combine(vm.CurrentFolderPath!, "source.txt")));
    }

    [Fact]
    public async Task Copies_RejectOverwrittenAndModifiedOutputs()
    {
        using var vm = await CreateAsync();
        string file = vm.Items.First(i => !i.IsFolder).Path;
        await vm.RememberCopiesAsync([new("somewhere", file) { HadOverwrite = true }]);
        Assert.Null(vm.NextFolderEdit(false));
        string input = Path.Combine(_temp, "source.txt");
        File.WriteAllText(input, "a");
        await vm.ImportPathsAsync([input], moveWhenMapped: false);
        var copy = vm.NextFolderEdit(false)!;
        Assert.Equal(FolderEditKind.Copy, copy.Kind);
        string output = Path.Combine(vm.CurrentFolderPath!, "source.txt");
        File.AppendAllText(output, "b");
        Assert.False(await vm.ReplayFolderEditAsync(copy, false, IntPtr.Zero));
        Assert.Equal("ab", File.ReadAllText(output));
    }

    [Fact]
    public async Task UndoCopy_NeverRecyclesContentAddedAfterAFolderWasCopied()
    {
        using var vm = await CreateAsync();
        var source = Directory.CreateDirectory(Path.Combine(_temp, "Album")).FullName;
        File.WriteAllText(Path.Combine(source, "cover.txt"), "initial");
        await vm.ImportPathsAsync([source], moveWhenMapped: false);
        string folder = Path.Combine(vm.CurrentFolderPath!, "Album");
        var receipt = vm.NextFolderEdit(false)!;
        Assert.Equal(FolderEditKind.Copy, receipt.Kind);
        DateTime timestamp = Directory.GetLastWriteTimeUtc(folder);
        File.WriteAllText(Path.Combine(folder, "new.txt"), "not part of the copy");
        Directory.SetLastWriteTimeUtc(folder, timestamp);
        Assert.False(await vm.ReplayFolderEditAsync(receipt, false, IntPtr.Zero));
        Assert.True(File.Exists(Path.Combine(folder, "new.txt")));
    }

    [Fact]
    public async Task GroupingUndo_IsolatedFromSiblingSortChanges()
    {
        using var vm = await CreateAsync();
        vm.SetGrouping(FileGrouping.Type);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
        vm.SetSortMode(WidgetSortMode.Size, true);
        Assert.True(await vm.NavigateUpAsync());
        var action = vm.NextFolderEdit(false)!;
        Assert.True(await vm.ReplayFolderEditAsync(action, false, IntPtr.Zero));
        Assert.Equal(FileGrouping.None, vm.GroupBy);
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.Equal(FileGrouping.Type, vm.GroupBy);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
        Assert.Equal(WidgetSortMode.Size, vm.EffectiveSortMode);
        Assert.True(vm.EffectiveSortDescending);
    }

    [Fact]
    public async Task OpenHere_LeavesExplorerDefaultUntouchedAfterTheReturnToRoot()
    {
        using var vm = await CreateAsync();
        FileWidgetFolderOpenBehaviorNames.SetOverride(vm.Config, FileWidgetFolderOpenBehaviorNames.Explorer);
        Assert.False(vm.IsEmbeddedFolderNavigationEnabled);
        Assert.True(await vm.BrowseFolderOnceAsync(vm.Items.Single(x => x.IsFolder), () => { }));
        Assert.True(vm.CanNavigateUp);
        Assert.True(await vm.NavigateUpAsync());
        Assert.False(vm.IsEmbeddedFolderNavigationEnabled);
        Assert.Equal(FileWidgetFolderOpenBehaviorNames.Explorer, FileWidgetFolderOpenBehaviorNames.GetOverride(vm.Config));
    }

    [Fact]
    public async Task GroupingAndAutoStacking_AreMutuallyExclusiveWithoutTouchingFiles()
    {
        using var vm = await CreateAsync();
        var paths = vm.Items.Select(item => item.Path).ToArray();
        vm.SetAutoStacking(true);
        Assert.True(vm.AutoStacking);
        vm.SetGrouping(FileGrouping.Name);
        Assert.False(vm.AutoStacking);
        vm.SetAutoStacking(true);
        Assert.Equal(FileGrouping.None, vm.GroupBy);
        Assert.True(vm.AutoStacking);
        Assert.All(paths, path => Assert.True(File.Exists(path) || Directory.Exists(path)));
    }

    [Fact]
    public void MenuLabels_AreAvailableInResidentHostAndSizeFallbacksStayBounded()
    {
        foreach (var key in new[] { "Settings.ManagedStorage.OpenTooltip", "Settings.Nav.FileWidget",
            "Settings.FileWidget.FolderOpenBehavior.Embedded", "Settings.Caption.Alignment" })
            Assert.False(LocalizationService.IsPureSettingsUiKey(key));
        Assert.Equal(SettingsService.DefaultIconSize, SettingsService.NormalizeIconSize(double.NaN));
        Assert.Equal(SettingsService.MaxIconSize, SettingsService.NormalizeIconSize(double.MaxValue));
        Assert.Equal(SettingsService.DefaultTextSize, SettingsService.NormalizeTextSize(double.NegativeInfinity));
        Assert.Equal(SettingsService.MinTextSize, SettingsService.NormalizeTextSize(0));
    }

    [Fact]
    public async Task Review_DelayedCopyNotificationAloneCannotAuthoriseRecyclingAnUnrelatedFile()
    {
        using var vm = await CreateAsync();
        string other = Path.Combine(vm.CurrentFolderPath!, "test.txt");
        await vm.RememberCopiesAsync([new FileService.FileTransferResult(Path.Combine(_temp, "gone"), other)]);
        Assert.Null(vm.NextFolderEdit(false));
        Assert.Equal("test", File.ReadAllText(other));
    }

    [Fact]
    public void Review_RestoreMustNotAdoptAnEditOrNewDescendantsForRedo()
    {
        string source = Directory.CreateDirectory(Path.Combine(_temp, "source")).FullName;
        string restored = Path.Combine(_temp, "restored");
        File.WriteAllText(Path.Combine(source, "a.txt"), "value");
        var identity = FileService.ReadHistoryStamp(source)!.Value.Identity;
        var tree = FolderCopyReceipt.Capture(source)!;
        Directory.Move(source, restored);
        string file = Path.Combine(restored, "a.txt");
        // Two immediate attribute changes can fall on the same Windows clock
        // tick. Require a real metadata transition before comparing receipts.
        var originalAttributes = File.GetAttributes(file);
        var initial = FileService.ReadHistoryStamp(file)!.Value;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            File.SetAttributes(file, originalAttributes ^ FileAttributes.Hidden);
            File.SetAttributes(file, originalAttributes);
            return FileService.ReadHistoryStamp(file) is { } stamp &&
                stamp.ChangeTime != initial.ChangeTime;
        }, TimeSpan.FromSeconds(2)));
        Assert.Equal(initial.Identity, FileService.ReadHistoryStamp(file)!.Value.Identity);
        var returnedTree = FolderCopyReceipt.Capture(restored)!;
        Assert.False(tree.MatchesSnapshot(returnedTree));
        Assert.True(FileService.MatchesRestoredEntry(identity, tree,
            FileService.ReadHistoryStamp(restored)!.Value, returnedTree));
        var beforeEdit = FileService.ReadHistoryStamp(file)!.Value;
        File.AppendAllText(file, " changed");
        Assert.False(FileService.MatchesRestoredEntry(beforeEdit.Identity, null,
            FileService.ReadHistoryStamp(file)!.Value, null));
        Assert.False(FileService.MatchesRestoredEntry(identity, tree,
            FileService.ReadHistoryStamp(restored)!.Value, FolderCopyReceipt.Capture(restored)));
        File.WriteAllText(Path.Combine(restored, "extra.txt"), "added");
        Assert.False(FileService.MatchesRestoredEntry(identity, tree,
            FileService.ReadHistoryStamp(restored)!.Value, FolderCopyReceipt.Capture(restored)));
    }

    [Fact]
    public void Review_FolderReceiptDetectsSameLengthEditWithRestoredWriteTime()
    {
        Directory.CreateDirectory(_temp);
        string file = Path.Combine(_temp, "work.txt");
        File.WriteAllText(file, "old");
        var time = File.GetLastWriteTimeUtc(file);
        var receipt = FolderCopyReceipt.Capture(_temp)!;
        Assert.True(receipt.Matches(_temp));
        File.WriteAllText(file, "new");
        File.SetLastWriteTimeUtc(file, time);
        Assert.False(receipt.Matches(_temp));
    }

    [Fact]
    public async Task FolderTransfer_OnlyActualWritesClearTheMatchingRedoBranch()
    {
        using var vm = await CreateAsync();
        string folder = vm.CurrentFolderPath!;
        vm.SetSortMode(WidgetSortMode.Size, false);
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        var existing = vm.NextFolderEdit(true);
        Assert.NotNull(existing);

        async Task Cancel(string target, FileService.FileTransferResult[] completed)
        {
            var cause = new FileService.FileTransferCanceledException(completed, default);
            var seen = await Assert.ThrowsAsync<FileService.FileTransferCanceledException>(() =>
                vm.TrackFolderTransferAsync(target, Task.FromException<int>(cause), static n => n));
            Assert.Same(cause, seen);
        }

        string child = Path.Combine(folder, "child");
        await Cancel(folder, []);
        Assert.Equal(existing, vm.NextFolderEdit(true));
        await vm.TrackFolderTransferAsync(folder, Task.FromResult(0), static n => n);
        Assert.Equal(existing, vm.NextFolderEdit(true));
        await Cancel(child, [new("from", Path.Combine(child, "done"))]);
        Assert.Equal(existing, vm.NextFolderEdit(true));
        await Cancel(folder, [new("from", Path.Combine(folder, "done"))]);
        Assert.Null(vm.NextFolderEdit(true));
    }

    [Fact]
    public void PartialSkip_ShowsTheCompletedCountOnlyWhenSomethingWasTransferred()
    {
        var localization = new LocalizationService(new SettingsService(Path.Combine(_temp, "settings")));
        string Message(int count, bool? moved) =>
            DeskBox.Controls.WidgetContents.FileSurfaceContent.FormatSkippedTransferFeedback(
                localization, 2, count, moved);
        string skipped = localization.Format("Widget.Import.UserSkipped", 2);
        Assert.Equal(skipped, Message(0, true));
        foreach (var (moved, key) in new (bool?, string)[]
            { (true, "Widget.MovedCount"), (false, "Widget.CopyCount"), (null, "Widget.FilesImported") })
        {
            var message = Message(3, moved);
            Assert.Contains(localization.Format(key, 3), message);
            Assert.Contains(skipped, message);
        }
    }

    [Fact]
    public async Task Review_RedoRejectsReplacementOfParentDirectoryAtSamePath()
    {
        using var vm = await CreateAsync();
        string work = vm.CurrentFolderPath!;
        string input = Path.Combine(_temp, "picture.txt");
        File.WriteAllText(input, "original");
        await vm.ImportPathsAsync([input], moveWhenMapped: true);
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        var redo = vm.NextFolderEdit(true)!;
        Directory.Move(work, work + "-previous");
        Directory.CreateDirectory(work);
        Assert.False(await vm.ReplayFolderEditAsync(redo, true, IntPtr.Zero));
        Assert.True(File.Exists(input));
        Assert.Empty(Directory.GetFileSystemEntries(work));
    }

    [Fact]
    public async Task Review_NewDescendantIsNotCarriedAlongByAnOldMoveRedo()
    {
        using var vm = await CreateAsync();
        string input = Directory.CreateDirectory(Path.Combine(_temp, "Photos")).FullName;
        File.WriteAllText(Path.Combine(input, "original.txt"), "owned");
        await vm.ImportPathsAsync([input], moveWhenMapped: true);
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        var redo = vm.NextFolderEdit(true)!;
        var saved = Directory.GetLastWriteTimeUtc(input);
        File.WriteAllText(Path.Combine(input, "later.txt"), "unrelated");
        Directory.SetLastWriteTimeUtc(input, saved);
        Assert.False(await vm.ReplayFolderEditAsync(redo, true, IntPtr.Zero));
        Assert.True(File.Exists(Path.Combine(input, "later.txt")));
    }

    [Fact]
    public async Task Review_UndoMoveRefusesAChangedDescendantBeforeMovingAnyBatchMember()
    {
        using var vm = await CreateAsync();
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "Batch")).FullName;
        var plain = Path.Combine(_temp, "other.txt");
        File.WriteAllText(plain, "first");
        File.WriteAllText(Path.Combine(dir, "second.txt"), "second");
        await vm.ImportPathsAsync([plain, dir], moveWhenMapped: true);
        var action = vm.NextFolderEdit(false)!;
        var output = Path.Combine(vm.CurrentFolderPath!, "Batch", "second.txt");
        DateTime stamp = File.GetLastWriteTimeUtc(output);
        File.WriteAllText(output, "edited");
        File.SetLastWriteTimeUtc(output, stamp);
        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ReplayFolderEditAsync(action, false, IntPtr.Zero));
        Assert.False(File.Exists(plain));
        Assert.Equal("first", File.ReadAllText(Path.Combine(vm.CurrentFolderPath!, "other.txt")));
        Assert.Equal("edited", File.ReadAllText(output));
    }

    [Fact]
    public async Task Review_MoveRestoreDoesNotClobberAnotherFileWithTheOriginalName()
    {
        using var vm = await CreateAsync();
        string path = Path.Combine(_temp, "conflict.txt");
        File.WriteAllText(path, "owned");
        await vm.ImportPathsAsync([path], moveWhenMapped: true);
        File.WriteAllText(path, "unrelated");
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        Assert.Equal("unrelated", File.ReadAllText(path));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.Equal("unrelated", File.ReadAllText(path));
        Assert.Equal("owned", File.ReadAllText(Path.Combine(vm.CurrentFolderPath!, "conflict.txt")));
    }

    [Fact]
    public async Task Review_LateReceiptRejectsAReplacementAfterTheTransferActuallyCompleted()
    {
        using var vm = await CreateAsync();
        string destination = Path.Combine(vm.CurrentFolderPath!, "arrived.txt");
        File.WriteAllText(destination, "first");
        var receipt = new FileService.FileTransferResult("source", destination).WithCopyReceipt();
        File.Move(destination, Path.Combine(_temp, "relocated.txt"));
        File.WriteAllText(destination, "not mine");
        await vm.RememberCopiesAsync([receipt]);
        Assert.Null(vm.NextFolderEdit(false));
        Assert.Equal("not mine", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData(WidgetSortMode.Name)]
    [InlineData(WidgetSortMode.Manual)]
    public async Task RefreshKeepsSelectionAndHydratedIconUntilFileVersionChanges(WidgetSortMode sort)
    {
        using var vm = await CreateAsync();
        if (vm.EffectiveSortMode != sort) vm.SetSortMode(sort);
        var file = vm.Items.Single(item => item.Name == "test.txt");
        var bitmap = (Microsoft.UI.Xaml.Media.Imaging.BitmapImage)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                typeof(Microsoft.UI.Xaml.Media.Imaging.BitmapImage));
        file.Icon = bitmap;
        file.IsSelected = true;
        file.IsCut = true;
        file.HydratedIconFileSize = file.FileSize;
        file.HydratedIconStamp = file.LastModified;
        int signature = vm.ComputeCurrentIconRequestSignature();
        file.HydratedIconRequestSignature = signature;
        File.Delete(Path.Combine(_temp, "Work", "a.csv"));
        await vm.RefreshFolderContentsAsync();
        Assert.Same(file, vm.Items.Single(item => item.Name == "test.txt"));
        Assert.Same(bitmap, file.Icon);
        Assert.Equal(signature, file.HydratedIconRequestSignature);
        Assert.False(file.IsProvisionalIcon);
        Assert.True(file.IsSelected);
        Assert.True(file.IsCut);

        File.AppendAllText(file.Path, "different length");
        await vm.RefreshFolderContentsAsync();
        Assert.Same(file, vm.Items.Single(item => item.Name == "test.txt"));
        Assert.Null(file.Icon);
        Assert.Equal(0, file.HydratedIconRequestSignature);
    }

    [Fact]
    public async Task EqualLengthButReplacedProjectionStillReleasesDepartedIcon()
    {
        using var vm = await CreateAsync();
        var file = vm.Items.Single(item => item.Name == "test.txt");
        int index = vm.RenderedItems.IndexOf(file);
        Assert.True(index >= 0);
        file.Icon = (Microsoft.UI.Xaml.Media.Imaging.BitmapImage)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                typeof(Microsoft.UI.Xaml.Media.Imaging.BitmapImage));
        Assert.Equal(0, vm.ReleaseUnrenderedItemIcons());
        Assert.NotNull(file.Icon);
        vm.RenderedItems[index] = new WidgetItem { Path = file.Path };
        Assert.Equal(1, vm.ReleaseUnrenderedItemIcons());
        Assert.Null(file.Icon);
    }

    private async Task<WidgetViewModel> CreateAsync(SettingsService? settings = null)
    {
        string folder = Path.Combine(_temp, "Work");
        Directory.CreateDirectory(Path.Combine(folder, "child"));
        File.WriteAllText(Path.Combine(folder, "test.txt"), "test");
        File.WriteAllText(Path.Combine(folder, "a.csv"), "1,2,3");
        settings ??= new SettingsService(Path.Combine(_temp, "settings"));
        await settings.LoadAsync();
        settings.Settings.ShowFileExtensions = true;
        settings.Settings.FileWidgetFolderOpenBehavior = FileWidgetFolderOpenBehaviorNames.Embedded;
        var config = new WidgetConfig { Name = "Work", MappedFolderPath = folder,
            FollowsDefaultStoragePath = false, SortMode = WidgetSortMode.Name };
        settings.Settings.Widgets.Add(config);
        var files = new FileService();
        var vm = new WidgetViewModel(config, files, TestOrganizerServices.Create(settings, files), settings, null);
        await vm.InitializeAsync();
        return vm;
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }
}
