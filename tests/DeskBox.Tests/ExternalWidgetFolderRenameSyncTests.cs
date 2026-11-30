using System.Diagnostics;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Storage;
using DeskBox.ViewModels;
using DeskBox.Views;

namespace DeskBox.Tests;

public sealed class ExternalWidgetFolderRenameSyncTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _storageRoot;
    private readonly string _desktopRoot;
    private readonly SettingsService _settingsService;
    private readonly FileService _fileService;
    private readonly OrganizerService _organizerService;
    private readonly WidgetManager _widgetManager;

    public ExternalWidgetFolderRenameSyncTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.ExtRenameTests", Guid.NewGuid().ToString("N"));
        _storageRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "storage")).FullName;
        _desktopRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "desktop")).FullName;

        _settingsService = new SettingsService(Path.Combine(_tempRoot, "settings"));
        _settingsService.Settings.DefaultManagedStorageRootPath = _storageRoot;

        _fileService = new FileService();
        _organizerService = TestOrganizerServices.Create(_settingsService, _fileService);
        var themeService = new ThemeService(_settingsService);
        _widgetManager = new WidgetManager(
            _settingsService,
            _fileService,
            _organizerService,
            themeService,
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_tempRoot, "quick-capture"))),
            localizationService: null,
            desktopPathProvider: () => _desktopRoot,
            recycleManagedFolderDeletes: false);
    }

    [Fact]
    public async Task ManagedWidget_ExternalRename_SyncsNameManifestPathsAndAllowsFolderDrop()
    {
        string oldFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "待处理")).FullName;
        string existingFile = Path.Combine(oldFolder, "spec.md");
        string existingFileTwo = Path.Combine(oldFolder, "notes.md");
        File.WriteAllText(existingFile, "spec");
        File.WriteAllText(existingFileTwo, "notes");

        var widget = new WidgetConfig
        {
            Name = "待处理",
            IsDefaultTitle = false,
            WidgetKind = WidgetKind.File,
            MappedFolderPath = oldFolder,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "待处理",
            SortMode = WidgetSortMode.Manual,
            Items =
            [
                new WidgetItemConfig { Path = existingFile, SortOrder = 0 },
                new WidgetItemConfig { Path = existingFileTwo, SortOrder = 1 }
            ]
        };
        widget.FileAddedAtByPath[existingFile] = DateTimeOffset.UtcNow.AddMinutes(-5);
        WidgetFileStackSettings.SetStackMemberOverrides(
            widget,
            new Dictionary<string, List<string>>
            {
                ["manual:docs"] = [existingFile, existingFileTwo]
            });
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
        _settingsService.Settings.Widgets.Add(widget);
        _widgetManager.SyncStorageFolderEntries();

        string newFolder = Path.Combine(_storageRoot, "项目归档");
        Directory.Move(oldFolder, newFolder);

        bool rebased = await _widgetManager.ReconcileExternalWidgetFolderRenameAsync(
            widget.Id,
            oldFolder,
            newFolder);

        Assert.True(rebased);
        Assert.Equal("项目归档", widget.Name);
        Assert.Equal("项目归档", widget.ManagedFolderName);
        Assert.Equal(newFolder, widget.MappedFolderPath);
        Assert.True(widget.FollowsDefaultStoragePath);
        Assert.Equal(Path.Combine(newFolder, "spec.md"), widget.Items[0].Path);
        Assert.True(widget.FileAddedAtByPath.ContainsKey(Path.Combine(newFolder, "spec.md")));
        Assert.Contains(
            Path.Combine(newFolder, "notes.md"),
            WidgetFileStackSettings.GetStackMemberOverrides(widget)["manual:docs"]);
        Assert.Empty(_widgetManager.GetOrphanManagedStorageFolders());

        // Verify dropping a folder into the externally renamed widget now succeeds seamlessly.
        string droppedSourceFolder = Directory.CreateDirectory(Path.Combine(_desktopRoot, "交付文件夹")).FullName;
        File.WriteAllText(Path.Combine(droppedSourceFolder, "readme.txt"), "hello");

        using var vm = new WidgetViewModel(
            widget,
            _fileService,
            _organizerService,
            _settingsService,
            dispatcherQueue: null);
        IReadOnlyList<string> imported = await vm.ImportPathsAsync([droppedSourceFolder], moveWhenMapped: true);

        Assert.Single(imported);
        Assert.True(Directory.Exists(Path.Combine(newFolder, "交付文件夹")));
        Assert.True(File.Exists(Path.Combine(newFolder, "交付文件夹", "readme.txt")));
    }

    [Fact]
    public async Task MappedWidget_ExternalRename_SyncsDefaultFolderTitleAndPreservesCustomAlias()
    {
        string externalParent = Directory.CreateDirectory(Path.Combine(_tempRoot, "external")).FullName;
        string defaultNamedDir = Directory.CreateDirectory(Path.Combine(externalParent, "Alpha")).FullName;
        string customAliasedDir = Directory.CreateDirectory(Path.Combine(externalParent, "repo-v1")).FullName;

        var defaultWidget = new WidgetConfig
        {
            Name = "Alpha",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = defaultNamedDir,
            FollowsDefaultStoragePath = false
        };
        var aliasedWidget = new WidgetConfig
        {
            Name = "核心代码库",
            IsDefaultTitle = false,
            WidgetKind = WidgetKind.File,
            MappedFolderPath = customAliasedDir,
            FollowsDefaultStoragePath = false
        };
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(defaultWidget));
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(aliasedWidget));
        _settingsService.Settings.Widgets.Add(defaultWidget);
        _settingsService.Settings.Widgets.Add(aliasedWidget);

        string renamedAlpha = Path.Combine(externalParent, "Beta");
        string renamedRepo = Path.Combine(externalParent, "repo-v2");
        Directory.Move(defaultNamedDir, renamedAlpha);
        Directory.Move(customAliasedDir, renamedRepo);

        Assert.True(await _widgetManager.ReconcileExternalWidgetFolderRenameAsync(defaultWidget.Id, defaultNamedDir, renamedAlpha));
        Assert.True(await _widgetManager.ReconcileExternalWidgetFolderRenameAsync(aliasedWidget.Id, customAliasedDir, renamedRepo));

        Assert.Equal("Beta", defaultWidget.Name);
        Assert.Equal(renamedAlpha, defaultWidget.MappedFolderPath);

        Assert.Equal("核心代码库", aliasedWidget.Name);
        Assert.Equal(renamedRepo, aliasedWidget.MappedFolderPath);
    }

    [Fact]
    public async Task ManagedWidget_MovedOutsideManagedStorageRoot_ConvertsToExternalMappedWidget()
    {
        string managedDir = Directory.CreateDirectory(Path.Combine(_storageRoot, "临时收件箱")).FullName;
        File.WriteAllText(Path.Combine(managedDir, "doc.txt"), "payload");

        var widget = new WidgetConfig
        {
            Name = "临时收件箱",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = managedDir,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "临时收件箱"
        };
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
        _settingsService.Settings.Widgets.Add(widget);
        _widgetManager.SyncStorageFolderEntries();

        string outsideParent = Directory.CreateDirectory(Path.Combine(_tempRoot, "projects")).FullName;
        string relocatedDir = Path.Combine(outsideParent, "正式项目");
        Directory.Move(managedDir, relocatedDir);

        // Root watcher observes moving out of _storageRoot as a Deleted event.
        await _widgetManager.ProcessManagedRootDirectoryChangesAsync(
        [
            new ManagedRootDirectoryChange(null, managedDir, WatcherChangeTypes.Deleted)
        ]);

        Assert.False(widget.FollowsDefaultStoragePath);
        Assert.Null(widget.ManagedFolderName);
        Assert.Equal("正式项目", widget.Name);
        Assert.Equal(relocatedDir, widget.MappedFolderPath);
        Assert.False(ManagedStorageOwnershipFileOps.ReadSnapshot(_storageRoot).ManagedFolders.Contains("临时收件箱"));
    }

    [Fact]
    public async Task OfflineRename_StartupReconcile_HealsMissingFolderAndRespectsPathFirstRule()
    {
        string offlineOld = Directory.CreateDirectory(Path.Combine(_storageRoot, "OfflineBefore")).FullName;
        string presentFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "StillHere")).FullName;
        string archivedOldFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "ArchivedOld")).FullName;

        var offlineRenamedWidget = new WidgetConfig
        {
            Name = "OfflineBefore",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = offlineOld,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "OfflineBefore"
        };
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(offlineRenamedWidget));

        // Simulate a stale FileId on presentWidget pointing at archivedOldFolder while
        // presentWidget.MappedFolderPath ("StillHere") actually exists on disk.
        var pathFirstWidget = new WidgetConfig
        {
            Name = "StillHere",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = presentFolder,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "StillHere"
        };
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(archivedOldFolder, out WidgetFolderObjectIdentity staleId));
        WidgetFolderIdentityService.SetPersistedIdentity(pathFirstWidget, staleId);

        _settingsService.Settings.Widgets.Add(offlineRenamedWidget);
        _settingsService.Settings.Widgets.Add(pathFirstWidget);

        string offlineNew = Path.Combine(_storageRoot, "OfflineAfter");
        Directory.Move(offlineOld, offlineNew);

        int healed = await _widgetManager.ReconcileAllFileWidgetFoldersFromDiskAsync();

        Assert.Equal(1, healed);
        Assert.Equal("OfflineAfter", offlineRenamedWidget.Name);
        Assert.Equal(offlineNew, offlineRenamedWidget.MappedFolderPath);

        // Path-first: StillHere was NOT hijacked to ArchivedOld, and its stored FileId refreshed to StillHere.
        Assert.Equal(presentFolder, pathFirstWidget.MappedFolderPath);
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(presentFolder, out WidgetFolderObjectIdentity livePresentId));
        Assert.True(WidgetFolderIdentityService.TryGetPersistedIdentity(pathFirstWidget, out WidgetFolderObjectIdentity refreshedId));
        Assert.Equal(livePresentId, refreshedId);

        // Cross-profile restore clears machine-bound FileId metadata.
        var crossProfileSettings = new AppSettings();
        crossProfileSettings.FileWidget.DefaultManagedStorageRootPath = @"C:\Users\Alice\DeskBox";
        var restoredWidget = new WidgetConfig
        {
            Name = "Box",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = @"C:\Users\Alice\DeskBox\Box",
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "Box"
        };
        WidgetFolderIdentityService.SetPersistedIdentity(restoredWidget, livePresentId);
        crossProfileSettings.WidgetLayout.Widgets.Add(restoredWidget);

        RestoreMachineLocalPathRebase.Rebase(
            crossProfileSettings,
            @"C:\Users\Alice\AppData\Local\DeskBox\data",
            @"C:\Users\Bob");
        Assert.False(WidgetFolderIdentityService.TryGetPersistedIdentity(restoredWidget, out _));
    }

    [Fact]
    public void RecycleBinAndInternalPaths_AreRejectedAsRenameTargets()
    {
        Assert.False(WidgetFolderIdentityService.IsAcceptableRenameTargetPath(
            @"C:\$RECYCLE.BIN\S-1-5-21-1000\$R8A3F12",
            enforceManagedStorageRules: false,
            out bool isRecycleBin));
        Assert.True(isRecycleBin);

        string simulatedRecycle = Directory.CreateDirectory(
            Path.Combine(_tempRoot, "$RECYCLE.BIN", "S-1-5-21-1000", "$R999999")).FullName;
        Assert.False(WidgetFolderIdentityService.IsAcceptableRenameTargetPath(
            simulatedRecycle,
            enforceManagedStorageRules: false,
            out bool nestedRecycle));
        Assert.True(nestedRecycle);

        string tempStaging = Directory.CreateDirectory(
            Path.Combine(_tempRoot, ".deskbox-migration-temp", "Box")).FullName;
        Assert.False(WidgetFolderIdentityService.IsAcceptableRenameTargetPath(
            tempStaging,
            enforceManagedStorageRules: false,
            out bool stagingIsRecycle));
        Assert.False(stagingIsRecycle);
    }

    [Fact]
    public async Task InternalRenameWithSanitizedCharacters_DelayedWatcherEchoPreservesDisplayTitle()
    {
        string initialFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "Initial")).FullName;
        var widget = new WidgetConfig
        {
            Name = "Initial",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = initialFolder,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "Initial"
        };
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
        _settingsService.Settings.Widgets.Add(widget);

        string richTitle = "2026/12 报价: 终版?";
        await _widgetManager.RenameWidgetAsync(widget.Id, richTitle);

        string sanitizedDiskPath = widget.MappedFolderPath!;
        Assert.Equal(richTitle, widget.Name);
        Assert.NotEqual(richTitle, Path.GetFileName(sanitizedDiskPath));

        // Simulate late asynchronous Shell/FSW notification arriving after RenameWidgetAsync completed.
        bool rebasedOnEcho = await _widgetManager.ReconcileExternalWidgetFolderRenameAsync(
            widget.Id,
            initialFolder,
            sanitizedDiskPath);
        await _widgetManager.ProcessManagedRootDirectoryChangesAsync(
        [
            new ManagedRootDirectoryChange(initialFolder, sanitizedDiskPath, WatcherChangeTypes.Renamed)
        ]);

        Assert.False(rebasedOnEcho);
        Assert.Equal(richTitle, widget.Name);
    }

    [Fact]
    public async Task CaseOnlyExternalRename_UpdatesCasingAcrossConfigItemsAndStacks()
    {
        string lowerFolder = Directory.CreateDirectory(Path.Combine(_storageRoot, "inbox")).FullName;
        string lowerFile = Path.Combine(lowerFolder, "todo.txt");
        File.WriteAllText(lowerFile, "1");

        var widget = new WidgetConfig
        {
            Name = "inbox",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = lowerFolder,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "inbox",
            SortMode = WidgetSortMode.Manual,
            Items = [new WidgetItemConfig { Path = lowerFile, SortOrder = 0 }]
        };
        widget.FileAddedAtByPath[lowerFile] = DateTimeOffset.UtcNow;
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
        _settingsService.Settings.Widgets.Add(widget);

        string upperFolder = Path.Combine(_storageRoot, "Inbox");
        await _fileService.RenameEntryAsync(lowerFolder, upperFolder);

        bool rebased = await _widgetManager.ReconcileExternalWidgetFolderRenameAsync(
            widget.Id,
            lowerFolder,
            upperFolder);

        Assert.True(rebased);
        Assert.Equal("Inbox", widget.Name);
        Assert.Equal("Inbox", widget.ManagedFolderName);
        Assert.Equal(upperFolder, widget.MappedFolderPath);
        Assert.Equal(Path.Combine(upperFolder, "todo.txt"), widget.Items[0].Path);
    }

    [Fact]
    public async Task TwoWayFolderSwap_MatchesEachWidgetByPreBatchIdentity()
    {
        string folderA = Directory.CreateDirectory(Path.Combine(_storageRoot, "BoxA")).FullName;
        string folderB = Directory.CreateDirectory(Path.Combine(_storageRoot, "BoxB")).FullName;
        File.WriteAllText(Path.Combine(folderA, "only-in-a.txt"), "A");
        File.WriteAllText(Path.Combine(folderB, "only-in-b.txt"), "B");

        var widgetA = new WidgetConfig
        {
            Name = "BoxA",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = folderA,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "BoxA"
        };
        var widgetB = new WidgetConfig
        {
            Name = "BoxB",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = folderB,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "BoxB"
        };
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widgetA));
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widgetB));
        _settingsService.Settings.Widgets.Add(widgetA);
        _settingsService.Settings.Widgets.Add(widgetB);

        string swapTemp = Path.Combine(_storageRoot, "BoxSwapTmp");
        Directory.Move(folderA, swapTemp);
        Directory.Move(folderB, folderA);
        Directory.Move(swapTemp, folderB);

        IReadOnlyList<ManagedRootDirectoryChange> coalesced = ManagedStorageRootWatcher.CoalesceDirectoryChanges(
        [
            new ManagedRootDirectoryChange(folderA, swapTemp, WatcherChangeTypes.Renamed),
            new ManagedRootDirectoryChange(folderB, folderA, WatcherChangeTypes.Renamed),
            new ManagedRootDirectoryChange(swapTemp, folderB, WatcherChangeTypes.Renamed)
        ]);
        await _widgetManager.ProcessManagedRootDirectoryChangesAsync(coalesced);

        Assert.Equal("BoxB", widgetA.Name);
        Assert.Equal(folderB, widgetA.MappedFolderPath);
        Assert.True(File.Exists(Path.Combine(widgetA.MappedFolderPath!, "only-in-a.txt")));

        Assert.Equal("BoxA", widgetB.Name);
        Assert.Equal(folderA, widgetB.MappedFolderPath);
        Assert.True(File.Exists(Path.Combine(widgetB.MappedFolderPath!, "only-in-b.txt")));
    }

    [Fact]
    public async Task DynamicJunctionTargetRename_PreservesLogicalJunctionMapping()
    {
        string versionsRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "scoop", "nodejs")).FullName;
        string v1 = Directory.CreateDirectory(Path.Combine(versionsRoot, "20.11.0")).FullName;
        string v2 = Directory.CreateDirectory(Path.Combine(versionsRoot, "22.0.0")).FullName;
        string junctionPath = Path.Combine(versionsRoot, "current");

        if (!TryCreateDirectoryJunction(junctionPath, v1))
        {
            return;
        }

        var widget = new WidgetConfig
        {
            Name = "current",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = junctionPath,
            FollowsDefaultStoragePath = false
        };
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget));
        _settingsService.Settings.Widgets.Add(widget);

        string v1Old = Path.Combine(versionsRoot, "20.11.0-old");
        Directory.Move(v1, v1Old);
        Directory.Delete(junctionPath);
        Assert.True(TryCreateDirectoryJunction(junctionPath, v2));

        bool changed = await _widgetManager.ReconcileExternalWidgetFolderRenameAsync(
            widget.Id,
            v1,
            v1Old);

        Assert.False(changed);
        Assert.Equal(junctionPath, widget.MappedFolderPath);
        Assert.Equal("current", widget.Name);
    }

    [Fact]
    public async Task ManualRenameAndUnclaimedSubfolderAdoption_HealBrokenOrUnregisteredFolders()
    {
        // 1. Legacy widget without persisted FileId whose folder was already renamed in Explorer:
        //    renaming the widget title in DeskBox to match adopts the folder instead of throwing.
        string missingOldPath = Path.Combine(_storageRoot, "旧名字");
        string externallyRenamedPath = Directory.CreateDirectory(Path.Combine(_storageRoot, "新名字")).FullName;
        File.WriteAllText(Path.Combine(externallyRenamedPath, "keep.txt"), "data");

        var legacyWidget = new WidgetConfig
        {
            Name = "旧名字",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = missingOldPath,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = "旧名字"
        };
        _settingsService.Settings.Widgets.Add(legacyWidget);

        await _widgetManager.RenameWidgetAsync(legacyWidget.Id, "新名字");
        Assert.Equal("新名字", legacyWidget.Name);
        Assert.Equal(externallyRenamedPath, legacyWidget.MappedFolderPath);
        Assert.True(File.Exists(Path.Combine(legacyWidget.MappedFolderPath!, "keep.txt")));

        // 2. Unclaimed subfolder under DefaultManagedStorageRootPath can be restored via conflict flow.
        string unclaimedDir = Directory.CreateDirectory(Path.Combine(_storageRoot, "未登记目录")).FullName;
        Assert.True(_widgetManager.CanAdoptUnclaimedManagedSubfolder(unclaimedDir));
        var plan = FolderMappingConflictWindow.PlanButtons(
            FileWidgetPathConflictKind.ManagedStorageRoot,
            FileWidgetPathRelation.CandidateInsideOther,
            canRestoreManagedWidget: true);
        Assert.True(plan.ShowRestoreManagedWidget);
        Assert.False(plan.ShowChangeStorage);

        Assert.True(await _widgetManager.AdoptUnclaimedManagedSubfolderAsync(unclaimedDir));
        Assert.Contains(
            _settingsService.Settings.Widgets,
            w => w.FollowsDefaultStoragePath &&
                 string.Equals(w.MappedFolderPath, unclaimedDir, StringComparison.OrdinalIgnoreCase));

        // 3. ImportPathsAsync heals on-the-spot when folder rename happened right before drop.
        string preDropRenamed = Path.Combine(_storageRoot, "拖拽瞬间改名");
        Directory.Move(externallyRenamedPath, preDropRenamed);
        using var vm = new WidgetViewModel(
            legacyWidget,
            _fileService,
            _organizerService,
            _settingsService,
            dispatcherQueue: null)
        {
            ExternalRootFolderSignalHandler = (oldP, newP) =>
                _widgetManager.ReconcileExternalWidgetFolderRenameAsync(legacyWidget.Id, oldP, newP)
        };
        string droppedDir = Directory.CreateDirectory(Path.Combine(_desktopRoot, "待收录目录")).FullName;
        File.WriteAllText(Path.Combine(droppedDir, "item.txt"), "ok");

        IReadOnlyList<string> imported = await vm.ImportPathsAsync([droppedDir], moveWhenMapped: true);
        Assert.Single(imported);
        Assert.Equal("拖拽瞬间改名", legacyWidget.Name);
        Assert.True(File.Exists(Path.Combine(preDropRenamed, "待收录目录", "item.txt")));
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _widgetManager.CloseAll();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                // Remove any junction first without recursing into targets.
                foreach (string dir in Directory.EnumerateDirectories(_tempRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        {
                            Directory.Delete(dir, recursive: false);
                        }
                    }
                    catch
                    {
                    }
                }

                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
