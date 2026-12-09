using DeskBox.Platform;

namespace DeskBox.Tests;

/// <summary>
/// The managed-storage ownership manifest is replaced through a temp file inside
/// the user's storage root. When the live manifest is held open by another process
/// the replace fails; the unpublished temp file must be removed again instead of
/// lingering as a visible file next to the user's folders.
/// </summary>
public sealed class ManagedStorageOwnershipManifestTempFileTests : IDisposable
{
    private const string TemporaryMigrationFolderName = ".deskbox-migration";

    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Path.GetTempPath(),
        "DeskBox.Tests",
        $"OwnershipManifest-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // A leftover sandbox under %TEMP% must not fail the test run.
        }
    }

    [Fact]
    public void RegisterManagedFolders_WhenManifestIsLocked_LeavesNoTempFileBehind()
    {
        ManagedStorageOwnershipFileOps.RegisterManagedFolders(_root, ["Alpha"], TemporaryMigrationFolderName);

        string manifestPath = Path.Combine(_root, ManagedStorageOwnershipFileOps.ManifestFileName);
        Assert.True(File.Exists(manifestPath));
        ManagedStorageOwnershipSnapshot before = ManagedStorageOwnershipFileOps.ReadSnapshot(_root);
        Assert.True(before.HasManifest);
        Assert.Contains("Alpha", before.ManagedFolders);

        using (File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // The replace cannot go through while the manifest is exclusively held.
            ManagedStorageOwnershipFileOps.RegisterManagedFolders(_root, ["Alpha", "Beta"], TemporaryMigrationFolderName);
            Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        }

        // Once the lock is gone the registration lands normally and still leaves no temp file.
        ManagedStorageOwnershipFileOps.RegisterManagedFolders(_root, ["Alpha", "Beta"], TemporaryMigrationFolderName);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        ManagedStorageOwnershipSnapshot after = ManagedStorageOwnershipFileOps.ReadSnapshot(_root);
        Assert.True(after.HasManifest);
        Assert.Contains("Alpha", after.ManagedFolders);
        Assert.Contains("Beta", after.ManagedFolders);
    }
}
