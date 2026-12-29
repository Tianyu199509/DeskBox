using System.Diagnostics;
using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Storage;

namespace DeskBox.Tests;

public sealed class WidgetManagerStorageCleanupTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _storageRoot;
    private readonly string _desktopRoot;
    private readonly SettingsService _settingsService;
    private readonly WidgetManager _widgetManager;

    public WidgetManagerStorageCleanupTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _storageRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "storage")).FullName;
        _desktopRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "desktop")).FullName;

        _settingsService = new SettingsService(Path.Combine(_tempRoot, "settings"));
        _settingsService.Settings.DefaultManagedStorageRootPath = _storageRoot;

        var fileService = new FileService();
        var organizerService = TestOrganizerServices.Create(_settingsService, fileService);
        var themeService = new ThemeService(_settingsService);
        _widgetManager = new WidgetManager(
            _settingsService,
            fileService,
            organizerService,
            themeService,
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_tempRoot, "quick-capture"))),
            localizationService: null,
            desktopPathProvider: () => _desktopRoot,
            recycleManagedFolderDeletes: false);
    }

    [Fact]
    public void DefaultManagedWidgets_UseActualNumberedFolderNamesAndPreviewFirstFolder()
    {
        var layout = _settingsService.Settings.WidgetLayout;
        _settingsService.Settings.Core.Language = "zh-CN";
        Assert.Equal("deskbox", ManagedWidgetFolder.GetPreviewName(_storageRoot, layout));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_storageRoot));

        foreach (string expected in new[] { "deskbox", "deskbox2", "deskbox3" })
        {
            WidgetConfig config = _widgetManager.CreateManagedWidgetConfig();
            layout.Widgets.Add(config);
            Assert.True(config.FollowsDefaultStoragePath);
            Assert.False(config.IsDefaultTitle);
            Assert.Equal(expected, config.Name);
            Assert.Equal(expected, config.ManagedFolderName);
            Assert.Equal(Path.Combine(_storageRoot, expected), config.MappedFolderPath);
            Assert.True(Directory.Exists(config.MappedFolderPath));
            Assert.Contains(expected, ManagedStorageOwnershipFileOps.ReadSnapshot(_storageRoot).ManagedFolders);
            Assert.Equal("deskbox", ManagedWidgetFolder.GetPreviewName(_storageRoot, layout));
        }
    }

    [Fact]
    public void DefaultManagedWidgets_SkipFilesExistingDirectoriesAndUnavailableWidgetPaths()
    {
        var layout = _settingsService.Settings.WidgetLayout;
        string other = Directory.CreateDirectory(Path.Combine(_storageRoot, "DESKBOX")).FullName;
        File.WriteAllText(Path.Combine(other, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(_storageRoot, "deskbox2"), "file");
        layout.Widgets.Add(CreateManagedWidget("自定义标题", Path.Combine(_storageRoot, "DeskBox3")));
        layout.Widgets.Add(new WidgetConfig
        {
            WidgetKind = WidgetKind.File,
            MappedFolderPath = Path.Combine(_storageRoot, "DeskBox4"),
            FollowsDefaultStoragePath = false
        });

        WidgetConfig config = _widgetManager.CreateManagedWidgetConfig();

        Assert.Equal("deskbox5", config.Name);
        Assert.Equal(config.Name, config.ManagedFolderName);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(other, "keep.txt")));
        Assert.Equal("file", File.ReadAllText(Path.Combine(_storageRoot, "deskbox2")));
        Assert.Contains("DESKBOX", ManagedStorageOwnershipFileOps.ReadSnapshot(_storageRoot).ForeignFolders);
        Assert.Equal("自定义标题", layout.Widgets[0].Name);
    }

    [Fact]
    public void ManagedWidgetFolder_CustomTitleDoesNotBecomePartOfThePath()
    {
        WidgetConfig config = _widgetManager.CreateManagedWidgetConfig("我的桌面");
        Assert.Equal("我的桌面", config.Name);
        Assert.Equal("deskbox", config.ManagedFolderName);
        Assert.Equal(Path.Combine(_storageRoot, "deskbox"), config.MappedFolderPath);
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "我的桌面")));
    }

    [Fact]
    public void GetOrphanManagedStorageFolders_ReturnsOnlyUntrackedRootChildren()
    {
        string activeFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Active")).FullName;
        string orphanFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Orphan")).FullName;
        string mappedFolderOutsideRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped")).FullName;
        File.WriteAllText(Path.Combine(orphanFolder, "note.txt"), "orphan");

        _settingsService.Settings.Widgets.Add(CreateManagedWidget("Active", activeFolder));
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Mapped",
            MappedFolderPath = mappedFolderOutsideRoot,
            FollowsDefaultStoragePath = false
        });

        var candidates = _widgetManager.GetOrphanManagedStorageFolders();

        var candidate = Assert.Single(candidates);
        Assert.Equal("Orphan", candidate.Name);
        Assert.Equal(orphanFolder, candidate.Path);
        Assert.Equal(1, candidate.ItemCount);
    }

    [Fact]
    public void EnsureFileWidgetPathAvailable_AllowsStrictlyNestedExternalWidgetPaths()
    {
        string mappedFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped", "projects")).FullName;
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Projects",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        });

        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(mappedFolder));
        _widgetManager.EnsureFileWidgetPathAvailable(
            Path.Combine(mappedFolder, "nested"));
        _widgetManager.EnsureFileWidgetPathAvailable(
            Path.GetDirectoryName(mappedFolder)!);

        _widgetManager.EnsureFileWidgetPathAvailable(Path.Combine(_tempRoot, "mapped", "sibling"));
    }

    [Fact]
    public void EnsureFileWidgetPathAvailable_RejectsOverlapWithManagedWidget()
    {
        string managedFolder = Directory.CreateDirectory(
            Path.Combine(_storageRoot, "Managed")).FullName;
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Managed",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = managedFolder,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "Managed"
        });

        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(
                Path.Combine(managedFolder, "nested")));
        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(
                Path.GetDirectoryName(managedFolder)!));
    }

    [Fact]
    public void EnsureFileWidgetPathAvailable_RejectsManagedCandidateOverlappingExternalWidget()
    {
        string mappedFolder = Directory.CreateDirectory(
            Path.Combine(_tempRoot, "mapped", "projects")).FullName;
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "External",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        });

        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(
                Path.Combine(mappedFolder, "managed"),
                candidateFollowsDefaultStoragePath: true));
    }

    [Fact]
    public void EnsureFileWidgetPathAvailable_RejectsExternalMappingOverlappingManagedRoot()
    {
        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(
                Path.Combine(_storageRoot, "external")));
        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(
                Path.GetDirectoryName(_storageRoot)!));
    }

    [Fact]
    public void EnsureFileWidgetPathAvailable_RejectsAliasOfExistingExternalWidget()
    {
        string mappedFolder = Directory.CreateDirectory(
            Path.Combine(_tempRoot, "mapped-alias-target")).FullName;
        string mappedAlias = Path.Combine(_tempRoot, "mapped-alias");
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "External",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        });

        Assert.True(
            TryCreateDirectoryJunction(mappedAlias, mappedFolder),
            "The Windows test host must support creating a directory junction.");
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                _widgetManager.EnsureFileWidgetPathAvailable(mappedAlias));
        }
        finally
        {
            TryDeleteDirectoryJunction(mappedAlias);
        }
    }

    [Fact]
    public void EnsureFileWidgetPathAvailable_AllowsCurrentWidgetWhenEditing()
    {
        string mappedFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped")).FullName;
        var widget = new WidgetConfig
        {
            Name = "Mapped",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        };
        _settingsService.Settings.Widgets.Add(widget);

        _widgetManager.EnsureFileWidgetPathAvailable(mappedFolder, widget.Id);
        Assert.Single(_settingsService.Settings.Widgets);
        Assert.Throws<InvalidOperationException>(() =>
            _widgetManager.EnsureFileWidgetPathAvailable(mappedFolder, Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task MoveOrphanManagedStorageFolderContentsToDesktopAsync_MovesContentsAndDeletesEmptyFolder()
    {
        string orphanFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Orphan")).FullName;
        string sourcePath = Path.Combine(orphanFolder, "note.txt");
        string existingDesktopPath = Path.Combine(_desktopRoot, "note.txt");
        File.WriteAllText(sourcePath, "orphan");
        File.WriteAllText(existingDesktopPath, "existing");

        await _widgetManager.MoveOrphanManagedStorageFolderContentsToDesktopAsync(orphanFolder);

        Assert.False(Directory.Exists(orphanFolder));
        Assert.Equal("existing", File.ReadAllText(existingDesktopPath));
        Assert.Equal("orphan", File.ReadAllText(Path.Combine(_desktopRoot, "note (2).txt")));
    }

    [Fact]
    public async Task MoveOrphanManagedStorageFolderContentsToDesktopAsync_RejectsActiveManagedFolder()
    {
        string activeFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Active")).FullName;
        string activeFile = Path.Combine(activeFolder, "note.txt");
        File.WriteAllText(activeFile, "active");
        _settingsService.Settings.Widgets.Add(CreateManagedWidget("Active", activeFolder));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.MoveOrphanManagedStorageFolderContentsToDesktopAsync(activeFolder));

        Assert.True(Directory.Exists(activeFolder));
        Assert.Equal("active", File.ReadAllText(activeFile));
    }

    [Fact]
    public async Task DeleteOrphanManagedStorageFolderAsync_DeletesValidatedOrphanFolder()
    {
        string orphanFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Orphan")).FullName;
        File.WriteAllText(Path.Combine(orphanFolder, "note.txt"), "orphan");

        await _widgetManager.DeleteOrphanManagedStorageFolderAsync(orphanFolder);

        Assert.False(Directory.Exists(orphanFolder));
    }

    [Fact]
    public async Task RestoreOrphanManagedStorageFoldersAsync_CreatesManagedWidgetsForExistingFolders()
    {
        string orphanFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Orphan")).FullName;
        File.WriteAllText(Path.Combine(orphanFolder, "note.txt"), "orphan");

        int restored = await _widgetManager.RestoreOrphanManagedStorageFoldersAsync([orphanFolder]);

        Assert.Equal(1, restored);
        var widget = Assert.Single(_settingsService.Settings.Widgets);
        Assert.Equal("Orphan", widget.Name);
        Assert.Equal(WidgetKind.File, widget.WidgetKind);
        Assert.True(widget.FollowsDefaultStoragePath);
        Assert.Equal("Orphan", widget.ManagedFolderName);
        Assert.Equal(orphanFolder, widget.MappedFolderPath);
        Assert.True(widget.IsVisible);
        Assert.False(widget.IsDisabled);
        Assert.True(Directory.Exists(orphanFolder));
        Assert.Empty(_widgetManager.GetOrphanManagedStorageFolders());
    }

    [Fact]
    public async Task RestoreWidgetsAsync_SkipsFutureContentWidgetsWhileRegistryIsClosed()
    {
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Id = "tags-hidden",
            Name = "Tags",
            WidgetKind = WidgetKind.Tags,
            IsVisible = true
        });

        await _widgetManager.RestoreWidgetsAsync();

        Assert.Empty(_widgetManager.ContentWidgets);
        Assert.False(WidgetRegistry.Default.CanCreateWindow(WidgetKind.Tags));
    }

    [Fact]
    public void RepairLegacyContentFeatureFileShells_RemovesOnlyEmptyMusicFileShells()
    {
        var musicConfig = new WidgetConfig
        {
            Id = "music-real",
            Name = "Music",
            WidgetKind = WidgetKind.Music,
            IsVisible = true
        };
        var legacyShell = new WidgetConfig
        {
            Id = "music-shell",
            Name = "\u97F3\u4E50",
            WidgetKind = WidgetKind.File,
            IsVisible = true
        };
        var userFileWidget = new WidgetConfig
        {
            Id = "music-user-file",
            Name = "Music",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = _desktopRoot,
            IsVisible = true
        };
        FeatureWidgetSettings.SetEnabled(_settingsService.Settings, WidgetKind.Music, true);
        _settingsService.Settings.Widgets.Add(musicConfig);
        _settingsService.Settings.Widgets.Add(legacyShell);
        _settingsService.Settings.Widgets.Add(userFileWidget);

        int repaired = _widgetManager.RepairLegacyContentFeatureFileShells();

        Assert.Equal(1, repaired);
        Assert.DoesNotContain(_settingsService.Settings.Widgets, widget => widget.Id == legacyShell.Id);
        Assert.Contains(_settingsService.Settings.Widgets, widget => widget.Id == musicConfig.Id);
        Assert.Contains(_settingsService.Settings.Widgets, widget => widget.Id == userFileWidget.Id);
        Assert.Contains(legacyShell.Id, _settingsService.Settings.DeletedWidgetIds);
    }

    [Fact]
    public async Task CreateWidgetFromConfigAsync_RejectsContentFeatureConfigBeforeMutatingKind()
    {
        var musicConfig = new WidgetConfig
        {
            Id = "music-window",
            Name = "Music",
            WidgetKind = WidgetKind.Music
        };
        var method = typeof(WidgetManager).GetMethod(
            "CreateWidgetFromConfigAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task>(method!.Invoke(
            _widgetManager,
            [musicConfig, false, false, false]));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await task);
        Assert.Contains("File config", exception.Message);
        Assert.Equal(WidgetKind.Music, musicConfig.WidgetKind);
    }

    [Fact]
    public async Task EmptyManagedClose_BlockedDeleteOffersOnlyKeepOrCancel_AndPreservesLateFiles()
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        using var pin = DeskBox.Platform.ManagedPath.OpenDirectory(target.FolderPath, follow: false, pinName: true);
        var decision = await Assert.ThrowsAsync<ManagedFolderNeedsConfirmationException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
                IntPtr.Zero, target));
        Assert.True(decision.KeepOnly);
        Assert.Contains(widget, _settingsService.Settings.Widgets);
        Assert.DoesNotContain(widget.Id, _settingsService.Settings.DeletedWidgetIds);
        string late = Path.Combine(target.FolderPath, "after.txt");
        await File.WriteAllTextAsync(late, "keep");
        await _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.RemoveWidgetOnly);
        Assert.DoesNotContain(widget, _settingsService.Settings.Widgets);
        Assert.Equal("keep", await File.ReadAllTextAsync(late));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(19, true)]
    [InlineData(32, true)]
    [InlineData(33, true)]
    [InlineData(2, false)]
    [InlineData(145, false)]
    public void EmptyManagedClose_OnlyOffersKeepOnlyForKnownRemovalRestrictions(int win32, bool expected)
    {
        var failure = new IOException("localized OS error", unchecked((int)0x80070000) | win32);
        Assert.Equal(expected, ManagedFolderNeedsConfirmationException.IsRemovalBlocked(failure));
        Assert.False(new ManagedFolderNeedsConfirmationException().KeepOnly);
    }

    [Fact]
    public async Task EmptyManagedClose_RemovesOnlyTheInspectedEmptyDirectory()
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        Assert.Equal(0, target.EntryCount);

        await _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
            IntPtr.Zero, target);

        Assert.False(Directory.Exists(target.FolderPath));
        Assert.DoesNotContain(widget, _settingsService.Settings.Widgets);
        Assert.Contains(widget.Id, _settingsService.Settings.DeletedWidgetIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyManagedClose_LateEntryRequiresConfirmationAndKeepsWidget(bool hidden)
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        string late = Path.Combine(target.FolderPath, "late.txt");
        File.WriteAllText(late, "late");
        if (hidden)
        {
            File.SetAttributes(late, FileAttributes.Hidden);
        }

        await Assert.ThrowsAsync<ManagedFolderNeedsConfirmationException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
                IntPtr.Zero, target));

        Assert.Equal("late", File.ReadAllText(late));
        Assert.Contains(widget, _settingsService.Settings.Widgets);
        Assert.DoesNotContain(widget.Id, _settingsService.Settings.DeletedWidgetIds);
        await _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.RemoveWidgetOnly);
        Assert.True(File.Exists(late));
    }

    [Theory]
    [InlineData(WidgetRemovalAction.DeleteEmptyManagedFolder)]
    [InlineData(WidgetRemovalAction.DeleteManagedFolder)]
    public async Task ManagedClose_RejectsAReplacementAtTheSamePath(WidgetRemovalAction action)
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        string moved = target.FolderPath + "-original";
        Directory.Move(target.FolderPath, moved);
        Directory.CreateDirectory(target.FolderPath);

        await Assert.ThrowsAsync<IOException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, action, IntPtr.Zero, target));

        Assert.True(Directory.Exists(moved));
        Assert.True(Directory.Exists(target.FolderPath));
        Assert.Contains(widget, _settingsService.Settings.Widgets);
    }

    [Fact]
    public async Task ManagedClose_PathReplacedWithJunction_PreservesBothDirectories()
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        Directory.Move(target.FolderPath, target.FolderPath + "-original");
        var external = Directory.CreateDirectory(Path.Combine(_tempRoot, "external")).FullName;
        Assert.True(TestJunction.TryCreate(target.FolderPath, external));
        try
        {
            Assert.Null(await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id));
            await Assert.ThrowsAsync<IOException>(() =>
                _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
                    IntPtr.Zero, target));
            Assert.True(Directory.Exists(external));
            Assert.True(Directory.Exists(target.FolderPath));
            Assert.Contains(widget, _settingsService.Settings.Widgets);
        }
        finally
        {
            Directory.Delete(target.FolderPath, recursive: false);
        }
    }

    [Fact]
    public async Task EmptyManagedClose_RejectsUninspectedNonemptyAndReboundTargets()
    {
        var widget = AddEmptyManagedWidget();
        string file = Path.Combine(widget.MappedFolderPath!, "sample.txt");
        File.WriteAllText(file, "sample");
        var nonempty = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(nonempty);
        Assert.Equal(1, nonempty.EntryCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
                IntPtr.Zero, nonempty));

        widget.FollowsDefaultStoragePath = false;
        Assert.Null(await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteManagedFolder,
                IntPtr.Zero, nonempty));
        Assert.Equal("sample", File.ReadAllText(file));
        Assert.Contains(widget, _settingsService.Settings.Widgets);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyManagedClose_RejectsFoldersClaimedByAnotherWidgetOrChannel(bool siblingChannel)
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        if (siblingChannel)
        {
            _widgetManager.SiblingChannelActivePathsProvider = () =>
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target.FolderPath };
        }
        else
        {
            _settingsService.Settings.Widgets.Add(new WidgetConfig
            {
                WidgetKind = WidgetKind.File,
                MappedFolderPath = target.FolderPath,
                FollowsDefaultStoragePath = false
            });
        }

        await Assert.ThrowsAsync<IOException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
                IntPtr.Zero, target));
        Assert.True(Directory.Exists(target.FolderPath));
        Assert.Contains(widget, _settingsService.Settings.Widgets);
    }

    [Fact]
    public async Task EmptyManagedClose_PreservesAlternateStreamOnDirectory()
    {
        var widget = AddEmptyManagedWidget();
        var target = await _widgetManager.InspectManagedFolderForCloseAsync(widget.Id);
        Assert.NotNull(target);
        string stream = target.FolderPath + ":metadata";
        File.WriteAllText(stream, "retained");

        await Assert.ThrowsAsync<ManagedFolderNeedsConfirmationException>(() =>
            _widgetManager.RemoveWidgetCoreAsync(widget.Id, WidgetRemovalAction.DeleteEmptyManagedFolder,
                IntPtr.Zero, target));
        Assert.Equal("retained", File.ReadAllText(stream));
        Assert.Contains(widget, _settingsService.Settings.Widgets);
    }

    private WidgetConfig AddEmptyManagedWidget()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Managed")).FullName;
        var widget = CreateManagedWidget("Managed", folder);
        _settingsService.Settings.Widgets.Add(widget);
        return widget;
    }

    [Fact]
    public async Task RemoveWidgetAsync_MoveManagedFolderContentsToDesktop_RemovesConfigAndMovesFiles()
    {
        string managedFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Managed")).FullName;
        string sourcePath = Path.Combine(managedFolder, "note.txt");
        File.WriteAllText(sourcePath, "managed");
        var widget = CreateManagedWidget("Managed", managedFolder);
        _settingsService.Settings.Widgets.Add(widget);

        await _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.MoveManagedFolderContentsToDesktop);

        Assert.DoesNotContain(_settingsService.Settings.Widgets, item => item.Id == widget.Id);
        Assert.Contains(widget.Id, _settingsService.Settings.DeletedWidgetIds);
        Assert.False(Directory.Exists(managedFolder));
        Assert.Equal("managed", File.ReadAllText(Path.Combine(_desktopRoot, "note.txt")));
    }

    [Fact]
    public async Task RemoveWidgetAsync_FailedMoveBackToDesktop_KeepsWidgetAndFiles()
    {
        // A move-back that cannot complete must surface its failure with the
        // widget fully intact — never a silent half-on-desktop, half-in-folder
        // state behind an already-removed widget.
        string managedFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Stuck")).FullName;
        string sourcePath = Path.Combine(managedFolder, "note.txt");
        File.WriteAllText(sourcePath, "managed");
        var widget = CreateManagedWidget("Stuck", managedFolder);
        _settingsService.Settings.Widgets.Add(widget);

        // Make the desktop destination unusable: a file where the desktop
        // directory should be makes every planned move fail.
        Directory.Delete(_desktopRoot);
        File.WriteAllText(_desktopRoot, "not a directory");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            _widgetManager.RemoveWidgetAsync(
                widget.Id,
                WidgetRemovalAction.MoveManagedFolderContentsToDesktop));

        Assert.Contains(_settingsService.Settings.Widgets, item => item.Id == widget.Id);
        Assert.True(File.Exists(sourcePath));
    }

    [Fact]
    public async Task RemoveWidgetAsync_MissingManagedFolder_RemovesConfigWithoutCreatingFolder()
    {
        string missingFolder = Path.Combine(_storageRoot, "Missing");
        var widget = CreateManagedWidget("Missing", missingFolder);
        _settingsService.Settings.Widgets.Add(widget);

        Assert.False(_widgetManager.CanCleanupManagedStorageForWidget(widget.Id));

        await _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.DeleteManagedFolder);

        Assert.DoesNotContain(_settingsService.Settings.Widgets, item => item.Id == widget.Id);
        Assert.Contains(widget.Id, _settingsService.Settings.DeletedWidgetIds);
        Assert.False(Directory.Exists(missingFolder));
    }

    [Fact]
    public async Task RemoveWidgetAsync_InvalidManagedCleanup_RemovesConfigAndKeepsFolder()
    {
        string mappedFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped")).FullName;
        var widget = new WidgetConfig
        {
            Name = "Mapped",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        };
        _settingsService.Settings.Widgets.Add(widget);

        await _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.DeleteManagedFolder);

        Assert.DoesNotContain(_settingsService.Settings.Widgets, item => item.Id == widget.Id);
        Assert.Contains(widget.Id, _settingsService.Settings.DeletedWidgetIds);
        Assert.True(Directory.Exists(mappedFolder));
    }

    [Fact]
    public async Task RemoveWidgetAsync_MappedFolderCleanupRequest_RemovesConfigAndKeepsFolder()
    {
        string mappedFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped")).FullName;
        string mappedFile = Path.Combine(mappedFolder, "note.txt");
        File.WriteAllText(mappedFile, "mapped");
        var widget = new WidgetConfig
        {
            Name = "Mapped",
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        };
        _settingsService.Settings.Widgets.Add(widget);

        await _widgetManager.RemoveWidgetAsync(widget.Id, WidgetRemovalAction.DeleteManagedFolder);

        Assert.DoesNotContain(_settingsService.Settings.Widgets, item => item.Id == widget.Id);
        Assert.Contains(widget.Id, _settingsService.Settings.DeletedWidgetIds);
        Assert.True(Directory.Exists(mappedFolder));
        Assert.Equal("mapped", File.ReadAllText(mappedFile));
    }

    [Fact]
    public async Task TodoMenuToggle_AndSettingsToggle_UseTheSameTransitionOrder()
    {
        FeatureWidgetSettings.SetEnabled(_settingsService.Settings, WidgetKind.Todo, true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transitions = new List<bool>();
        TodoSettingsCoordinator? coordinator = null;
        coordinator = new TodoSettingsCoordinator(_settingsService, async enabled =>
        {
            transitions.Add(enabled);
            coordinator!.CommitEnabledState(enabled);
            if (!enabled)
            {
                entered.TrySetResult();
                await release.Task;
            }
        });
        var fileService = new FileService();
        var manager = new WidgetManager(
            _settingsService,
            fileService,
            TestOrganizerServices.Create(_settingsService, fileService),
            new ThemeService(_settingsService),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_tempRoot, "todo-toggle-capture"))),
            localizationService: null,
            desktopPathProvider: () => _desktopRoot,
            recycleManagedFolderDeletes: false,
            todoSettings: coordinator);

        Task menuDisable = manager.SetFeatureWidgetEnabledAsync(
            WidgetKind.Todo, enabled: false, reveal: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task settingsEnable = coordinator.SetEnabledAsync(true);
        Assert.False(settingsEnable.IsCompleted);
        release.TrySetResult();
        await Task.WhenAll(menuDisable, settingsEnable);

        Assert.Equal([false, true], transitions);
        Assert.True(FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Todo));
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task HiddenMerge_PostSaveFailureAndRejectedRollbackKeepCommittedTopologyUsable()
    {
        var target = new WidgetConfig
        {
            Name = "Target",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = Directory.CreateDirectory(Path.Combine(_tempRoot, "target-files")).FullName,
            FollowsDefaultStoragePath = false,
            IsVisible = false
        };
        var source = new WidgetConfig
        {
            Name = "Source",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = Directory.CreateDirectory(Path.Combine(_tempRoot, "source-files")).FullName,
            FollowsDefaultStoragePath = false,
            IsVisible = false
        };
        WidgetChromeModeNames.SetOverrideMode(target, WidgetChromeMode.Standard);
        WidgetChromeModeNames.SetOverrideMode(source, WidgetChromeMode.Standard);
        _settingsService.Settings.Widgets.Add(target);
        _settingsService.Settings.Widgets.Add(source);

        string? previousRoot = Environment.GetEnvironmentVariable("DESKBOX_DEV_DATA_ROOT");
        string? previousStage = Environment.GetEnvironmentVariable("DESKBOX_DEV_GROUP_FAIL_STAGE");
        try
        {
            Environment.SetEnvironmentVariable("DESKBOX_DEV_DATA_ROOT", _tempRoot);
            Environment.SetEnvironmentVariable("DESKBOX_DEV_GROUP_FAIL_STAGE",
                "merge-post-save-commit,merge-rollback-save");

            Assert.True(await _widgetManager.MergeWidgetsAsync(source.Id, target.Id));
            Assert.False(WidgetGroupFailureProbe.Consume("merge-post-save-commit"));
            Assert.False(WidgetGroupFailureProbe.Consume("merge-rollback-save"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DESKBOX_DEV_DATA_ROOT", previousRoot);
            Environment.SetEnvironmentVariable("DESKBOX_DEV_GROUP_FAIL_STAGE", previousStage);
        }

        WidgetGroupConfig group = Assert.Single(_settingsService.Settings.WidgetGroups);
        Assert.Equal([target.Id, source.Id], group.MemberIds);
        Assert.Equal(target.Id, group.ActiveMemberId);
        Assert.False(group.IsVisible);
        Assert.Equal(0, _widgetManager.LoadedSurfaceCount);
        var reloaded = new SettingsService(Path.Combine(_tempRoot, "settings"));
        await reloaded.LoadAsync();
        Assert.Equal(group.Id, Assert.Single(reloaded.Settings.WidgetGroups).Id);
    }

    [Fact]
    public async Task RenameWidgetAsync_ManagedWidgetRejectsDuplicateNameWithoutCreatingFolder()
    {
        string existingFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "AI")).FullName;
        string targetFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        var existingWidget = CreateManagedWidget("AI", existingFolder);
        var targetWidget = CreateManagedWidget("Work", targetFolder);
        _settingsService.Settings.Widgets.Add(existingWidget);
        _settingsService.Settings.Widgets.Add(targetWidget);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.RenameWidgetAsync(targetWidget.Id, "AI"));

        Assert.Equal("Work", targetWidget.Name);
        Assert.Equal("Work", targetWidget.ManagedFolderName);
        Assert.Equal(targetFolder, targetWidget.MappedFolderPath);
        Assert.True(Directory.Exists(targetFolder));
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "AI (2)")));
    }

    [Fact]
    public async Task RenameWidgetAsync_EmptyWidgetAdoptsClosedWidgetResidueFolder()
    {
        // A closed widget kept its managed folder behind by design; a fresh
        // empty widget renamed to the same name must adopt it instead of
        // dead-ending on a misleading duplicate-name error (#113).
        string residueFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Sysinternals")).FullName;
        File.WriteAllText(Path.Combine(residueFolder, "procmon.lnk"), "old shortcut");
        string emptyFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        var widget = CreateManagedWidget("Work", emptyFolder);
        _settingsService.Settings.Widgets.Add(widget);

        await _widgetManager.RenameWidgetAsync(widget.Id, "Sysinternals");

        Assert.Equal("Sysinternals", widget.Name);
        Assert.Equal("Sysinternals", widget.ManagedFolderName);
        Assert.Equal(residueFolder, widget.MappedFolderPath, ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(residueFolder, "procmon.lnk")),
            "The adopted folder's contents must stay untouched.");
        Assert.False(Directory.Exists(emptyFolder),
            "The fresh widget's empty default folder must be cleaned up.");
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "Sysinternals (2)")));
    }

    [Fact]
    public async Task RenameWidgetAsync_RejectsAdoptionWhenFolderClaimedByLiveWidget()
    {
        // A mapped widget's folder under the managed root must never be
        // adopted — two widgets sharing one directory means the first
        // "close and delete files" wipes the other's contents.
        string claimedFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "AI")).FullName;
        File.WriteAllText(Path.Combine(claimedFolder, "theirs.txt"), "mapped content");
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Mapped",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = claimedFolder,
            FollowsDefaultStoragePath = false
        });
        string emptyFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        var widget = CreateManagedWidget("Work", emptyFolder);
        _settingsService.Settings.Widgets.Add(widget);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.RenameWidgetAsync(widget.Id, "AI"));

        Assert.Equal("Work", widget.ManagedFolderName);
        Assert.Equal(emptyFolder, widget.MappedFolderPath, ignoreCase: true);
        Assert.True(Directory.Exists(emptyFolder));
        Assert.True(File.Exists(Path.Combine(claimedFolder, "theirs.txt")));
    }

    [Fact]
    public async Task RenameWidgetAsync_RejectsAdoptionThroughJunctionAlias()
    {
        // "OldA" is a junction onto the live widget's real folder: a
        // lexical path compare sees two different strings, but resolved
        // they are the same physical directory. Adopting it would leave
        // both widgets sharing one tree — the first "close and delete
        // files" would wipe the other's contents.
        string claimedFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "AI")).FullName;
        File.WriteAllText(Path.Combine(claimedFolder, "theirs.txt"), "mapped content");
        _settingsService.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Mapped",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = claimedFolder,
            FollowsDefaultStoragePath = false
        });
        string junctionFolder = Path.Combine(_storageRoot, "OldA");
        Assert.True(
            TryCreateDirectoryJunction(junctionFolder, claimedFolder),
            "The Windows test host must support creating a directory junction.");
        try
        {
            string emptyFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
            var widget = CreateManagedWidget("Work", emptyFolder);
            _settingsService.Settings.Widgets.Add(widget);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _widgetManager.RenameWidgetAsync(widget.Id, "OldA"));

            Assert.Equal("Work", widget.ManagedFolderName);
            Assert.Equal(emptyFolder, widget.MappedFolderPath, ignoreCase: true);
            Assert.True(Directory.Exists(emptyFolder),
                "A rejected adoption must keep the widget's current folder.");
            Assert.True(File.Exists(Path.Combine(claimedFolder, "theirs.txt")));
            Assert.True(Directory.Exists(junctionFolder),
                "The foreign junction is never adopted or removed.");
        }
        finally
        {
            TryDeleteDirectoryJunction(junctionFolder);
        }
    }

    [Fact]
    public async Task RenameWidgetAsync_RejectsNameWhenBothFoldersHoldFiles()
    {
        string residueFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "AI")).FullName;
        File.WriteAllText(Path.Combine(residueFolder, "old.txt"), "residue content");
        string targetFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        File.WriteAllText(Path.Combine(targetFolder, "mine.txt"), "current content");
        var widget = CreateManagedWidget("Work", targetFolder);
        _settingsService.Settings.Widgets.Add(widget);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _widgetManager.RenameWidgetAsync(widget.Id, "AI"));

        Assert.Equal("Work", widget.Name);
        Assert.Equal("Work", widget.ManagedFolderName);
        Assert.Equal(targetFolder, widget.MappedFolderPath, ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(residueFolder, "old.txt")));
        Assert.True(File.Exists(Path.Combine(targetFolder, "mine.txt")),
            "A rejected rename must not move, merge, or delete either side.");
    }

    [Fact]
    public async Task RenameWidgetAsync_ManagedWidgetMovesFolderAfterValidation()
    {
        string sourceFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        File.WriteAllText(Path.Combine(sourceFolder, "note.txt"), "content");
        var widget = CreateManagedWidget("Work", sourceFolder);
        _settingsService.Settings.Widgets.Add(widget);

        await _widgetManager.RenameWidgetAsync(widget.Id, "AI");

        string destinationFolder = Path.Combine(_storageRoot, "AI");
        Assert.Equal("AI", widget.Name);
        Assert.Equal("AI", widget.ManagedFolderName);
        Assert.Equal(destinationFolder, widget.MappedFolderPath);
        Assert.False(Directory.Exists(sourceFolder));
        Assert.Equal("content", File.ReadAllText(Path.Combine(destinationFolder, "note.txt")));
    }

    [Fact]
    public async Task RenameWidgetAsync_ConcurrentManagedRenamesDoNotCreateDuplicateFolders()
    {
        string sourceFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        var widget = CreateManagedWidget("Work", sourceFolder);
        _settingsService.Settings.Widgets.Add(widget);

        var firstRename = _widgetManager.RenameWidgetAsync(widget.Id, "AI");
        var secondRename = _widgetManager.RenameWidgetAsync(widget.Id, "AI");
        await Task.WhenAll(firstRename, secondRename);

        string destinationFolder = Path.Combine(_storageRoot, "AI");
        Assert.Equal("AI", widget.Name);
        Assert.Equal("AI", widget.ManagedFolderName);
        Assert.Equal(destinationFolder, widget.MappedFolderPath);
        Assert.True(Directory.Exists(destinationFolder));
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "AI (2)")));
    }

    [Fact]
    public async Task RenameWidgetAsync_ConcurrentManagedRenamesRespectDuplicateNameGuard()
    {
        string existingFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "AI")).FullName;
        string targetFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Work")).FullName;
        var existingWidget = CreateManagedWidget("AI", existingFolder);
        var targetWidget = CreateManagedWidget("Work", targetFolder);
        _settingsService.Settings.Widgets.Add(existingWidget);
        _settingsService.Settings.Widgets.Add(targetWidget);

        var firstRename = _widgetManager.RenameWidgetAsync(targetWidget.Id, "AI");
        var secondRename = _widgetManager.RenameWidgetAsync(targetWidget.Id, "AI");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            await Task.WhenAll(firstRename, secondRename));

        Assert.Equal("Work", targetWidget.Name);
        Assert.Equal("Work", targetWidget.ManagedFolderName);
        Assert.Equal(targetFolder, targetWidget.MappedFolderPath);
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "AI (2)")));
    }

    [Fact]
    public async Task RenameWidgetAsync_ManagedWidgetMissingSourceDoesNotCreateTargetFolder()
    {
        string missingFolder = Path.Combine(_storageRoot, "Missing");
        var widget = CreateManagedWidget("Missing", missingFolder);
        _settingsService.Settings.Widgets.Add(widget);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            _widgetManager.RenameWidgetAsync(widget.Id, "AI"));

        Assert.Equal("Missing", widget.Name);
        Assert.Equal("Missing", widget.ManagedFolderName);
        Assert.Equal(missingFolder, widget.MappedFolderPath);
        Assert.False(Directory.Exists(Path.Combine(_storageRoot, "AI")));
    }

    [Fact]
    public async Task SaveQuickCaptureItemToFileWidgetAsync_WritesRealFiles()
    {
        string managedFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Target")).FullName;
        var widget = CreateManagedWidget("Target", managedFolder);
        _settingsService.Settings.Widgets.Add(widget);

        string? textPath = await _widgetManager.SaveQuickCaptureItemToFileWidgetAsync(
            new QuickCaptureItem
            {
                Type = QuickCaptureItemType.Text,
                Body = "hello world"
            },
            widget.Id,
            "Capture");

        string? linkPath = await _widgetManager.SaveQuickCaptureItemToFileWidgetAsync(
            new QuickCaptureItem
            {
                Type = QuickCaptureItemType.Link,
                Body = "https://example.com/docs",
                Url = "https://example.com/docs"
            },
            widget.Id,
            "Capture");

        string sourceImagePath = Path.Combine(_tempRoot, "source.png");
        await File.WriteAllBytesAsync(sourceImagePath, [1, 2, 3, 4]);
        string? imagePath = await _widgetManager.SaveQuickCaptureItemToFileWidgetAsync(
            new QuickCaptureItem
            {
                Type = QuickCaptureItemType.Image,
                Body = "Image",
                ImagePath = sourceImagePath,
                UpdatedAt = new DateTimeOffset(2026, 6, 21, 14, 32, 0, TimeSpan.Zero)
            },
            widget.Id,
            "Capture");

        Assert.NotNull(textPath);
        Assert.Equal("hello world", await File.ReadAllTextAsync(textPath));
        Assert.EndsWith(".txt", textPath, StringComparison.OrdinalIgnoreCase);

        Assert.NotNull(linkPath);
        Assert.Contains("URL=https://example.com/docs", await File.ReadAllTextAsync(linkPath));
        Assert.EndsWith(".url", linkPath, StringComparison.OrdinalIgnoreCase);

        Assert.NotNull(imagePath);
        Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(imagePath));
        Assert.StartsWith("Capture ", Path.GetFileName(imagePath), StringComparison.Ordinal);
        Assert.EndsWith(".png", imagePath, StringComparison.OrdinalIgnoreCase);

        var target = Assert.Single(_widgetManager.GetQuickCaptureFileWidgetTargets());
        Assert.Equal(widget.Id, target.WidgetId);
        Assert.Equal(managedFolder, target.FolderPath);
        Assert.Equal(widget.Id, _settingsService.Settings.LastQuickCaptureFileWidgetId);

        var lastTarget = _widgetManager.GetLastQuickCaptureFileWidgetTarget();
        Assert.NotNull(lastTarget);
        Assert.Equal(widget.Id, lastTarget.WidgetId);
    }

    [Fact]
    public void TryGetFileWidgetPathConflict_ReportsManagedStorageRootOverlap()
    {
        Assert.True(_widgetManager.TryGetFileWidgetPathConflict(
            Path.Combine(_storageRoot, "new-folder"),
            out FileWidgetPathConflict? rootConflict));
        Assert.Equal(FileWidgetPathConflictKind.ManagedStorageRoot, rootConflict!.Kind);
        Assert.Null(rootConflict.ConflictingWidget);
    }

    [Fact]
    public void TryGetFileWidgetPathConflict_ReportsTheConflictingWidget()
    {
        string mappedFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped-conflict")).FullName;
        var widget = new WidgetConfig
        {
            Id = "mapped-widget",
            Name = "Mapped",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        };
        _settingsService.Settings.Widgets.Add(widget);

        Assert.True(_widgetManager.TryGetFileWidgetPathConflict(
            mappedFolder,
            out FileWidgetPathConflict? conflict));
        Assert.Equal(FileWidgetPathConflictKind.ExistingWidget, conflict!.Kind);
        Assert.Equal("mapped-widget", conflict.ConflictingWidget!.Id);
    }

    [Fact]
    public void TryGetFileWidgetPathConflict_HonorsExclusionAndReportsNoConflict()
    {
        string mappedFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "mapped-excluded")).FullName;
        var widget = new WidgetConfig
        {
            Id = "excluded-widget",
            Name = "Mapped",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = mappedFolder,
            FollowsDefaultStoragePath = false
        };
        _settingsService.Settings.Widgets.Add(widget);
        string freeFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "free")).FullName;

        Assert.True(_widgetManager.TryGetFileWidgetPathConflict(
            mappedFolder,
            out _,
            excludedWidgetId: "another-widget"));
        Assert.True(_widgetManager.TryGetFileWidgetPathConflict(mappedFolder, out _));
        Assert.False(_widgetManager.TryGetFileWidgetPathConflict(
            mappedFolder,
            out FileWidgetPathConflict? excluded,
            excludedWidgetId: widget.Id));
        Assert.Null(excluded);
        Assert.False(_widgetManager.TryGetFileWidgetPathConflict(
            freeFolder,
            out FileWidgetPathConflict? none));
        Assert.Null(none);
    }

    [Fact]
    public async Task TryGetFileWidgetPathConflict_UnresolvableExternalWidgetDoesNotBlockUnrelatedFolder()
    {
        string loopA = Path.Combine(_tempRoot, "junction-loop-a");
        string loopB = Directory.CreateDirectory(Path.Combine(_tempRoot, "junction-loop-b")).FullName;
        Assert.True(TestJunction.TryCreate(loopA, loopB));
        Directory.Delete(loopB);
        // Pointing loopB back to loopA forms a 2-hop reparse cycle so
        // TryResolvePathIdentity deterministically fails on loopA, matching an
        // offline SMB/NAS share or locked external drive without network waits.
        _ = TestJunction.TryCreate(loopB, loopA);

        try
        {
            Assert.False(FileService.TryResolvePathIdentity(loopA, out _));

            var offlineLikeWidget = new WidgetConfig
            {
                Id = "offline-widget",
                Name = "OfflineDrive",
                WidgetKind = WidgetKind.File,
                MappedFolderPath = loopA,
                FollowsDefaultStoragePath = false,
            };
            _settingsService.Settings.Widgets.Add(offlineLikeWidget);

            string unrelatedLocalFolder = Directory.CreateDirectory(
                Path.Combine(_tempRoot, "local-folder")).FullName;

            Assert.False(_widgetManager.TryGetFileWidgetPathConflict(
                unrelatedLocalFolder,
                out FileWidgetPathConflict? unrelatedConflict));
            Assert.Null(unrelatedConflict);

            (FileWidgetPathConflict? asyncConflict, _, _) =
                await _widgetManager.EvaluateExternalMappingConflictAsync(unrelatedLocalFolder);
            Assert.Null(asyncConflict);

            Assert.True(_widgetManager.TryGetFileWidgetPathConflict(
                loopA,
                out FileWidgetPathConflict? exactSameConflict));
            Assert.Equal("offline-widget", exactSameConflict!.ConflictingWidget!.Id);
        }
        finally
        {
            TryDeleteJunctionDirectory(loopB);
            TryDeleteJunctionDirectory(loopA);
        }
    }

    [Fact]
    public void TryGetFileWidgetPathConflict_OnlineDirectoryJunctionAliasStillConflicts()
    {
        string realFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "real-mapped")).FullName;
        string aliasJunction = Path.Combine(_tempRoot, "alias-mapped");
        Assert.True(TestJunction.TryCreate(aliasJunction, realFolder));

        try
        {
            _settingsService.Settings.Widgets.Add(new WidgetConfig
            {
                Id = "real-widget",
                Name = "RealMapped",
                WidgetKind = WidgetKind.File,
                MappedFolderPath = realFolder,
                FollowsDefaultStoragePath = false,
            });

            Assert.True(_widgetManager.TryGetFileWidgetPathConflict(
                aliasJunction,
                out FileWidgetPathConflict? conflict));
            Assert.Equal(FileWidgetPathConflictKind.ExistingWidget, conflict!.Kind);
            Assert.Equal("real-widget", conflict.ConflictingWidget!.Id);
        }
        finally
        {
            TryDeleteJunctionDirectory(aliasJunction);
        }
    }

    private static void TryDeleteJunctionDirectory(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void DescribeFileWidgetPathRelation_DistinguishesSameInsideAndContains()
    {
        string root = Directory.CreateDirectory(Path.Combine(_tempRoot, "relation")).FullName;
        string parent = Directory.CreateDirectory(Path.Combine(root, "parent")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;
        string elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;

        Assert.Equal(
            FileWidgetPathRelation.SameDirectory,
            WidgetManager.DescribeFileWidgetPathRelation(parent, parent));
        Assert.Equal(
            FileWidgetPathRelation.CandidateInsideOther,
            WidgetManager.DescribeFileWidgetPathRelation(child, parent));
        Assert.Equal(
            FileWidgetPathRelation.CandidateContainsOther,
            WidgetManager.DescribeFileWidgetPathRelation(parent, child));
        // Unrelated paths never reach the conflict formatter, but the
        // classifier still answers from the neutral "cannot verify" bucket.
        Assert.Equal(
            FileWidgetPathRelation.UnresolvableOverlap,
            WidgetManager.DescribeFileWidgetPathRelation(parent, elsewhere));
    }

    [Fact]
    public void FormatFileWidgetPathConflictMessage_NamesTheOtherPath()
    {
        string parent = Directory.CreateDirectory(Path.Combine(_tempRoot, "conflict-parent")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(parent, "conflict-child")).FullName;

        string message = _widgetManager.FormatFileWidgetPathConflictMessage(child, "配置", parent);

        Assert.Contains("配置", message);
        Assert.Contains(parent, message);
    }

    private static WidgetConfig CreateManagedWidget(string name, string folderPath)
    {
        return new WidgetConfig
        {
            Name = name,
            WidgetKind = WidgetKind.File,
            MappedFolderPath = folderPath,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = Path.GetFileName(folderPath)
        };
    }

    private static bool TryCreateDirectoryJunction(string junction, string target) =>
        TestJunction.TryCreate(junction, target);

    private static void TryDeleteDirectoryJunction(string junction)
    {
        try
        {
            Directory.Delete(junction, recursive: false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
