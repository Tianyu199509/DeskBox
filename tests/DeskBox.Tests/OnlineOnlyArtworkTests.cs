using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Status = DeskBox.Helpers.IconHelper.IconLoadStatus;

namespace DeskBox.Tests;

public sealed class OnlineOnlyArtworkTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("DeskBox-Preview-");
    private readonly string _key = $"source:{Guid.NewGuid():N}|test:size=48";

    public void Dispose()
    {
        IconHelper.RemoveCachedIconBytesForTest(_key);
        _dir.Delete(recursive: true);
    }

    private string Item(string file) => Path.Combine(_dir.FullName, file);

    private static FileAttributes MarkOffline(string path)
    {
        var original = File.GetAttributes(path);
        File.SetAttributes(path, original | FileAttributes.Offline);
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Offline));
        return original;
    }

    [Theory]
    [InlineData("website.url")]
    [InlineData("document.lnk")]
    public async Task PassiveMetadataSkipsOnlineOnlyLinksEvenAfterWarmupAndAllowsActivation(string name)
    {
        var service = new FileService();
        var link = Item(name);
        var target = Item("target.txt");
        File.WriteAllText(target, "example");
        if (name.EndsWith(".url", StringComparison.Ordinal))
            File.WriteAllText(link, "[InternetShortcut]\nURL=https://example.invalid/\n");
        else
            ShortcutHelper.CreateOrUpdateFolderShortcut(link, target, "preview");

        string resident = await service.GetStoredShortcutTargetAsync(link, forPreview: true);
        Assert.NotEmpty(resident);
        var original = MarkOffline(link);
        Assert.Null(ShortcutHelper.ReadStoredMetadataForPreview(link, out bool restricted));
        Assert.True(restricted);
        Assert.Empty(await service.GetStoredShortcutTargetAsync(link, forPreview: true));
        var item = await service.CreateWidgetItemAsync(link, loadIcon: false, loadFolderItemCount: false);
        Assert.True(item.IsCloudUnhydrated);
        Assert.Empty(item.TargetPath);
        if (name.EndsWith(".lnk", StringComparison.Ordinal))
        {
            // Simulate a directory entry captured before the cloud state changed.
            item.IsCloudUnhydrated = false;
            Assert.Equal(NamespaceShortcutKind.None, NamespaceShortcutHelper.ResolveKind(item));
            Assert.False(item.IsNamespaceShortcutKindResolved);
        }

        foreach (bool hide in new[] { false, true })
        {
            var blocked = await IconHelper.ResolveIconSourceWithCacheKeyAsync(link, hide);
            Assert.True(blocked.Source.OnlineOnly);
            Assert.Empty(blocked.CacheKey);
        }

        // This exercises the activation-time metadata path without launching anything.
        Assert.Equal(resident, await service.GetStoredShortcutTargetAsync(link));
        File.SetAttributes(link, original);
        Assert.Equal(resident, await service.GetStoredShortcutTargetAsync(link, forPreview: true));
        Assert.False((await IconHelper.ResolveIconSourceWithCacheKeyAsync(link, true)).Source.OnlineOnly);
    }

    [Theory]
    [InlineData("website.url", "custom.ico")]
    [InlineData("photo.lnk", "photo.png")]
    [InlineData("tool.lnk", "tool.exe")]
    public async Task ExternalArtworkIsCheckedBeforeTheShellForBothOverlayModes(string linkName, string fileName)
    {
        string link = Item(linkName), resource = Item(fileName);
        File.WriteAllBytes(resource, [1, 2, 3]);
        if (linkName.EndsWith(".url", StringComparison.Ordinal))
            File.WriteAllText(link, $"[InternetShortcut]\nURL=https://example.invalid/\nIconFile={fileName}\n");
        else
            ShortcutHelper.CreateOrUpdateFolderShortcut(link, resource, "preview");
        var original = MarkOffline(resource);
        foreach (bool hide in new[] { false, true })
        {
            var blocked = await IconHelper.ResolveIconSourceWithCacheKeyAsync(link, hide);
            Assert.True(blocked.Source.OnlineOnly);
            Assert.Equal(resource, blocked.Source.ResourcePath ?? blocked.Source.Path, ignoreCase: true);
            Assert.Empty(blocked.CacheKey);
        }
        File.SetAttributes(resource, original);
        foreach (bool hide in new[] { false, true })
        {
            var available = await IconHelper.ResolveIconSourceWithCacheKeyAsync(link, hide);
            Assert.False(available.Source.OnlineOnly);
            Assert.NotEmpty(available.CacheKey);
        }
    }

    [Theory]
    [InlineData("photo.png")]
    [InlineData("photo.jpg")]
    public async Task DirectImageTargetRechecksAfterResolutionAndNeverFallsBackToReadingTheLink(string fileName)
    {
        var target = Item(fileName);
        byte[] bytes = [1, 2, 3];
        File.WriteAllBytes(target, bytes);
        var loader = new IconHelper.DisplayIconLoader(Item("photo.lnk"), new(target), true, 48, _key)
        {
            ReadShellIcon = (_, _, _) => throw new InvalidOperationException("Unexpected shell fallback")
        };
        var original = MarkOffline(target);
        var blocked = await loader.ReadAsync(false);
        Assert.Equal(Status.OnlineOnly, blocked.Status);
        Assert.Null(blocked.Bytes);
        Assert.False(IconHelper.HasCachedIconBytesForTest(_key));
        File.SetAttributes(target, original);
        Assert.Equal(bytes, IconHelper.TryReadDirectImageIconBytes(target).Bytes);
    }

    [Theory]
    [InlineData("file.txt")]
    [InlineData("file.exe")]
    [InlineData("file.ico")]
    [InlineData("file.png")]
    [InlineData("file.clip")]
    public async Task IconOnlyRequestsBypassRealOnlineFilesButKeepResidentFiles(string name)
    {
        string path = Item(name);
        File.WriteAllBytes(path, [1]);
        var original = MarkOffline(path);
        var blocked = await IconHelper.ResolveIconSourceWithCacheKeyAsync(path, false);
        Assert.True(blocked.Source.OnlineOnly);
        File.SetAttributes(path, original);
        var available = await IconHelper.ResolveIconSourceWithCacheKeyAsync(path, false);
        Assert.False(available.Source.OnlineOnly);
        Assert.NotEmpty(available.CacheKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProxyRestrictionStopsFollowUpReadsAndCannotPoisonAByteCache(bool hide)
    {
        string link = Item("app.lnk");
        string source = hide ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : link;
        int calls = 0;
        var loader = new IconHelper.DisplayIconLoader(link, new(source), hide, 48, _key)
        {
            ReadShellIcon = (_, _, overlays) =>
            {
                Assert.Equal(!hide, overlays);
                calls++;
                return Task.FromResult(ShellThumbnailProxy.ExtractionResult.OnlineOnly);
            }
        };
        var result = await loader.ReadAsync(false);
        Assert.Equal(1, calls);
        Assert.Null(result.Bytes);
        Assert.Equal(Status.OnlineOnly, result.Status);
        Assert.False(IconHelper.HasCachedIconBytesForTest(_key));
    }
}
