using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DeskBox.Core.Persistence;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Lyrics;
using DeskBox.Contracts;

namespace DeskBox.Tests;

public sealed class DeskBoxDataBackupServiceTests : IDisposable
{
    [Fact]
    public async Task FullRestoreFromDefaultManualExportKeepsPreviousClipboardInSafetyArchive()
    {
        string sourceRoot = Path.Combine(_appDataRoot, "source");
        string data = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "settings.json"), "{}");
        var sourceClipboard = Directory.CreateDirectory(Path.Combine(data, "clipboard", "payloads")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceClipboard, "captured.bin"), "source");
        var export = await new DeskBoxDataBackupService(sourceRoot).ExportBackupAsync(_exportRoot);
        using (var zip = ZipFile.OpenRead(export))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("clipboard/", StringComparison.OrdinalIgnoreCase));

        var target = new DeskBoxDataBackupService(_appDataRoot);
        string current = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data", "clipboard", "payloads")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_appDataRoot, "data", "settings.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(current, "captured.bin"), "retained");
        await target.PrepareRestoreAsync(export);
        Assert.True(await target.ConfirmPendingFullRestoreAsync());
        await target.ApplyPendingRestoreAsync();
        Assert.Equal("retained", await File.ReadAllTextAsync(Path.Combine(current, "captured.bin")));
        using var safety = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(target.PreRestoreBackupDirectory, "*.zip")));
        var entry = Assert.Single(safety.Entries, e => e.FullName.EndsWith("clipboard/payloads/captured.bin", StringComparison.Ordinal));
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("retained", await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticHistoryRequiresExplicitConsentAtStartupAndRuntime(bool include)
    {
        string data = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        var settings = new AppSettings { ClipboardIncludeInAutomaticBackup = include };
        string path = Path.Combine(data, "settings.json");
        await File.WriteAllTextAsync(path, include ? "{\"clipboardIncludeInAutomaticBackup\":true}" : "{}");
        string clipboard = Directory.CreateDirectory(Path.Combine(data, "clipboard")).FullName;
        await File.WriteAllTextAsync(Path.Combine(clipboard, "clipboard.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        var options = DataBackupSettingsPolicy.ReadStartupOptions(path);
        Assert.Equal(include, options.IncludeClipboard);
        Assert.Equal(include, DataBackupSettingsPolicy.GetOptions(settings).IncludeClipboard);
        service.UpdateAutomaticBackupOptions(options);
        var result = await service.CreateAutomaticSnapshotResultAsync(true);
        using var zip = ZipFile.OpenRead(Assert.IsType<string>(result.ArchivePath));
        Assert.Equal(include, zip.Entries.Any(e => e.FullName.EndsWith("clipboard/clipboard.json", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DetailedSnapshotResult_DistinguishesEmptyDataFromFilesystemFailure()
    {
        var empty = new DeskBoxDataBackupService(_appDataRoot);
        Assert.Equal(BackupOutcome.Skipped, (await empty.CreateAutomaticSnapshotResultAsync(true)).Outcome);
        string data = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "settings.json"), "{}");
        string blockedRecovery = Path.Combine(_tempRoot, "blocked-recovery");
        await File.WriteAllTextAsync(blockedRecovery, "occupied");
        var failing = new DeskBoxDataBackupService(_appDataRoot, blockedRecovery);
        LocalBackupResult result = await failing.CreateAutomaticSnapshotResultAsync(true);
        Assert.Equal(BackupOutcome.Failed, result.Outcome);
        Assert.Null(result.ArchivePath);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task CanceledSnapshot_DoesNotLeaveACompletedArchive()
    {
        string data = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "settings.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        using var cancellation = new CancellationTokenSource();
        await DesktopOrganizationTransaction.OperationGate.WaitAsync();
        try
        {
            Task<LocalBackupResult> pending = service.CreateAutomaticSnapshotResultAsync(true, cancellation.Token);
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally { DesktopOrganizationTransaction.OperationGate.Release(); }
        Assert.Empty(Directory.EnumerateFiles(_tempRoot, "*.zip", SearchOption.AllDirectories));
    }

    private readonly string _tempRoot;
    private readonly string _appDataRoot;
    private readonly string _exportRoot;

    public DeskBoxDataBackupServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _appDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "app-data")).FullName;
        _exportRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "exports")).FullName;
    }

    [Fact]
    public async Task ExportBackupAsync_CopiesFileSafetyMetadataUnderOperationGate()
    {
        // settings/history/journal are committed as a unit under
        // OperationGate; the snapshot must copy them under the same gate or
        // a backup could capture history@T1 with settings@T0 — a mix that
        // never existed in the live system.
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{\"language\":\"en-US\"}");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "desktop-organization-history.json"),
            "{\"entries\":[]}");
        var service = new DeskBoxDataBackupService(_appDataRoot);

        await DesktopOrganizationTransaction.OperationGate.WaitAsync();
        Task<string> backup;
        try
        {
            backup = service.ExportBackupAsync(_exportRoot);
            await Task.Delay(750);
            Assert.False(
                backup.IsCompleted,
                "the snapshot must wait for OperationGate before copying FileSafety metadata");

            // A journal appearing while the snapshot waits for the gate must
            // land in the backup — the FileSafety set is resolved inside the
            // gate, not from the pre-enumerated file list.
            await File.WriteAllTextAsync(
                Path.Combine(dataDirectory, "desktop-organization-recovery.json"),
                "{\"transactionId\":\"in-flight\"}");
        }
        finally
        {
            DesktopOrganizationTransaction.OperationGate.Release();
        }

        string backupPath = await backup;
        Assert.True(File.Exists(backupPath));
        using ZipArchive archive = ZipFile.OpenRead(backupPath);
        Assert.NotNull(archive.GetEntry("data/settings.json"));
        Assert.NotNull(archive.GetEntry("data/desktop-organization-history.json"));
        Assert.NotNull(archive.GetEntry("data/desktop-organization-recovery.json"));
    }

    [Fact]
    public async Task ExportBackupAsync_CopiesSettingsPairUnderFileWriteLock()
    {
        // A plain settings save commits settings.json + widget-layout.json
        // under the settings file-write gate WITHOUT touching
        // OperationGate. The snapshot must wait on that gate too, or it can
        // tear the pair mid-save into a combination that never existed.
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{\"language\":\"en-US\"}");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "widget-layout.json"),
            "{\"schemaVersion\":1,\"layout\":{\"widgets\":[]}}");
        var service = new DeskBoxDataBackupService(_appDataRoot);

        SemaphoreSlim writeLock = SettingsService.FileWriteLockFor(dataDirectory);
        await writeLock.WaitAsync();
        Task<string> backup;
        try
        {
            backup = service.ExportBackupAsync(_exportRoot);
            // Give the export time to reach the metadata copy; it must be
            // blocked on the write gate, not racing it.
            await Task.Delay(750);
            Assert.False(
                backup.IsCompleted,
                "the snapshot must wait for the settings write gate before " +
                "copying the settings/layout pair");
        }
        finally
        {
            writeLock.Release();
        }

        string backupPath = await backup;
        Assert.True(File.Exists(backupPath));
        using ZipArchive archive = ZipFile.OpenRead(backupPath);
        Assert.NotNull(archive.GetEntry("data/settings.json"));
        Assert.NotNull(archive.GetEntry("data/widget-layout.json"));
    }

    [Fact]
    public async Task ExportBackupAsync_IncludesManifestDataAndNestedAttachments()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        string attachmentDirectory = Directory.CreateDirectory(
            Path.Combine(dataDirectory, "widgets", "todo", "attachments")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{\"language\":\"en-US\"}");
        await File.WriteAllBytesAsync(Path.Combine(attachmentDirectory, "spec.pdf"), [1, 2, 3]);
        // User attachments keep their original names — "database.bak",
        // "config.json.bak", "*.corrupt-*", "*.json.corrupt-*" and "*.tmp"
        // are all user data under attachments/, not store sidecars, and
        // must never be filtered out of the backup.
        await File.WriteAllBytesAsync(Path.Combine(attachmentDirectory, "database.bak"), [10, 11]);
        await File.WriteAllBytesAsync(Path.Combine(attachmentDirectory, "config.json.bak"), [10, 11]);
        await File.WriteAllBytesAsync(Path.Combine(attachmentDirectory, "report.corrupt-copy.pdf"), [12, 13]);
        await File.WriteAllBytesAsync(Path.Combine(attachmentDirectory, "report.json.corrupt-copy"), [12, 13]);
        await File.WriteAllBytesAsync(Path.Combine(attachmentDirectory, "file.tmp"), [12, 13]);
        // Internal ResilientJsonStore sidecars are the only .bak/.corrupt-*
        // paths that belong outside the backup.
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json.bak"), "{}");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "desktop-organization-recovery.json.bak"), "{}");
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "ignored.tmp"), "partial");
        // WidgetStyle restore's two-file transaction journal is in-flight
        // machine state, not user data — it must never ride into a backup.
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "settings.json.style-restore.pending"), "{}");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "settings.json.style-restore.committed"), "{}");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "settings.json.style-restore.orig"), "{}");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "widget-layout.json.style-restore.orig"), "{}");
        string thumbnailDirectory = Directory.CreateDirectory(
            Path.Combine(dataDirectory, "quick-capture", "thumbnails")).FullName;
        string exportDirectory = Directory.CreateDirectory(
            Path.Combine(dataDirectory, "quick-capture", "exports")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(thumbnailDirectory, "cached.png"), [4, 5, 6]);
        await File.WriteAllTextAsync(Path.Combine(exportDirectory, "temporary.txt"), "temporary");
        string glanceCacheDirectory = Directory.CreateDirectory(
            Path.Combine(dataDirectory, "cache", "glance", "images")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(glanceCacheDirectory, "wallpaper.jpg"), [7, 8, 9]);
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "weather-cache.json"),
            "{\"schemaVersion\":2}");
        string learning = Directory.CreateDirectory(Path.Combine(dataDirectory, "local-cache")).FullName;
        await File.WriteAllTextAsync(Path.Combine(learning, "layout-learning-v1.json"), "{}");
        // Device-local sync protocol state must never travel with a backup.
        string syncOutbox = Directory.CreateDirectory(
            Path.Combine(dataDirectory, "sync", "outbox", "todo-data")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "sync", "state.json"),
            "{\"schemaVersion\":1}");
        await File.WriteAllTextAsync(
            Path.Combine(syncOutbox, "op-1.json"),
            "{\"domain\":\"todo-data\"}");
        var service = new DeskBoxDataBackupService(_appDataRoot);

        string backupPath = await service.ExportBackupAsync(_exportRoot);

        Assert.True(File.Exists(backupPath));
        using ZipArchive archive = ZipFile.OpenRead(backupPath);
        Assert.NotNull(archive.GetEntry("data/settings.json"));
        Assert.NotNull(archive.GetEntry("data/widgets/todo/attachments/spec.pdf"));
        Assert.NotNull(archive.GetEntry("data/widgets/todo/attachments/database.bak"));
        Assert.NotNull(archive.GetEntry("data/widgets/todo/attachments/config.json.bak"));
        Assert.NotNull(archive.GetEntry("data/widgets/todo/attachments/report.corrupt-copy.pdf"));
        Assert.NotNull(archive.GetEntry("data/widgets/todo/attachments/report.json.corrupt-copy"));
        Assert.NotNull(archive.GetEntry("data/widgets/todo/attachments/file.tmp"));
        Assert.Null(archive.GetEntry("data/settings.json.bak"));
        Assert.Null(archive.GetEntry("data/desktop-organization-recovery.json.bak"));
        Assert.Null(archive.GetEntry("data/ignored.tmp"));
        Assert.Null(archive.GetEntry("data/settings.json.style-restore.pending"));
        Assert.Null(archive.GetEntry("data/settings.json.style-restore.committed"));
        Assert.Null(archive.GetEntry("data/settings.json.style-restore.orig"));
        Assert.Null(archive.GetEntry("data/widget-layout.json.style-restore.orig"));
        Assert.Null(archive.GetEntry("data/quick-capture/thumbnails/cached.png"));
        Assert.Null(archive.GetEntry("data/quick-capture/exports/temporary.txt"));
        Assert.Null(archive.GetEntry("data/cache/glance/images/wallpaper.jpg"));
        Assert.Null(archive.GetEntry("data/weather-cache.json"));
        Assert.Null(archive.GetEntry("data/local-cache/layout-learning-v1.json"));
        Assert.Null(archive.GetEntry("data/sync/state.json"));
        Assert.Null(archive.GetEntry("data/sync/outbox/todo-data/op-1.json"));
        ZipArchiveEntry manifestEntry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry("manifest.json"));
        string manifestJson;
        using (var reader = new StreamReader(manifestEntry.Open()))
        {
            manifestJson = await reader.ReadToEndAsync();
        }

        Assert.Contains("\n  \"schemaVersion\": 2", manifestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"SchemaVersion\"", manifestJson, StringComparison.Ordinal);
        using JsonDocument manifest = JsonDocument.Parse(manifestJson);
        Assert.Equal(2, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("manual", manifest.RootElement.GetProperty("kind").GetString());
        JsonElement[] files = manifest.RootElement.GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(7, files.Length);
        Assert.All(files, file =>
        {
            Assert.Equal(JsonValueKind.String, file.GetProperty("path").ValueKind);
            Assert.Equal(JsonValueKind.Number, file.GetProperty("length").ValueKind);
            Assert.Equal(64, file.GetProperty("sha256").GetString()!.Length);
            Assert.False(file.TryGetProperty("Path", out _));
            Assert.False(file.TryGetProperty("Length", out _));
            Assert.False(file.TryGetProperty("Sha256", out _));
        });
        Assert.False(Directory.Exists(service.BackupSnapshotStagingDirectory));
    }

    [Fact]
    public async Task ExportBackupAsync_ArchivesStableSnapshotWhenSourceChangesAfterStaging()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        string settingsPath = Path.Combine(dataDirectory, "settings.json");
        await File.WriteAllTextAsync(settingsPath, "{\"theme\":\"Light\"}");
        string largeFilePath = Path.Combine(dataDirectory, "000-large.bin");
        await File.WriteAllBytesAsync(largeFilePath, new byte[24 * 1024 * 1024]);
        var service = new DeskBoxDataBackupService(_appDataRoot);

        Task<string> exportTask = service.ExportBackupAsync(_exportRoot);
        string stagedSettingsPath = await WaitForStagedFileAsync(
            service.BackupSnapshotStagingDirectory,
            Path.Combine("data", "settings.json"));
        Assert.True(File.Exists(stagedSettingsPath));

        await File.WriteAllTextAsync(settingsPath, "{\"theme\":\"Dark\"}");
        await File.WriteAllBytesAsync(largeFilePath, [9, 8, 7]);
        string backupPath = await exportTask;

        using (ZipArchive archive = ZipFile.OpenRead(backupPath))
        {
            ZipArchiveEntry settingsEntry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry("data/settings.json"));
            using var reader = new StreamReader(settingsEntry.Open());
            Assert.Contains("Light", await reader.ReadToEndAsync());
        }

        string restoreRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "snapshot-restore")).FullName;
        var restoreService = new DeskBoxDataBackupService(restoreRoot);
        DeskBoxRestorePreparation preparation = await restoreService.PrepareRestoreAsync(backupPath);
        Assert.True(preparation.HasIntegrityManifest);
        Assert.False(Directory.Exists(service.BackupSnapshotStagingDirectory));
    }

    [Fact]
    public async Task ExportBackupAsync_RemovesSnapshotStagingAfterValidationFailure()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{ invalid json");
        var service = new DeskBoxDataBackupService(_appDataRoot);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportBackupAsync(_exportRoot));

        Assert.False(Directory.Exists(service.BackupSnapshotStagingDirectory));
        Assert.Empty(Directory.EnumerateFiles(_exportRoot));
    }

    [Fact]
    public async Task CreateAutomaticSnapshotIfDueAsync_CreatesOnlyOneSnapshotPerDay()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);

        string? firstPath = await service.CreateAutomaticSnapshotIfDueAsync();
        string? secondPath = await service.CreateAutomaticSnapshotIfDueAsync();

        Assert.NotNull(firstPath);
        Assert.True(File.Exists(firstPath));
        Assert.Null(secondPath);
        Assert.Single(Directory.EnumerateFiles(service.AutomaticSnapshotDirectory, "DeskBox-Auto-*.zip"));
        Assert.False(Directory.Exists(service.BackupSnapshotStagingDirectory));
    }

    [Fact]
    public async Task CreateAutomaticSnapshotIfDueAsync_ReturnsNullWhenThereIsNoData()
    {
        var service = new DeskBoxDataBackupService(_appDataRoot);

        string? snapshotPath = await service.CreateAutomaticSnapshotIfDueAsync();

        Assert.Null(snapshotPath);
        Assert.False(Directory.Exists(service.AutomaticSnapshotDirectory));
    }

    [Fact]
    public async Task CreateAutomaticSnapshotNowAsync_CreatesSnapshotEvenWhenOneAlreadyExistsToday()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);

        string? firstPath = await service.CreateAutomaticSnapshotNowAsync();
        string? secondPath = await service.CreateAutomaticSnapshotNowAsync();

        Assert.NotNull(firstPath);
        Assert.NotNull(secondPath);
        Assert.NotEqual(firstPath, secondPath);
        Assert.Equal(2, Directory.EnumerateFiles(service.AutomaticSnapshotDirectory, "*.zip").Count());
    }

    private static async Task SeedBackupSourceDataAsync(string appDataRoot)
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{}");
    }

    [Fact]
    public async Task CreateAutomaticSnapshotIfDueAsync_SkipsWhenDisabled()
    {
        await SeedBackupSourceDataAsync(_appDataRoot);
        var service = new DeskBoxDataBackupService(_appDataRoot);
        service.UpdateAutomaticBackupOptions(new AutomaticBackupOptions(
            IsEnabled: false,
            IntervalMinutes: 1440,
            RetentionCount: 7,
            CustomDirectory: null));

        string? snapshotPath = await service.CreateAutomaticSnapshotIfDueAsync();

        Assert.Null(snapshotPath);
        Assert.False(Directory.Exists(service.AutomaticSnapshotDirectory));

        // "Back up now" (force) still works with the schedule disabled.
        string? forcedPath = await service.CreateAutomaticSnapshotNowAsync();
        Assert.NotNull(forcedPath);
    }

    [Fact]
    public async Task CreateAutomaticSnapshotAsync_UsesCustomDirectoryWhenConfigured()
    {
        await SeedBackupSourceDataAsync(_appDataRoot);
        string customDirectory = Directory.CreateDirectory(Path.Combine(_tempRoot, "usb-backups")).FullName;
        var service = new DeskBoxDataBackupService(_appDataRoot);
        service.UpdateAutomaticBackupOptions(new AutomaticBackupOptions(
            IsEnabled: true,
            IntervalMinutes: 1440,
            RetentionCount: 7,
            CustomDirectory: customDirectory));

        string? snapshotPath = await service.CreateAutomaticSnapshotIfDueAsync();

        Assert.NotNull(snapshotPath);
        Assert.StartsWith(customDirectory, snapshotPath, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(service.AutomaticSnapshotDirectory));
        Assert.Null(service.LastAutomaticSnapshotFallbackMessage);
        Assert.Equal(customDirectory, service.GetAutomaticBackupDirectoryStatus().EffectiveDirectory);
    }

    [Fact]
    public async Task CreateAutomaticSnapshotAsync_FallsBackToDefaultDirectoryWhenCustomDirectoryIsUnusable()
    {
        await SeedBackupSourceDataAsync(_appDataRoot);
        // A file occupying the directory path makes Directory.CreateDirectory fail.
        string blockedPath = Path.Combine(_tempRoot, "blocked");
        await File.WriteAllTextAsync(blockedPath, "not a directory");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        service.UpdateAutomaticBackupOptions(new AutomaticBackupOptions(
            IsEnabled: true,
            IntervalMinutes: 1440,
            RetentionCount: 7,
            CustomDirectory: blockedPath));

        string? snapshotPath = await service.CreateAutomaticSnapshotIfDueAsync();

        Assert.NotNull(snapshotPath);
        Assert.StartsWith(service.AutomaticSnapshotDirectory, snapshotPath, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(service.LastAutomaticSnapshotFallbackMessage);
        AutomaticBackupDirectoryStatus status = service.GetAutomaticBackupDirectoryStatus();
        Assert.Equal(service.AutomaticSnapshotDirectory, status.EffectiveDirectory);
        Assert.False(status.IsCustomDirectoryActive);
    }

    [Fact]
    public async Task CreateAutomaticSnapshotAsync_RejectsCustomDirectoryInsideAppDataRoot()
    {
        await SeedBackupSourceDataAsync(_appDataRoot);
        var service = new DeskBoxDataBackupService(_appDataRoot);
        service.UpdateAutomaticBackupOptions(new AutomaticBackupOptions(
            IsEnabled: true,
            IntervalMinutes: 1440,
            RetentionCount: 7,
            CustomDirectory: Path.Combine(_appDataRoot, "nested-backups")));

        string? snapshotPath = await service.CreateAutomaticSnapshotIfDueAsync();

        Assert.NotNull(snapshotPath);
        Assert.StartsWith(service.AutomaticSnapshotDirectory, snapshotPath, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_appDataRoot, "nested-backups")));
        Assert.False(service.IsValidCustomAutomaticBackupDirectory(
            Path.Combine(_appDataRoot, "nested-backups"),
            out string? rejectionReasonKey));
        Assert.Equal(
            "Settings.DataBackup.AutomaticBackupDirectory.InvalidInsideDataRoot",
            rejectionReasonKey);
    }

    [Fact]
    public async Task AutomaticSnapshot_RetentionCountIsDrivenByOptions()
    {
        await SeedBackupSourceDataAsync(_appDataRoot);
        var service = new DeskBoxDataBackupService(_appDataRoot);
        service.UpdateAutomaticBackupOptions(new AutomaticBackupOptions(
            IsEnabled: true,
            IntervalMinutes: 1440,
            RetentionCount: 3,
            CustomDirectory: null));

        for (int i = 0; i < 5; i++)
        {
            Assert.NotNull(await service.CreateAutomaticSnapshotNowAsync());
        }

        Assert.Equal(3, Directory.EnumerateFiles(service.AutomaticSnapshotDirectory, "DeskBox-Auto-*.zip").Count());
    }

    [Fact]
    public async Task CreateAutomaticSnapshotIfDueAsync_RespectsConfiguredInterval()
    {
        await SeedBackupSourceDataAsync(_appDataRoot);
        var service = new DeskBoxDataBackupService(_appDataRoot);
        service.UpdateAutomaticBackupOptions(new AutomaticBackupOptions(
            IsEnabled: true,
            IntervalMinutes: 5,
            RetentionCount: 7,
            CustomDirectory: null));

        // A snapshot newer than 5 minutes is fresh for a 5-minute schedule...
        string recentSnapshot = Path.Combine(service.AutomaticSnapshotDirectory, "DeskBox-Auto-20260101-000000.zip");
        Directory.CreateDirectory(service.AutomaticSnapshotDirectory);
        await File.WriteAllTextAsync(recentSnapshot, "placeholder");
        File.SetLastWriteTimeUtc(recentSnapshot, DateTime.UtcNow.AddMinutes(-2));
        Assert.Null(await service.CreateAutomaticSnapshotIfDueAsync());

        // ...but stale for the default daily schedule is not enough for 5 minutes,
        // so make it older than the configured interval.
        File.SetLastWriteTimeUtc(recentSnapshot, DateTime.UtcNow.AddMinutes(-10));
        string? freshSnapshot = await service.CreateAutomaticSnapshotIfDueAsync();
        Assert.NotNull(freshSnapshot);
        Assert.NotEqual(recentSnapshot, freshSnapshot);
    }

    [Fact]
    public async Task AutomaticSnapshot_IsStoredOutsideAppDataAndCanBeDiscoveredAfterReinstall()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{\"theme\":\"Dark\"}");
        string recoveryRoot = Path.Combine(_tempRoot, "DeskBox-Recovery");
        var service = new DeskBoxDataBackupService(_appDataRoot, recoveryRoot);

        string snapshotPath = Assert.IsType<string>(await service.CreateAutomaticSnapshotNowAsync());

        Assert.True(File.Exists(snapshotPath));
        Assert.StartsWith(recoveryRoot, snapshotPath, StringComparison.OrdinalIgnoreCase);
        Assert.False(snapshotPath.StartsWith(_appDataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        Directory.Delete(_appDataRoot, recursive: true);
        DeskBoxBackupSnapshotInfo? recoverySnapshot = await service.GetLatestRecoverySnapshotAsync();

        Assert.NotNull(recoverySnapshot);
        Assert.Equal(snapshotPath, recoverySnapshot.Path, ignoreCase: true);
        Assert.True(recoverySnapshot.IsReadable);
    }

    [Fact]
    public async Task SnapshotInventory_ReportsUnreadableEntriesAndAllowsManagedDeletion()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        string snapshotPath = Assert.IsType<string>(await service.CreateAutomaticSnapshotNowAsync());
        Directory.CreateDirectory(service.PreRestoreBackupDirectory);
        string unreadablePath = Path.Combine(service.PreRestoreBackupDirectory, "DeskBox-PreRestore-broken.zip");
        await File.WriteAllTextAsync(unreadablePath, "not a zip archive");

        IReadOnlyList<DeskBoxBackupSnapshotInfo> snapshots = await service.GetSnapshotInventoryAsync();

        Assert.Equal(2, snapshots.Count);
        Assert.Contains(snapshots, snapshot => snapshot.Path == snapshotPath && snapshot.IsReadable);
        Assert.Contains(snapshots, snapshot => snapshot.Path == unreadablePath && !snapshot.IsReadable);
        Assert.True(await service.DeleteSnapshotAsync(unreadablePath));
        Assert.False(File.Exists(unreadablePath));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteSnapshotAsync(Path.Combine(_exportRoot, "outside.zip")));
    }

    [Fact]
    public async Task PrepareAndApplyRestore_ReplacesDataAndRebasesManagedAttachments()
    {
        string sourceRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "source-app-data")).FullName;
        string sourceData = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        var sourceSettings = new AppSettings
        {
            Language = "zh-CN",
            WidgetCollapseBehavior = SettingsService.WidgetCollapseBehaviorClick,
            WidgetCompactWidthMode = SettingsService.WidgetCompactWidthModeIndependent,
            WidgetCompactContentMode = SettingsService.WidgetCompactContentModeSummary,
            FileStacksEnabled = true,
            FileStackGroupBy = SettingsService.FileStackGroupByCustom,
            FileStackUnmatchedBehavior = SettingsService.FileStackUnmatchedOther,
            FileStackCustomRules =
            [
                new FileStackCustomRule
                {
                    Id = "design",
                    Name = "Design",
                    Extensions = [".psd", ".fig"]
                }
            ],
            QuickCaptureItemPreviewLineCount = 3,
            QuickCaptureEditorEnterBehavior = SettingsService.EditorEnterBehaviorEnterSaves,
            TodoItemPreviewLineCount = 2,
            TodoEditorEnterBehavior = SettingsService.EditorEnterBehaviorEnterSaves,
            Widgets =
            [
                new WidgetConfig
                {
                    Id = "files",
                    Name = "Files",
                    WidgetKind = WidgetKind.File,
                    CompactWidth = 196,
                    CompactPlacement = new WidgetCompactPlacement
                    {
                        X = 80,
                        Y = 120,
                        PositionAnchor = "LeftTop"
                    },
                    Metadata = new Dictionary<string, string>
                    {
                        [WidgetCollapseBehaviorNames.MetadataKey] = "Smart",
                        [WidgetFileStackSettings.GroupByOverrideMetadataKey] =
                            SettingsService.FileStackGroupByCustom
                    }
                }
            ]
        };
        await File.WriteAllTextAsync(
            Path.Combine(sourceData, "settings.json"),
            JsonSerializer.Serialize(sourceSettings, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }));
        string sourceQuickCapture = Directory.CreateDirectory(
            Path.Combine(sourceData, "quick-capture")).FullName;
        string sourceAttachment = Path.Combine(
            sourceQuickCapture,
            "attachments",
            "note",
            "image.png");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceAttachment)!);
        await File.WriteAllBytesAsync(sourceAttachment, [1, 2, 3, 4]);
        var sourceStore = new QuickCaptureStore(sourceQuickCapture);
        await sourceStore.SaveAsync(new QuickCaptureStoreData
        {
            Items =
            [
                new QuickCaptureItem
                {
                    Id = "note",
                    Body = "Restored note",
                    ImagePath = sourceAttachment,
                    Attachments =
                    [
                        new TodoAttachment
                        {
                            Id = "image",
                            FilePath = sourceAttachment,
                            DisplayName = "image.png",
                            Type = "image",
                            StorageMode = TodoAttachment.ManagedStorageMode
                        }
                    ]
                }
            ]
        });
        string backupPath = await new DeskBoxDataBackupService(sourceRoot)
            .ExportBackupAsync(_exportRoot);

        string targetData = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(targetData, "settings.json"), "{\"language\":\"en-US\"}");
        var targetService = new DeskBoxDataBackupService(_appDataRoot);

        DeskBoxRestorePreparation preparation = await targetService.PrepareRestoreAsync(backupPath);
        // The settings flow confirms the restore after the dialog before
        // the relaunch that applies it.
        Assert.True(await targetService.ConfirmPendingFullRestoreAsync());
        DeskBoxRestoreApplyResult result = await targetService.ApplyPendingRestoreAsync();

        Assert.True(preparation.FileCount >= 3);
        Assert.Equal(2, preparation.BackupSchemaVersion);
        Assert.True(preparation.HasIntegrityManifest);
        Assert.True(result.HadPendingRestore);
        Assert.True(result.Succeeded, result.ErrorMessage);
        // The post-restore recovery pass keys off these: a full restore is
        // the only kind that re-registers startup and rebases profile-local
        // paths, and the manifest's source data path is its rebase anchor.
        Assert.Equal(DeskBoxRestoreApplyKind.Full, result.Kind);
        Assert.Equal(Path.GetFullPath(sourceData), result.SourceDataPath, ignoreCase: true);
        Assert.False(File.Exists(targetService.PendingRestoreMarkerPath));
        string restoredAttachment = Path.Combine(
            targetData,
            "quick-capture",
            "attachments",
            "note",
            "image.png");
        Assert.True(File.Exists(restoredAttachment));
        QuickCaptureStoreData restored = await new QuickCaptureStore(
            Path.Combine(targetData, "quick-capture")).LoadAsync();
        QuickCaptureItem restoredItem = Assert.Single(restored.Items);
        Assert.Equal(restoredAttachment, restoredItem.ImagePath, ignoreCase: true);
        Assert.Equal(
            restoredAttachment,
            Assert.Single(restoredItem.Attachments).FilePath,
            ignoreCase: true);
        AppSettings restoredSettings = JsonSerializer.Deserialize<AppSettings>(
            await File.ReadAllTextAsync(Path.Combine(targetData, "settings.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(
            SettingsService.WidgetCollapseBehaviorClick,
            restoredSettings.WidgetCollapseBehavior);
        Assert.Equal(
            SettingsService.WidgetCompactWidthModeIndependent,
            restoredSettings.WidgetCompactWidthMode);
        Assert.Equal(SettingsService.WidgetCompactContentModeSummary, restoredSettings.WidgetCompactContentMode);
        Assert.True(restoredSettings.FileStacksEnabled);
        Assert.Equal(SettingsService.FileStackUnmatchedOther, restoredSettings.FileStackUnmatchedBehavior);
        Assert.Equal("Design", Assert.Single(restoredSettings.FileStackCustomRules).Name);
        Assert.Equal(3, restoredSettings.QuickCaptureItemPreviewLineCount);
        Assert.Equal(2, restoredSettings.TodoItemPreviewLineCount);
        WidgetConfig restoredWidget = Assert.Single(restoredSettings.Widgets);
        Assert.Equal(196, restoredWidget.CompactWidth);
        Assert.Equal("LeftTop", restoredWidget.CompactPlacement?.PositionAnchor);
        Assert.Equal("Smart", restoredWidget.Metadata[WidgetCollapseBehaviorNames.MetadataKey]);
        Assert.Single(Directory.EnumerateFiles(
            targetService.PreRestoreBackupDirectory,
            "DeskBox-PreRestore-*.zip"));
        Assert.False(Directory.Exists(targetService.BackupSnapshotStagingDirectory));
    }

    [Fact]
    public async Task PrepareRestoreAsync_RejectsPathTraversalWithoutLeavingPendingRestore()
    {
        string archivePath = Path.Combine(_exportRoot, "unsafe.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.2.9\"}");
            WriteEntry(archive, "data/../outside.txt", "unsafe");
        }

        var service = new DeskBoxDataBackupService(_appDataRoot);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareRestoreAsync(archivePath));
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
        Assert.False(File.Exists(Path.Combine(_appDataRoot, "outside.txt")));
    }

    [Fact]
    public async Task PrepareRestoreAsync_RejectsInvalidCoreJson()
    {
        string archivePath = Path.Combine(_exportRoot, "invalid-json.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.2.9\"}");
            WriteEntry(archive, "data/settings.json", "{ invalid json");
        }

        var service = new DeskBoxDataBackupService(_appDataRoot);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareRestoreAsync(archivePath));
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
    }

    [Fact]
    public async Task PrepareRestoreAsync_AcceptsLegacySchemaOneBackupWithCoreSettings()
    {
        string archivePath = Path.Combine(_exportRoot, "legacy.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.2.9\"}");
            WriteEntry(archive, "data/settings.json", "{\"theme\":\"Dark\"}");
        }

        var service = new DeskBoxDataBackupService(_appDataRoot);

        DeskBoxRestorePreparation preparation = await service.PrepareRestoreAsync(archivePath);

        Assert.Equal(1, preparation.BackupSchemaVersion);
        Assert.False(preparation.HasIntegrityManifest);
        Assert.True(File.Exists(service.PendingRestoreMarkerPath));
        await service.CancelPendingRestoreAsync();
    }

    [Fact]
    public async Task PrepareRestoreAsync_AcceptsUnknownControlFieldsAndWritesCanonicalPendingMarker()
    {
        const string settingsJson = "{}";
        byte[] settingsBytes = System.Text.Encoding.UTF8.GetBytes(settingsJson);
        string settingsSha256 = Convert.ToHexString(SHA256.HashData(settingsBytes));
        string archivePath = Path.Combine(_exportRoot, "future-control-fields.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                $$"""
                {
                  "schemaVersion": 2,
                  "kind": "manual",
                  "createdAtUtc": "2026-07-01T00:00:00Z",
                  "appVersion": "1.2.9",
                  "files": [
                    {
                      "path": "settings.json",
                      "length": {{settingsBytes.Length}},
                      "sha256": "{{settingsSha256}}",
                      "futureFileField": { "ignored": true }
                    }
                  ],
                  "futureManifestField": true
                }
                """);
            WriteEntry(archive, "data/settings.json", settingsJson);
        }
        var service = new DeskBoxDataBackupService(_appDataRoot);

        DeskBoxRestorePreparation preparation = await service.PrepareRestoreAsync(archivePath);

        Assert.Equal(2, preparation.BackupSchemaVersion);
        Assert.True(preparation.HasIntegrityManifest);
        string markerJson = await File.ReadAllTextAsync(service.PendingRestoreMarkerPath);
        Assert.Contains("\n  \"stagingRoot\":", markerJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"StagingRoot\"", markerJson, StringComparison.Ordinal);
        using JsonDocument marker = JsonDocument.Parse(markerJson);
        Assert.Equal(
            new[]
            {
                "appVersion",
                "archivePath",
                "backupCreatedAtUtc",
                "preparedAtUtc",
                "stagingRoot"
            },
            marker.RootElement
                .EnumerateObject()
                .Select(property => property.Name)
                .Order(StringComparer.Ordinal));
        string stagingRoot = marker.RootElement.GetProperty("stagingRoot").GetString()!;
        Assert.True(Directory.Exists(stagingRoot));

        string trimmedMarker = markerJson.TrimEnd();
        string markerWithUnknownField =
            trimmedMarker[..^1] + ",\n  \"futureMarkerField\": true\n}";
        await File.WriteAllTextAsync(service.PendingRestoreMarkerPath, markerWithUnknownField);
        await service.CancelPendingRestoreAsync();

        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
        Assert.False(Directory.Exists(stagingRoot));
    }

    [Fact]
    public async Task PrepareRestoreAsync_RejectsPascalCaseControlManifestProperties()
    {
        string archivePath = Path.Combine(_exportRoot, "pascal-case-manifest.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"SchemaVersion\":1,\"Kind\":\"manual\",\"CreatedAtUtc\":\"2026-07-01T00:00:00Z\",\"AppVersion\":\"1.2.9\"}");
            WriteEntry(archive, "data/settings.json", "{}");
        }
        var service = new DeskBoxDataBackupService(_appDataRoot);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareRestoreAsync(archivePath));

        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
    }

    [Fact]
    public async Task PrepareRestoreAsync_PreservesCaseInsensitiveUserDataAndEnumCompatibility()
    {
        string archivePath = Path.Combine(_exportRoot, "mixed-case-user-data.zip");
        string sourceDataPath = Path.Combine(_tempRoot, "legacy-source", "data");
        string quickRelativePath = Path.Combine(
            "quick-capture",
            "attachments",
            "mixed-note",
            "image.png");
        string todoRelativePath = Path.Combine(
            "widgets",
            "todo-widget",
            "attachments",
            "mixed-task",
            "spec.pdf");
        string sourceQuickAttachment = Path.Combine(sourceDataPath, quickRelativePath);
        string sourceTodoAttachment = Path.Combine(sourceDataPath, todoRelativePath);
        string sourceQuickAttachmentJson = JsonSerializer.Serialize(sourceQuickAttachment);
        string sourceTodoAttachmentJson = JsonSerializer.Serialize(sourceTodoAttachment);
        string manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            kind = "manual",
            createdAtUtc = DateTimeOffset.Parse("2026-07-01T00:00:00Z"),
            appVersion = "1.2.9",
            sourceDataPath
        });
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "manifest.json", manifestJson);
            WriteEntry(
                archive,
                "data/settings.json",
                """
                {
                  "LANGUAGE": "zh-CN",
                  "WIDGETS": [
                    {
                      "ID": "mixed-files",
                      "WIDGETKIND": "File",
                      "VIEWMODE": "List",
                      "SORTMODE": 3,
                      "FUTUREWIDGETFIELD": true
                    }
                  ],
                  "FUTUREROOTFIELD": true
                }
                """);
            WriteEntry(
                archive,
                "data/quick-capture/quick-capture.json",
                $$"""
                {
                  "VERSION": 4,
                  "CURRENTVIEW": "Pinned",
                  "ITEMS": [
                    {
                      "ID": "mixed-note",
                      "TYPE": "Link",
                      "APPEARANCEPRESET": 1,
                      "SOURCEKIND": "Clipboard",
                      "ATTACHMENTS": [
                        {
                          "FILEPATH": {{sourceQuickAttachmentJson}},
                          "STORAGEMODE": "managed",
                          "FUTUREATTACHMENTFIELD": true
                        }
                      ],
                      "FUTUREITEMFIELD": "ignored"
                    }
                  ],
                  "FUTUREROOTFIELD": true
                }
                """);
            WriteEntry(
                archive,
                "data/widgets/todo-widget/todo.json",
                $$"""
                {
                  "VERSION": 3,
                  "ITEMS": [
                    {
                      "ID": "mixed-task",
                      "TEXT": "Mixed case task",
                      "ATTACHMENTS": [
                        {
                          "FILEPATH": {{sourceTodoAttachmentJson}},
                          "STORAGEMODE": "managed",
                          "FUTUREATTACHMENTFIELD": true
                        }
                      ],
                      "FUTUREITEMFIELD": "ignored"
                    }
                  ],
                  "FUTUREROOTFIELD": true
                }
                """);
            WriteEntry(
                archive,
                "data/quick-capture/attachments/mixed-note/image.png",
                "quick attachment");
            WriteEntry(
                archive,
                "data/widgets/todo-widget/attachments/mixed-task/spec.pdf",
                "todo attachment");
        }
        var service = new DeskBoxDataBackupService(_appDataRoot);

        DeskBoxRestorePreparation preparation = await service.PrepareRestoreAsync(archivePath);

        Assert.Equal(1, preparation.BackupSchemaVersion);
        using JsonDocument marker = JsonDocument.Parse(
            await File.ReadAllTextAsync(service.PendingRestoreMarkerPath));
        string stagingRoot = marker.RootElement.GetProperty("stagingRoot").GetString()!;
        string stagedData = Path.Combine(stagingRoot, "data");
        using JsonDocument quick = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(stagedData, "quick-capture", "quick-capture.json")));
        JsonElement quickItem = Assert.Single(
            quick.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("Pinned", quick.RootElement.GetProperty("currentView").GetString());
        Assert.Equal("Link", quickItem.GetProperty("type").GetString());
        Assert.Equal("Paper", quickItem.GetProperty("appearancePreset").GetString());
        Assert.Equal("Clipboard", quickItem.GetProperty("sourceKind").GetString());
        Assert.False(quick.RootElement.TryGetProperty("CURRENTVIEW", out _));
        Assert.False(quick.RootElement.TryGetProperty("FUTUREROOTFIELD", out _));
        Assert.Equal(
            Path.Combine(service.DataDirectory, quickRelativePath),
            Assert.Single(quickItem.GetProperty("attachments").EnumerateArray())
                .GetProperty("filePath")
                .GetString(),
            ignoreCase: true);

        using JsonDocument todo = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(stagedData, "widgets", "todo-widget", "todo.json")));
        JsonElement todoItem = Assert.Single(todo.RootElement.GetProperty("items").EnumerateArray());
        Assert.False(todo.RootElement.TryGetProperty("ITEMS", out _));
        Assert.False(todo.RootElement.TryGetProperty("FUTUREROOTFIELD", out _));
        Assert.Equal(
            Path.Combine(service.DataDirectory, todoRelativePath),
            Assert.Single(todoItem.GetProperty("attachments").EnumerateArray())
                .GetProperty("filePath")
                .GetString(),
            ignoreCase: true);
        Assert.Contains(
            "\"LANGUAGE\"",
            await File.ReadAllTextAsync(Path.Combine(stagedData, "settings.json")),
            StringComparison.Ordinal);

        await service.CancelPendingRestoreAsync();
    }

    [Fact]
    public async Task PrepareRestoreAsync_AllowsBackupFromNewerDeskBoxVersion_WithWarningFlag()
    {
        // The schema version is the compatibility gate, not the app version:
        // a staggered rollout would otherwise strand every device that has
        // not updated yet. The preparation flags the newer version so the
        // confirm dialog can warn.
        string archivePath = Path.Combine(_exportRoot, "newer-version.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"99.0.0\"}");
            WriteEntry(archive, "data/settings.json", "{}");
        }

        var service = new DeskBoxDataBackupService(_appDataRoot);

        DeskBoxRestorePreparation preparation = await service.PrepareRestoreAsync(archivePath);
        Assert.True(preparation.IsFromNewerAppVersion);
        Assert.True(File.Exists(service.PendingRestoreMarkerPath));

        await service.CancelPendingRestoreAsync();
    }

    [Fact]
    public async Task PrepareRestoreAsync_RejectsLegacyBackupWithoutSettings()
    {
        string archivePath = Path.Combine(_exportRoot, "missing-settings.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.2.9\"}");
            WriteEntry(archive, "data/other.json", "{}");
        }

        var service = new DeskBoxDataBackupService(_appDataRoot);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareRestoreAsync(archivePath));
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
    }

    [Fact]
    public async Task PrepareRestoreAsync_AcceptsPreRestoreBackupWithoutSettings()
    {
        // A pre-restore safety archive can legitimately lack settings.json —
        // it captured whatever survived on a device that lost it. Refusing
        // to restore it would strand the very data it exists to protect.
        string archivePath = Path.Combine(_exportRoot, "pre-restore-no-settings.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"pre-restore\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.2.9\"}");
            WriteEntry(archive, "data/surviving-note.txt", "data that outlived settings");
        }

        var service = new DeskBoxDataBackupService(_appDataRoot);

        DeskBoxRestorePreparation preparation = await service.PrepareRestoreAsync(archivePath);

        Assert.True(File.Exists(service.PendingRestoreMarkerPath));

        Assert.True(await service.ConfirmPendingFullRestoreAsync());
        DeskBoxRestoreApplyResult applied = await service.ApplyPendingRestoreAsync();
        Assert.True(applied.Succeeded);
        Assert.True(File.Exists(Path.Combine(_appDataRoot, "data", "surviving-note.txt")));
    }

    [Fact]
    public async Task ApplyPendingRestoreAsync_SkipsSafetyNetWhenOnlyExcludedFilesRemain()
    {
        // device.id and sync/ are filtered out of backups, so a data
        // directory holding only them must not trigger a pre-restore
        // archive — the filtered snapshot would be empty and its
        // validation would fail the very restore it protects.
        string sourceRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "restore-source")).FullName;
        string sourceData = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceData, "settings.json"), "{\"theme\":\"Dark\"}");
        string archivePath = await new DeskBoxDataBackupService(sourceRoot).ExportBackupAsync(_exportRoot);

        string currentData = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(currentData, "device.id"), "device-id");
        Directory.CreateDirectory(Path.Combine(currentData, "sync"));
        await File.WriteAllTextAsync(Path.Combine(currentData, "sync", "state.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        await service.PrepareRestoreAsync(archivePath);
        Assert.True(await service.ConfirmPendingFullRestoreAsync());

        DeskBoxRestoreApplyResult result = await service.ApplyPendingRestoreAsync();

        Assert.True(result.Succeeded);
        Assert.False(
            Directory.Exists(service.PreRestoreBackupDirectory) &&
            Directory.EnumerateFiles(service.PreRestoreBackupDirectory, "*.zip").Any(),
            "no safety archive when nothing back-uppable exists");
        Assert.Contains("Dark", await File.ReadAllTextAsync(Path.Combine(currentData, "settings.json")));
    }

    [Fact]
    public async Task ScopedRestore_RepeatedFailuresKeepOriginalSafetyBackup()
    {
        // A scoped restore retries on every launch — but only
        // MaxScopedRestoreApplyAttempts times. While it retries, each
        // attempt must reuse the FIRST pre-restore snapshot — the only
        // one holding pre-restore data — instead of stacking
        // post-restore archives that eventually prune the original away.
        string dataDir = Directory.CreateDirectory(
            Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(dataDir, "settings.json"),
            """{"language":"xx-ORIGINAL","widgetOpacity":0.9}""");

        // A layout stamped by a newer schema makes the style apply throw
        // AFTER the safety net — every attempt fails deterministically.
        var slice = new WidgetLayoutSettingsSlice
        {
            Widgets = [new WidgetConfig { Id = "w1", WidgetKind = WidgetKind.Todo }]
        };
        await File.WriteAllTextAsync(
            Path.Combine(dataDir, "widget-layout.json"),
            JsonSerializer.Serialize(
                new WidgetLayoutDocument { SchemaVersion = 99, Layout = slice },
                WidgetLayoutJsonContext.Default.WidgetLayoutDocument));

        var cloudSettings = new AppSettings { WidgetOpacity = 0.42 };
        string backupPath = await new DeskBoxDataBackupService(_appDataRoot)
            .ExportScopedBackupAsync(
                _exportRoot,
                CloudBackupDomain.WidgetStyle,
                _ => Task.FromResult<byte[]?>(
                    WidgetStyleBackupProjection.Serialize(cloudSettings)));

        var service = new DeskBoxDataBackupService(_appDataRoot);
        await service.PrepareScopedRestoreAsync(
            backupPath, CloudBackupDomain.WidgetStyle);
        Assert.True(await service.SetPendingRestoreItemReplaceModeAsync(false));

        // Attempts below the cap keep the marker (with a bumped counter)
        // so the next launch retries.
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            DeskBoxRestoreApplyResult result = await service.ApplyPendingRestoreAsync();
            Assert.False(result.Succeeded, $"attempt {attempt} should keep failing");
            Assert.DoesNotContain("abandoned", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(service.PendingRestoreMarkerPath));
            using JsonDocument marker = JsonDocument.Parse(
                await File.ReadAllTextAsync(service.PendingRestoreMarkerPath));
            Assert.Equal(
                attempt,
                marker.RootElement.GetProperty("applyAttemptCount").GetInt32());
        }

        // The third failed apply gives up: marker and staging are
        // cleared so a deterministically broken archive cannot block
        // scheduled uploads forever.
        string stagingRoot;
        using (JsonDocument marker = JsonDocument.Parse(
            await File.ReadAllTextAsync(service.PendingRestoreMarkerPath)))
        {
            stagingRoot = marker.RootElement.GetProperty("stagingRoot").GetString()!;
        }

        DeskBoxRestoreApplyResult abandoned = await service.ApplyPendingRestoreAsync();

        Assert.True(abandoned.HadPendingRestore);
        Assert.False(abandoned.Succeeded);
        Assert.Contains("abandoned", abandoned.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
        Assert.False(Directory.Exists(stagingRoot));

        // The pre-restore safety net survives the whole retry cycle:
        // exactly one archive, holding the ORIGINAL pre-restore state.
        string archive = Assert.Single(
            Directory.GetFiles(service.PreRestoreBackupDirectory, "DeskBox-PreRestore-*.zip"));

        using var zip = new ZipArchive(File.OpenRead(archive), ZipArchiveMode.Read);
        ZipArchiveEntry? settingsEntry = zip.GetEntry("data/settings.json");
        Assert.NotNull(settingsEntry);
        using var reader = new StreamReader(settingsEntry!.Open());
        string archivedSettings = await reader.ReadToEndAsync();
        Assert.Contains("xx-ORIGINAL", archivedSettings);
    }

    [Fact]
    public async Task PrepareRestoreAsync_RejectsTamperedSchemaTwoFile()
    {
        string dataDirectory = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "settings.json"), "{}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        string archivePath = await service.ExportBackupAsync(_exportRoot);

        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry settingsEntry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry("data/settings.json"));
            settingsEntry.Delete();
            WriteEntry(archive, "data/settings.json", "{\"theme\":\"Dark\"}");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareRestoreAsync(archivePath));
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
    }

    [Fact]
    public async Task ApplyPendingRestoreAsync_FailureClearsPendingRestoreAndPreservesCurrentData()
    {
        string sourceRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "failed-restore-source")).FullName;
        string sourceData = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceData, "settings.json"), "{\"theme\":\"Dark\"}");
        string archivePath = await new DeskBoxDataBackupService(sourceRoot).ExportBackupAsync(_exportRoot);

        string currentData = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        string currentSettingsPath = Path.Combine(currentData, "settings.json");
        await File.WriteAllTextAsync(currentSettingsPath, "{\"theme\":\"Light\"}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        await service.PrepareRestoreAsync(archivePath);
        Assert.True(await service.ConfirmPendingFullRestoreAsync());
        using JsonDocument marker = JsonDocument.Parse(await File.ReadAllTextAsync(service.PendingRestoreMarkerPath));
        string stagingRoot = marker.RootElement.GetProperty("stagingRoot").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(stagingRoot, "data", "settings.json"), "{ invalid json");

        DeskBoxRestoreApplyResult result = await service.ApplyPendingRestoreAsync();

        Assert.True(result.HadPendingRestore);
        Assert.False(result.Succeeded);
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
        Assert.Contains("Light", await File.ReadAllTextAsync(currentSettingsPath));
    }

    [Fact]
    public async Task ApplyPendingRestoreAsync_UnconfirmedFullRestore_IsDiscardedAndKeepsCurrentData()
    {
        // The pending marker is written BEFORE the confirmation dialog opens.
        // A crash, hidden settings window, or exit while that dialog is up
        // must never let the next launch swap the whole data directory.
        string sourceRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "unconfirmed-source")).FullName;
        string sourceData = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceData, "settings.json"), "{\"theme\":\"Dark\"}");
        string archivePath = await new DeskBoxDataBackupService(sourceRoot).ExportBackupAsync(_exportRoot);

        string currentData = Directory.CreateDirectory(Path.Combine(_appDataRoot, "data")).FullName;
        string currentSettingsPath = Path.Combine(currentData, "settings.json");
        await File.WriteAllTextAsync(currentSettingsPath, "{\"theme\":\"Light\"}");
        var service = new DeskBoxDataBackupService(_appDataRoot);
        await service.PrepareRestoreAsync(archivePath);
        Assert.True(File.Exists(service.PendingRestoreMarkerPath));

        // No ConfirmPendingFullRestoreAsync(): simulates the dialog never
        // being answered. A marker written by an older version is
        // byte-identical here (the field is omitted while false), so this
        // also covers legacy markers.
        DeskBoxRestoreApplyResult result = await service.ApplyPendingRestoreAsync();

        Assert.Equal(DeskBoxRestoreApplyResult.NoPendingRestore, result);
        Assert.False(File.Exists(service.PendingRestoreMarkerPath));
        Assert.Contains("Light", await File.ReadAllTextAsync(currentSettingsPath));
    }

    [Fact]
    public async Task CrossProfileRestore_RebasesGlanceLocalPathsAndValidatesClipboardAndGlanceJson()
    {
        string aliceProfile = Path.Combine(_tempRoot, "Users", "alice");
        string bobProfile = Path.Combine(_tempRoot, "Users", "bob");
        string sourceRoot = Directory.CreateDirectory(
            Path.Combine(aliceProfile, "AppData", "Local", "DeskBox")).FullName;
        string targetRoot = Directory.CreateDirectory(
            Path.Combine(bobProfile, "AppData", "Local", "DeskBox")).FullName;

        string sourceData = Directory.CreateDirectory(Path.Combine(sourceRoot, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceData, "settings.json"), "{}");

        string sourceClipboardDir = Directory.CreateDirectory(Path.Combine(sourceData, "clipboard")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(sourceClipboardDir, "clipboard.json"),
            "{\"version\":1,\"items\":[],\"observedApps\":[]}");

        string sourceGlanceDir = Directory.CreateDirectory(Path.Combine(sourceData, "glance", "widgets")).FullName;
        var sourceGlance = new GlanceWidgetData
        {
            BackgroundSource = GlanceBackgroundSource.LocalFolder,
            LocalFolderPath = Path.Combine(aliceProfile, "Pictures", "Wallpapers"),
            LocalImagePaths =
            [
                Path.Combine(aliceProfile, "Pictures", "shot-1.jpg"),
                @"D:\SharedWallpapers\keep.jpg"
            ]
        };
        await File.WriteAllTextAsync(
            Path.Combine(sourceGlanceDir, "g1.json"),
            JsonSerializer.Serialize(sourceGlance, GlancePreferencesJsonContext.Default.Preferences));

        string exportDir = Directory.CreateDirectory(Path.Combine(_exportRoot, "glance-cross-profile")).FullName;
        string validArchive = await new DeskBoxDataBackupService(sourceRoot).ExportBackupAsync(exportDir);

        var targetService = new DeskBoxDataBackupService(targetRoot);
        await targetService.PrepareRestoreAsync(validArchive);
        Assert.True(await targetService.ConfirmPendingFullRestoreAsync());
        DeskBoxRestoreApplyResult applyResult = await targetService.ApplyPendingRestoreAsync();
        Assert.True(applyResult.Succeeded, applyResult.ErrorMessage);

        GlanceWidgetData? restoredGlance = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(Path.Combine(targetService.DataDirectory, "glance", "widgets", "g1.json")),
            GlancePreferencesJsonContext.Default.Preferences);
        Assert.NotNull(restoredGlance);
        Assert.Equal(Path.Combine(bobProfile, "Pictures", "Wallpapers"), restoredGlance!.LocalFolderPath);
        Assert.Equal(
            [Path.Combine(bobProfile, "Pictures", "shot-1.jpg"), @"D:\SharedWallpapers\keep.jpg"],
            restoredGlance.LocalImagePaths);

        // Corrupt data/clipboard/clipboard.json and corrupt data/glance/widgets/g1.json must be rejected
        // during PrepareRestoreAsync / ValidateRestoreData before overwriting live data.
        string guardTargetRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "guard-target")).FullName;
        string guardLiveData = Directory.CreateDirectory(Path.Combine(guardTargetRoot, "data")).FullName;
        string guardLiveSettingsPath = Path.Combine(guardLiveData, "settings.json");
        await File.WriteAllTextAsync(guardLiveSettingsPath, "{\"language\":\"zh-TW\"}");
        var guardService = new DeskBoxDataBackupService(guardTargetRoot);

        string corruptClipArchive = Path.Combine(_exportRoot, "corrupt-clip.zip");
        using (ZipArchive archive = ZipFile.Open(corruptClipArchive, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.6.0\"}");
            WriteEntry(archive, "data/settings.json", "{}");
            WriteEntry(archive, "data/clipboard/clipboard.json", "{ invalid clipboard json");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => guardService.PrepareRestoreAsync(corruptClipArchive));
        Assert.False(File.Exists(guardService.PendingRestoreMarkerPath));
        Assert.Contains("zh-TW", await File.ReadAllTextAsync(guardLiveSettingsPath), StringComparison.Ordinal);

        string corruptGlanceArchive = Path.Combine(_exportRoot, "corrupt-glance.zip");
        using (ZipArchive archive = ZipFile.Open(corruptGlanceArchive, ZipArchiveMode.Create))
        {
            WriteEntry(
                archive,
                "manifest.json",
                "{\"schemaVersion\":1,\"kind\":\"manual\",\"createdAtUtc\":\"2026-07-01T00:00:00Z\",\"appVersion\":\"1.6.0\"}");
            WriteEntry(archive, "data/settings.json", "{}");
            WriteEntry(archive, "data/glance/widgets/g1.json", "{ invalid glance json");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => guardService.PrepareRestoreAsync(corruptGlanceArchive));
        Assert.False(File.Exists(guardService.PendingRestoreMarkerPath));
        Assert.Contains("zh-TW", await File.ReadAllTextAsync(guardLiveSettingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LyricsCacheStore_PersistsNonZeroUserOffsetOutsideLruEviction()
    {
        string lyricsRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "lyrics-offset-lru")).FullName;
        string tempCacheDir = Path.Combine(lyricsRoot, "cache", "lyrics");
        var store = new LyricsCacheStore(tempCacheDir);

        await store.PutAsync(new CachedLyricsEntry
        {
            CacheKey = "track-1",
            Status = CachedLyricsStatus.Synced,
            SyncedLyrics = "[00:01.00] Opening verse",
            DurationSeconds = 215,
            UserOffsetMs = 0
        });

        int appliedOffset = await store.UpdateUserOffsetAsync("track-1", deltaMs: 450);
        Assert.Equal(450, appliedOffset);

        string track1CacheFile = Path.Combine(tempCacheDir, "track-1.json");
        Assert.True(File.Exists(track1CacheFile));
        File.SetLastWriteTimeUtc(track1CacheFile, DateTime.UtcNow.AddMinutes(-10));

        for (int i = 2; i <= 208; i++)
        {
            await store.PutAsync(new CachedLyricsEntry
            {
                CacheKey = $"track-{i}",
                Status = CachedLyricsStatus.Synced,
                SyncedLyrics = $"[00:01.00] Track {i}",
                DurationSeconds = 180,
                UserOffsetMs = 0
            });
        }

        store.PruneDiskCacheIfNeeded();

        Assert.False(File.Exists(track1CacheFile));
        Assert.True(File.Exists(store.OffsetsFilePath));
        Assert.Equal(LyricsCacheStore.OffsetsFileName, Path.GetFileName(store.OffsetsFilePath));

        var coldStore = new LyricsCacheStore(tempCacheDir);
        Assert.Equal(450, await coldStore.GetSavedUserOffsetMsAsync("track-1"));

        await coldStore.PutAsync(new CachedLyricsEntry
        {
            CacheKey = "track-1",
            Status = CachedLyricsStatus.Synced,
            SyncedLyrics = "[00:01.00] Re-cached verse",
            DurationSeconds = 215,
            UserOffsetMs = 0
        });

        CachedLyricsEntry? hydrated = await coldStore.TryGetValidAsync("track-1");
        Assert.NotNull(hydrated);
        Assert.Equal(450, hydrated!.UserOffsetMs);
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static async Task<string> WaitForStagedFileAsync(
        string stagingDirectory,
        string relativePath)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!timeout.IsCancellationRequested)
        {
            if (Directory.Exists(stagingDirectory))
            {
                string? stagedFile = Directory
                    .EnumerateDirectories(stagingDirectory)
                    .Select(snapshotRoot => Path.Combine(snapshotRoot, relativePath))
                    .FirstOrDefault(File.Exists);
                if (stagedFile is not null)
                {
                    return stagedFile;
                }
            }

            await Task.Delay(10, timeout.Token);
        }

        throw new TimeoutException($"Timed out waiting for staged file '{relativePath}'.");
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
        catch
        {
        }
    }
}
