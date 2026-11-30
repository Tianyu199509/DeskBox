using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.CustomWidgets;

namespace DeskBox.Tests;

public sealed class StorageSplitAndCustomDataRootTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(
        Path.GetTempPath(),
        "DeskBox.Tests",
        $"StorageSplit-{Guid.NewGuid():N}");

    [Fact]
    public void StoreV2Migration_MovesLegacyDeskBoxAppdataToDotDeskbox_EvenWhenDotDeskboxPreexistsWithLog_AndCleansEmptyDeskBoxShell()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "LocalAppData")).FullName;
        string fakeUserProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "UserProfile")).FullName;

        string legacyDeskBoxDir = Directory.CreateDirectory(Path.Combine(fakeUserProfile, "DeskBox")).FullName;
        string legacyAppData = Directory.CreateDirectory(Path.Combine(legacyDeskBoxDir, ".appdata")).FullName;
        string legacyData = Directory.CreateDirectory(Path.Combine(legacyAppData, "data")).FullName;
        string legacyTodoDir = Directory.CreateDirectory(Path.Combine(legacyData, "widgets", "todo-1", "attachments")).FullName;
        string legacyRecovery = Directory.CreateDirectory(Path.Combine(legacyDeskBoxDir, ".appdata-recovery", "automatic")).FullName;

        string legacyAttach = Path.Combine(legacyTodoDir, "plan.md");
        File.WriteAllText(legacyAttach, "# Plan", Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(legacyData, "settings.json"),
            "{\"schemaVersion\":20,\"defaultManagedStorageRootPath\":\"D:\\\\DeskBox\"}",
            Encoding.UTF8);
        string escapedLegacyAttach = legacyAttach.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(
            Path.Combine(legacyData, "widgets", "todo-1", "todo.json"),
            $"{{\"items\":[{{\"id\":\"1\",\"attachments\":[{{\"filePath\":\"{escapedLegacyAttach}\",\"storageMode\":\"managed\"}}]}}]}}",
            Encoding.UTF8);
        File.WriteAllText(Path.Combine(legacyAppData, ".direct-sync-watermark.v1"), "wm-123", Encoding.UTF8);
        File.WriteAllText(Path.Combine(legacyRecovery, "snap.zip"), "zip", Encoding.UTF8);

        // Simulate early startup log written into .deskbox before EnsureStoreDurableRootInitialized runs.
        string newStoreRoot = Directory.CreateDirectory(Path.Combine(fakeUserProfile, ".deskbox")).FullName;
        File.WriteAllText(Path.Combine(newStoreRoot, "DeskBox.log"), "boot log", Encoding.UTF8);

        var storePaths = new DeskBoxDataPathService(
            rootPath: null,
            isMicrosoftStore: true,
            localAppDataPath: fakeLocalAppData,
            userProfilePath: fakeUserProfile);

        Assert.Equal(newStoreRoot, storePaths.RootPath);
        Assert.Equal(Path.Combine(fakeUserProfile, ".deskbox-recovery"), storePaths.RecoveryDirectory);

        // .deskbox must NOT be marked Hidden (unlike legacy .appdata).
        FileAttributes attrs = File.GetAttributes(newStoreRoot);
        Assert.Equal((FileAttributes)0, attrs & FileAttributes.Hidden);

        // Payload, watermark, recovery, and rebased attachment path must all be present in .deskbox.
        string migratedAttach = Path.Combine(newStoreRoot, "data", "widgets", "todo-1", "attachments", "plan.md");
        Assert.True(File.Exists(migratedAttach));
        Assert.True(File.Exists(Path.Combine(newStoreRoot, ".direct-sync-watermark.v1")));
        Assert.True(File.Exists(Path.Combine(fakeUserProfile, ".deskbox-recovery", "automatic", "snap.zip")));

        string rebasedTodo = File.ReadAllText(Path.Combine(newStoreRoot, "data", "widgets", "todo-1", "todo.json"), Encoding.UTF8);
        Assert.Contains(migratedAttach.Replace("\\", "\\\\", StringComparison.Ordinal), rebasedTodo, StringComparison.OrdinalIgnoreCase);

        // Legacy .appdata and empty %USERPROFILE%\DeskBox shell (since file storage points to D:\DeskBox) must be retired.
        Assert.False(Directory.Exists(legacyAppData));
        Assert.False(Directory.Exists(legacyDeskBoxDir));
    }

    [Fact]
    public void StoreV2Migration_PreservesNonEmptyUserDeskBoxFolderWhenRetiringLegacyAppdata()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "LocalAppData2")).FullName;
        string fakeUserProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "UserProfile2")).FullName;

        string userDeskBoxDir = Directory.CreateDirectory(Path.Combine(fakeUserProfile, "DeskBox")).FullName;
        string userWorkFolder = Directory.CreateDirectory(Path.Combine(userDeskBoxDir, "项目资料")).FullName;
        File.WriteAllText(Path.Combine(userWorkFolder, "contract.docx"), "doc", Encoding.UTF8);

        string legacyAppData = Directory.CreateDirectory(Path.Combine(userDeskBoxDir, ".appdata", "data")).FullName;
        File.WriteAllText(
            Path.Combine(legacyAppData, "settings.json"),
            $"{{\"schemaVersion\":20,\"defaultManagedStorageRootPath\":\"{userDeskBoxDir.Replace("\\", "\\\\", StringComparison.Ordinal)}\"}}",
            Encoding.UTF8);

        _ = new DeskBoxDataPathService(
            rootPath: null,
            isMicrosoftStore: true,
            localAppDataPath: fakeLocalAppData,
            userProfilePath: fakeUserProfile);

        Assert.True(File.Exists(Path.Combine(fakeUserProfile, ".deskbox", "data", "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(userDeskBoxDir, ".appdata")));
        Assert.True(File.Exists(Path.Combine(userWorkFolder, "contract.docx")));
    }

    [Fact]
    public void FourWayMutualExclusion_EnforcesDisjointSlotsDriveRulesAndStoreDefaultAnchor()
    {
        string fakeDesktop = Path.Combine(_sandbox, "ValProfile", "Desktop");
        string fakePublicDesktop = Path.Combine(_sandbox, "PublicDesktop");
        string fakeProfile = Path.Combine(_sandbox, "ValProfile");
        string fakeLocalAppData = Path.Combine(fakeProfile, "AppData", "Local");
        string fakeRoaming = Path.Combine(fakeProfile, "AppData", "Roaming");
        string oneDriveRoot = Path.Combine(fakeProfile, "OneDrive");

        string slotsParent = Path.Combine(_sandbox, "SlotsParent");
        var active = new StoragePathSlotSnapshot(
            FileWidgetStorageRoot: Path.Combine(slotsParent, "Boxes"),
            AppDataRoot: Path.Combine(slotsParent, "AppDataCustom"),
            AutomaticBackupRoot: Path.Combine(slotsParent, "Backups"),
            CustomWidgetExportRoot: Path.Combine(slotsParent, "Exports"));

        // Equal, parent, and child overlaps against FileWidgetStorage must fail for AppDataRoot.
        foreach (string overlapping in new[]
                 {
                     active.FileWidgetStorageRoot!,
                     Path.Combine(active.FileWidgetStorageRoot!, "Sub"),
                     slotsParent
                 })
        {
            StoragePathValidationResult res = StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.AppDataRoot,
                overlapping,
                active,
                isStoreChannel: false,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming,
                driveTypeOverride: DriveType.Fixed,
                isTransientBusOverride: false,
                cloudSyncRootsOverride: [oneDriveRoot]);
            Assert.False(res.IsValid);
            Assert.Equal(StoragePathValidationProblem.OverlapsFileWidgetStorage, res.Problem);
        }

        // Removable/USB and OneDrive must fail for AppDataRoot, while succeeding for CustomWidgetExport.
        string cloudSub = Path.Combine(oneDriveRoot, "MyExports");
        Assert.Equal(
            StoragePathValidationProblem.CloudSyncedDirectory,
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.AppDataRoot,
                cloudSub,
                active,
                isStoreChannel: false,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming,
                driveTypeOverride: DriveType.Fixed,
                isTransientBusOverride: false,
                cloudSyncRootsOverride: [oneDriveRoot]).Problem);

        Assert.True(
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.CustomWidgetExport,
                cloudSub,
                active,
                isStoreChannel: false,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming,
                driveTypeOverride: DriveType.Fixed,
                isTransientBusOverride: false,
                cloudSyncRootsOverride: [oneDriveRoot]).IsValid);

        Assert.Equal(
            StoragePathValidationProblem.RemovableOrTransientDrive,
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.AppDataRoot,
                Path.Combine(_sandbox, "UsbTarget"),
                active,
                isStoreChannel: false,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming,
                driveTypeOverride: DriveType.Removable,
                isTransientBusOverride: true,
                cloudSyncRootsOverride: []).Problem);

        // Store canonical .deskbox anchor is valid for AppDataRoot (ResetToDefault) but blocked for FileWidgetStorage.
        string storeDefaultRoot = Path.Combine(fakeProfile, ".deskbox");
        Assert.True(
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.AppDataRoot,
                storeDefaultRoot,
                active,
                isStoreChannel: true,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming,
                driveTypeOverride: DriveType.Fixed,
                isTransientBusOverride: false,
                cloudSyncRootsOverride: []).IsValid);

        Assert.False(
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.FileWidgetStorage,
                storeDefaultRoot,
                active,
                isStoreChannel: true,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming).IsValid);
    }

    [Fact]
    public void CustomProductionDataRoot_PreservesRetailInstanceScopeAndAnchorsUpdaterPaths()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "AnchorLocal")).FullName;
        string fakeProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "AnchorProfile")).FullName;
        string customRoot = Directory.CreateDirectory(Path.Combine(_sandbox, "CustomProdData")).FullName;

        AppDataRootBootstrapStore.SaveCustomRoot(
            isMicrosoftStore: false,
            localAppDataPath: fakeLocalAppData,
            userProfilePath: fakeProfile,
            customRootPath: customRoot,
            legacyCopyRootPath: null,
            writeRegistryMirror: false);

        AppDataRootBootstrapResolution resolution = AppDataRootBootstrapStore.Resolve(
            isMicrosoftStore: false,
            localAppDataPath: fakeLocalAppData,
            userProfilePath: fakeProfile,
            allowRegistrySelfHeal: false);
        Assert.Equal(AppDataRootBootstrapState.CustomRootReady, resolution.State);
        Assert.Equal(customRoot, resolution.EffectiveRootPath);

        var paths = new DeskBoxDataPathService(
            rootPath: null,
            isMicrosoftStore: false,
            localAppDataPath: fakeLocalAppData,
            userProfilePath: fakeProfile,
            deferStoreMigration: false,
            useBootstrapStore: true,
            allowRegistrySelfHeal: false);

        Assert.False(paths.IsDevelopmentRoot);
        Assert.True(paths.IsCustomUserDataRoot);
        Assert.Equal("7F3A9B2E", paths.InstanceScope);
        Assert.Equal(customRoot, paths.RootPath);
        Assert.Equal(Path.Combine(fakeLocalAppData, "DeskBox", "updates"), paths.UpdatesDirectory);
        Assert.Equal(Path.Combine(fakeLocalAppData, "DeskBox", "DeskBox.Updater.log"), paths.UpdaterLogFilePath);

        // Missing volume root triggers CustomRootOfflineOrUnavailable instead of silently creating blank profile.
        AppDataRootBootstrapStore.SaveCustomRoot(
            isMicrosoftStore: false,
            localAppDataPath: fakeLocalAppData,
            userProfilePath: fakeProfile,
            customRootPath: @"Z:\NonExistentLockedDrive_7F3A9B2E\DeskBoxData",
            legacyCopyRootPath: null,
            writeRegistryMirror: false);

        if (!Directory.Exists(@"Z:\"))
        {
            AppDataRootBootstrapResolution offline = AppDataRootBootstrapStore.Resolve(
                isMicrosoftStore: false,
                localAppDataPath: fakeLocalAppData,
                userProfilePath: fakeProfile,
                allowRegistrySelfHeal: false);
            Assert.Equal(AppDataRootBootstrapState.CustomRootOfflineOrUnavailable, offline.State);
        }
    }

    [Fact]
    public async Task AppDataRootMigrationService_RelocatesRebasesCleansLegacyCopyAndResetsToDefault()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "MigLocal")).FullName;
        string fakeProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "MigProfile")).FullName;
        string defaultRoot = Path.Combine(fakeLocalAppData, "DeskBox");
        string defaultData = Directory.CreateDirectory(Path.Combine(defaultRoot, "data")).FullName;
        string clipDir = Directory.CreateDirectory(Path.Combine(defaultData, "clipboard")).FullName;

        File.WriteAllText(Path.Combine(defaultData, "settings.json"), "{\"schemaVersion\":21}", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(clipDir, "clip1.bin"), new byte[2048]);

        string currentActiveRoot = defaultRoot;
        var service = new AppDataRootMigrationService(
            activeSlotsProvider: () => new StoragePathSlotSnapshot(
                FileWidgetStorageRoot: Path.Combine(_sandbox, "MigFiles"),
                AppDataRoot: currentActiveRoot,
                AutomaticBackupRoot: Path.Combine(_sandbox, "MigBackups"),
                CustomWidgetExportRoot: Path.Combine(_sandbox, "MigExports")),
            isMicrosoftStoreOverride: false,
            localAppDataOverride: fakeLocalAppData,
            userProfileOverride: fakeProfile,
            currentRootProviderOverride: () => currentActiveRoot,
            writeRegistryMirror: false);

        string targetFolder = Directory.CreateDirectory(Path.Combine(_sandbox, "NewAppData")).FullName;
        AppDataRootTargetPreview preview = await service.PreviewTargetAsync(
            targetFolder,
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.True(preview.IsValid);
        Assert.False(preview.ExistingProfileDetected);
        Assert.True(preview.SourceFileCount >= 2);

        AppDataRootCommitResult commit = await service.CommitChangeAsync(
            new AppDataRootCommitRequest(preview.NormalizedTargetPath, ConnectExistingProfile: false, ResetToDefault: false),
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.True(commit.Succeeded);
        Assert.True(File.Exists(Path.Combine(commit.FinalRootPath, "data", "settings.json")));
        Assert.True(File.Exists(Path.Combine(commit.FinalRootPath, "data", "clipboard", "clip1.bin")));

        // Simulate restart onto the new custom root.
        currentActiveRoot = commit.FinalRootPath;
        AppDataStorageOverviewSnapshot overview = await service.GetOverviewAsync();
        Assert.True(overview.IsCustomRoot);
        Assert.Equal(2048, overview.ClipboardBytes);
        Assert.Equal(defaultRoot, overview.LegacyCopyRootPath);
        Assert.True(overview.LegacyCopyBytes >= 2048);

        // One-click cleanup removes old data/backups while preserving data-root.json in the anchor root!
        AppDataLegacyCopyCleanupResult cleanup = await service.CleanupLegacyCopyAsync();
        Assert.True(cleanup.Succeeded);
        Assert.True(cleanup.FreedBytes >= 2048);
        Assert.True(File.Exists(Path.Combine(defaultRoot, AppDataRootBootstrapStore.BootstrapFileName)));
        Assert.False(Directory.Exists(Path.Combine(defaultRoot, "data")));

        // ResetToDefault copies latest custom data back to defaultRoot.
        File.WriteAllText(Path.Combine(currentActiveRoot, "data", "settings.json"), "{\"schemaVersion\":21,\"language\":\"zh-CN\"}", Encoding.UTF8);
        AppDataRootCommitResult reset = await service.CommitChangeAsync(
            new AppDataRootCommitRequest(string.Empty, ConnectExistingProfile: false, ResetToDefault: true),
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.True(reset.Succeeded);
        Assert.Equal(defaultRoot, reset.FinalRootPath);
        Assert.Contains("zh-CN", File.ReadAllText(Path.Combine(defaultRoot, "data", "settings.json"), Encoding.UTF8));
    }

    [Fact]
    public async Task ManagedRelativePath_HealsMovedDataDirectoryInTodoAndQuickCaptureStores()
    {
        Directory.CreateDirectory(_sandbox);
        string sourceFile = Path.Combine(_sandbox, "invoice.pdf");
        await File.WriteAllTextAsync(sourceFile, "pdf-bytes", Encoding.UTF8);

        // Stage managed attachment under oldPaths.DataDirectory.
        var oldPaths = new DeskBoxDataPathService(Path.Combine(_sandbox, "OldRoot"));
        string oldManagedDir = Path.Combine(oldPaths.DataDirectory, "widgets", "widget-a", "attachments");
        TodoAttachment? staged = await AttachmentStorageService.ImportPathAsync(
            sourceFile,
            oldManagedDir,
            copyToManagedStorage: true);
        Assert.NotNull(staged);
        Assert.False(string.IsNullOrWhiteSpace(staged!.ManagedRelativePath));
        Assert.StartsWith("widgets/widget-a/attachments/", staged.ManagedRelativePath, StringComparison.Ordinal);

        // Move entire DataDirectory tree to a brand-new root without running JSON string rebase.
        var newPaths = new DeskBoxDataPathService(Path.Combine(_sandbox, "RelocatedRoot"));
        CopyAll(oldPaths.DataDirectory, newPaths.DataDirectory);
        Directory.Delete(oldPaths.RootPath, recursive: true);

        // Save a todo item still carrying the stale old FilePath alongside ManagedRelativePath, then reload under newPaths.
        string todoFile = Path.Combine(newPaths.DataDirectory, "widgets", "widget-a", "todo.json");
        Directory.CreateDirectory(Path.GetDirectoryName(todoFile)!);
        var staleDoc = new TodoWidgetData
        {
            Items =
            [
                new TodoItem
                {
                    Text = "Check invoice",
                    Attachments = [staged]
                }
            ]
        };
        await File.WriteAllTextAsync(
            todoFile,
            JsonSerializer.Serialize(staleDoc, TodoJsonContext.Default.StoreData),
            Encoding.UTF8);

        var relocatedStore = new TodoWidgetStore(Path.Combine(newPaths.DataDirectory, "widgets"), "widget-a");
        TodoWidgetData loaded = await relocatedStore.LoadAsync();
        TodoAttachment healed = Assert.Single(Assert.Single(loaded.Items).Attachments);
        Assert.Equal(
            Path.Combine(newPaths.DataDirectory, "widgets", "widget-a", "attachments", Path.GetFileName(staged.FilePath)),
            healed.FilePath);
        Assert.True(File.Exists(healed.FilePath));
    }

    [Fact]
    public void SettingsMigration20To21_PopulatesShortcutSyncAndExportDefaults_AndExportEngineResolvesRoot()
    {
        var v20 = new AppSettings { SchemaVersion = 20 };
        var (migrated, anyApplied) = new SettingsMigrationPipeline().RunMigrationsOnCopy(v20);
        Assert.True(anyApplied);
        Assert.Equal(21, migrated.SchemaVersion);
        Assert.True(migrated.FileWidget.SyncMappedWidgetShortcuts);
        Assert.Equal(string.Empty, migrated.FileWidget.CustomWidgetExportRootPath);

        string customExportDir = Path.Combine(_sandbox, "MyWidgetExports");
        Func<string?>? prev = CustomWidgetLocalFileEngine.ConfiguredExportRootProvider;
        try
        {
            CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = () => customExportDir;
            Assert.Equal(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(customExportDir)),
                CustomWidgetLocalFileEngine.ResolveEffectiveExportRootPath());

            CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = () => "";
            Assert.Equal(
                CustomWidgetLocalFileEngine.GetDefaultExportRootPath(),
                CustomWidgetLocalFileEngine.ResolveEffectiveExportRootPath());
        }
        finally
        {
            CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = prev;
        }
    }

    private static void CopyAll(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, dir)));
        }

        foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
            {
                Directory.Delete(_sandbox, recursive: true);
            }
        }
        catch
        {
        }
    }
}
