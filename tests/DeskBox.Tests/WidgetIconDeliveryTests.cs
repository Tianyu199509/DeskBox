using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class WidgetIconDeliveryTests
{
    [Fact]
    public async Task ReadyIconsAreDeliveredTogetherWithoutWaitingForTheSlowItem()
    {
        var slow = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Enumerable.Range(1, 7).Select(value => Task.FromResult(value)).ToList();
        pending.Insert(0, slow.Task);

        var first = await WidgetViewModel.TakeCompletedIconResultsAsync(pending, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(Enumerable.Range(1, 7), first.Order());
        Assert.Same(slow.Task, Assert.Single(pending));

        slow.SetResult(8);
        var last = await WidgetViewModel.TakeCompletedIconResultsAsync(pending, CancellationToken.None);
        Assert.Equal(8, Assert.Single(last));
        Assert.Empty(pending);
    }

    [Fact]
    public async Task CancelledGenerationStopsWaitingWithoutCancellingSharedExtraction()
    {
        using var cancellation = new CancellationTokenSource();
        var slow = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new List<Task<int>> { slow.Task };
        var delivery = WidgetViewModel.TakeCompletedIconResultsAsync(pending, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(slow.Task.IsCompleted);
        Assert.Same(slow.Task, Assert.Single(pending));
    }

    [Theory]
    [InlineData("size")]
    [InlineData("modified")]
    [InlineData("utc")]
    [InlineData("cloud")]
    [InlineData("signature")]
    public void SamePathReplacementRejectsOldResultBeforeAnySideEffects(string change)
    {
        var item = new WidgetItem { Path = @"C:\document.pdf", ResolvedIconPath = "current" };
        int signature = 42;
        var version = WidgetViewModel.IconRequestVersion.Capture(item, signature);
        switch (change)
        {
            case "size": item.FileSize++; break;
            case "modified": item.LastModified = item.LastModified.AddTicks(1); break;
            case "utc": item.LastWriteTimeUtcTicks++; break;
            case "cloud": item.IsCloudUnhydrated = true; break;
            case "signature": signature++; break;
        }

        var cooling = new Dictionary<WidgetItem, long>();
        Assert.False(WidgetViewModel.TryApplyIconResult(item, DeferredResult, version, signature, cooling));
        Assert.Equal("current", item.ResolvedIconPath);
        Assert.Empty(cooling);
        Assert.Equal(-1L, item.HydratedIconFileSize);
    }

    [Fact]
    public void NoBitmapWithDeadlineSkipsShortRetriesButRemainsEligibleForLateRepair()
    {
        var item = new WidgetItem { Path = @"C:\document.pdf" };
        var version = WidgetViewModel.IconRequestVersion.Capture(item, 42);
        var cooling = new Dictionary<WidgetItem, long>();
        Assert.True(WidgetViewModel.TryApplyIconResult(item, DeferredResult, version, 42, cooling));
        Assert.Equal(DeferredResult.ResolvedPath, item.ResolvedIconPath);
        Assert.Equal(DeferredResult.RetryAt, cooling[item]);
        Assert.False(WidgetViewModel.NeedsIconDelivery(item, cooling));
        Assert.True(WidgetViewModel.NeedsIconDelivery(item, cooling, retryCooling: true));

        var replacement = new WidgetItem { Path = item.Path };
        Assert.True(WidgetViewModel.NeedsIconDelivery(replacement, cooling));
        Assert.False(WidgetViewModel.NeedsIconDelivery(replacement, cooling, retryCooling: true));
    }

    [Fact]
    public void MissingImageWithoutDeadlineStaysOnTheBoundedShortRetryPath()
    {
        var item = new WidgetItem { Path = @"C:\document.pdf" };
        var version = WidgetViewModel.IconRequestVersion.Capture(item, 42);
        var cooling = new Dictionary<WidgetItem, long>();
        var missing = DeferredResult with { Status = IconHelper.IconLoadStatus.NoImage, RetryAt = 0 };
        Assert.True(WidgetViewModel.TryApplyIconResult(item, missing, version, 42, cooling));
        Assert.Empty(cooling);
        Assert.True(WidgetViewModel.NeedsIconDelivery(item, cooling));
        Assert.False(WidgetViewModel.NeedsIconDelivery(item, cooling, retryCooling: true));
    }

    [Theory]
    [InlineData("photo.JPG", false, false, "\uE91B")]
    [InlineData("photo.webp", false, false, "\uE91B")]
    [InlineData("photo.png", true, false, "\uE8B7")]
    [InlineData("photo.png", false, true, "\uE71B")]
    [InlineData("app.EXE", false, false, "\uECAA")]
    [InlineData("notes.txt", false, false, "\uE7C3")]
    public void PictureFallbackPreservesFolderShortcutAndApplicationPriority(
        string path, bool folder, bool shortcut, string expected)
    {
        var item = new WidgetItem { Path = path, IsFolder = folder, IsShortcut = shortcut };
        Assert.Equal(expected, item.FallbackGlyph);
    }

    private static IconHelper.ResolvedWidgetIconResult DeferredResult =>
        new(null, false, "old", IconHelper.IconLoadStatus.RetryLater, RetryAt: 30_000);
}
