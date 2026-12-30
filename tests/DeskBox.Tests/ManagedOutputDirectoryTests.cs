using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Storage;

namespace DeskBox.Tests;

public sealed class ManagedOutputDirectoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-ManagedOutput-").FullName;
    private readonly Func<string?>? _original = CustomWidgetLocalFileEngine.ConfiguredExportRootProvider;
    private const string Slug = "test-widget";

    [Theory]
    [InlineData(0x9000001Au, true)]
    [InlineData(0x9000301Au, true)]
    [InlineData(0x80000021u, true)]
    [InlineData(0x90000041u, false)]
    [InlineData(0xA0000003u, false)]
    [InlineData(0xA000000Cu, false)]
    [InlineData(null, false)]
    public void DirectoryValidationAllowsOnlyRecognizedCloudTags(uint? tag, bool allowed)
    {
        const FileAttributes flags = FileAttributes.ReparsePoint | FileAttributes.Offline;
        Assert.Equal(allowed, ManagedOutputDirectory.IsSafeCloudEntry(flags | FileAttributes.Directory, tag));
        Assert.False(ManagedOutputDirectory.IsSafeCloudEntry(flags, tag));
        Assert.Equal(tag is 0x9000001Au or 0x9000301Au,
            ManagedOutputDirectory.IsSafeCloudEntry(FileAttributes.ReparsePoint, tag));
    }

    [Fact]
    public void ValidationCanInspectMissingDirectoryButRejectsAFileInItsPlace()
    {
        string target = Path.Combine(_root, "planned");
        ManagedOutputDirectory.CheckDirectory(target);
        Assert.False(Directory.Exists(target));
        File.WriteAllText(target, "untouched");
        Assert.Throws<IOException>(() => ManagedOutputDirectory.CheckDirectory(target));
        Assert.Null(ManagedOutputDirectory.TryPin(target, create: true));
        Assert.Equal("untouched", File.ReadAllText(target));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("widget")]
    [InlineData("child")]
    public async Task ManagedExportRejectsRedirectedAncestorsEvenAfterResolution(string level)
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "exports")).FullName;
        string external = Directory.CreateDirectory(Path.Combine(_root, "unrelated")).FullName;
        CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = () => root;
        string widget = CustomWidgetLocalFileEngine.ResolveWidgetManagedDocumentsRoot(Slug);
        string child = Directory.CreateDirectory(Path.Combine(widget, "notes")).FullName;
        Assert.True(CustomWidgetLocalFileEngine.TryResolveWidgetFilePath("notes/report.txt", Slug, true,
            out var target, out bool managed, out var error), error);
        Assert.True(managed);
        string replaced = level switch { "root" => root, "widget" => widget, _ => child };
        Directory.Move(replaced, Path.Combine(_root, "saved"));
        Assert.True(TestJunction.TryCreate(replaced, external));
        try
        {
            Assert.False(CustomWidgetLocalFileEngine.TryResolveWidgetFilePath(
                "notes/report.txt", Slug, true, out _, out managed, out _));
            Assert.False(managed);
            Assert.False(CustomWidgetLocalFileEngine.TryResolveWidgetFilePath(
                target, Slug, false, out _, out _, out _));
            Assert.False((await CustomWidgetLocalFileEngine.WriteTextFileAsync(
                target, "test", false, default, widget)).Succeeded);
            Assert.False((await CustomWidgetLocalFileEngine.WriteTextFileAsync(target, "test", append: true)).Succeeded);
            string source = Path.Combine(_root, "input.txt");
            await File.WriteAllTextAsync(source, "keep");
            Assert.False((await CustomWidgetLocalFileEngine.ManageFileAsync(
                "move", source, target, default, null, widget)).Succeeded);
            Assert.True(File.Exists(source));
            Assert.Empty(Directory.EnumerateFileSystemEntries(external));
        }
        finally { Directory.Delete(replaced); }
    }

    [Fact]
    public async Task ChangingExportRootDuringConfirmationRefusesOldTargetAndKeepsIndependentPaths()
    {
        string active = Path.Combine(_root, "before");
        CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = () => active;
        string expected = CustomWidgetLocalFileEngine.ResolveWidgetManagedDocumentsRoot(Slug);
        string captured = Path.Combine(expected, "export.md");
        Assert.True((await CustomWidgetLocalFileEngine.WriteTextFileAsync(
            captured, "before", false, default, expected)).Succeeded);

        active = Path.Combine(_root, "after");
        Assert.False((await CustomWidgetLocalFileEngine.WriteTextFileAsync(
            captured, "replaced", false, default, expected)).Succeeded);
        string userFile = Path.Combine(_root, "ordinary.txt");
        Assert.False((await CustomWidgetLocalFileEngine.ManageFileAsync(
            "move", captured, userFile, default, expected, null)).Succeeded);
        Assert.Equal("before", File.ReadAllText(captured));
        Assert.False(File.Exists(userFile));
        Assert.False(Directory.Exists(active));
        Assert.True((await CustomWidgetLocalFileEngine.WriteTextFileAsync(userFile, "user")).Succeeded);
        string current = CustomWidgetLocalFileEngine.ResolveWidgetManagedDocumentsRoot(Slug);
        Assert.True((await CustomWidgetLocalFileEngine.ManageFileAsync(
            "copy", userFile, Path.Combine(current, "copy.txt"), default, null, current)).Succeeded);
        Assert.Equal("user", File.ReadAllText(Path.Combine(current, "copy.txt")));
    }

    [Fact]
    public void PinProtectsAncestorNamesOnlyUntilTheOperationCompletes()
    {
        string root = Path.Combine(_root, "before");
        string other = Path.Combine(_root, "after");
        using (ManagedOutputDirectory.Pin(Path.Combine(root, "one", "two"), create: true))
            Assert.ThrowsAny<IOException>(() => Directory.Move(root, other));
        Directory.Move(root, other);
        Assert.True(Directory.Exists(Path.Combine(other, "one", "two")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncAndCleanupPreserveUserEditedShortcutEvenWithOriginalDescription(bool retargeted)
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "storage")).FullName;
        string mapped = Directory.CreateDirectory(Path.Combine(_root, "mapped")).FullName;
        var (main, manager, widget) = await CreateManager(root, mapped);
        try
        {
            manager.SyncMappedWidgetShortcut(widget.Id);
            string link = Path.Combine(root, "test.lnk");
            var existing = Assert.IsType<ShortcutInfo>(ShortcutHelper.ReadStoredMetadata(link));
            string target = Directory.CreateDirectory(Path.Combine(_root, "different")).FullName;
            var edited = retargeted
                ? existing with { TargetPath = target, WorkingDirectory = target }
                : existing with { Arguments = "--user" };
            Assert.True(ShortcutNativeBackend.WriteShortcut(link, edited).Success);
            var bytes = File.ReadAllBytes(link);
            manager.SyncMappedWidgetShortcut(widget.Id);
            string copy = Path.Combine(root, "test (2).lnk");
            Assert.True(File.Exists(copy));
            Assert.Equal(bytes, File.ReadAllBytes(link));
            main.Settings.SyncMappedWidgetShortcuts = false;
            Assert.True(await main.SaveCheckedAsync());
            await AssertShortcutRemovedAsync(copy);
            Assert.Equal(bytes, File.ReadAllBytes(link));
        }
        finally { manager.CloseAll(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExternalRenameRebindsOnlyTheKnownFolderShortcutAndKeepsTheAlias(bool alias) =>
        VerifyReboundShortcutAsync(alias, restart: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task StartupRemovesReboundShortcutWhenSyncWasDisabledWhileClosed(bool alias) =>
        VerifyReboundShortcutAsync(alias, restart: true);

    private async Task VerifyReboundShortcutAsync(bool alias, bool restart)
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "storage")).FullName;
        string mapped = Directory.CreateDirectory(Path.Combine(_root, alias ? "original" : "test")).FullName;
        string renamed = Path.Combine(_root, "renamed");
        var (main, manager, widget) = await CreateManager(root, mapped);
        try
        {
            Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
            string link = Path.Combine(root, "test.lnk");
            // The description, target and working directory written by older releases.
            ShortcutHelper.CreateOrUpdateFolderShortcut(link, mapped, "DeskBox mapped widget shortcut:" + widget.Id);
            var original = FileService.TryCaptureSourceIdentity(link);
            Assert.NotNull(original);
            manager.SyncMappedWidgetShortcut(widget.Id);
            Assert.Equal(original, FileService.TryCaptureSourceIdentity(link));
            Directory.Move(mapped, renamed);
            Assert.True(await manager.ReconcileExternalWidgetFolderRenameAsync(widget.Id, mapped, renamed));
            string rebound = Assert.Single(Directory.GetFiles(root, "*.lnk"));
            Assert.Equal(alias ? "test.lnk" : "renamed.lnk", Path.GetFileName(rebound));
            var metadata = Assert.IsType<ShortcutInfo>(ShortcutHelper.ReadStoredMetadata(rebound));
            Assert.Equal(renamed, metadata.TargetPath);
            Assert.Equal(renamed, metadata.WorkingDirectory);
            if (restart) manager.CloseAll();
            main.Settings.SyncMappedWidgetShortcuts = false;
            Assert.True(await main.SaveCheckedAsync());
            if (restart)
            {
                var cold = new SettingsService(Path.Combine(_root, "data"));
                await cold.LoadAsync();
                Assert.False(cold.CommittedMappedShortcutSync);
                manager = CreateWidgetManager(cold);
                Assert.Equal(rebound, Assert.Single(Directory.GetFiles(root, "*.lnk")));
            }
            else
            {
                // PersistenceSucceeded already queued cleanup on the STA. Verify
                // it before a second pass can contend for the same Shell link.
                await AssertShortcutRemovedAsync(rebound);
                Assert.Empty(Directory.GetFiles(root, "*.lnk"));
            }
            Assert.True(manager.SyncStorageFolderEntries());
            Assert.Empty(Directory.GetFiles(root, "*.lnk"));
            Assert.True(Directory.Exists(renamed));
        }
        finally { manager.CloseAll(); }
    }

    private static async Task AssertShortcutRemovedAsync(string path)
    {
        // File.Exists can return false while deletion is pending. Check the
        // directory entry, as the storage overview does, until it disappears.
        var root = Path.GetDirectoryName(path)!;
        bool Present() => Directory.EnumerateFiles(root, "*.lnk").Contains(path, StringComparer.OrdinalIgnoreCase);
        for (int n = 0; n < 150 && Present(); n++) await Task.Delay(20);
        Assert.DoesNotContain(path, Directory.GetFiles(root, "*.lnk"), StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("replaced-link")]
    [InlineData("retargeted-link")]
    [InlineData("reused-folder-name")]
    [InlineData("no-original-identity")]
    public async Task ExternalRenamePreservesUnverifiedLinksAndReplacements(string change)
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "storage")).FullName;
        string mapped = Directory.CreateDirectory(Path.Combine(_root, "original")).FullName;
        string renamed = Path.Combine(_root, "renamed");
        var (_, manager, widget) = await CreateManager(root, mapped);
        try
        {
            if (change != "no-original-identity")
                Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
            manager.SyncMappedWidgetShortcut(widget.Id);
            string link = Path.Combine(root, "test.lnk");
            var original = Assert.IsType<ShortcutInfo>(ShortcutHelper.ReadStoredMetadata(link));
            Directory.Move(mapped, renamed);
            if (change == "replaced-link")
            {
                File.Delete(link);
                File.WriteAllText(link, "user file");
            }
            if (change == "retargeted-link")
            {
                string target = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
                Assert.True(ShortcutNativeBackend.WriteShortcut(link,
                    original with { TargetPath = target, WorkingDirectory = target }).Success);
            }
            if (change == "reused-folder-name") File.WriteAllText(mapped, "user file");
            byte[] preserved = File.ReadAllBytes(link);
            Assert.True(await manager.ReconcileExternalWidgetFolderRenameAsync(widget.Id, mapped, renamed));
            Assert.Equal(preserved, File.ReadAllBytes(link));
            string generated = Path.Combine(root, "test (2).lnk");
            Assert.Equal(renamed, ShortcutHelper.ReadStoredMetadata(generated)?.TargetPath);
            await manager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.RemoveWidgetOnly);
            Assert.False(File.Exists(generated));
            Assert.Equal(preserved, File.ReadAllBytes(link));
            if (change == "reused-folder-name") Assert.Equal("user file", File.ReadAllText(mapped));
        }
        finally { manager.CloseAll(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovedWidgetAfterRestartDoesNotOwnRetargetedOrUnregisteredLinks(bool enabled)
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "storage")).FullName;
        string mapped = Directory.CreateDirectory(Path.Combine(_root, "mapped")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        string link = Path.Combine(root, "test.lnk");
        string unknown = Path.Combine(root, "unknown.lnk");
        var (main, manager, widget) = await CreateManager(root, mapped);
        byte[] edited;
        byte[] unregistered;
        try
        {
            manager.SyncMappedWidgetShortcut(widget.Id);
            var original = Assert.IsType<ShortcutInfo>(ShortcutHelper.ReadStoredMetadata(link));
            Assert.True(ShortcutNativeBackend.WriteShortcut(link,
                original with { TargetPath = target, WorkingDirectory = target }).Success);
            ShortcutHelper.CreateOrUpdateFolderShortcut(unknown, mapped,
                "DeskBox mapped widget shortcut:" + Guid.NewGuid().ToString("N"));
            edited = File.ReadAllBytes(link);
            unregistered = File.ReadAllBytes(unknown);
            manager.SyncMappedWidgetShortcut(widget.Id);
            string generated = Path.Combine(root, "test (2).lnk");
            Assert.True(File.Exists(generated));
            main.Settings.SyncMappedWidgetShortcuts = enabled;
            Assert.True(await main.SaveCheckedAsync());
            await manager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.RemoveWidgetOnly);
            Assert.False(File.Exists(generated));
        }
        finally { manager.CloseAll(); }

        var cold = new SettingsService(Path.Combine(_root, "data"));
        await cold.LoadAsync();
        Assert.Equal(enabled, cold.CommittedMappedShortcutSync);
        Assert.DoesNotContain(cold.Settings.Widgets, w => w.Id == widget.Id);
        var restarted = CreateWidgetManager(cold);
        try
        {
            Assert.True(restarted.SyncStorageFolderEntries());
            Assert.Equal(edited, File.ReadAllBytes(link));
            Assert.Equal(unregistered, File.ReadAllBytes(unknown));
        }
        finally { restarted.CloseAll(); }
    }

    private async Task<(SettingsService Main, WidgetManager Manager, WidgetConfig Widget)> CreateManager(
        string root, string target)
    {
        var main = new SettingsService(Path.Combine(_root, "data"));
        await main.LoadAsync();
        main.Settings.DefaultManagedStorageRootPath = root;
        var widget = new WidgetConfig
        {
            Name = "test", MappedFolderPath = target, WidgetKind = WidgetKind.File,
            FollowsDefaultStoragePath = false
        };
        main.Settings.Widgets.Add(widget);
        Assert.True(await main.SaveCheckedAsync());
        return (main, CreateWidgetManager(main), widget);
    }

    private WidgetManager CreateWidgetManager(SettingsService main)
    {
        var files = new FileService();
        return new WidgetManager(main, files, TestOrganizerServices.Create(main, files),
            new ThemeService(main), new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "quick"))),
            () => Path.Combine(_root, "desktop"), recycleManagedFolderDeletes: false);
    }

    [Fact]
    public async Task MappedShortcutRefreshCannotWriteOrCleanARedirectedStorageRoot()
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "storage")).FullName;
        string mapped = Directory.CreateDirectory(Path.Combine(_root, "mapped")).FullName;
        string junction = Path.Combine(_root, "external-junction");
        Assert.True(TestJunction.TryCreate(junction, mapped));
        var (main, manager, widget) = await CreateManager(root, junction);
        try
        {
            manager.SyncMappedWidgetShortcut(widget.Id);
            string link = Path.Combine(root, "test.lnk");
            Assert.True(File.Exists(link));
            var original = File.ReadAllBytes(link);
            string external = Path.Combine(_root, "now-unrelated");
            Directory.Move(root, external);
            Assert.True(TestJunction.TryCreate(root, external));
            try
            {
                widget.Name = "renamed";
                manager.SyncMappedWidgetShortcut(widget.Id);
                Assert.False(manager.SyncStorageFolderEntries());
                main.Settings.SyncMappedWidgetShortcuts = false;
                Assert.True(await main.SaveCheckedAsync());
                Assert.False(manager.SyncStorageFolderEntries());
                Assert.Equal(original, File.ReadAllBytes(Path.Combine(external, "test.lnk")));
                Assert.Single(Directory.EnumerateFileSystemEntries(external));
            }
            finally { Directory.Delete(root); }
        }
        finally { manager.CloseAll(); Directory.Delete(junction); }
    }

    public void Dispose()
    {
        CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = _original;
        Directory.Delete(_root, recursive: true);
    }
}
