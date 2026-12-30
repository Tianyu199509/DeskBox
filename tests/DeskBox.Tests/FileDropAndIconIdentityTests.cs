using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Services;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Tests;

public sealed class FileDropAndIconIdentityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedInternalSelectionRejectsTheWholeBatch(bool keepFirst)
    {
        using var root = new TempFolder();
        string a = root.Create("first.txt"), b = root.Create("second.txt");
        var package = new DataPackage();
        package.Properties[DeskBoxDragData.SourcePathsProperty] = new[] { a, b, a };
        package.Properties[DeskBoxDragData.InternalFileDragTokenProperty] = DeskBoxDragData.InternalFileDragToken;
        var view = package.GetView();
        using var original = await DeskBoxDragData.TryGetDroppedFilesAsync(view);
        Assert.Equal([a, b], original.Files.Select(f => f.Path));
        File.Move(b, b + ".moved");
        if (!keepFirst) File.Delete(a);
        using var batch = await DeskBoxDragData.TryGetDroppedFilesAsync(view);
        Assert.Empty(batch.Files);
        Assert.Equal(2, batch.SkippedCount);
        Assert.Empty(DeskBoxDragData.GetInternalDroppedFiles(view));
    }

    [Theory]
    [InlineData(".scr")]
    [InlineData(".cpl")]
    [InlineData(".appref-ms")]
    [InlineData(".msc")]
    public void PerInstanceIconMustNeverUseSharedWarmEntry(string extension)
    {
        Assert.False(IconHelper.IsSharedExtensionIconCandidate("item" + extension, false, true));
        Assert.False(IconHelper.IsSharedExtensionIconCandidate("item" + extension, false, false));
    }

    [Fact]
    public async Task DeferredStorageProviderPublishesAllItemsAndRejectsNativeOnlyShortcuts()
    {
        using var root = new TempFolder();
        string a = root.Create("a.txt"), b = root.Create("b.txt");
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FileService();
        var package = new DataPackage();
        Assert.True(FileItemDragPackage.ProvideStorageItems(package, [a, b], service, ready.Task));
        var reading = package.GetView().GetStorageItemsAsync().AsTask();
        Assert.False(reading.IsCompleted);
        ready.SetResult(true);
        var received = await reading.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal([a, b], received.Select(f => f.Path));

        var mixed = new DataPackage();
        Assert.False(FileItemDragPackage.ProvideStorageItems(mixed, [a, root.Create("link.lnk")], service));
        Assert.Empty(mixed.GetView().AvailableFormats);
    }

    [Fact]
    public void NativeDropKeepsProviderOriginsAndRejectsAnyMissingPath()
    {
        using var root = new TempFolder();
        string a = root.Create("a.txt"), b = root.Create("b.txt");
        DroppedItemOriginKind[] origins = [DroppedItemOriginKind.RealFileSystemPath,
            DroppedItemOriginKind.MaterializedVirtualStream];
        using var both = DeskBoxDragData.ResolveDropPaths([a, b], true, origins);
        Assert.False(both.Files[0].ForceManagedCopy);
        Assert.True(both.Files[1].ForceManagedCopy);
        File.Delete(a);
        using var missing = DeskBoxDragData.ResolveDropPaths([a, b], true, origins);
        Assert.Empty(missing.Files);
        Assert.Equal(2, missing.SkippedCount);
    }

    [Fact]
    public void ThumbnailRetryDeadlineTracksBackoffAndExplicitInvalidation()
    {
        var retry = new ShellImageRetryCache(8);
        var mode = ShellThumbnailProxy.ShellImageMode.Thumbnail;
        retry.Record("file.pdf", mode, 64, 0);
        Assert.Equal(30000, retry.RetryAt("file.pdf", mode, 64));
        Assert.Equal(0, retry.RetryAt("file.pdf", mode, 96));
        retry.Record("file.pdf", mode, 64, 30000);
        Assert.Equal(90000, retry.RetryAt("file.pdf", mode, 64));
        retry.Invalidate("FILE.PDF");
        Assert.Equal(0, retry.RetryAt("file.pdf", mode, 64));
    }

    [Theory]
    [InlineData("xaml", "Root_Drop(")]
    [InlineData("ItemVisuals", "ItemSurface_Drop(")]
    [InlineData("ItemVisuals", "StackSurface_Drop(")]
    [InlineData("Navigation", "HandleFolderNavigationButtonDropAsync(")]
    public void RoutedDropCapturesInputBeforeAcquiringFiles(string part, string method)
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            $"src/DeskBox/Controls/WidgetContents/FileSurfaceContent.{part}.cs"));
        string signature = part == "Navigation" ? "private async Task " : "private async void ";
        int start = source.IndexOf(signature + method, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int acquire = source.IndexOf("await GetSurfaceDropFilesAsync(", start, StringComparison.Ordinal);
        int snapshot = source.IndexOf("CaptureSurfaceDrop(e", start, StringComparison.Ordinal);
        Assert.InRange(snapshot, start, acquire - 1);
        int resolve = source.IndexOf("ResolveSurfaceDropIntent(", acquire, StringComparison.Ordinal);
        int end = source.IndexOf(';', resolve);
        Assert.Contains("drop: drop", source[resolve..end]);
        Assert.DoesNotContain("IsAsyncKeyPressed", source[acquire..end]);
        if (part == "Navigation")
        {
            foreach (string key in new[] { "Control", "Shift", "Alt" })
                Assert.Contains($"drop.Keys.HasFlag(DragDropModifiers.{key})", source[acquire..resolve]);
            Assert.Contains("drop.Allowed", source[resolve..end]);
        }
    }

    [Fact]
    public void DirectImageBytesBelongOnlyToShortcutArtwork()
    {
        Assert.False(IconHelper.IsShortcutArtwork("red.png", "red.png"));
        Assert.False(IconHelper.IsShortcutArtwork("another.jpg", "photo.png"));
        Assert.True(IconHelper.IsShortcutArtwork("game.url", "cover.png"));
        Assert.True(IconHelper.IsShortcutArtwork("game.lnk", "cover.png"));
        Assert.False(IconHelper.IsShortcutArtwork("game.lnk", "app.exe"));
    }

    [Fact]
    public void ThumbnailEvictionKeepsOtherSizesOfTheSameVersion()
    {
        string scope = Guid.NewGuid().ToString("N");
        string prefix = $"thumb:{scope}|photo.png:";
        var task = Task.FromResult<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?>(null);
        try
        {
            foreach (string key in new[] { "4:ab:decode=32", "4:ab:decode=64", "4:a:decode=64" })
                IconHelper.IndexThumbnailTaskForTest(prefix + key, task);
            IconHelper.RemoveStaleThumbnailEntries(prefix, prefix + "4:ab:");
            Assert.True(IconHelper.HasThumbnailCacheEntryForTest(prefix + "4:ab:decode=32"));
            Assert.True(IconHelper.HasThumbnailCacheEntryForTest(prefix + "4:ab:decode=64"));
            Assert.False(IconHelper.HasThumbnailCacheEntryForTest(prefix + "4:a:decode=64"));
        }
        finally { IconHelper.ClearCacheScope(scope); }
    }

    [Fact]
    public void RecycleDropRejectsMissingSourceBeforeStartingShellOperation()
    {
        using var root = new TempFolder();
        string a = root.Create("keep.txt");
        string b = root.Create("renamed.txt");
        File.Move(b, b + ".moved");
        var completed = new HashSet<string>();
        Assert.Throws<FileNotFoundException>(() => FileService.SelectShellDeletePaths([a, b], true, completed));
        Assert.Empty(completed);
        Assert.Equal([a], FileService.SelectShellDeletePaths([a, b], false, completed));
        Assert.Contains(b, completed);
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("DeskBox-identity-");
        public string Create(string name)
        {
            string path = Path.Combine(_folder.FullName, name);
            File.WriteAllText(path, name);
            return path;
        }

        public void Dispose() => _folder.Delete(recursive: true);
    }
}
