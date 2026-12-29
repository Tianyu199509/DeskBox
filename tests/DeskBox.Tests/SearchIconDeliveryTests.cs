using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media.Imaging;
using IconResult = DeskBox.Helpers.IconHelper.ResolvedWidgetIconResult;
using Status = DeskBox.Helpers.IconHelper.IconLoadStatus;

namespace DeskBox.Tests;

public sealed class SearchIconDeliveryTests
{
    private static SearchResultItem FileItem(string name) => new()
    {
        Kind = SearchResultKind.File,
        Title = name,
        DetailPath = Path.Combine(@"C:\Search", name)
    };

    // Only reference identity is used. Do not construct a real WinUI bitmap or
    // call any WinRT members in the headless test host.
    private static BitmapImage IconToken() =>
        (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage));

    [Fact]
    public async Task ShellRevisionSeparatesTypeAndPackageArtworkButKeepsPhotosAndOrdinaryWarmHits()
    {
        int revision = 0, photos = 0;
        var loads = new List<string>();
        using var service = new FileMetaService(
            (_, _, _) =>
            {
                photos++;
                return Task.FromResult(new IconResult(IconToken(), false));
            },
            (key, _) =>
            {
                loads.Add(key);
                return Task.FromResult<BitmapImage?>(IconToken());
            }, () => revision);
        var first = FileItem("one.txt");
        var second = FileItem("two.txt");
        var photo = FileItem("picture.png");
        var app = new SearchResultItem { Kind = SearchResultKind.PackagedApp, Title = "Paint", AppUserModelId = "Demo!Paint" };
        await service.EnrichIconAsync(first, default);
        await service.EnrichIconAsync(second, default);
        await service.EnrichIconAsync(photo, default);
        await service.EnrichIconAsync(app, default);
        var original = first.Icon;
        var oldLogo = app.Icon;
        Assert.Same(original, second.Icon);
        Assert.Equal(new[] { ".txt", "app:Demo!Paint" }, loads);

        // A catalog refresh is narrower than an association change.
        service.InvalidatePackageLogos();
        await service.EnrichIconAsync(FileItem("third.txt"), default);
        Assert.Equal(2, loads.Count);
        revision++;
        Assert.True(first.NeedsIconFor(revision));
        Assert.False(photo.NeedsIconFor(revision));
        await service.EnrichIconAsync(second, default);
        await service.EnrichIconAsync(first, default);
        await service.EnrichIconAsync(photo, default);
        await service.EnrichIconAsync(app, default);
        Assert.NotSame(original, first.Icon);
        Assert.NotSame(oldLogo, app.Icon);
        Assert.Same(first.Icon, second.Icon);
        Assert.False(first.NeedsIconFor(revision));
        Assert.Equal(new[] { ".txt", "app:Demo!Paint", ".txt", "app:Demo!Paint" }, loads);
        Assert.Equal(1, photos);
        Assert.False(first.StatsResolved);
    }

    [Fact]
    public async Task RetiredExtensionTaskCannotPopulateOrEvictTheNewSearchResult()
    {
        int revision = 1, calls = 0;
        var stale = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fresh = IconToken();
        using var service = new FileMetaService((_, _, _) => throw new InvalidOperationException(),
            (_, _) => ++calls == 1 ? stale.Task : Task.FromResult<BitmapImage?>(fresh), () => revision);
        var first = FileItem("example.pdf");
        var progress = new List<SearchResultItem>();
        var old = service.EnrichRecommendationIconsAsync([first], progress.Add);
        revision++;
        var second = FileItem("another.pdf");
        await service.EnrichIconAsync(second, default);
        stale.SetResult(IconToken());
        await old;
        Assert.Empty(progress);
        Assert.Null(first.Icon);
        Assert.False(first.IconResolved);
        await service.EnrichIconAsync(first, default);
        Assert.Same(fresh, first.Icon);
        Assert.Same(fresh, second.Icon);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task AssociationChangeIgnoresStaleShortcutCooldownAndLateDelivery()
    {
        int revision = 2, calls = 0;
        var stale = new TaskCompletionSource<IconResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallback = IconToken();
        var fresh = IconToken();
        using var service = new FileMetaService((_, _, _) => ++calls switch
        {
            1 => Task.FromResult(new IconResult(fallback, false, Status: Status.RetryLater, RetryAt: long.MaxValue)),
            2 => stale.Task,
            _ => Task.FromResult(new IconResult(fresh, false))
        }, readArtworkRevision: () => revision);
        var item = FileItem("app.lnk");
        await service.EnrichIconAsync(item, default);
        Assert.False(item.NeedsIconFor(revision));
        revision++;
        var old = service.EnrichIconAsync(item, default);
        Assert.Same(fallback, item.Icon);
        revision++;
        await service.EnrichIconAsync(item, default);
        stale.SetResult(new IconResult(IconToken(), false));
        await old;
        Assert.Same(fresh, item.Icon);
        Assert.Equal(0, item.IconRetryAt);
        Assert.True(item.IconResolved);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("launcher.EXE", true)]
    [InlineData("shortcut.lnk", true)]
    [InlineData("internet.url", true)]
    [InlineData("control.cpl", true)]
    [InlineData("photo.jpg", false)]
    public async Task IndividualIcons_BypassTheExtensionCacheAndDoNotReadStats(string name, bool asIcon)
    {
        var item = FileItem(name);
        item.FileSize = 123;
        item.ModifiedAt = DateTimeOffset.Now;
        (string Path, bool HideArrow, bool AsIcon)? request = null;
        using var service = new FileMetaService((path, hideArrow, showAsIcon) =>
        {
            request = (path, hideArrow, showAsIcon);
            return Task.FromResult(new IconResult(null, false, Status: Status.NoImage));
        });

        await service.EnrichIconAsync(item, default, hideShortcutArrowOverlay: true);

        Assert.Equal((item.DetailPath!, true, asIcon), request.GetValueOrDefault());
        Assert.True(item.IconResolved);
        Assert.Equal(0, item.IconRetryAt);
        Assert.Equal(0, service.CachedIconCount);
        Assert.False(item.StatsResolved);
        Assert.Null(item.SizeDisplay);
        Assert.Null(item.DateDisplay);

        await service.EnrichAsync([item]);
        Assert.True(item.StatsResolved);
        Assert.Equal(FileMetaService.FormatSize(123), item.SizeDisplay);
        Assert.NotNull(item.DateDisplay);
    }

    [Fact]
    public async Task Stats_CanBeCancelledAndRetriedIndependentlyAndAreNotRepeated()
    {
        string path = TestPaths.FromRepository("src/DeskBox/Services/FileMetaService.cs");
        var item = new SearchResultItem { Kind = SearchResultKind.File, Title = "source", DetailPath = path };
        using var service = new FileMetaService();
        await service.EnrichStatsAsync(item, new CancellationToken(canceled: true));
        Assert.False(item.StatsResolved);
        Assert.Null(item.FileSize);

        await service.EnrichStatsAsync(item, default);
        Assert.True(item.StatsResolved);
        Assert.Equal(new FileInfo(path).Length, item.FileSize);
        Assert.False(item.IconResolved);
        Assert.Equal(0, service.CachedIconCount);

        item.SizeDisplay = null;
        await service.EnrichStatsAsync(item, default);
        Assert.Null(item.SizeDisplay);
        FileMetaService.FillStats(item);
        Assert.NotNull(item.SizeDisplay);

        var app = new SearchResultItem { Kind = SearchResultKind.PackagedApp, Title = "App", AppUserModelId = "App!Test" };
        await service.EnrichStatsAsync(app, default);
        Assert.True(app.StatsResolved);
        Assert.False(app.IconResolved);
    }

    [Fact]
    public async Task ProvisionalIcon_PaintsOnceAndRespectsCooldownUntilFinalReplacement()
    {
        var item = FileItem("app.exe");
        var fallback = IconToken();
        var final = IconToken();
        long retryAt = Environment.TickCount64 + 60_000;
        int attempts = 0;
        using var service = new FileMetaService((_, _, _) => Task.FromResult(++attempts switch
        {
            1 => new IconResult(fallback, false, Status: Status.RetryLater, RetryAt: retryAt),
            2 => new IconResult(null, false, Status: Status.ProxyUnavailable),
            _ => new IconResult(final, false)
        }));
        var progress = new List<SearchResultItem>();
        await service.EnrichRecommendationIconsAsync([item, item], progress.Add);
        Assert.Same(item, Assert.Single(progress));
        Assert.Same(fallback, item.Icon);
        Assert.False(item.IconResolved);
        Assert.Equal(retryAt, item.IconRetryAt);

        await service.EnrichIconAsync(item, default);
        await service.EnrichRecommendationIconsAsync([item], progress.Add);
        Assert.Equal(1, attempts);

        item.IconRetryAt = 0;
        long before = Environment.TickCount64;
        await service.EnrichRecommendationIconsAsync([item], progress.Add);
        Assert.Same(fallback, item.Icon);
        Assert.Single(progress);
        Assert.False(item.IconResolved);
        Assert.True(item.IconRetryAt > before);

        item.IconRetryAt = 0;
        await service.EnrichIconAsync(item, default);
        Assert.Same(final, item.Icon);
        Assert.True(item.IconResolved);
        Assert.Equal(0, item.IconRetryAt);
        await service.EnrichIconAsync(item, default);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task CancelledWaiter_CannotPublishOrPreventANewRequest()
    {
        var item = FileItem("app.exe");
        var pending = new TaskCompletionSource<IconResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        int attempts = 0;
        using var service = new FileMetaService((_, _, _) => ++attempts == 1
            ? pending.Task : Task.FromResult(new IconResult(null, false, Status: Status.NoImage)));
        var progress = new List<SearchResultItem>();
        Task old = service.EnrichRecommendationIconsAsync([item], progress.Add, cts.Token);
        cts.Cancel();
        pending.SetResult(new IconResult(IconToken(), false));
        await old;
        Assert.Empty(progress);
        Assert.Null(item.Icon);
        Assert.False(item.IconResolved);
        Assert.Equal(0, item.IconRetryAt);

        await service.EnrichIconAsync(item, default);
        Assert.True(item.IconResolved);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Recommendations_RefillOneFreedSlotWithoutWaitingForTheViewport()
    {
        var items = Enumerable.Range(0, 13).Select(i => FileItem($"{i}.exe")).ToArray();
        var gates = items.ToDictionary(item => item.DetailPath!, _ =>
            new TaskCompletionSource<IconResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        var started = new ConcurrentQueue<string>();
        var notified = new ConcurrentQueue<SearchResultItem>();
        var refill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new FileMetaService((path, _, _) =>
        {
            started.Enqueue(path);
            if (path == items[^1].DetailPath) refill.SetResult();
            return gates[path].Task;
        });

        Task batch = service.EnrichRecommendationIconsAsync(items, item =>
        {
            notified.Enqueue(item);
            if (item == items[1]) throw new InvalidOperationException("observer failure");
        });
        try
        {
            Assert.Equal(items.Take(12).Select(item => item.DetailPath), started);
            gates[items[1].DetailPath!].SetResult(new IconResult(IconToken(), false));
            await refill.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(items[1], Assert.Single(notified));
            Assert.False(batch.IsCompleted);
            gates[items[2].DetailPath!].SetException(new IOException("loader failure"));
            gates[items[3].DetailPath!].SetResult(default);
        }
        finally
        {
            foreach (var gate in gates.Values) gate.TrySetResult(new IconResult(null, false, Status: Status.NoImage));
            await batch;
        }

        Assert.True(items[^1].IconResolved);
        Assert.False(items[2].IconResolved);
        Assert.False(items[3].IconResolved);
        Assert.True(items[2].IconRetryAt > 0);
        Assert.True(items[3].IconRetryAt > 0);
        Assert.All(items, item => Assert.False(item.StatsResolved));
    }
}
