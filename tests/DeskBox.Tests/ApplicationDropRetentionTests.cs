using DeskBox.Helpers;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class ApplicationDropRetentionTests
{
    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(1u, 1u)]
    [InlineData(2u, 0u)]
    [InlineData(3u, 1u)]
    [InlineData(4u, 4u)]
    [InlineData(5u, 4u)]
    [InlineData(6u, 4u)]
    [InlineData(7u, 4u)]
    public void LaunchAcknowledgesOnlyAnOfferedNondestructiveEffect(uint allowed, uint expected)
    {
        Assert.Equal(expected, TransferIntentEngine.LaunchEffect(allowed));
    }

    [Fact]
    public void LaunchWorkerRejectsASelectionWithAMissingMember()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox-LaunchBatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "一个 文档.txt");
            File.WriteAllText(path, "fixture");
            Assert.True(ShortcutFileLauncher.AllPathsAvailable([path, root]));
            Assert.False(ShortcutFileLauncher.AllPathsAvailable([path, Path.Combine(root, "gone")]));
            Assert.False(ShortcutFileLauncher.AllPathsAvailable([path, ""]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ApplicationOwnsTheDropBeforeMaterializationAndKeepsFilesUntilLaunch()
    {
        string text = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ItemVisuals.cs"));
        int start = text.IndexOf("private async Task TryHandleLaunchTargetDropAsync(", StringComparison.Ordinal);
        int read = text.IndexOf("using DroppedFileBatch? batch", start, StringComparison.Ordinal);
        int claim = text.IndexOf("MarkNativeLaunchConsumed();", start, StringComparison.Ordinal);
        int launch = text.IndexOf("ShortcutFileLauncher.LaunchWithFilesAsync(", read, StringComparison.Ordinal);
        int keep = text.IndexOf("await batch.RetainForLaunchAsync()", launch, StringComparison.Ordinal);
        int finish = text.IndexOf("deferral.Complete()", read, StringComparison.Ordinal);
        Assert.InRange(claim, start, read - 1);
        Assert.Contains("e.Handled = true", text[start..read]);
        Assert.InRange(keep, launch, finish - 1);
        Assert.Contains("ReferenceEquals(launchItem, current)", text[read..launch]);
    }
}
