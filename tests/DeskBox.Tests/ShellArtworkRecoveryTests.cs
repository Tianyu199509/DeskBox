using System.Runtime.CompilerServices;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Tests;

public sealed class ShellArtworkRecoveryTests
{
    [Theory]
    [InlineData("explorer-restart", true)]
    [InlineData("display-message,explorer-restart", true)]
    [InlineData("shell-associations", true)]
    [InlineData("resume,shell-associations", true)]
    [InlineData("session-unlock,display-power-on", false)]
    [InlineData("time-change", false)]
    [InlineData("resume", false)]
    public void OrdinaryWakeKeepsWarmArtwork(string reason, bool expected)
    {
        Assert.Equal(expected, DisplayRecoveryState.RequiresShellArtworkRefresh(reason));
        Assert.False(RecoveryScope.All.HasFlag(RecoveryScope.ShellArtwork));
    }

    [Fact]
    public async Task AssociationAndExplorerBurstRunsOnce()
    {
        var runs = new List<RecoveryScope>();
        var queue = new LifecycleRecovery(scope =>
        {
            runs.Add(scope);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(20));
        var first = queue.Request(RecoveryScope.Files | RecoveryScope.ShellArtwork);
        Assert.Same(first, queue.Request(RecoveryScope.All | RecoveryScope.ShellArtwork, immediate: true));
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(RecoveryScope.All | RecoveryScope.ShellArtwork, Assert.Single(runs));
    }

    [Theory]
    [InlineData("App.lnk", false, false, true)]
    [InlineData("App.exe", false, false, true)]
    [InlineData("Page.url", false, false, true)]
    [InlineData("Icon.ico", false, false, true)]
    [InlineData("Paint.clip", false, false, true)]
    [InlineData("Photo.jpg", false, false, false)]
    [InlineData("Video.mp4", false, false, false)]
    [InlineData("Photo.jpg", true, false, true)]
    [InlineData("Folder.jpg", false, true, true)]
    public void ShellRefreshRejectsOldFramesButKeepsMediaAndVisibleFallbacks(
        string path, bool asIcon, bool folder, bool changed)
    {
        var bitmap = (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage));
        var item = new WidgetItem { Path = path, IsFolder = folder, Icon = bitmap, IsProvisionalIcon = true };
        int original = IconHelper.ArtworkSignature(item, 175, asIcon, 0);
        int current = IconHelper.ArtworkSignature(item, 175, asIcon, 1);
        Assert.Equal(changed, original != current);
        var old = WidgetViewModel.IconRequestVersion.Capture(item, original);
        var cooling = new Dictionary<WidgetItem, long>();
        var retry = new IconHelper.ResolvedWidgetIconResult(null, false, path,
            IconHelper.IconLoadStatus.RetryLater, Environment.TickCount64 + 500);
        Assert.Equal(!changed, WidgetViewModel.TryApplyIconResult(item, retry, old, current, cooling));
        Assert.Equal(!changed, cooling.ContainsKey(item));
        Assert.Same(bitmap, item.Icon);
        Assert.True(item.IsProvisionalIcon);
    }

    [Fact]
    public void InvalidationDisjoinsActiveProxyAndWarmKeys()
    {
        string key = "source:app.lnk|path:app.exe:size=96";
        Assert.NotEqual(IconHelper.ShellCacheKey(key, 0), IconHelper.ShellCacheKey(key, 1));
        Assert.NotEqual(IconHelper.ShellCacheKey(key, 1), IconHelper.ShellCacheKey(key, 2));
        var queue = new ShellThumbnailProxy.BatchQueue(3);
        var current = queue.Admit(ShellThumbnailProxy.ShellImageMode.Icon, 48, "app.lnk", 0)!;
        var pending = queue.Admit(ShellThumbnailProxy.ShellImageMode.Icon, 48, "other.lnk", 1)!;
        queue.TakeBatch([], 2, 1);
        queue.Invalidate();
        var fresh = queue.Admit(ShellThumbnailProxy.ShellImageMode.Icon, 48, "app.lnk", 3);
        Assert.NotNull(fresh);
        Assert.NotSame(current, fresh);
        Assert.True(current.Completion.Task.IsCompletedSuccessfully);
        Assert.True(pending.Completion.Task.IsCompletedSuccessfully);
        queue.Finish(current);
        Assert.Same(fresh, queue.Admit(ShellThumbnailProxy.ShellImageMode.Icon, 48, "App.LNK", 4));
    }

    [Fact]
    public void WatchedArtworkReplacementRevalidatesOnlyReferencingVisibleLinks()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        var bitmap = (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage));
        WidgetItem Link(string name, string? artwork) => new()
        {
            Path = Path.Combine(root, name + ".lnk"), IsShortcut = true, Icon = bitmap,
            TargetPath = Path.Combine(root, "tool.exe"), HydratedIconRequestSignature = 42,
            IconResourcePath = artwork is null ? null : Path.Combine(root, artwork)
        };
        var updated = Link("first", "image.ICO");
        var renamed = Link("second", "previous.png");
        var plain = Link("third", null);
        var unaffected = Link("other", "permanent.ico");
        WidgetItem[] viewport = [updated, renamed, plain, unaffected];
        Assert.False(IconHelper.RefreshShortcutDependencies(viewport,
            [new(Path.Combine(root, "unrelated.txt"), WatcherChangeTypes.Changed)]));
        Assert.True(IconHelper.RefreshShortcutDependencies(viewport, [
            new(Path.Combine(root, "image.ico"), WatcherChangeTypes.Changed),
            new(Path.Combine(root, "after.png"), WatcherChangeTypes.Renamed, Path.Combine(root, "previous.png")),
            new(Path.Combine(root, "tool.exe"), WatcherChangeTypes.Changed)]));
        Assert.All(viewport.Take(3), item =>
        {
            Assert.True(item.IsProvisionalIcon);
            Assert.Same(bitmap, item.Icon);
            Assert.Equal(0, item.HydratedIconRequestSignature);
        });
        Assert.False(unaffected.IsProvisionalIcon);
        Assert.Equal(42, unaffected.HydratedIconRequestSignature);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HiddenSurfaceDefersOnlyTheWatchedArtworkAndRejectsAnOldReply(bool overflow)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var image = (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage));
        WidgetItem Link(string name, string icon) => new()
        {
            Path = Path.Combine(root, name + ".lnk"), IsShortcut = true, Icon = image,
            TargetPath = Path.Combine(root, "program.exe"), IsShortcutTargetLoaded = true,
            IconResourcePath = icon, HydratedIconRequestSignature = 17
        };
        var affected = Link("one", Path.Combine(root, "picture.ico"));
        var other = Link("two", Path.Combine(root + "-other", "picture.ico"));
        var old = WidgetViewModel.IconRequestVersion.Capture(affected, 17);
        FolderChangeBatch batch = new(root, overflow ? [] :
            [new(Path.Combine(root, "moved.ico"), WatcherChangeTypes.Renamed, affected.IconResourcePath)], overflow);
        Assert.True(IconHelper.ObserveShortcutChanges([affected, other], batch, defer: true));
        Assert.True(affected.PendingShortcutArtwork);
        Assert.False(other.PendingShortcutArtwork);
        Assert.False(affected.IsProvisionalIcon);
        Assert.False(WidgetViewModel.NeedsIconDelivery(affected, null));
        Assert.Equal(17, affected.HydratedIconRequestSignature);
        Assert.Same(image, affected.Icon);

        IconHelper.ApplyPendingShortcutArtwork(affected);
        Assert.True(affected.IsProvisionalIcon);
        Assert.True(WidgetViewModel.NeedsIconDelivery(affected, null));
        Assert.False(affected.PendingShortcutArtwork);
        Assert.True(affected.IsShortcutTargetLoaded);
        Assert.Same(image, affected.Icon);
        int next = IconHelper.ArtworkSignature(affected, 17, false, 0);
        Assert.False(WidgetViewModel.TryApplyIconResult(affected, new(image, false), old, next, []));
        Assert.True(affected.IsProvisionalIcon);
        Assert.Equal(17, IconHelper.ArtworkSignature(other, 17, false, 0));
    }

    [Fact]
    public void RepointedLinkDiscardsItsOldResourceAndNamespaceOnlyOnReveal()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var link = new WidgetItem
        {
            Path = Path.Combine(root, "edited.lnk"), IsShortcut = true,
            TargetPath = Path.Combine(root, "old.exe"), IsShortcutTargetLoaded = true,
            IconResourcePath = Path.Combine(root, "old.ico"),
            NamespaceShortcutKind = NamespaceShortcutKind.RecycleBin,
            IsNamespaceShortcutKindResolved = true, NamespaceShortcutParsingName = "old"
        };
        Assert.True(IconHelper.ObserveShortcutChanges([link],
            new(root, [new(link.Path, WatcherChangeTypes.Changed)], false), defer: true));
        Assert.True(link.IsShortcutTargetLoaded);
        Assert.True(link.IsNamespaceShortcutKindResolved);
        IconHelper.ApplyPendingShortcutArtwork(link);
        Assert.False(link.IsShortcutTargetLoaded);
        Assert.Empty(link.TargetPath);
        Assert.Null(link.IconResourcePath);
        Assert.False(link.IsNamespaceShortcutKindResolved);
        Assert.Equal(NamespaceShortcutKind.None, link.NamespaceShortcutKind);
        Assert.Empty(link.NamespaceShortcutParsingName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OverlayLinkTracksActualResourceVersionEvenWhenLinkWasNotEdited(bool customIcon)
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-LinkResource-");
        try
        {
            string link = Path.Combine(dir.FullName, "program.lnk");
            string target = Path.Combine(dir.FullName, "program.exe");
            string icon = customIcon ? Path.Combine(dir.FullName, "custom.ico") : target;
            File.WriteAllText(target, "app");
            if (customIcon) File.WriteAllText(icon, "old");
            var written = ShortcutNativeBackend.WriteShortcut(link,
                new(target, "icon", "", dir.FullName, customIcon ? icon : "", 0));
            Assert.True(written.Success, written.Detail);
            var linkVersion = FileArtworkVersion.TryRead(link);
            var before = await IconHelper.ResolveIconSourceWithCacheKeyAsync(link, false);
            Assert.Equal(link, before.Source.Path);
            Assert.Equal(icon, before.Source.ResourcePath, ignoreCase: true);
            string replacement = Path.Combine(dir.FullName, "temp");
            File.WriteAllText(replacement, "new");
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(icon));
            File.Move(replacement, icon, true);
            var after = await IconHelper.ResolveIconSourceWithCacheKeyAsync(link, false);
            Assert.Equal(linkVersion, FileArtworkVersion.TryRead(link));
            Assert.NotEqual(before.CacheKey, after.CacheKey);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("effective", Win32Helper.ExtractImageId)]
    [InlineData("effective", Win32Helper.ThumbnailProviderId)]
    [InlineData(".clip", Win32Helper.ExtractImageId)]
    [InlineData(".clip", Win32Helper.ThumbnailProviderId)]
    [InlineData("Paint.Image", Win32Helper.ExtractImageId)]
    [InlineData("Paint.Image", Win32Helper.ThumbnailProviderId)]
    [InlineData(@"SystemFileAssociations\.clip", Win32Helper.ExtractImageId)]
    [InlineData(@"SystemFileAssociations\image", Win32Helper.ThumbnailProviderId)]
    public void BothThumbnailContractsUseTheActiveAssociationAndExistingFallbacks(string provider, string iid)
    {
        static string? ReadExtension(string? value) => value == "PerceivedType" ? "image" : "Paint.Image";
        Assert.NotNull(Win32Helper.GetThumbnailProviderIdentity(".clip",
            (ext, id) => provider == "effective" && ext == ".clip" && id == iid ? "registered" : null,
            (path, name) => path == ".clip" ? ReadExtension(name) :
                path == $@"{provider}\ShellEx\{iid}" && name == null ? "registered" : null, _ => null));
    }

    [Fact]
    public void ExtensionAloneCannotClaimAHandler()
    {
        Assert.Null(Win32Helper.GetThumbnailProviderIdentity(".clip",
            (_, _) => null, (path, _) => path == ".clip" ? "Paint.Image" : null, _ => null));
    }
}
