using System.Text.RegularExpressions;
using DeskBox.Platform;

namespace DeskBox.Tests;

/// <summary>
/// The data-root bootstrap pointer and the verified relocation copy used to carry
/// raw File/Directory Move/Delete/Copy calls in the Services layer (a red
/// ModuleBoundaryContractTests baseline). The mutation now lives behind the
/// Platform primitives; this pins both sides of that move so the raw calls cannot
/// creep back and the primitives keep the exact semantics the callers rely on.
/// </summary>
public sealed class AppDataRootFileOpsBoundaryTests
{
    private static readonly Regex DestructiveFileOperation = new(
        @"(?<![A-Za-z_])(?:File|Directory)\.(?:Move|Delete|Copy|Replace)\s*\(",
        RegexOptions.Compiled);

    [Theory]
    [InlineData("src/DeskBox/Services/Storage/AppDataRootBootstrapStore.cs")]
    [InlineData("src/DeskBox/Services/Storage/AppDataRootMigrationService.cs")]
    public void DataRootServices_CarryNoRawFileMutation(string relativePath)
    {
        string source = File.ReadAllText(TestPaths.FromRepository(relativePath));

        Assert.Empty(DestructiveFileOperation.Matches(source));
    }

    [Fact]
    public void PlatformPrimitives_PublishOverwriteAndRemoveLikeTheRawCalls()
    {
        string sandbox = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            $"AppDataRootFileOps-{Guid.NewGuid():N}")).FullName;
        try
        {
            // MoveFileOverwrite: temp-then-replace publish, replacing the live file.
            string temp = Path.Combine(sandbox, "pointer.json.tmp");
            string live = Path.Combine(sandbox, "pointer.json");
            File.WriteAllText(temp, "new");
            File.WriteAllText(live, "old");
            StoreUserAssetMigrationFileOps.MoveFileOverwrite(temp, live);
            Assert.False(File.Exists(temp));
            Assert.Equal("new", File.ReadAllText(live));

            // CopyFileOverwrite: an existing destination is replaced, not appended.
            string copy = Path.Combine(sandbox, "copy.json");
            File.WriteAllText(copy, "stale");
            StoreUserAssetMigrationFileOps.CopyFileOverwrite(live, copy);
            Assert.Equal("new", File.ReadAllText(copy));

            // DeleteDirectoryTree: recursive, and throws for a missing tree like the raw call.
            string tree = Directory.CreateDirectory(Path.Combine(sandbox, "tree", "sub")).FullName;
            File.WriteAllBytes(Path.Combine(tree, "x.bin"), new byte[16]);
            StoreUserAssetMigrationFileOps.DeleteDirectoryTree(tree);
            Assert.False(Directory.Exists(tree));
            Assert.Throws<DirectoryNotFoundException>(
                () => StoreUserAssetMigrationFileOps.DeleteDirectoryTree(tree));

            // TryDeleteFileQuietly: deletes once, then stays silent for a missing file.
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(copy);
            Assert.False(File.Exists(copy));
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(copy);
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(null);

            // TryDeleteEmptyDirectory: only an empty, non-reparse directory disappears.
            string emptyRoot = Directory.CreateDirectory(Path.Combine(sandbox, "legacy")).FullName;
            string occupiedRoot = Directory.CreateDirectory(Path.Combine(sandbox, "occupied")).FullName;
            File.WriteAllText(Path.Combine(occupiedRoot, "notes.txt"), "keep");
            Assert.True(StorageMigrationNativeMethods.TryDeleteEmptyDirectory(emptyRoot));
            Assert.False(Directory.Exists(emptyRoot));
            Assert.False(StorageMigrationNativeMethods.TryDeleteEmptyDirectory(occupiedRoot));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(occupiedRoot, "notes.txt")));
        }
        finally
        {
            try
            {
                Directory.Delete(sandbox, recursive: true);
            }
            catch
            {
                // A leftover sandbox under %TEMP% must not fail the test run.
            }
        }
    }
}
