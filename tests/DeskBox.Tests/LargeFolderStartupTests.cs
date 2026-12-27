using System.Collections.Specialized;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class LargeFolderStartupTests
{
    [Theory]
    [InlineData(0, 0, 300, 5000, -1, -1)]
    [InlineData(3000, 0, 300, 30000, 0, 29)]
    [InlineData(3000, 14000, 300, 30000, 1400, 1429)]
    [InlineData(3000, 29700, 300, 30000, 2970, 2999)]
    [InlineData(3000, 40000, 300, 30000, 2970, 2999)]
    [InlineData(3000, 0, 300, 0, -1, -1)]
    public void NativePanelFallbackCoversTheRequestedRows(int count, double offset,
        double height, double extent, int first, int last)
    {
        Assert.Equal((first, last), WidgetViewModel.EstimateIconViewport(count, offset, height, extent));
    }

    [Fact]
    public void ColdSnapshot_PublishesOnlyTheCompleteSource_AndKeepsIncrementalUpdates()
    {
        var source = new FileItemCollection();
        var events = new List<(NotifyCollectionChangedAction Action, int Count)>();
        source.CollectionChanged += (_, change) => events.Add((change.Action, source.Count));
        var items = Enumerable.Range(0, 5000).Select(i => new WidgetItem { Path = $"item-{i}" }).ToArray();

        Assert.True(source.TryInitialize(items));
        Assert.Equal((NotifyCollectionChangedAction.Reset, 5000), Assert.Single(events));
        Assert.False(source.TryInitialize(items));
        Assert.Same(items[4999], source[4999]);
        source.Move(4999, 0);
        source.RemoveAt(1);
        Assert.Same(items[4999], source[0]);
        Assert.Equal((NotifyCollectionChangedAction.Move, 5000), events[1]);
        Assert.Equal((NotifyCollectionChangedAction.Remove, 4999), events[2]);
    }

    [Fact]
    public void SmallSnapshot_LeavesNormalNotificationsToCaller()
    {
        var source = new FileItemCollection();
        Assert.False(source.TryInitialize([new WidgetItem()]));
        Assert.Empty(source);
    }

    [Fact]
    public void ManualOrder_UsesFirstSnapshotInstanceAndStableRanksAcrossFiveThousandPaths()
    {
        var items = Enumerable.Range(0, 5000).Select(i => new WidgetItem { Path = $"item-{i}" }).ToList();
        items.Add(new WidgetItem { Path = "ITEM-4500" });
        WidgetItemConfig[] saved = [
            new() { Path = "item-22", SortOrder = 2 },
            new() { Path = "ITEM-4500", SortOrder = 0 },
            new() { Path = "item-91", SortOrder = 0 },
            new() { Path = "item-4500", SortOrder = 1 }
        ];
        var actual = WidgetManualOrderPolicy.Reconcile(items, ["foreign"], saved, i => i.Path);
        Assert.Equal(5000, actual.Count);
        Assert.Same(items[4500], actual[0]);
        Assert.Same(items[91], actual[1]);
        Assert.Same(items[22], actual[2]);
        Assert.Same(items[0], actual[3]);
        Assert.Same(items[4999], actual[^1]);
    }

    [Fact]
    public async Task DirectoryStream_FastPathPreservesNaturalOrderAndHiddenFileFiltering()
    {
        var directory = Directory.CreateTempSubdirectory("DeskBox-LargeSource-");
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "z"));
            foreach (var name in new[] { "item10.txt", "item2.txt", "item1.txt", "desktop.ini" })
                File.WriteAllText(Path.Combine(directory.FullName, name), "x");
            var result = await new FileService().EnumerateDirectoryForRefreshAsync(directory.FullName,
                showFileExtensions: true);
            Assert.Equal(FolderSnapshotStatus.SuccessWithItems, result.Status);
            Assert.Equal(new[] { "z", "item1.txt", "item2.txt", "item10.txt" }, result.Items.Select(item => item.Name));
            Assert.All(result.Items, item => Assert.Null(item.Icon));
            Assert.Equal(Enumerable.Range(0, 4), result.Items.Select(item => item.SortOrder));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SnapshotKeepsHiddenEntriesInStabilityCheckAndDefersShortcutTargets()
    {
        var directory = Directory.CreateTempSubdirectory("DeskBox-Reader-");
        try
        {
            var service = new FileService();
            string empty = Directory.CreateDirectory(Path.Combine(directory.FullName, "folder.pdf")).FullName;
            string hidden = Path.Combine(directory.FullName, "hidden.txt");
            File.WriteAllText(hidden, "ignored");
            File.SetAttributes(hidden, FileAttributes.Hidden);
            foreach (var name in new[] { ".profile", "test.LNK", "hello.url", "file.one.txt", "desktop.ini" })
                File.WriteAllText(Path.Combine(directory.FullName, name), "abc");

            foreach (bool extensions in new[] { false, true })
            foreach (bool hideLinks in new[] { false, true })
            {
                var result = await service.EnumerateDirectoryForRefreshAsync(directory.FullName,
                    showFileExtensions: extensions, hideShortcutExtensionWhenShowingFileExtensions: hideLinks,
                    loadFolderItemCounts: true);
                Assert.Equal(FolderSnapshotStatus.SuccessWithItems, result.Status);
                Assert.Equal(5, result.Items.Count);
                Assert.Equal(empty, result.Items[0].Path);
                Assert.True(result.Items[0].IsFolderItemCountLoaded);
                Assert.Equal(0, result.Items[0].FolderItemCount);
                Assert.Equal(2, result.Items.Count(item => item.IsShortcut));
                foreach (var item in result.Items)
                {
                    Assert.Equal(FileService.GetDisplayName(item.Path, item.IsFolder, extensions, hideLinks), item.Name);
                    Assert.Equal(item.IsShortcut ? "" : item.Path, item.TargetPath);
                    Assert.Equal(item.IsFolder ? 0 : 3, item.FileSize);
                    Assert.False(item.IsShortcutTargetLoaded);
                    Assert.Null(item.Icon);
                }
            }
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.EnumerateDirectoryForRefreshAsync(directory.FullName, cancellationToken: cancelled.Token));
        }
        finally { directory.Delete(recursive: true); }
    }
}
