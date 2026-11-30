using System.Text;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression for the nested app-data-root target: the relocation copies
/// &lt;current&gt;\data and &lt;current&gt;\backups into the new root, so a target picked
/// inside the running root would make the destination a subdirectory of its own
/// source (recursive self-copy into the live data directory). The validator must
/// refuse it before any disk work starts, while an equal target stays a no-op.
/// </summary>
public sealed class AppDataRootNestedTargetTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(
        Path.GetTempPath(),
        "DeskBox.Tests",
        $"AppDataRootNested-{Guid.NewGuid():N}");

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
    public void ValidateCandidate_AppDataRootInsideActiveRoot_IsRejectedWithOverlap()
    {
        string fakeDesktop = Path.Combine(_sandbox, "ValProfile", "Desktop");
        string fakePublicDesktop = Path.Combine(_sandbox, "PublicDesktop");
        string fakeProfile = Path.Combine(_sandbox, "ValProfile");
        string fakeLocalAppData = Path.Combine(fakeProfile, "AppData", "Local");
        string fakeRoaming = Path.Combine(fakeProfile, "AppData", "Roaming");

        string slotsParent = Path.Combine(_sandbox, "SlotsParent");
        string activeRoot = Path.Combine(slotsParent, "AppDataCustom");
        var active = new StoragePathSlotSnapshot(
            FileWidgetStorageRoot: Path.Combine(slotsParent, "Boxes"),
            AppDataRoot: activeRoot,
            AutomaticBackupRoot: Path.Combine(slotsParent, "Backups"),
            CustomWidgetExportRoot: Path.Combine(slotsParent, "Exports"));

        StoragePathValidationResult Validate(string candidate) =>
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.AppDataRoot,
                candidate,
                active,
                isStoreChannel: false,
                userDesktopOverride: fakeDesktop,
                commonDesktopOverride: fakePublicDesktop,
                userProfileOverride: fakeProfile,
                localAppDataOverride: fakeLocalAppData,
                roamingAppDataOverride: fakeRoaming,
                driveTypeOverride: DriveType.Fixed,
                isTransientBusOverride: false,
                cloudSyncRootsOverride: []);

        // A nested target — directly inside the root, or inside its live data tree —
        // is an overlap and names the running root as the conflicting path.
        foreach (string nested in new[]
                 {
                     Path.Combine(activeRoot, "DeskBoxData"),
                     Path.Combine(activeRoot, "data"),
                     Path.Combine(activeRoot, "data", "widgets", "DeskBoxData")
                 })
        {
            StoragePathValidationResult result = Validate(nested);
            Assert.False(result.IsValid);
            Assert.Equal(StoragePathValidationProblem.OverlapsAppDataRoot, result.Problem);
            Assert.Equal(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(activeRoot)),
                result.ConflictingPath);
        }

        // The channel anchor directory (data-root.json, updater staging) stays the valid
        // reset-to-default target.
        string anchorRoot = Path.Combine(fakeLocalAppData, "DeskBox");
        Assert.True(Validate(anchorRoot).IsValid);

        // The same root is a no-op change, not an overlap, and a sibling stays valid.
        Assert.True(Validate(activeRoot).IsValid);
        Assert.True(Validate(Path.Combine(slotsParent, "AppDataOther")).IsValid);
    }

    [Fact]
    public async Task CommitChangeAsync_TargetInsideRunningDataDirectory_IsRefusedWithoutTouchingIt()
    {
        string fakeLocalAppData = Directory.CreateDirectory(Path.Combine(_sandbox, "MigLocal")).FullName;
        string fakeProfile = Directory.CreateDirectory(Path.Combine(_sandbox, "MigProfile")).FullName;
        string defaultRoot = Path.Combine(fakeLocalAppData, "DeskBox");
        string defaultData = Directory.CreateDirectory(Path.Combine(defaultRoot, "data")).FullName;
        string clipDir = Directory.CreateDirectory(Path.Combine(defaultData, "clipboard")).FullName;

        string settingsPath = Path.Combine(defaultData, "settings.json");
        string clipPath = Path.Combine(clipDir, "clip1.bin");
        File.WriteAllText(settingsPath, "{\"schemaVersion\":21}", Encoding.UTF8);
        File.WriteAllBytes(clipPath, new byte[2048]);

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

        // Picking the live data folder resolves to a "DeskBoxData" child inside it:
        // exactly the shape that used to make the verified copy walk into itself.
        string nestedTarget = Path.Combine(defaultData, "DeskBoxData");

        AppDataRootTargetPreview preview = await service.PreviewTargetAsync(
            defaultData,
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.False(preview.IsValid);
        Assert.Equal(StoragePathValidationProblem.OverlapsAppDataRoot, preview.Problem);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultRoot)),
            preview.ConflictingPath);

        AppDataRootCommitResult commit = await service.CommitChangeAsync(
            new AppDataRootCommitRequest(nestedTarget, ConnectExistingProfile: false, ResetToDefault: false),
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.False(commit.Succeeded);
        Assert.Equal(nameof(StoragePathValidationProblem.OverlapsAppDataRoot), commit.ErrorCode);
        Assert.Equal(0, commit.CopiedFileCount);

        // Nothing was created inside the live data tree and the pointer was not written.
        Assert.False(Directory.Exists(nestedTarget));
        Assert.Equal(2, Directory.GetFiles(defaultData, "*", SearchOption.AllDirectories).Length);
        Assert.False(File.Exists(Path.Combine(defaultRoot, AppDataRootBootstrapStore.BootstrapFileName)));

        // A disjoint target still migrates normally.
        string outsideTarget = Path.Combine(_sandbox, "NewAppData");
        AppDataRootCommitResult ok = await service.CommitChangeAsync(
            new AppDataRootCommitRequest(outsideTarget, ConnectExistingProfile: false, ResetToDefault: false),
            driveTypeOverride: DriveType.Fixed,
            isTransientBusOverride: false,
            cloudSyncRootsOverride: []);
        Assert.True(ok.Succeeded, ok.ErrorCode);
        Assert.True(File.Exists(Path.Combine(ok.FinalRootPath, "data", "clipboard", "clip1.bin")));
    }
}
