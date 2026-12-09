using System.Text;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Legacy-copy cleanup after the relocation: a custom root left behind by an
/// earlier move is emptied of DeskBox-owned content and removed only when nothing
/// else lives in it, while the live root and the anchor's data-root.json pointer
/// stay intact.
/// </summary>
public sealed class AppDataRootLegacyCopyCleanupTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(
        Path.GetTempPath(),
        "DeskBox.Tests",
        $"AppDataRootLegacyCleanup-{Guid.NewGuid():N}");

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
            // A leftover sandbox under %TEMP% must not fail the test run.
        }
    }

    [Fact]
    public async Task CleanupLegacyCopyAsync_RemovesEmptiedCustomLegacyRoot_AndKeepsPointerForLiveRoot()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "MigLocal")).FullName;
        string fakeProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "MigProfile")).FullName;
        string defaultRoot = Path.Combine(fakeLocalAppData, "DeskBox");
        string defaultData = Directory.CreateDirectory(Path.Combine(defaultRoot, "data")).FullName;
        File.WriteAllText(Path.Combine(defaultData, "settings.json"), "{\"schemaVersion\":21}", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(defaultData, "clip.bin"), new byte[512]);

        string rootA = Path.Combine(_sandbox, "RootA");
        string rootB = Path.Combine(_sandbox, "RootB");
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

        await AssertMoveSucceededAsync(service, rootA);
        currentActiveRoot = rootA;

        // Moving on to RootB records RootA as the retained old-location copy.
        await AssertMoveSucceededAsync(service, rootB);
        currentActiveRoot = rootB;

        AppDataLegacyCopyCleanupResult cleanup = await service.CleanupLegacyCopyAsync();

        Assert.True(cleanup.Succeeded);
        Assert.Equal(0, cleanup.RemainingLockedFiles);
        Assert.True(cleanup.FreedBytes >= 512);
        Assert.False(Directory.Exists(Path.Combine(rootA, "data")));
        Assert.False(Directory.Exists(rootA));
        Assert.True(File.Exists(Path.Combine(rootB, "data", "settings.json")));
        Assert.True(File.Exists(Path.Combine(rootB, "data", "clip.bin")));

        string pointerPath = Path.Combine(defaultRoot, AppDataRootBootstrapStore.BootstrapFileName);
        Assert.True(File.Exists(pointerPath));
        AppDataRootBootstrapDocument? pointer = AppDataRootBootstrapStore.ReadCurrentDocument(
            false, fakeLocalAppData, fakeProfile);
        Assert.NotNull(pointer);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootB)),
            pointer!.CustomRootPath);
        Assert.Null(pointer.LegacyCopyRootPath);
    }

    [Fact]
    public async Task CleanupLegacyCopyAsync_KeepsLegacyRootHoldingForeignFiles()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "MigLocal")).FullName;
        string fakeProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "MigProfile")).FullName;
        string defaultRoot = Path.Combine(fakeLocalAppData, "DeskBox");
        string defaultData = Directory.CreateDirectory(Path.Combine(defaultRoot, "data")).FullName;
        File.WriteAllText(Path.Combine(defaultData, "settings.json"), "{\"schemaVersion\":21}", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(defaultData, "clip.bin"), new byte[256]);

        string rootA = Path.Combine(_sandbox, "RootA");
        string rootB = Path.Combine(_sandbox, "RootB");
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

        await AssertMoveSucceededAsync(service, rootA);
        currentActiveRoot = rootA;
        await AssertMoveSucceededAsync(service, rootB);
        currentActiveRoot = rootB;

        // The user parked their own file next to the old DeskBox data.
        string foreign = Path.Combine(rootA, "notes.txt");
        File.WriteAllText(foreign, "keep");

        AppDataLegacyCopyCleanupResult cleanup = await service.CleanupLegacyCopyAsync();

        Assert.True(cleanup.Succeeded);
        Assert.False(Directory.Exists(Path.Combine(rootA, "data")));
        Assert.True(File.Exists(foreign));
        Assert.Equal("keep", File.ReadAllText(foreign));
        Assert.True(File.Exists(Path.Combine(rootB, "data", "settings.json")));
    }

    [Fact]
    public async Task MalformedLegacyPointer_OverviewAndCleanupReadItAsNoLegacyCopy()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "MigLocal")).FullName;
        string fakeProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "MigProfile")).FullName;
        string defaultRoot = Path.Combine(fakeLocalAppData, "DeskBox");
        string defaultData = Directory.CreateDirectory(Path.Combine(defaultRoot, "data")).FullName;
        File.WriteAllText(Path.Combine(defaultData, "settings.json"), "{\"schemaVersion\":21}", Encoding.UTF8);
        string clipboardDir = Directory.CreateDirectory(Path.Combine(defaultData, "clipboard")).FullName;
        File.WriteAllBytes(Path.Combine(clipboardDir, "clip.bin"), new byte[128]);

        // data-root.json is user-writable: an embedded NUL can never be a path,
        // and Path.GetFullPath throws on it.
        File.WriteAllText(
            Path.Combine(defaultRoot, AppDataRootBootstrapStore.BootstrapFileName),
            "{\"schemaVersion\":1,\"customRootPath\":null,\"legacyCopyRootPath\":\"\\u0000\"}",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var service = new AppDataRootMigrationService(
            activeSlotsProvider: () => new StoragePathSlotSnapshot(
                FileWidgetStorageRoot: Path.Combine(_sandbox, "MigFiles"),
                AppDataRoot: defaultRoot,
                AutomaticBackupRoot: Path.Combine(_sandbox, "MigBackups"),
                CustomWidgetExportRoot: Path.Combine(_sandbox, "MigExports")),
            isMicrosoftStoreOverride: false,
            localAppDataOverride: fakeLocalAppData,
            userProfileOverride: fakeProfile,
            currentRootProviderOverride: () => defaultRoot,
            writeRegistryMirror: false);

        AppDataStorageOverviewSnapshot overview = await service.GetOverviewAsync();

        Assert.Equal(defaultRoot, overview.EffectiveRootPath);
        Assert.Null(overview.LegacyCopyRootPath);
        Assert.Equal(0, overview.LegacyCopyBytes);
        Assert.Equal(128, overview.ClipboardBytes);

        AppDataLegacyCopyCleanupResult cleanup = await service.CleanupLegacyCopyAsync();
        Assert.True(cleanup.Succeeded);
        Assert.Equal(0L, cleanup.FreedBytes);
    }

    private static async Task AssertMoveSucceededAsync(AppDataRootMigrationService service, string targetRoot)
    {
        AppDataRootCommitResult commit = await service.CommitChangeAsync(
            new AppDataRootCommitRequest(targetRoot, ConnectExistingProfile: false, ResetToDefault: false),
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.True(commit.Succeeded, commit.ErrorCode);
    }
}
