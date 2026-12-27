using DeskBox.Controls.WidgetContents;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class FileTransferSelectionTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DeskBox-Source-" + Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangedEntryAfterDropPreventsAnyWrite(bool move, bool replace)
    {
        string a = Path.Combine(_root, "A.txt"), b = Path.Combine(_root, "B.txt");
        string dest = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
        await File.WriteAllTextAsync(a, "A0");
        await File.WriteAllTextAsync(b, "B0");
        using var batch = DeskBoxDragData.ResolveDropPaths([a, b]);
        var originals = await FileTransferSources.ForImportAsync(batch.Files);
        var plans = OrganizerService.CreateTransferPlans(dest, [a, b], capturedSources: originals);
        string renamed = Path.Combine(_root, "B-old.txt");
        File.Move(b, renamed);
        if (replace)
        {
            await File.WriteAllTextAsync(b, "BX");
            File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(renamed));
        }

        var files = new FileService();
        await Assert.ThrowsAnyAsync<IOException>(() => files.ExecuteTransferPlanAsync(plans, move));
        await Assert.ThrowsAnyAsync<IOException>(() => files.TransferItemsWithResultAsync(
            [a, b], dest, move, capturedSources: originals));
        await Assert.ThrowsAnyAsync<IOException>(() => FileTransferSources.ForImportAsync(batch.Files));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dest));
        Assert.Equal("A0", await File.ReadAllTextAsync(a));
        Assert.Equal("B0", await File.ReadAllTextAsync(renamed));
        Assert.Equal(replace, File.Exists(b));
        if (replace) Assert.Equal("BX", await File.ReadAllTextAsync(b));
        Assert.Equal(0, files.TransferSessions.ActiveSessionCount);
    }

    [Fact]
    public async Task LostMemberFromFreshPathsStopsBeforeCreatingTheDestination()
    {
        string file = Path.Combine(_root, "first.txt");
        string dest = Path.Combine(_root, "target");
        await File.WriteAllTextAsync(file, "selected");
        await Assert.ThrowsAnyAsync<IOException>(() => new FileService().TransferItemsWithResultAsync(
            [file, Path.Combine(_root, "lost.txt")], dest, true));
        Assert.False(Directory.Exists(dest));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task ForwardedDropKeepsOriginalFileIdentityAndOrder()
    {
        string a = Path.Combine(_root, "A.txt"), b = Path.Combine(_root, "B.txt");
        await File.WriteAllTextAsync(a, "A0");
        await File.WriteAllTextAsync(b, "B0");
        using var batch = DeskBoxDragData.ResolveDropPaths([a, b]);
        bool current = true;
        var handoff = new HostFileDrop(batch, () => current);
        var origins = batch.Files.Select(static file => file.OriginKind).ToArray();
        Assert.True(handoff.CanCommit);
        using var swapped = handoff.Borrow([b, a], origins);
        using var incomplete = handoff.Borrow([a, b], origins[..1]);
        Assert.Empty(swapped.Files);
        Assert.Empty(incomplete.Files);
        string saved = Path.Combine(_root, "Original.txt");
        File.Move(b, saved);
        await File.WriteAllTextAsync(b, "BX");
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(saved));
        using var original = handoff.Borrow([a, b], origins);
        Assert.Same(batch.Files[1], original.Files[1]);
        await Assert.ThrowsAsync<FileTransferSources.ChangedException>(
            () => FileTransferSources.ForImportAsync(original.Files));
        current = false;
        Assert.False(handoff.CanCommit);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
