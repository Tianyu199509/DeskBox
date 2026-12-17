using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed partial class ExplorerMenuTests
{
    [Fact]
    public void SmartCategoriesUseFileFamiliesAndDoNotSplitEachChineseInitial()
    {
        string[] names = ["截图.png", "素材.JPG", "01.txt", "02.pdf", "实验.mp4", "数据.csv", "app.lnk", "tmp.7z"];
        var files = names.Select(x => new WidgetItem { Name = x, Path = x }).ToArray();
        var byType = ExplorerGrouping.Partition(files, FileGrouping.Type, false, DateTime.Today, s => s);
        Assert.Equal(2, byType.Single(x => x.Title == "Widget.Stack.Category.Images").Members.Length);
        Assert.Equal(3, byType.Single(x => x.Title == "Widget.Stack.Category.Documents").Members.Length);
        Assert.Single(byType.Single(x => x.Title == "FileFilter.Shortcuts").Members);
        Assert.Single(byType.Single(x => x.Title == "Widget.Stack.Category.Archives").Members);
        var byName = ExplorerGrouping.Partition(files, FileGrouping.Name, false, DateTime.Today, s => s);
        Assert.Equal(4, byName.Single(x => x.Title == "FileFilter.Han").Members.Length);
        Assert.Equal(2, byName.Single(x => x.Title == "0–9").Members.Length);
    }

    [Fact]
    public async Task FlatFilterSurvivesViewChangesAndDoesNotMutateSourceOrOrder()
    {
        using var vm = await CreateAsync();
        var items = vm.Items.ToArray();
        vm.SetGrouping(FileGrouping.Type);
        var documents = vm.Sections.Single(s => s.Members.Any(x => !x.IsFolder));
        vm.SelectFilter(documents.Key);
        foreach (var mode in Enum.GetValues<ExplorerView>())
        {
            vm.SetExplorerView(mode);
            Assert.Equal(documents.Members, vm.RenderedItems.ToArray());
            Assert.DoesNotContain(vm.RenderedItems, item => item.IsFolder);
            Assert.Equal(items, vm.Items.ToArray());
        }
        vm.SelectFilter(null);
        Assert.Equal(items, vm.Items.ToArray());
        Assert.Equal(items.Length, vm.RenderedItems.Count);
    }

    [Fact]
    public async Task AssignMultipleLabelsAndKeepUntouchedMixedMembership()
    {
        using var vm = await CreateAsync();
        var members = vm.Items.Where(i => !i.IsFolder).ToArray();
        var first = await vm.CaptureTagTargetsAsync([members[0]]);
        Assert.NotNull(first);
        Assert.True(await vm.AssignTagsAsync(first, new Dictionary<string, bool>(), "待审"));
        var second = await vm.CaptureTagTargetsAsync(members);
        Assert.NotNull(second);
        Assert.True(await vm.AssignTagsAsync(second, new Dictionary<string, bool>(), "常用", 2));
        var a = vm.Tags.Tags[0];
        var b = vm.Tags.Tags[1];
        Assert.Single(a.Members);
        Assert.Equal(2, b.Members.Count);
        Assert.False(vm.EditTags(t => t.Save(null, "  常用 ", 1, false)));
        Assert.True(vm.EditTags(t => t.Save(a.Id, "复核", 3, true)));
        Assert.True(vm.EditTags(t => t.Reorder(b.Id, -1)));
        Assert.Equal("常用", vm.Tags.Tags[0].Name);
        var restored = FileTagCatalog.Decode(vm.Config.Metadata[FileTagCatalog.MetadataKey]);
        Assert.NotNull(restored);
        Assert.Equal(3, restored.Find(a.Id)!.Color);
        Assert.Single(restored.Find(a.Id)!.Members);
        Assert.True(await vm.AssignTagsAsync(second, new Dictionary<string, bool> { [a.Id] = false }));
        Assert.Empty(vm.Tags.Find(a.Id)!.Members);
        Assert.Equal(2, vm.Tags.Find(b.Id)!.Members.Count);
    }

    [Fact]
    public async Task LabelDeletionAndUndoRedoNeverDeleteFilesOrReplayThePreviousFileOperation()
    {
        using var vm = await CreateAsync();
        var file = vm.Items.Single(i => Path.GetFileName(i.Path) == "test.txt");
        await vm.RenameItemAsync(file, "kept.txt");
        var path = file.Path;
        string text = File.ReadAllText(path);
        var target = await vm.CaptureTagTargetsAsync([file]);
        Assert.NotNull(target);
        Assert.True(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "Flag"));
        var tag = Assert.Single(vm.Tags.Tags);
        Assert.True(vm.EditTags(t => t.Tags.RemoveAll(x => x.Id == tag.Id) == 1));
        foreach (var redo in new[] { false, true, false, false, true })
        {
            var token = vm.NextFolderEdit(redo)!;
            Assert.Equal(FolderEditKind.Tags, token.Kind);
            Assert.True(await vm.ReplayFolderEditAsync(token, redo, IntPtr.Zero));
            Assert.Equal(text, File.ReadAllText(path));
        }
        Assert.Contains(target.Files[0].Key, vm.Tags.Find(tag.Id)!.Members);
    }

    [Fact]
    public async Task RenameMaintainsIdentityOnUndoAndRedoButAReplacementDoesNotInherit()
    {
        using var vm = await CreateAsync();
        var file = vm.Items.Single(x => Path.GetFileName(x.Path) == "test.txt");
        var target = await vm.CaptureTagTargetsAsync([file]);
        Assert.NotNull(target);
        Assert.True(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "Flag"));
        var original = file.Path;
        var key = target.Files.Single().Key;
        await vm.RenameItemAsync(file, "renamed.txt");
        var dest = file.Path;
        Assert.NotEqual(original, dest);
        Assert.Equal(FolderEditKind.Rename, vm.NextFolderEdit(false)!.Kind);
        Assert.Equal(key, FileTagCatalog.Identify(dest));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        Assert.Equal(key, FileTagCatalog.Identify(original));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.Equal(key, FileTagCatalog.Identify(dest));
        File.Move(dest, Path.Combine(_temp, "stored.txt"));
        File.WriteAllText(dest, "replacement");
        Assert.DoesNotContain(FileTagCatalog.Identify(dest)!, Assert.Single(vm.Tags.Tags).Members);
        Assert.False(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        Assert.Equal("replacement", File.ReadAllText(dest));
    }

    [Fact]
    public async Task ReplacementMidEditAbortsTheWholeSelection()
    {
        using var vm = await CreateAsync();
        var selected = vm.Items.Where(x => !x.IsFolder).ToArray();
        var snapshot = await vm.CaptureTagTargetsAsync(selected);
        Assert.NotNull(snapshot);
        var path = selected[1].Path;
        File.Move(path, Path.Combine(_temp, "prior.txt"));
        File.WriteAllText(path, "other");
        Assert.False(await vm.AssignTagsAsync(snapshot, new Dictionary<string, bool>(), "Do not apply"));
        Assert.Empty(vm.Tags.Tags);
        Assert.Equal("other", File.ReadAllText(path));
        Assert.True(File.Exists(selected[0].Path));
    }

    [Fact]
    public async Task DelayedPanelAndCorruptMetadataCannotOverwriteExistingLabels()
    {
        using var vm = await CreateAsync();
        var selected = vm.Items.Where(x => !x.IsFolder).ToArray();
        var target = (await vm.CaptureTagTargetsAsync(selected))!;
        Assert.False(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "Late", stillActive: () => false));
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(x => x.IsFolder)));
        Assert.False(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "Wrong folder"));
        vm.Config.Metadata[FileTagCatalog.MetadataKey] = "{invalid";
        Assert.False(vm.EditTags(book => book.Save(null, "Do not overwrite", 0, true)));
        Assert.Equal("{invalid", vm.Config.Metadata[FileTagCatalog.MetadataKey]);
    }

    [Fact]
    public async Task FilteringLargeFoldersProjectsBeforeTheRenderWindowAndKeepsAnEmptyFilter()
    {
        using var vm = await CreateAsync();
        string root = vm.CurrentFolderPath!;
        for (int i = 0; i < 360; i++) File.WriteAllText(Path.Combine(root, $"a{i:000}.txt"), "text");
        string last = Path.Combine(root, "z-last.jpg");
        File.WriteAllText(last, "test");
        await vm.RefreshFolderContentsAsync();
        vm.SetGrouping(FileGrouping.Type);
        var image = vm.Sections.Single(g => g.Members.Any(i => i.Path == last));
        vm.SelectFilter(image.Key);
        Assert.Equal(last, Assert.Single(vm.RenderedItems).Path);
        File.Move(last, Path.Combine(_temp, "relocated.jpg"));
        await vm.RefreshFolderContentsAsync();
        Assert.True(vm.IsFiltered);
        Assert.Empty(vm.RenderedItems);
        Assert.True(vm.Items.Count >= 360);
        vm.SelectFilter(null);
        Assert.NotEmpty(vm.RenderedItems);
    }

    [Fact]
    public async Task VerifiedVolumeChangesRetainTagsAcrossMoveUndoAndRedoWithoutTaggingCopies()
    {
        using var vm = await CreateAsync();
        var item = vm.Items.Single(x => Path.GetFileName(x.Path) == "test.txt");
        var original = FileService.TryCaptureSourceIdentity(item.Path)!.Value;
        var key = FileTagCatalog.KeyOf(original)!;
        var target = (await vm.CaptureTagTargetsAsync([item]))!;
        Assert.True(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "Archive"));
        string source = item.Path;
        string destination = Path.Combine(_temp, "copy.txt");
        File.Copy(source, destination);
        var copied = FileService.TryCaptureSourceIdentity(destination)!.Value;
        var receipt = new FileService.FileTransferResult(source, destination);
        Assert.False(FileTagCatalog.CarryMoves([vm.Config], [receipt]));
        Assert.DoesNotContain(FileTagCatalog.Identify(destination)!, vm.Tags.Tags[0].Members);
        var moved = copied with { VolumeSerialNumber = copied.VolumeSerialNumber ^ 3UL };
        var move = receipt with { MovedIdentities = [(original, moved)] };
        Assert.False(FileTagCatalog.CarryMoves([vm.Config], [move with { HadOverwrite = true }]));
        Assert.True(FileTagCatalog.CarryMoves([vm.Config], [move]));
        Assert.Equal(key, FileTagCatalog.Resolve(vm.Config, FileTagCatalog.KeyOf(moved)));
        var returned = original with { CreationTimeUtc = original.CreationTimeUtc!.Value.AddMinutes(1) };
        Assert.True(FileTagCatalog.CarryMoves([vm.Config], [move with { MovedIdentities = [(moved, returned)] }]));
        Assert.Equal(key, FileTagCatalog.Resolve(vm.Config, FileTagCatalog.KeyOf(returned)));
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(false)!, false, IntPtr.Zero));
        Assert.Empty(vm.Tags.Tags);
        Assert.True(await vm.ReplayFolderEditAsync(vm.NextFolderEdit(true)!, true, IntPtr.Zero));
        Assert.Contains(FileTagCatalog.Resolve(vm.Config, FileTagCatalog.KeyOf(returned))!, vm.Tags.Tags[0].Members);
        Assert.Equal("test", File.ReadAllText(destination));
    }

    [Fact]
    public async Task TaggedFilesAndEmptyTagSelectionAreIsolatedByDirectory()
    {
        using var vm = await CreateAsync();
        var file = vm.Items.Single(x => Path.GetFileName(x.Path) == "test.txt");
        var folder = vm.Items.Single(x => x.IsFolder);
        var targets = (await vm.CaptureTagTargetsAsync([file]))!;
        Assert.True(await vm.AssignTagsAsync(targets, new Dictionary<string, bool>(), "Pinned"));
        vm.SetGrouping(FileGrouping.Tags);
        var key = vm.Tags.Tags[0].Id;
        vm.SelectFilter(key);
        await WaitForTags(vm);
        Assert.Equal(file.Path, Assert.Single(vm.RenderedItems).Path);
        Assert.True(await vm.NavigateIntoFolderAsync(folder));
        Assert.Equal(FileGrouping.None, vm.GroupBy);
        vm.SetGrouping(FileGrouping.Tags);
        vm.SelectFilter(key);
        Assert.Empty(vm.RenderedItems);
        Assert.True(await vm.NavigateUpAsync());
        await WaitForTags(vm);
        Assert.Equal(file.Path, Assert.Single(vm.RenderedItems).Path);
        vm.SelectFilter(FileTagCatalog.Untagged);
        Assert.DoesNotContain(vm.RenderedItems, i => i.Path == file.Path);
        Assert.Equal(2, vm.RenderedItems.Count);
        vm.SelectFilter(null);
        Assert.Equal(3, vm.RenderedItems.Count);
    }

    [Fact]
    public async Task TagAssignmentHasNoAuthorityOverChangedDirectoryOrOtherFileHistory()
    {
        using var vm = await CreateAsync();
        var selection = vm.Items.Take(2).ToArray();
        var target = (await vm.CaptureTagTargetsAsync(selection))!;
        Assert.True(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "Current"));
        var action = vm.NextFolderEdit(false)!;
        Assert.Equal(FolderEditKind.Tags, action.Kind);
        var other = FileTagCatalog.Decode(vm.Config.Metadata[FileTagCatalog.MetadataKey])!;
        Assert.True(other.Save(null, "External", 2, true));
        FileTagCatalog.Store(vm.Config, other.Encode());
        Assert.False(await vm.ReplayFolderEditAsync(action, false, IntPtr.Zero));
        Assert.Equal(2, vm.Tags.Tags.Count);
        Assert.All(selection, i => Assert.True(Path.Exists(i.Path)));
    }

    [Fact]
    public void BothSurfacesUseTheSameFlatRenderWindowInNativeAot()
    {
        var folder = "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.";
        string view = File.ReadAllText(TestPaths.FromRepository(folder + "xaml"));
        string code = File.ReadAllText(TestPaths.FromRepository(folder + "xaml.cs"));
        string render = File.ReadAllText(TestPaths.FromRepository(folder + "ExplorerView.cs"));
        Assert.DoesNotContain("GroupStyle", view);
        Assert.DoesNotContain("CollectionViewSource", render);
        Assert.Contains("activeView.ItemsSource = ViewModel.RenderedItems", code);
        Assert.Contains("FileFilterBar", view);
    }

    private static async Task WaitForTags(WidgetViewModel vm)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (vm.IndexingTags) await Task.Delay(15, deadline.Token);
    }

    [Fact]
    public async Task HiddenSelectionCannotBeDeletedOrRenamedByALateCommand()
    {
        using var vm = await CreateAsync();
        var files = vm.Items.Where(x => !x.IsFolder).ToArray();
        var folder = vm.Items.Single(i => i.IsFolder);
        vm.SetGrouping(FileGrouping.Type);
        vm.SelectFilter(vm.Sections.Single(s => s.Members.Contains(folder)).Key);
        var result = await vm.DeleteItemsAsync([files[0], folder], recycle: false);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(2, result.Failures.Count);
        await Assert.ThrowsAsync<IOException>(() => vm.RenameItemAsync(files[0], "blocked.txt"));
        Assert.True(File.Exists(files[0].Path));
        Assert.True(Directory.Exists(folder.Path));
        Assert.Null(await vm.CaptureTagTargetsAsync(files));
    }

    [Fact]
    public async Task StaleTagCannotAuthorizeDeletionOfTheNewObjectAtTheSamePath()
    {
        using var vm = await CreateAsync();
        var files = vm.Items.Where(i => !i.IsFolder).ToArray();
        var targets = (await vm.CaptureTagTargetsAsync(files))!;
        Assert.True(await vm.AssignTagsAsync(targets, new Dictionary<string, bool>(), "Safe"));
        vm.SetGrouping(FileGrouping.Tags);
        vm.SelectFilter(vm.Tags.Tags[0].Id);
        await WaitForTags(vm);
        var path = files[1].Path;
        File.Move(path, Path.Combine(_temp, "relocated.txt"));
        File.WriteAllText(path, "Do not delete");
        var result = await vm.DeleteItemsAsync(files, recycle: false);
        Assert.Equal(0, result.DeletedCount);
        Assert.True(File.Exists(files[0].Path));
        Assert.Equal("Do not delete", File.ReadAllText(path));
        await vm.RefreshFolderContentsAsync();
        await WaitForTags(vm);
        Assert.DoesNotContain(vm.RenderedItems, i => i.Path == path);
    }

    [Fact]
    public void ZipClassifiedByTheShellAsAFolderRemainsAnArchive()
    {
        WidgetItem[] input = [new() { Path = "a.zip", ShellKind = "folder" }, new() { Path = "folder", IsFolder = true }];
        var buckets = ExplorerGrouping.Partition(input, FileGrouping.Type, false, DateTime.Today, key => key);
        Assert.Equal(["Widget.Stack.Category.Folders", "Widget.Stack.Category.Archives"], buckets.Select(g => g.Title));
    }

    [Fact]
    public async Task RefreshReevaluatesSizeMembershipEvenIfNamesAndCountDoNotChange()
    {
        using var vm = await CreateAsync();
        vm.SetGrouping(FileGrouping.Size);
        var selected = vm.Items.Single(item => Path.GetFileName(item.Path) == "test.txt");
        vm.SelectFilter(vm.Sections.Single(group => group.Members.Contains(selected)).Key);
        Assert.Contains(selected, vm.RenderedItems);
        int count = vm.Items.Count;
        File.WriteAllBytes(selected.Path, new byte[1024 * 1024]);
        await vm.RefreshFolderContentsAsync();
        Assert.Equal(count, vm.Items.Count);
        Assert.DoesNotContain(vm.RenderedItems, item => item.Path == selected.Path);
        Assert.Contains(vm.Items, item => item.Path == selected.Path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplayProofRequiresMoreThanAnIdenticalTimeAndLength(bool journal)
    {
        Directory.CreateDirectory(_temp);
        var path = Path.Combine(_temp, "tick.txt");
        File.WriteAllText(path, "111");
        var time = File.GetLastWriteTimeUtc(path);
        var before = FileService.ReadHistoryStamp(path, journal)!.Value;
        Assert.True(before.Usn > 0 || before.ContentDigest is not null);
        Assert.Equal(before, FileService.ReadHistoryStamp(path, journal)!.Value);
        if (!journal) Assert.NotNull(before.ContentDigest);
        File.WriteAllText(path, "222");
        File.SetLastWriteTimeUtc(path, time);
        var after = FileService.ReadHistoryStamp(path, journal)!.Value;
        Assert.Equal(before.Identity, after.Identity);
        // Force a clock collision irrespective of the machine's clock granularity.
        Assert.NotEqual(before, after with { ChangeTime = before.ChangeTime });
    }

    [Fact]
    public void PersistedMoveProofAlsoProtectsEditedFolderMembers()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "folder")).FullName;
        var path = Path.Combine(root, "doc.txt");
        string prior = Path.Combine(_temp, "prior");
        File.WriteAllText(path, "old");
        var time = File.GetLastWriteTimeUtc(path);
        string proof = FolderCopyReceipt.MoveProof(root, prior)!;
        Assert.StartsWith("p2:", proof);
        Assert.StartsWith("p1:", FolderCopyReceipt.MoveProof(root, prior, legacy: true));
        Assert.Equal(proof, FolderCopyReceipt.MoveProof(root, prior));
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, time);
        Assert.NotEqual(proof, FolderCopyReceipt.MoveProof(root, prior));
    }

    [Fact]
    public async Task RepeatedTagSelectionDoesNotRaceAHeadlessWindowRefresh()
    {
        using var vm = await CreateAsync();
        var selected = vm.Items.Single(i => Path.GetFileName(i.Path) == "test.txt");
        var target = (await vm.CaptureTagTargetsAsync([selected]))!;
        Assert.True(await vm.AssignTagsAsync(target, new Dictionary<string, bool>(), "A"));
        vm.SetGrouping(FileGrouping.Tags);
        for (int turn = 0; turn < 10; turn++)
        {
            await vm.RefreshFolderContentsAsync();
            vm.SelectFilter(vm.Tags.Tags[0].Id);
            Assert.Equal(selected.Path, Assert.Single(vm.RenderedItems).Path);
            vm.SelectFilter(FileTagCatalog.Untagged);
            Assert.Equal(2, vm.RenderedItems.Count);
            vm.SelectFilter(null);
            Assert.Equal(3, vm.RenderedItems.Count);
        }
    }
}
