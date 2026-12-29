using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Storage;

namespace DeskBox.Tests;

public sealed partial class ManagedStorageCopyMigrationTests
{
    private static void RegisterFolderA(string root) =>
        ManagedStorageOwnershipFileOps.RegisterManagedFolders(
            root, ["A"], ManagedStorageMigrationService.TemporaryFolderName);

    [Fact]
    public async Task EmptySwitch_RejectsRedirectedRootBeforeTouchingAnyDestination()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        string existing = Directory.CreateDirectory(Path.Combine(elsewhere, "A")).FullName;
        RegisterFolderA(elsewhere);
        Assert.True(TestJunction.TryCreate(New, elsewhere));
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => _manager.TrySwitchEmptyManagedStorageRootAsync(New));
            Assert.True(Directory.Exists(existing));
            AssertOldMapping();
        }
        finally { Directory.Delete(New); }
    }

    [Fact]
    public async Task EmptySwitch_ReusesTheSameVerifiedDirectoryWithoutRemovingIt()
    {
        Directory.CreateDirectory(Destination);
        RegisterFolderA(New);
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(Destination, out var before));
        Assert.NotNull(await _manager.TrySwitchEmptyManagedStorageRootAsync(New));
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(Destination, out var after));
        Assert.Equal(before, after);
        Assert.False(Directory.Exists(Old));
    }

    [Fact]
    public async Task EmptySwitch_DoesNotInferOwnershipFromAnUnrecognizedManifest()
    {
        Directory.CreateDirectory(Destination);
        string marker = Path.Combine(New, ManagedStorageOwnershipFileOps.ManifestFileName);
        await File.WriteAllTextAsync(marker, "other-application\nM:A\n");
        await Assert.ThrowsAnyAsync<IOException>(() => _manager.TrySwitchEmptyManagedStorageRootAsync(New));
        Assert.Equal("other-application\nM:A\n", await File.ReadAllTextAsync(marker));
        Assert.True(Directory.Exists(Destination));
        AssertOldMapping();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Migration_PreservesAnUnrelatedFolderCreatedAtTheOldNameAfterCommit(bool forceCopy)
    {
        RegisterFolderA(Old);
        _manager.StorageMigration.ForceCrossVolumeForTesting = forceCopy;
        _manager.PostManagedStorageMigrationCommitAsync = (_, _) =>
        {
            if (forceCopy) Directory.Move(Source, Path.Combine(_root, "detached"));
            Directory.CreateDirectory(Source);
            return Task.CompletedTask;
        };
        var result = await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.True(result.OldRootStillExists);
        Assert.True(Directory.Exists(Source));
        Assert.Equal(Destination, Widget.MappedFolderPath);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("temporary")]
    [InlineData("manifest")]
    [InlineData("source")]
    [InlineData("child")]
    public async Task Migration_NeverPrunesObjectsWithNewDirectoryOrManifestStreams(string item)
    {
        RegisterFolderA(Old);
        string path = item switch
        {
            "temporary" => Directory.CreateDirectory(Path.Combine(
                Old, ManagedStorageMigrationService.TemporaryFolderName)).FullName,
            "manifest" => Path.Combine(Old, ManagedStorageOwnershipFileOps.ManifestFileName),
            "source" => Source,
            "child" => Directory.CreateDirectory(Path.Combine(Source, "child")).FullName,
            _ => Old
        };
        _manager.PostManagedStorageMigrationCommitAsync = (_, _) =>
            File.WriteAllTextAsync(path + ":user-note", "keep");
        var result = await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.True(result.OldRootStillExists);
        Assert.Equal("keep", await File.ReadAllTextAsync(path + ":user-note"));
    }

    [Fact]
    public async Task Migration_PreservesLateEmptyDirectoriesAndOnlyPrunesTheVerifiedInventory()
    {
        string prior = Directory.CreateDirectory(Path.Combine(Source, "existing")).FullName;
        string later = Path.Combine(Source, "added");
        _manager.PostManagedStorageMigrationCommitAsync = (_, _) =>
        {
            Directory.CreateDirectory(later);
            return Task.CompletedTask;
        };
        await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.True(Directory.Exists(later));
        Assert.False(Directory.Exists(prior));
        Assert.True(Directory.Exists(Path.Combine(Destination, "existing")));
    }

    [Fact]
    public async Task Migration_RejectsAReplacedSourceIdentityOnAnUnchangedVolume()
    {
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(Source, out var identity));
        WidgetFolderIdentityService.SetPersistedIdentity(Widget, identity);
        Directory.Move(Source, Path.Combine(_root, "other"));
        Directory.CreateDirectory(Source);
        await File.WriteAllTextAsync(Path.Combine(Source, "unrelated"), "keep");
        await Assert.ThrowsAnyAsync<IOException>(() => _manager.UpdateDefaultManagedStorageRootAsync(New));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(Source, "unrelated")));
        AssertOldMapping();
        Assert.False(Directory.Exists(Destination));
    }

    [Fact]
    public async Task Migration_DoesNotMoveAnUnverifiedWidgetFromAnotherRootAlongsideALiveWidget()
    {
        string external = Directory.CreateDirectory(Path.Combine(_root, "external", "B")).FullName;
        await File.WriteAllTextAsync(Path.Combine(external, "unrelated"), "keep");
        _settings.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "B", WidgetKind = WidgetKind.File, ManagedFolderName = "B",
            MappedFolderPath = external, FollowsDefaultStoragePath = true
        });
        await Assert.ThrowsAnyAsync<IOException>(() => _manager.UpdateDefaultManagedStorageRootAsync(New));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(external, "unrelated")));
        Assert.True(Directory.Exists(Source));
        Assert.False(Directory.Exists(Destination));
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("replaced")]
    [InlineData("changed")]
    public async Task Cleanup_PreservesTheOriginalIfTheVerifiedCopyNoLongerExists(string change)
    {
        string original = Path.Combine(Source, "document.txt");
        string copied = Path.Combine(Destination, "document.txt");
        await File.WriteAllTextAsync(original, "original");
        _manager.PostManagedStorageMigrationCommitAsync = (_, _) =>
        {
            DateTime timestamp = File.GetLastWriteTimeUtc(copied);
            if (change == "deleted") File.Delete(copied);
            else
            {
                if (change == "replaced") File.Move(copied, Path.Combine(_root, "old-copy"));
                File.WriteAllText(copied, "modified");
                File.SetLastWriteTimeUtc(copied, timestamp);
            }
            return Task.CompletedTask;
        };
        var result = await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.Equal(0, result.CleanedSourceFileCount);
        Assert.Equal(1, result.RemainingSourceFileCount);
        Assert.Equal(1, (await _manager.RetryManagedStorageSourceCleanupAsync(New)).RemainingFileCount);
        Assert.Equal("original", await File.ReadAllTextAsync(original));
        if (change != "deleted") Assert.Equal("modified", await File.ReadAllTextAsync(copied));
    }

    [Fact]
    public async Task InterruptedCleanup_PreservesTheOnlyCopyWhenTheOriginalIsMissing()
    {
        await StopAfterFirstCopyAsync();
        string original = Path.Combine(Source, "one.txt");
        string copied = Path.Combine(Destination, "one.txt");
        string contents = await File.ReadAllTextAsync(original);
        File.Delete(original);
        var result = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
        Assert.Equal(0, result.CleanedFileCount);
        Assert.Equal(1, result.RemainingFileCount);
        Assert.Equal(contents, await File.ReadAllTextAsync(copied));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedCleanup_RequiresBothFilesToBeFreeOfWritersUntilDeletion(bool writingSource)
    {
        await StopAfterFirstCopyAsync();
        string source = Path.Combine(Source, "one.txt");
        string copy = Path.Combine(Destination, "one.txt");
        using (File.Open(writingSource ? source : copy, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var busy = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
            Assert.Equal(0, busy.CleanedFileCount);
            Assert.True(File.Exists(source));
            Assert.True(File.Exists(copy));
        }
        var retry = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
        Assert.Equal(1, retry.CleanedFileCount);
        Assert.False(File.Exists(copy));
        Assert.Equal("one", await File.ReadAllTextAsync(source));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("contents")]
    [InlineData("stream")]
    public async Task InterruptedCleanup_LegacyIdentityAloneCannotAuthorizeDeletingChangedData(string change)
    {
        await StopAfterFirstCopyAsync();
        var journal = ReadJournal();
        var entry = Assert.Single(journal.Entries, e => e.RelativePath == "one.txt");
        Assert.NotNull(entry.DestinationIdentity);
        entry.DestinationUsn = null;
        entry.VerifiedCopyHash = null;
        await _manager.StorageMigration.SaveAsync(journal);

        string copied = Path.Combine(Destination, "one.txt");
        if (change != "unchanged")
        {
            DateTime stamp = File.GetLastWriteTimeUtc(copied);
            await File.WriteAllTextAsync(change == "stream" ? copied + ":note" : copied, "two");
            File.SetLastWriteTimeUtc(copied, stamp);
            Assert.Equal(entry.DestinationIdentity, FileService.TryCaptureSourceIdentity(copied));
        }

        var result = await _manager.CleanupInterruptedMigrationCopiesAsync(New);
        Assert.Equal(change == "unchanged" ? 1 : 0, result.CleanedFileCount);
        Assert.Equal(change == "unchanged" ? 0 : 1, result.RemainingFileCount);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(Source, "one.txt")));
        if (change == "unchanged") Assert.False(File.Exists(copied));
        else Assert.Equal("two", await File.ReadAllTextAsync(change == "stream" ? copied + ":note" : copied));
    }

    [Fact]
    public async Task SameVolumeRollback_DoesNotRelocateAReplacementDirectory()
    {
        _manager.StorageMigration.ForceCrossVolumeForTesting = false;
        string saved = Path.Combine(_root, "original");
        await File.WriteAllTextAsync(Path.Combine(Source, "document"), "original");
        var progress = new InlineProgress<ManagedStorageMigrationProgress>(report =>
        {
            if (report.Phase != ManagedStorageMigrationPhase.Moving || report.CompletedItems != 1) return;
            Directory.Move(Destination, saved);
            Directory.CreateDirectory(Destination);
            File.WriteAllText(Path.Combine(Destination, "unrelated"), "keep");
        });
        var error = await Assert.ThrowsAsync<StorageMigrationException>(() =>
            _manager.UpdateDefaultManagedStorageRootAsync(New, new ManagedStorageMigrationOptions(progress)));
        Assert.Equal(StorageMigrationProblem.DestinationChanged, error.Problem);
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(Destination, "unrelated")));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(saved, "document")));
        AssertOldMapping();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CommittingCannotAdoptAReplacementRootOrWidgetDirectory(bool copy, bool replaceRoot)
    {
        _manager.StorageMigration.ForceCrossVolumeForTesting = copy;
        await File.WriteAllTextAsync(Path.Combine(Source, "document"), "original");
        string saved = Path.Combine(_root, "verified");
        var progress = new InlineProgress<ManagedStorageMigrationProgress>(report =>
        {
            if (report.Phase != ManagedStorageMigrationPhase.Committing) return;
            Directory.Move(replaceRoot ? New : Destination, saved);
            Directory.CreateDirectory(Destination);
            File.WriteAllText(Path.Combine(Destination, "unrelated"), "keep");
        });

        var error = await Assert.ThrowsAsync<StorageMigrationException>(() =>
            _manager.UpdateDefaultManagedStorageRootAsync(New, new ManagedStorageMigrationOptions(progress)));
        Assert.Equal(StorageMigrationProblem.DestinationChanged, error.Problem);
        AssertOldMapping();
        Assert.Equal("original", File.ReadAllText(Path.Combine(replaceRoot ? Path.Combine(saved, "A") : saved, "document")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Destination, "unrelated")));
        Assert.False(File.Exists(Path.Combine(New, ManagedStorageOwnershipFileOps.ManifestFileName)));
        Directory.Move(New, Path.Combine(_root, "released"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedDestinationsRemainPinnedThroughSettingsPersistenceOnly(bool copy)
    {
        _manager.StorageMigration.ForceCrossVolumeForTesting = copy;
        string other = Path.Combine(_root, "moved");
        Exception? blocked = null;
        _settings.PersistenceSucceeded += () =>
        {
            if (Widget.MappedFolderPath == Destination)
                blocked = Record.Exception(() => Directory.Move(Destination, other));
        };
        await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.True(blocked is IOException or UnauthorizedAccessException);
        Directory.Move(Destination, other);
        Assert.True(Directory.Exists(other));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedSaveRestoresThePreviousIdentityAndAllowsRetry(bool reuseReservation, bool hadIdentity)
    {
        _manager.StorageMigration.ForceCrossVolumeForTesting = false;
        if (reuseReservation)
        {
            Directory.CreateDirectory(Destination);
            RegisterFolderA(New);
        }
        if (hadIdentity) Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(Widget));
        string? previous = Widget.Metadata.GetValueOrDefault(WidgetFolderIdentityService.MetadataKey);
        Assert.True(await _settings.SaveCheckedAsync());

        string path = Path.Combine(_root, "settings", "settings.json");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => _manager.TrySwitchEmptyManagedStorageRootAsync(New));
        AssertOldMapping();
        Assert.Equal(previous, Widget.Metadata.GetValueOrDefault(WidgetFolderIdentityService.MetadataKey));
        Assert.True(Directory.Exists(Source));
        Assert.Equal(reuseReservation, Directory.Exists(Destination));

        var retry = await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.Equal(reuseReservation, retry.Resumed);
        Assert.Equal(Destination, Widget.MappedFolderPath);
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(Destination, out var actual));
        Assert.True(WidgetFolderIdentityService.TryGetPersistedIdentity(Widget, out var stored));
        Assert.Equal(actual, stored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedSaveAndRecoveryPreserveAConcurrentRebind(bool copy)
    {
        _manager.StorageMigration.ForceCrossVolumeForTesting = copy;
        string elsewhere = Path.Combine(_root, "elsewhere");
        string folder = Directory.CreateDirectory(Path.Combine(elsewhere, "B")).FullName;
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(folder, out var changed));
        Assert.True(await _settings.SaveCheckedAsync());
        _settings.PersistenceFailed += _ =>
        {
            if (Widget.MappedFolderPath != Destination) return;
            _settings.Settings.DefaultManagedStorageRootPath = elsewhere;
            Widget.MappedFolderPath = folder;
            Widget.ManagedFolderName = "B";
            Widget.Metadata["another-setting"] = "saved later";
            WidgetFolderIdentityService.SetPersistedIdentity(Widget, changed);
        };
        string settings = Path.Combine(_root, "settings", "settings.json");
        using (File.Open(settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => _manager.UpdateDefaultManagedStorageRootAsync(New));
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.Equal(elsewhere, _settings.Settings.DefaultManagedStorageRootPath);
        Assert.Equal(folder, Widget.MappedFolderPath);
        Assert.Equal("B", Widget.ManagedFolderName);
        Assert.Equal("saved later", Widget.Metadata["another-setting"]);
        Assert.True(WidgetFolderIdentityService.TryGetPersistedIdentity(Widget, out var stored));
        Assert.Equal(changed, stored);
    }

    [Fact]
    public async Task InterruptedCopyCommitRestoresSourceIdentityWithTheOldMapping()
    {
        Assert.True(WidgetFolderIdentityService.TryCaptureDirectoryIdentity(Source, out var original));
        await _manager.UpdateDefaultManagedStorageRootAsync(New, RetainOptions());
        var journal = ReadJournal();
        journal.State = "Committing";
        await _manager.StorageMigration.SaveAsync(journal);
        _settings.Settings.DefaultManagedStorageRootPath = Old;
        await _manager.RecoverManagedStorageCommitAsync();
        AssertOldMapping();
        Assert.True(WidgetFolderIdentityService.TryGetPersistedIdentity(Widget, out var restored));
        Assert.Equal(original, restored);
    }

    [Fact]
    public async Task SameVolumeRecovery_DoesNotRebindToAReplacementDirectory()
    {
        _manager.StorageMigration.ForceCrossVolumeForTesting = false;
        await _manager.UpdateDefaultManagedStorageRootAsync(New);
        var journal = ReadJournal();
        journal.State = "Committing";
        await _manager.StorageMigration.SaveAsync(journal);
        Directory.Move(Destination, Path.Combine(_root, "original"));
        Directory.CreateDirectory(Destination);
        _settings.Settings.FileWidget.DefaultManagedStorageRootPath = Old;
        Widget.MappedFolderPath = Source;

        await _manager.RecoverManagedStorageCommitAsync();

        AssertOldMapping();
        Assert.True(Directory.Exists(Destination));
        Assert.Equal("Committing", ReadJournal().State);
    }

    private async Task<StorageMigrationJournal> InterruptLegacyMoveAsync(bool partial, bool rememberSource)
    {
        var first = Widget;
        if (rememberSource) Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(first));
        var journal = new StorageMigrationJournal
        {
            OldRootPath = Old, NewRootPath = New, Mode = nameof(ManagedStorageMigrationMode.SameVolumeMove),
            State = "Moving", Folders = [new(first.Id, "A", "A", Source, Destination, "A", Source)]
        };
        if (partial)
        {
            string path = Directory.CreateDirectory(Path.Combine(Old, "B")).FullName;
            var second = new WidgetConfig
            {
                Name = "B", WidgetKind = WidgetKind.File, ManagedFolderName = "B",
                MappedFolderPath = path, FollowsDefaultStoragePath = true
            };
            Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(second));
            _settings.Settings.Widgets.Add(second);
            journal.Folders.Add(new(second.Id, "B", "B", path, Path.Combine(New, "B"), "B", path));
        }
        journal.TemporaryDirectory = Path.Combine(New, ManagedStorageMigrationService.TemporaryFolderName, journal.Id);
        await _manager.StorageMigration.SaveAsync(journal);
        Directory.CreateDirectory(New);
        await File.WriteAllTextAsync(Path.Combine(Source, "original"), "first");
        Directory.Move(Source, Destination);
        return journal;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task LegacyMove_UsesOriginalWidgetIdentityOrExistingDestinationReceipt(bool partial, bool receipt)
    {
        var first = Widget;
        var journal = await InterruptLegacyMoveAsync(partial, rememberSource: !receipt);
        if (receipt)
        {
            journal.State = "Committing";
            journal.DestinationIdentities.Add(FileService.TryCaptureSourceIdentity(Destination));
            await _manager.StorageMigration.SaveAsync(journal);
        }
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.False(_manager.StorageMoveNeedsAttention);
        Assert.Equal(partial ? "Stopped" : "Committed", ReadJournal().State);
        Assert.Equal(partial ? Old : New, _settings.Settings.FileWidget.DefaultManagedStorageRootPath);
        Assert.Equal(partial ? Source : Destination, first.MappedFolderPath);
        Assert.Equal("first", File.ReadAllText(Path.Combine(first.MappedFolderPath!, "original")));
        Assert.False(Directory.Exists(partial ? Destination : Source));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LegacyMove_WithoutProofNeverMovesOrRebindsANamesake(bool partial, bool remembered)
    {
        var first = Widget;
        await InterruptLegacyMoveAsync(partial, remembered);
        string detached = Path.Combine(_root, "detached");
        Directory.Move(Destination, detached);
        Directory.CreateDirectory(Destination);
        await File.WriteAllTextAsync(Path.Combine(Destination, "foreign"), "keep");

        await _manager.RecoverManagedStorageCommitAsync();
        Assert.True(_manager.StorageMoveNeedsAttention);
        Assert.Equal("UnverifiedMove", ReadJournal().LastOutcome);
        Assert.Equal(remembered ? "Moving" : "Failed", ReadJournal().State);
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.False(_manager.StorageMoveNeedsAttention);
        Assert.Equal(Old, _settings.Settings.FileWidget.DefaultManagedStorageRootPath);
        Assert.Equal(Source, first.MappedFolderPath);
        Assert.False(Directory.Exists(Source));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Destination, "foreign")));
        Assert.Equal("first", File.ReadAllText(Path.Combine(detached, "original")));

        if (!remembered) return;
        Directory.Move(Destination, Path.Combine(_root, "foreign"));
        Directory.Move(detached, Destination);
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.Equal(partial ? "Stopped" : "Committed", ReadJournal().State);
        Assert.Equal("first", File.ReadAllText(Path.Combine(first.MappedFolderPath!, "original")));
    }

    [Fact]
    public async Task LegacyMove_CannotLearnTheOriginalIdFromAWidgetBoundToTheDestination()
    {
        await InterruptLegacyMoveAsync(partial: false, rememberSource: false);
        Widget.MappedFolderPath = Destination;
        Assert.True(WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(Widget));
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.True(_manager.StorageMoveNeedsAttention);
        Assert.Equal("Failed", ReadJournal().State);
        await _manager.RecoverManagedStorageCommitAsync();
        Assert.False(_manager.StorageMoveNeedsAttention);
        Assert.Equal(Old, _settings.Settings.FileWidget.DefaultManagedStorageRootPath);
        Assert.Equal(Destination, Widget.MappedFolderPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyReceipt_OnlyCleansMatchingFileContentsAndLeavesUnprovenDirectories(bool changed)
    {
        string original = Path.Combine(Source, "document.txt");
        string copied = Path.Combine(Destination, "document.txt");
        await File.WriteAllTextAsync(original, "original");
        FileStream? busy = null;
        try
        {
            _manager.PostManagedStorageMigrationCommitAsync = (_, _) =>
            {
                busy = File.OpenRead(original);
                return Task.CompletedTask;
            };
            Assert.Equal(1, (await _manager.UpdateDefaultManagedStorageRootAsync(New)).RemainingSourceFileCount);
        }
        finally { busy?.Dispose(); }
        var journal = ReadJournal();
        journal.SourceIdentities.Clear();
        journal.OldRootIdentity = null;
        var entry = Assert.Single(journal.Entries);
        entry.DestinationUsn = null;
        entry.VerifiedCopyHash = null;
        await _manager.StorageMigration.SaveAsync(journal);
        if (changed)
        {
            DateTime timestamp = File.GetLastWriteTimeUtc(copied);
            await File.WriteAllTextAsync(copied, "modified");
            File.SetLastWriteTimeUtc(copied, timestamp);
        }

        var result = await _manager.RetryManagedStorageSourceCleanupAsync(New);
        Assert.Equal(changed ? 1 : 0, result.RemainingFileCount);
        Assert.Equal(changed, File.Exists(original));
        Assert.True(Directory.Exists(Source));
        Assert.Equal(changed ? "modified" : "original", await File.ReadAllTextAsync(copied));
    }

    [Fact]
    public async Task StorageRootRecoveredFromTheWholeLayoutDoesNotGrantCleanupOfTheResetRoot()
    {
        string reset = Directory.CreateDirectory(Path.Combine(_root, "reset")).FullName;
        _settings.Settings.FileWidget.DefaultManagedStorageRootPath = reset;
        await File.WriteAllTextAsync(Path.Combine(Source, "old.txt"), "old data");
        await _manager.UpdateDefaultManagedStorageRootAsync(New);
        Assert.True(Directory.Exists(reset));
        Assert.Equal("old data", await File.ReadAllTextAsync(Path.Combine(Destination, "old.txt")));
    }

    [Fact]
    public void TemporaryCleanup_PreservesForeignPartialsAndWorkspaceStreams()
    {
        string task = Directory.CreateDirectory(Path.Combine(
            New, ManagedStorageMigrationService.TemporaryFolderName, Guid.NewGuid().ToString("N"))).FullName;
        string partial = Path.Combine(task, Guid.NewGuid().ToString("N") + ".partial");
        string user = Path.Combine(task, "user.partial");
        File.WriteAllText(partial, "interrupted");
        File.WriteAllText(user, "keep");
        File.WriteAllText(task + ":note", "keep stream");
        StorageMigrationNativeMethods.TryCleanTaskTemporaryFiles(task);
        Assert.False(File.Exists(partial));
        Assert.Equal("keep", File.ReadAllText(user));
        File.Delete(user);
        StorageMigrationNativeMethods.TryPruneEmptyMigrationWorkspace(task);
        Assert.Equal("keep stream", File.ReadAllText(task + ":note"));
    }
}
