using System.Diagnostics;
using System.Text.Json.Serialization.Metadata;
using DeskBox.Services.Backup;
using DeskBox.FileSafety;
using DeskBox.Platform;
using DeskBox.Services.Distribution;

namespace DeskBox.Services;

public sealed partial class DeskBoxDataBackupService
{
    // The preflight and the staging copy must accept the same independent
    // stores. A valid backup is promoted only in the private staging tree.
    internal static void CheckFeatureDocuments(string data, bool repairStage)
    {
        Check(Path.Combine(data, "quick-capture", "quick-capture.json"), s_quickCaptureDataJsonContext.StoreData);
        Check(Path.Combine(data, "desktop-organization-history.json"), DesktopOrganizationHistoryJsonContext.Default.DesktopOrganizationHistoryData);
        Check(Path.Combine(data, "clipboard", "clipboard.json"), ClipboardJsonContext.Default.ClipboardStoreDocument);
        Check(Path.Combine(data, "glance", "glance.json"), GlancePreferencesJsonContext.Default.Preferences);
        string glance = Path.Combine(data, "glance", "widgets");
        if (Directory.Exists(glance))
        {
            foreach (var path in Directory.EnumerateFiles(glance, "*.json*").ToArray())
            {
                if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    Check(path, GlancePreferencesJsonContext.Default.Preferences);
                else if (path.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase) && !File.Exists(path[..^4]))
                    Check(path[..^4], GlancePreferencesJsonContext.Default.Preferences);
            }
        }

        string widgets = Path.Combine(data, "widgets");
        if (Directory.Exists(widgets))
            foreach (var folder in Directory.EnumerateDirectories(widgets))
                Check(Path.Combine(folder, "todo.json"), s_todoDataJsonContext.StoreData);

        void Check<T>(string path, JsonTypeInfo<T> json)
        {
            string backup = path + ".bak";
            if (File.Exists(path))
            {
                try { ValidateJsonFileIfPresent(path, json); return; }
                catch (InvalidDataException) when (File.Exists(backup)) { }
            }
            if (!File.Exists(backup)) return;
            ProfileCompatibility.Check(backup, GetMaxCurrentSchemaVersion(typeof(T)), Path.GetFileName(path));
            ValidateJsonFileIfPresent(backup, json);
            if (repairStage) StoreProfileUpgrade.PromoteStagedBackup(path);
        }
    }

    // Only startup is quiescent under ProfileSession's exclusive leases.
    // Live manual, automatic and cloud exports retain their staging and pins.
    internal async Task<string?> CreateUpgradeCheckpointAsync(UpgradeFileDigests? cache = null,
        CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        await DesktopOrganizationTransaction.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var writer = SettingsService.FileWriteLockFor(DataDirectory);
            await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await CaptureUpgradeAsync(cache, cancellationToken, progress).ConfigureAwait(false); }
            finally { writer.Release(); }
        }
        finally { DesktopOrganizationTransaction.OperationGate.Release(); }
    }

    private async Task<string?> CaptureUpgradeAsync(UpgradeFileDigests? cache,
        CancellationToken cancellation, Action<string>? progress)
    {
        var timer = Stopwatch.StartNew();
        string data = StoreMigrationPaths.Physical(DataDirectory);
        ManagedPath.CheckTree(data);
        if (ManagedPath.Attributes(data) == null) return null;
        using var dataLease = UpgradeCheckpointFileOps.PinDirectory(data);
        static bool Include(string name) => ShouldIncludeInBackup(name, backupKind: "pre-restore");
        var inputs = new UpgradeCheckpointSource(data, Include, cancellation);
        ProfileCompatibility.RequireSupported(data);
        if (inputs.Files.Length == 0 && !StoreProfileUpgrade.HasProfileFiles(data)) return null;
        if (inputs.NeedsRaw || inputs.Files.Length == 0 || inputs.Files.Length > MaxRestoreFileCount ||
            inputs.Bytes > MaxRestoreTotalSizeBytes || inputs.Files.Any(x => x.Length > MaxRestoreFileSizeBytes))
            return PreserveRaw("sidecar or restore limit");

        try
        {
            ValidateRestoreData(data, requireSettings: false);
            ValidateJsonFileIfPresent(Path.Combine(data, "glance", "glance.json"),
                GlancePreferencesJsonContext.Default.Preferences);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            // A damaged original must be preserved before a loader can repair
            // it. Never turn I/O errors or a failed ZIP check into success.
            return PreserveRaw("unreadable source document");
        }

        inputs.CompleteSettings(cancellation);
        if (inputs.Bytes > MaxRestoreTotalSizeBytes || inputs.Files.Any(x => x.ArchiveLength > MaxRestoreFileSizeBytes))
            return PreserveRaw("completed settings exceed restore limit");
        if (await ExceedsManifestLimitAsync(inputs.Files, cancellation).ConfigureAwait(false))
            return PreserveRaw("manifest exceeds the restore limit");

        string directory = StoreMigrationPaths.Physical(PreRestoreBackupDirectory);
        ManagedPath.CheckTree(directory);
        Directory.CreateDirectory(directory);
        using var outputLease = UpgradeCheckpointFileOps.PinDirectory(directory);
        string path = GetAvailableArchivePath(directory,
            FormattableString.Invariant($"DeskBox-PreRestore-{DateTime.Now:yyyyMMdd-HHmmss}-upgrade.zip"));
        long preparationMs = timer.ElapsedMilliseconds;
        progress?.Invoke("planned");

        Task WriteManifest(Stream destination)
        {
            var files = inputs.Files.Select(item => new DeskBoxBackupFileManifest(
                item.Name, item.ArchiveLength, Convert.ToHexString(item.ArchiveDigest))).ToArray();
            return WriteBackupManifestAsync(destination, "pre-restore", files, cancellation);
        }

        if (!await UpgradeCheckpointWriter.WriteAsync(inputs, path, Include, WriteManifest, MaxManifestBytes,
                cache, cancellation, progress).ConfigureAwait(false))
            return PreserveRaw("manifest exceeds the restore limit");

        // Retention enumerates the logical path, including on machines with
        // a Windows-redirected LocalAppData. Pin the same spelling there.
        PrunePreRestoreBackups(Path.Combine(PreRestoreBackupDirectory, Path.GetFileName(path)));
        App.Log($"[UpgradeCheckpoint] planMs={preparationMs} totalMs={timer.ElapsedMilliseconds}");
        App.Log($"[Profile] Upgrade checkpoint ready: {path}");
        return path;

        string PreserveRaw(string reason)
        {
            cancellation.ThrowIfCancellationRequested();
            string rescue = UpgradeCheckpointFileOps.PreserveRaw(data, _recoveryRootPath, cancellation);
            App.Log($"[Profile] Preserved unnormalized profile at {rescue} ({reason}).");
            return rescue;
        }
    }

    // Do not write gigabytes only to discover that a v2 reader cannot open
    // the manifest. Only size borderline inventories, using the same JSON
    // contract and its escaping. The real header (including DPAPI approval)
    // is still checked independently at commit.
    private static async Task<bool> ExceedsManifestLimitAsync(UpgradeCheckpointSource.Item[] items,
        CancellationToken cancellation)
    {
        const int hexLength = 64;
        if (items.Sum(x => x.Name.Length + (long)hexLength) > MaxManifestBytes) return true;
        if (items.Sum(x => x.Name.Length * 6L + 192) < MaxManifestBytes - 32 * 1024) return false;
        string placeholder = new('0', hexLength);
        var files = items.Select(x => new DeskBoxBackupFileManifest(x.Name, x.ArchiveLength, placeholder)).ToArray();
        var estimate = new DeskBoxBackupManifest(BackupSchemaVersion, "pre-restore", default, "", "", files);
        using var output = new MemoryStream();
        await SerializeBackupManifestAsync(output, estimate, cancellation).ConfigureAwait(false);
        return output.Length > MaxManifestBytes;
    }
}
