using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class ManagedStorageCopyMigrationTests
{
    private async Task StopAfterResumedVerificationStartsAsync()
    {
        using var cancel = new CancellationTokenSource();
        var observer = new InlineProgress<ManagedStorageMigrationProgress>(progress =>
        {
            if (progress.Phase == ManagedStorageMigrationPhase.Verifying) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _manager.UpdateDefaultManagedStorageRootAsync(New, new(observer, cancel.Token)));
        AssertOldMapping();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InterruptedOwnership_PreservesMatchingNamesakes(bool replaceCopy, bool resume)
    {
        await StopAfterFirstCopyAsync();
        // A planned file was never copied, or a copied file has been replaced
        // by a different object with exactly the same content and timestamp.
        string name = replaceCopy ? "one.txt" : "two.txt";
        string target = Path.Combine(Destination, name);
        if (replaceCopy) File.Move(target, Path.Combine(_root, "detached"));
        File.Copy(Path.Combine(Source, name), target);
        var foreign = FileService.TryCaptureSourceIdentity(target);
        Assert.NotNull(foreign);

        if (resume) await StopAfterResumedVerificationStartsAsync();
        var cleanup = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
        Assert.Equal(1, cleanup.RemainingFileCount);
        Assert.Equal(resume || !replaceCopy ? 1 : 0, cleanup.CleanedFileCount);
        Assert.True(cleanup.TargetStillExists);
        Assert.Equal(foreign, FileService.TryCaptureSourceIdentity(target));
        Assert.Equal(replaceCopy ? "one" : "two", await File.ReadAllTextAsync(target));
        Assert.Equal(2, Directory.GetFiles(Source).Length);
        AssertOldMapping();
    }

    [Fact]
    public async Task InterruptedOwnership_MissingLegacyReceiptStaysUnprovenUntilRepublished()
    {
        await StopAfterFirstCopyAsync();
        var journal = ReadJournal();
        var prior = Assert.Single(journal.Entries, item => item.RelativePath == "one.txt");
        prior.DestinationIdentity = null;
        prior.DestinationUsn = null;
        prior.VerifiedCopyHash = null;
        await _manager.StorageMigration.SaveAsync(journal);

        await StopAfterResumedVerificationStartsAsync();
        var cleanup = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
        Assert.Equal(1, cleanup.CleanedFileCount);
        Assert.Equal(1, cleanup.RemainingFileCount);
        string first = Path.Combine(Destination, "one.txt");
        Assert.Equal("one", await File.ReadAllTextAsync(first));
        Assert.False(File.Exists(Path.Combine(Destination, "two.txt")));

        // A later, successful exclusive publication can supply fresh proof.
        File.Move(first, Path.Combine(_root, "kept"));
        await StopAfterResumedVerificationStartsAsync();
        var retry = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
        Assert.Equal(2, retry.CleanedFileCount);
        Assert.Equal(0, retry.RemainingFileCount);
        Assert.False(retry.TargetStillExists);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_root, "kept")));
    }
}
