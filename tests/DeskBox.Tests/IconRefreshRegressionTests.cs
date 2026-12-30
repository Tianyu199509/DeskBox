using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using DeskBox.Helpers;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media.Imaging;
using Status = DeskBox.Helpers.IconHelper.IconLoadStatus;
using IconResult = DeskBox.Helpers.IconHelper.ResolvedWidgetIconResult;

namespace DeskBox.Tests;

public sealed class IconRefreshRegressionTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("DB164isolated");
    public void Dispose() => dir.Delete(true);

    private static string Write(string root, string key, string val)
    {
        var p = Path.Combine(root, key);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, val);
        return p;
    }

    [Fact]
    public async Task RecommendationRefreshAfterReplacingSamePath()
    {
        string path = Write(dir.FullName, "Example.exe", "app-v1");
        var settings = new SettingsService(Path.Combine(dir.FullName, "settings"));
        settings.Settings.SearchShowRecommendations = true;
        var loc = new LocalizationService(settings);
        using var engine = new SearchEngineService(settings, loc, new EverythingSearchService(settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(dir.FullName, "notes"))))
        { ApplicationCatalog = new SearchApplicationCatalog([], [], () => []) };
        var history = new SearchHistoryService(Path.Combine(dir.FullName, "history.json"));
        history.RecordResult(new SearchResultItem { Kind = SearchResultKind.File, Title = "Example.exe", DetailPath = path });
        int calls = 0;
        using var meta = new FileMetaService((p, h, a) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new IconResult((BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage)), false));
        });
        using var vm = new SearchPopupViewModel(engine, settings, loc, history, meta, new SearchRecommendationLayoutService(Path.Combine(dir.FullName, "layout.json")));
        await vm.LoadRecommendationsAsync();
        Assert.Equal(1, calls);
        File.WriteAllText(path, "new-target-version-2");
        await vm.LoadRecommendationsAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RecommendationReplacement_ShellChangesKeepLiveIconsAndReloadOnNextOpen()
    {
        var settings = new SettingsService(Path.Combine(dir.FullName, "settings"));
        settings.Settings.SearchShowRecommendations = true;
        settings.Settings.SearchEverythingEnabled = false;
        var loc = new LocalizationService(settings);
        using var engine = new SearchEngineService(settings, loc, new EverythingSearchService(settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(dir.FullName, "notes"))))
        {
            ApplicationCatalog = new SearchApplicationCatalog([], [],
                () => [("Reader", "Example.Reader_12345!App"), ("Writer", "Example.Writer_12345!App")])
        };
        var history = new SearchHistoryService(Path.Combine(dir.FullName, "history.json"));
        var icons = Enumerable.Range(0, 3)
            .Select(_ => (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage))).ToArray();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int revision = 0, calls = 0;
        using var meta = new FileMetaService((_, _, _) => throw new InvalidOperationException(),
            (_, _) =>
            {
                // Two published logos, then one completed and one delayed replacement.
                if (Interlocked.Increment(ref calls) == 4)
                {
                    blocked.TrySetResult();
                    return late.Task;
                }
                return Task.FromResult<BitmapImage?>(icons[revision]);
            }, () => revision);
        using var vm = new SearchPopupViewModel(engine, settings, loc, history, meta,
            new SearchRecommendationLayoutService(Path.Combine(dir.FullName, "layout.json")));
        await vm.LoadRecommendationsAsync();
        var published = vm.RecommendedEntries.Select(entry => entry.AppItem!).ToArray();
        Assert.Equal(2, published.Length);
        Assert.All(published, app => Assert.Same(icons[0], app.Icon));
        Assert.True(vm.HasFreshRecommendationCache);

        Task replacement = vm.LoadRecommendationsAsync();
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        revision++;
        await vm.RefreshRecommendationArtworkAsync();
        revision++;
        await vm.RefreshRecommendationArtworkAsync();
        Assert.All(published, app => Assert.Same(icons[2], app.Icon));
        Assert.True(await vm.EnsureQueryResultsAsync("app:reader"));
        var selected = vm.SelectedItem;
        late.SetResult(icons[0]);
        await replacement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(selected, Assert.Single(vm.CurrentResults));
        Assert.Same(selected, vm.SelectedItem);
        Assert.Equal(8, calls);
        Assert.Equal(published, vm.RecommendedEntries.Select(entry => entry.AppItem!));
        Assert.False(vm.HasFreshRecommendationCache);

        vm.OnPopupHidden();
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.RecommendationLayoutUpdated += () =>
        {
            if (vm.RecommendedEntries.Count == 2 &&
                vm.RecommendedEntries.All(entry => !published.Contains(entry.AppItem!)))
                reloaded.TrySetResult();
        };
        await vm.OnPopupOpenedAsync();
        await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(10, calls);
        Assert.All(vm.RecommendedEntries, entry => Assert.Same(icons[2], entry.AppItem!.Icon));
    }

    [Fact]
    public void SameLengthAndTimestampReplacementShouldInvalidate()
    {
        var file = Path.Combine(dir.FullName, "a.bmp");
        File.WriteAllBytes(file, GenericShellIconMatcherTests.Page(48, 34, 44));
        var time = File.GetLastWriteTimeUtc(file);
        var first = IconHelper.GetFileIconVersion(file);
        var other = Path.Combine(dir.FullName, "b.bmp");
        File.WriteAllBytes(other, GenericShellIconMatcherTests.Page(48, 24, 30));
        File.SetLastWriteTimeUtc(other, time);
        File.Move(other, file, true);
        Assert.NotEqual(first, IconHelper.GetFileIconVersion(file));
    }

    [Fact]
    public async Task LockedLinkMustNotCacheGeneric()
    {
        const string id = "DeskBox.Demo_8wekyb3d8bbwe!App";
        var path = Path.Combine(dir.FullName, "test.lnk");
        Assert.True(ShellLinkVtableInterop.TryCreateShortcutFromPidlBytes(path, PackagedShortcutIdentityTests.AppsFolderPidl(id)));
        Assert.Equal(id, await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(path));
        var generic = await ShellThumbnailProxy.TryLoadIconAsync(Write(dir.FullName, "test." + Guid.NewGuid().ToString("N"), ""), 96);
        Assert.True(GenericShellIconMatcher.IsUsableReference(generic.Bytes));
        var control = await IconHelper.ResolvePackagedShortcutIconAsync(path, 96, generic.Bytes, Status.Ready, generic.Bytes);
        Assert.Equal(Status.RetryLater, control.Status);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = await IconHelper.ResolvePackagedShortcutIconAsync(path, 96, generic.Bytes, Status.Ready, generic.Bytes);
            Assert.Equal(Status.RetryLater, locked.Status);
            Assert.Null(locked.Bytes);
        }
        Assert.Equal(id, (await PackagedShortcutIdentity.ReadAsync(path)).AppId);
    }
}
