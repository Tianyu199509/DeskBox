using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

/// <summary>
/// Quick Capture can stage dropped files for a later save (inline composer,
/// new-draft detail page). Provider-temporary drop files live in a staging
/// directory owned by the drop batch, which is deleted as soon as the batch is
/// disposed, so a staged copy has to be re-staged outside that directory.
/// </summary>
public sealed class QuickCapturePendingDropAttachmentStagingTests
{
    [Theory]
    [InlineData(DroppedItemOriginKind.MaterializedVirtualStream)]
    [InlineData(DroppedItemOriginKind.TransientArchiveOrCache)]
    public async Task StageDropFileForPendingAttachmentAsync_StagedCopyOutlivesTheDisposedDropBatch(
        DroppedItemOriginKind originKind)
    {
        string testRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxPendingDropStage_" + Guid.NewGuid().ToString("N"));
        string batchDirectory = Path.Combine(testRoot, "batch");
        Directory.CreateDirectory(batchDirectory);
        string? stagedPath = null;
        try
        {
            string fileName = $"dg4-{Guid.NewGuid():N}.pdf";
            string sourcePath = Path.Combine(batchDirectory, fileName);
            byte[] payload = [.. Enumerable.Range(0, 4096).Select(static value => (byte)value)];
            await File.WriteAllBytesAsync(sourcePath, payload);

            var providerTemporary = new DroppedFilePath(
                sourcePath,
                fileName,
                ForceManagedCopy: true,
                originKind);

            DroppedFilePath staged = await QuickCaptureSurfaceContent
                .StageDropFileForPendingAttachmentAsync(providerTemporary);
            stagedPath = staged.Path;

            string pasteTempRoot = Path.GetFullPath(
                QuickCaptureWidgetViewModel.GetQuickCapturePasteTempDirectory());
            string? stagedDirectory = Path.GetDirectoryName(Path.GetFullPath(staged.Path));
            Assert.NotEqual(Path.GetFullPath(sourcePath), Path.GetFullPath(staged.Path));
            Assert.NotNull(stagedDirectory);
            Assert.Equal(pasteTempRoot, stagedDirectory!, ignoreCase: true);
            Assert.Equal(fileName, Path.GetFileName(staged.Path));
            Assert.Equal(fileName, staged.DisplayName);
            Assert.True(staged.ForceManagedCopy);
            Assert.Equal(payload, await File.ReadAllBytesAsync(staged.Path));

            // The batch owner deletes its staging directory as soon as the
            // routed drop returns. The pending entry must survive that.
            Directory.Delete(batchDirectory, recursive: true);

            Assert.False(File.Exists(sourcePath));
            Assert.True(File.Exists(staged.Path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(staged.Path));
        }
        finally
        {
            TryDeleteFile(stagedPath);
            TryDeleteDirectory(testRoot);
        }
    }

    [Fact]
    public async Task StageDropFileForPendingAttachmentAsync_RealFileSystemPathsAreNotCopied()
    {
        string testRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBoxPendingDropReal_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);
        try
        {
            string fileName = $"dg4-{Guid.NewGuid():N}.txt";
            string realPath = Path.Combine(testRoot, fileName);
            await File.WriteAllTextAsync(realPath, "linked-file");
            var realFile = new DroppedFilePath(realPath, fileName, ForceManagedCopy: false);

            DroppedFilePath result = await QuickCaptureSurfaceContent
                .StageDropFileForPendingAttachmentAsync(realFile);

            Assert.Same(realFile, result);
            Assert.Equal(realPath, result.Path);
            Assert.False(File.Exists(Path.Combine(
                QuickCaptureWidgetViewModel.GetQuickCapturePasteTempDirectory(),
                fileName)));
        }
        finally
        {
            TryDeleteDirectory(testRoot);
        }
    }

    [Fact]
    public async Task StageDropFileForPendingAttachmentAsync_FallsBackToTheOriginalEntryWhenStagingFails()
    {
        // Blank path: nothing to re-stage.
        var blank = new DroppedFilePath(string.Empty, "blank.bin", ForceManagedCopy: true);
        Assert.Same(
            blank,
            await QuickCaptureSurfaceContent.StageDropFileForPendingAttachmentAsync(blank));

        // The provider-temporary file vanished before it could be re-staged.
        string missingPath = Path.Combine(
            Path.GetTempPath(),
            $"dg4-missing-{Guid.NewGuid():N}.bin");
        var missing = new DroppedFilePath(
            missingPath,
            "missing.bin",
            ForceManagedCopy: true,
            DroppedItemOriginKind.MaterializedVirtualStream);
        Assert.Same(
            missing,
            await QuickCaptureSurfaceContent.StageDropFileForPendingAttachmentAsync(missing));
        Assert.False(File.Exists(missingPath));
    }

    [Fact]
    public void PendingDropAttachmentStaging_RoutesEveryStagedFileThroughTheRestagingHelper()
    {
        // Source pin, not a behaviour test: the two staging loops live in a
        // control that cannot be instantiated in this test host.
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/QuickCaptureSurfaceContent.ReorderAndDrop.cs"));

        Assert.Contains(
            "await TryAddPendingDropAttachmentAsync(_pendingInlineAttachments, file)",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "await TryAddPendingDropAttachmentAsync(_pendingDetailAttachments, file)",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_pendingInlineAttachments.Add(file)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_pendingDetailAttachments.Add(file)", source, StringComparison.Ordinal);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
