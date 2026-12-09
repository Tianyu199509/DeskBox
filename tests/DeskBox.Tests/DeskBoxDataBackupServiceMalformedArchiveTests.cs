using System.IO.Compression;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Malformed-archive robustness of the backup service's archive readers.
/// A backup the user picks is untrusted input: a duplicated manifest must be
/// refused as "no usable manifest" (the localized story) instead of escaping
/// as a raw InvalidOperationException, and a store carrying a null element —
/// which the typed validator accepts — must not turn the restore preparation
/// into a NullReferenceException.
/// </summary>
public sealed class DeskBoxDataBackupServiceMalformedArchiveTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _appDataRoot;
    private readonly string _exportRoot;

    public DeskBoxDataBackupServiceMalformedArchiveTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _appDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "app-data")).FullName;
        _exportRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "exports")).FullName;
    }

    [Fact]
    public async Task SnapshotInventory_DuplicatedManifest_ReportsOneUnreadableRowAndKeepsTheRest()
    {
        // A healthy snapshot must stay visible: one malformed archive in a
        // watched folder used to throw out of SingleOrDefault and blank the
        // WHOLE inventory, healthy snapshots included.
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        string snapshotPath = Assert.IsType<string>(await service.CreateAutomaticSnapshotNowAsync());

        Directory.CreateDirectory(service.PreRestoreBackupDirectory);
        string duplicatedPath = Path.Combine(
            service.PreRestoreBackupDirectory, "DeskBox-PreRestore-twin-manifest.zip");
        using (ZipArchive archive = ZipFile.Open(duplicatedPath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("manifest.json");
            archive.CreateEntry("manifest.json");
        }

        IReadOnlyList<DeskBoxBackupSnapshotInfo> snapshots = await service.GetSnapshotInventoryAsync();

        Assert.Equal(2, snapshots.Count);
        Assert.Contains(snapshots, snapshot => snapshot.Path == snapshotPath && snapshot.IsReadable);
        Assert.Contains(snapshots, snapshot => snapshot.Path == duplicatedPath && !snapshot.IsReadable);
    }

    [Fact]
    public async Task PrepareRestore_DuplicatedManifest_IsRejectedAsAnInvalidManifest()
    {
        // The UI localizes the failure off BackupManifestInvalidDataKey; the
        // framework's "Sequence contains more than one matching element"
        // carried no key and surfaced verbatim.
        string archivePath = Path.Combine(_exportRoot, "twin-manifest.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("manifest.json");
            archive.CreateEntry("manifest.json");
        }
        var service = new DeskBoxDataBackupService(_appDataRoot);

        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.PrepareRestoreAsync(archivePath));

        Assert.True(ex.Data.Contains(DeskBoxDataBackupService.BackupManifestInvalidDataKey));
        // The failed preparation must not leave a pending restore behind.
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareRestore_StoreWithNullItem_PreparesInsteadOfThrowing(bool quickCapture)
    {
        // The typed validator deserializes "items": [null, {...}] without
        // complaint (nullable annotations are not enforced), so the attachment
        // rebase that runs right after it must tolerate the null element too.
        string sourceRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "source-app-data")).FullName;
        string sourceData = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceData, "settings.json"), "{\"language\":\"en-US\"}");
        string storePath = quickCapture
            ? Path.Combine(sourceData, "quick-capture", "quick-capture.json")
            : Path.Combine(sourceData, "widgets", "todo-widget", "todo.json");
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        await File.WriteAllTextAsync(
            storePath,
            quickCapture
                ? """{"version":4,"items":[null,{"id":"q1","body":"kept"}]}"""
                : """{"version":4,"items":[null,{"id":"t1","text":"kept"}]}""");
        string backupPath = await new DeskBoxDataBackupService(sourceRoot).ExportBackupAsync(_exportRoot);

        var service = new DeskBoxDataBackupService(_appDataRoot);
        DeskBoxRestorePreparation preparation = await service.PrepareRestoreAsync(backupPath);

        Assert.True(preparation.FileCount >= 2);
        Assert.True(File.Exists(service.PendingRestoreMarkerPath));

        // The scoped cloud path runs the same rebase before its own
        // validation, so it must tolerate the null element as well.
        await service.CancelPendingRestoreAsync();
        CloudBackupDomain domain = quickCapture
            ? CloudBackupDomain.QuickCaptureData
            : CloudBackupDomain.TodoData;
        string scopedPath = await new DeskBoxDataBackupService(sourceRoot).ExportScopedBackupAsync(
            Path.Combine(_tempRoot, "scoped-exports"), domain);
        DeskBoxRestorePreparation scoped = await service.PrepareScopedRestoreAsync(scopedPath, domain);

        string expectedDomain = quickCapture ? "quick-capture-data" : "todo-data";
        Assert.Equal([expectedDomain], scoped.Domains);
        await service.CancelPendingRestoreAsync();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
