using System.Text;
using DeskBox.Helpers;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class PackagedShortcutIdentityTests : IDisposable
{
    private const string Family = "DeskBox.Demo_8wekyb3d8bbwe";
    private const string AppId = Family + "!App";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task ReadsStoredAppsFolderChildFromBackgroundThreadRegardlessOfFileName()
    {
        string path = WriteLink("Completely unrelated.LNK", AppsFolderPidl());

        Assert.Equal(AppId, await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(path));

        string renamed = Path.Combine(_folder.FullName, "another name.lnk");
        File.Move(path, renamed);
        Assert.Equal(AppId, await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(renamed));
    }

    [Fact]
    public async Task GenericIconProbe_AllowsExclusiveOpenAndCleansUpAfterFailure()
    {
        string? probe = null;
        await Assert.ThrowsAsync<InvalidDataException>(() => ShellIntegrationFileOps.WithGenericIconProbeAsync(path =>
        {
            probe = path;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Equal(0, stream.Length);
            throw new InvalidDataException("Simulated proxy failure");
        }));
        Assert.NotNull(probe);
        Assert.False(File.Exists(probe));
    }

    [Fact]
    public async Task GenericDocumentForUninstalledPackageCannotBecomeACachedSuccess()
    {
        string link = WriteLink("Uninstalled.lnk", AppsFolderPidl());
        string document = Path.Combine(_folder.FullName, $"blank.{Guid.NewGuid():N}");
        File.WriteAllBytes(document, []);
        var generic = await ShellThumbnailProxy.TryLoadIconAsync(document, 96);
        Assert.NotNull(generic.Bytes);

        var result = await IconHelper.RecoverPackagedShortcutIconAsync(
            link, 96, generic.Bytes, IconHelper.IconLoadStatus.Ready);
        Assert.Equal(IconHelper.IconLoadStatus.RetryLater, result.Status);
        if (result.Bytes is not null) Assert.Same(generic.Bytes, result.Bytes);

        var unavailable = await IconHelper.RecoverPackagedShortcutIconAsync(
            link, 48, null, IconHelper.IconLoadStatus.ProxyUnavailable);
        Assert.Null(unavailable.Bytes);
        Assert.Equal(IconHelper.IconLoadStatus.ProxyUnavailable, unavailable.Status);
    }

    [Fact]
    public async Task OnlyConfirmedGenericArtworkIsDiscardedWhenThePackageIsMissing()
    {
        string link = WriteLink("Uninstalled.lnk", AppsFolderPidl());
        var page = GenericShellIconMatcherTests.Page(96, 64, 84);
        var confirmed = await IconHelper.ResolvePackagedShortcutIconAsync(
            link, 96, page, IconHelper.IconLoadStatus.Ready, page.ToArray());
        Assert.Null(confirmed.Bytes);
        Assert.Equal(IconHelper.IconLoadStatus.RetryLater, confirmed.Status);

        var uncertain = await IconHelper.ResolvePackagedShortcutIconAsync(
            link, 96, page, IconHelper.IconLoadStatus.Ready, null);
        Assert.Same(page, uncertain.Bytes);
        Assert.Equal(IconHelper.IconLoadStatus.RetryLater, uncertain.Status);

        var distinct = await IconHelper.ResolvePackagedShortcutIconAsync(
            link, 96, page, IconHelper.IconLoadStatus.Ready, GenericShellIconMatcherTests.Page(96, 48, 48));
        Assert.Same(page, distinct.Bytes);
        Assert.Equal(IconHelper.IconLoadStatus.RetryLater, distinct.Status);
    }

    [Fact]
    public async Task GenericDocumentWithoutPackageIdentityIsNotReplaced()
    {
        string link = Path.Combine(_folder.FullName, "ChatGPT.lnk");
        ShortcutHelper.CreateOrUpdateFolderShortcut(link, _folder.FullName, "not a package");
        string document = Path.Combine(_folder.FullName, $"blank.{Guid.NewGuid():N}");
        File.WriteAllBytes(document, []);
        var generic = await ShellThumbnailProxy.TryLoadIconAsync(document, 48);
        Assert.NotNull(generic.Bytes);

        var result = await IconHelper.RecoverPackagedShortcutIconAsync(
            link, 48, generic.Bytes, IconHelper.IconLoadStatus.Ready);
        Assert.Same(generic.Bytes, result.Bytes);
        Assert.Equal(IconHelper.IconLoadStatus.Ready, result.Status);
    }

    [Fact]
    public async Task OrdinaryShortcutCannotClaimIdentityThroughItsNameOrPropertyStore()
    {
        string path = Path.Combine(_folder.FullName, AppId + ".lnk");
        string target = _folder.CreateSubdirectory("Target").FullName;
        ShortcutHelper.CreateOrUpdateFolderShortcut(path, target, @"shell:AppsFolder\" + AppId);
        Assert.True(JumpListService.TryStampShortcutAppUserModelId(path, AppId));

        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(path));
    }

    [Fact]
    public async Task AppsFolderItselfAndAnotherNamespaceWithTheSameChildAreNotPackagedApps()
    {
        byte[] pidl = AppsFolderPidl();
        string root = WriteLink("AppsFolder.lnk", [.. pidl[..20], 0, 0]);
        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(root));

        new Guid("20D04FE0-3AEA-1069-A2D8-08002B30309D").ToByteArray().CopyTo(pidl, 4); // This PC
        string other = WriteLink("This PC.lnk", pidl);
        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(other));
    }

    [Fact]
    public async Task RejectsNonPackageIdEvenInsideAppsFolder()
    {
        string path = WriteLink("Desktop.lnk", AppsFolderPidl(Family + "!A!p"));
        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(path));
    }

    [Fact]
    public async Task MissingCorruptAndNonLinkFilesAreNotIdentities()
    {
        string path = Path.Combine(_folder.FullName, "broken.lnk");
        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(path));
        File.WriteAllBytes(path, AppsFolderPidl());
        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(path));

        string copy = Path.Combine(_folder.FullName, "not-a-link.bin");
        File.Copy(WriteLink("valid.lnk", AppsFolderPidl()), copy);
        Assert.Null(await PackagedShortcutIdentity.TryGetAppUserModelIdAsync(copy));
    }

    private string WriteLink(string fileName, byte[] pidl)
    {
        string path = Path.Combine(_folder.FullName, fileName);
        Assert.True(ShellLinkVtableInterop.TryCreateShortcutFromPidlBytes(path, pidl));
        return path;
    }

    // Minimal Explorer AppsFolder PIDL: a single APPS child containing a serialized
    // AppUserModel property store. No installed package or local shortcut fixture required.
    internal static byte[] AppsFolderPidl(string id = AppId)
    {
        Assert.Equal(30, id.Length); // The fixed record sizes below include UTF-16 padding.
        return
        [
            .. Convert.FromHexString("14001F809BD434424502F34DB7803893943456E1"), // AppsFolder
            .. Convert.FromHexString("D2000000CC0041505053BA0008000300000000000000"), // APPS
            .. Convert.FromHexString("B60000003153505355284C9F799F394BA8D0E1D42DE1D5F3"), // 1SPS + FMTID
            .. Convert.FromHexString("4900000011000000001F0000001B000000"), // PID 17: package family
            .. Encoding.Unicode.GetBytes(Family + "\0\0"),
            .. Convert.FromHexString("5100000005000000001F0000001F000000"), // PID 5: AUMID
            .. Encoding.Unicode.GetBytes(id + "\0\0"),
            .. new byte[12] // End of properties, property stores, APPS item and PIDL.
        ];
    }
}
