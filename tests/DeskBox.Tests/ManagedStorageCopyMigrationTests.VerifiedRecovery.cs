using DeskBox.Services;
using DeskBox.Services.Storage;

namespace DeskBox.Tests;

public sealed partial class ManagedStorageCopyMigrationTests
{
    private async Task<StorageMigrationJournal> StopBeforeMetadataCommitAsync(bool copy)
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "payload.txt"), "original");
        Assert.True(await _settings.SaveCheckedAsync(notifySubscribers: false));
        ManagedStorageMigrationFolder[] folders = [new(Widget.Id, "A", "A", Source, Destination, "A", Source)];
        if (copy)
            await _manager.StorageMigration.CopyAsync(Old, New, folders, new());
        else
            await _manager.StorageMigration.MoveSameVolumeAsync(Old, New, folders, new());
        Assert.False(WidgetFolderIdentityService.TryGetPersistedIdentity(Widget, out _));
        var journal = ReadJournal();
        Assert.Equal("Verified", journal.State);
        return journal;
    }

    [Theory]
    [InlineData("primary")]
    [InlineData("backup-only")]
    [InlineData("damaged-primary")]
    public async Task VerifiedRecovery_ResumesSameVolumeBeforeMetadataCommitOnce(string source)
    {
        var journal = await StopBeforeMetadataCommitAsync(copy: false);
        if (source != "primary")
        {
            // Old schema-1 moves had only a destination ID after the rename.
            journal.SourceIdentities.Clear();
            await _manager.StorageMigration.SaveAsync(journal);
            string file = Assert.Single(Directory.GetFiles(_settings.ManagedStorageMigrationDirectory, "*.json"));
            File.Copy(file, ResilientJsonStore.GetBackupPath(file), overwrite: true);
            if (source == "backup-only") File.Delete(file);
            else await File.WriteAllTextAsync(file, "{");
        }

        await _manager.RecoverManagedStorageCommitAsync();

        Assert.Equal("Committed", ReadJournal().State);
        Assert.Equal(New, _settings.Settings.FileWidget.DefaultManagedStorageRootPath);
        Assert.Equal(Destination, Widget.MappedFolderPath);
        Assert.False(_manager.StorageMoveNeedsAttention);
        Assert.Empty(await _manager.StorageMigration.ReadPendingCommitsAsync());
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.Equal(journal.Id, ReadJournal().Id);
        Assert.False(Directory.Exists(Source));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Destination, "payload.txt")));
        var reloaded = new SettingsService(Path.Combine(_root, "settings"));
        await reloaded.LoadAsync();
        Assert.Equal(New, reloaded.Settings.FileWidget.DefaultManagedStorageRootPath);
        Assert.Equal(Destination, Assert.Single(reloaded.Settings.Widgets).MappedFolderPath);
    }

    [Fact]
    public async Task VerifiedRecovery_LeavesCrossVolumeCopyResumable()
    {
        var journal = await StopBeforeMetadataCommitAsync(copy: true);
        await _manager.RecoverManagedStorageCommitAsync();
        AssertOldMapping();
        Assert.Empty(await _manager.StorageMigration.ReadPendingCommitsAsync());
        Assert.Equal("Verified", ReadJournal().State);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Source, "payload.txt")));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Destination, "payload.txt")));
        Assert.True((await _manager.UpdateDefaultManagedStorageRootAsync(New, RetainOptions())).Resumed);
        Assert.Equal(journal.Id, ReadJournal().Id);
    }

    [Fact]
    public async Task VerifiedRecovery_DoesNotReplayBackupOverLockedNewerJournal()
    {
        var journal = await StopBeforeMetadataCommitAsync(copy: false);
        journal.State = "Committed";
        await _manager.StorageMigration.SaveAsync(journal);
        string file = Assert.Single(Directory.GetFiles(_settings.ManagedStorageMigrationDirectory, "*.json"));
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            await _manager.RecoverManagedStorageCommitAsync();
        AssertOldMapping();
        Assert.Equal("Committed", ReadJournal().State);
        Assert.Empty(await _manager.StorageMigration.ReadPendingCommitsAsync());
    }

    [Fact]
    public async Task VerifiedRecovery_LockedJournalCannotAuthorizeRollbackFromOlderMovingBackup()
    {
        var journal = await InterruptLegacyMoveAsync(partial: true, rememberSource: true);
        journal.State = "Stopped";
        await _manager.StorageMigration.SaveAsync(journal);
        string file = Assert.Single(Directory.GetFiles(_settings.ManagedStorageMigrationDirectory, "*.json"));
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            await _manager.RecoverManagedStorageCommitAsync();
        Assert.False(Directory.Exists(Source));
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(Destination, "original")));
        Assert.Equal("Stopped", ReadJournal().State);
        Assert.Empty(await _manager.StorageMigration.ReadPendingCommitsAsync());
    }

    [Fact]
    public async Task VerifiedRecovery_LeavesMappingAndFilesUntouchedWithoutHistoricalIdentity()
    {
        var journal = await InterruptLegacyMoveAsync(partial: false, rememberSource: false);
        journal.State = "Verified";
        await _manager.StorageMigration.SaveAsync(journal);
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.True(_manager.StorageMoveNeedsAttention);
        Assert.Equal(ManagedStorageMigrationService.UnverifiedMove, ReadJournal().LastOutcome);
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.False(_manager.StorageMoveNeedsAttention);
        AssertOldMapping();
        Assert.False(Directory.Exists(Source));
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(Destination, "original")));
    }
}
