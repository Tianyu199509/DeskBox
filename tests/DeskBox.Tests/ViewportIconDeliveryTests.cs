using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class ViewportIconDeliveryTests
{
    [Fact]
    public void AbandonedViewportYieldsToNewDemandWithoutDiscardingSharedWork()
    {
        using var cts = new CancellationTokenSource();
        var queue = new ShellThumbnailProxy.BatchQueue(4);
        var old = queue.Admit(ShellThumbnailProxy.ShellImageMode.Icon, 48, "old", 0, interest: cts.Token);
        cts.Cancel();
        var next = queue.Admit(ShellThumbnailProxy.ShellImageMode.Icon, 48, "live", 0);
        var batch = new List<ShellThumbnailProxy.ProxyBatchRequest>();
        queue.TakeBatch(batch, 1, 1);
        Assert.Same(next, Assert.Single(batch));
        batch.Clear();
        queue.TakeBatch(batch, 2, 1);
        Assert.Same(old, Assert.Single(batch));
    }

    [Fact]
    public void RecentOrderReusesOnlyNewObjectsAndRejectsSamePathReplacement()
    {
        var session = new DeskBox.Services.FolderNavigationSession();
        var order = (WidgetSortMode.Name, false);
        List<WidgetItem> Create() => Enumerable.Range(0, 1000)
            .Select(i => new WidgetItem { Path = i.ToString(), Name = i.ToString(), FileSize = i }).ToList();
        var first = Create();
        session.RememberOrder("a", first, order);
        var fresh = Create();
        fresh.Reverse();
        Assert.True(session.TryRestoreOrder("a", fresh, order));
        Assert.Equal(first.Select(i => i.Path), fresh.Select(i => i.Path));
        Assert.NotSame(first[0], fresh[0]);
        fresh[0].FileSize++;
        Assert.False(session.TryRestoreOrder("a", fresh, order));
        Assert.False(session.TryRestoreOrder("b", first, order));
        Assert.False(session.TryRestoreOrder("a", first, (WidgetSortMode.Name, true)));
    }

    [Fact]
    public void JumpToEndHasBoundedVisibleFirstDemand()
    {
        var indices = WidgetViewModel.PrioritizeViewport(5000, 4960, 4979, 12).ToArray();
        Assert.Equal(Enumerable.Range(4960, 20), indices.Take(20));
        Assert.Equal(44, indices.Length);
        Assert.Equal(indices.Length, indices.Distinct().Count());
        Assert.Equal(4948, indices.Min());
        Assert.Equal(4991, indices.Max());
    }

    [Fact]
    public void PartialRowsAndEmptyViewsStayInRange()
    {
        Assert.Empty(WidgetViewModel.PrioritizeViewport(0, 0, 5, 2));
        Assert.Equal(new[] { 0, 1, 2 }, WidgetViewModel.PrioritizeViewport(3, 0, 10, 12));
        Assert.Equal(new[] { 4, 3, 2 }, WidgetViewModel.PrioritizeViewport(5, 4, 4, 2));
    }

    [Theory]
    [InlineData("foo.lnk", null)]
    [InlineData("app.exe", null)]
    [InlineData("site.url", null)]
    [InlineData("image.png", ".png")]
    [InlineData("sheet.xlsx", ".xlsx")]
    public void OnlyTypeSafeHintsCanBeShared(string path, string? type)
    {
        Assert.Equal(type, WidgetIconService.TypeKey(new WidgetItem { Path = path }));
    }

    [Fact]
    public void PersistentCacheSkipsContentAndWeakIdentities()
    {
        Assert.False(IconArtworkStore.Eligible(@"C:\a.png", @"C:\a.png", "123#abc"));
        Assert.False(IconArtworkStore.Eligible(@"C:\a.lnk", @"C:\photo.jpg", "123#abc"));
        Assert.False(IconArtworkStore.Eligible(@"C:\a.lnk", @"C:\app.exe", "missing"));
        Assert.False(IconArtworkStore.Eligible(@"C:\a.lnk", @"\\s\share\app.exe", "123#abc"));
        Assert.True(IconArtworkStore.Eligible(@"C:\a.lnk", @"C:\app.exe", "123#abc"));
    }

    [Fact]
    public void DiskCacheRejectsStaleCorruptAndOversizedPayloads()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new IconArtworkStore(folder.FullName);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aF9kAAAAASUVORK5CYII=");
            store.Write("exe:v1", png);
            Assert.Equal(png, store.Read("exe:v1"));
            Assert.Null(store.Read("exe:v2"));
            store.Write("large", new byte[1_000_000]);
            var file = Assert.Single(folder.GetFiles());
            File.WriteAllBytes(file.FullName, new byte[128]);
            Assert.Null(store.Read("exe:v1"));
            store.Write("exe:v1", png);
            File.SetLastWriteTimeUtc(file.FullName, DateTime.UtcNow.AddDays(-20));
            Assert.Null(store.Read("exe:v1"));
        }
        finally { folder.Delete(true); }
    }
}
