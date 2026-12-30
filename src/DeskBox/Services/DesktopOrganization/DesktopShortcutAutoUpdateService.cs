using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.DragDrop;

namespace DeskBox.Services.DesktopOrganization;

public enum ShortcutMatchTier
{
    ExactTarget = 1,
    VersionedTarget = 2
}

public sealed record ShortcutMetadataSnapshot(
    bool IsInternetShortcut,
    string TargetOrUrl,
    string Arguments,
    bool TargetIsDirectory,
    bool TargetExists);

public sealed record MatchedWidgetShortcut(
    WidgetConfig Widget,
    string ShortcutPath,
    ShortcutMatchTier MatchTier);

public sealed record DesktopShortcutAutoUpdateResult(
    OrganizationHistoryEntry History,
    string DesktopShortcutPath,
    string ShortcutDisplayName,
    DesktopOrganizationSourceScope SourceScope,
    IReadOnlyList<MatchedWidgetShortcut> UpdatedShortcuts,
    bool DesktopSourceRemoved,
    bool RequiresPublicDesktopCleanup);

internal sealed class ShortcutAutoUpdateUndoManifest
{
    public string EntryId { get; set; } = string.Empty;

    public string DesktopShortcutPath { get; set; } = string.Empty;

    public string DesktopBackupFileName { get; set; } = string.Empty;

    public DesktopOrganizationSourceScope SourceScope { get; set; }

    public bool DesktopWasRemoved { get; set; }
    public FileService.FileTransferSourceIdentity? SourceReceipt { get; set; }
    public FileService.FileTransferSourceIdentity? RestoredDesktopReceipt { get; set; }
    public bool CleanupStarted { get; set; }

    public List<ShortcutAutoUpdateUndoTargetEntry> Targets { get; set; } = [];
}

internal sealed class ShortcutAutoUpdateUndoTargetEntry
{
    public string WidgetId { get; set; } = string.Empty;

    public string WidgetName { get; set; } = string.Empty;

    public string WidgetShortcutPath { get; set; } = string.Empty;

    public string BackupFileName { get; set; } = string.Empty;
    public FileService.FileTransferSourceIdentity? AppliedReceipt { get; set; }
    public FileService.FileTransferSourceIdentity? RestoredReceipt { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(
    typeof(ShortcutAutoUpdateUndoManifest),
    TypeInfoPropertyName = "UndoManifest")]
internal sealed partial class DesktopShortcutAutoUpdateJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Matches residual desktop shortcuts created by application updates against
/// shortcuts already organized inside DeskBox file widgets, updates matched
/// widget shortcuts in-place without disturbing user-placed multi-widget
/// copies, removes the desktop residual, and supports full reversible undo.
/// </summary>
public sealed partial class DesktopShortcutAutoUpdateService
{
    internal const int ManagedWidgetMaxScanDepth = 4;
    internal const int ExternalWidgetMaxScanDepth = 2;
    private const string UndoManifestFileName = "manifest.json";

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex WhitespaceCollapseRegex();

    [GeneratedRegex(
        @"^\s*--processStart\s+(?:""(?<exe>[^""]+)""|(?<exe>\S+))(?:\s+--process-start-args\s+(?:""(?<args>[^""]*)""|(?<args>\S+)))?(?<tail>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex SquirrelProcessStartRegex();

    [GeneratedRegex(
        @"^(?:app-|v)?\d+(?:[._-]\d+)+(?:-[A-Za-z0-9._-]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex PureVersionSegmentRegex();

    [GeneratedRegex(
        @"\s+v?\d+(?:\.\d+)+(?:-[A-Za-z0-9._-]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex TrailingVersionSuffixRegex();

    private readonly SettingsService _settingsService;
    private readonly DesktopAutoOrganizationSuppressionRegistry _suppressions;
    private readonly string _backupRootDirectory;
    private readonly Func<string, ShortcutMetadataSnapshot?> _metadataReader;

    internal DesktopShortcutAutoUpdateService(
        SettingsService settingsService,
        DesktopAutoOrganizationSuppressionRegistry suppressions,
        string? backupRootDirectory = null,
        Func<string, ShortcutMetadataSnapshot?>? metadataReader = null)
    {
        _settingsService = settingsService;
        _suppressions = suppressions;
        _backupRootDirectory = backupRootDirectory ?? Path.Combine(
            DeskBoxDataPathService.Current.DataDirectory,
            "shortcut-update-backups");
        _metadataReader = metadataReader ?? ReadDefaultShortcutMetadata;
    }

    public static bool IsCandidateShortcutExtension(string? path) =>
        ShortcutHelper.IsShortcutPath(path);

    public IReadOnlyList<MatchedWidgetShortcut> FindMatchingWidgetShortcuts(
        string desktopShortcutPath,
        IReadOnlyList<WidgetConfig> widgets,
        IReadOnlySet<string> deletedWidgetIds,
        IReadOnlySet<string>? excludedDesktopDirectories = null,
        bool? isPackagedStoreOverride = null)
    {
        if (string.IsNullOrWhiteSpace(desktopShortcutPath) ||
            !IsCandidateShortcutExtension(desktopShortcutPath) ||
            !File.Exists(desktopShortcutPath) ||
            ManagedStorageDesktopShortcutService.IsManagedStorageShortcutFile(desktopShortcutPath))
        {
            return [];
        }

        string fullDesktopShortcutPath;
        try
        {
            fullDesktopShortcutPath = Path.GetFullPath(desktopShortcutPath);
        }
        catch
        {
            return [];
        }

        NormalizedShortcutDescriptor? desktopDescriptor =
            TryBuildDescriptor(fullDesktopShortcutPath, stripDesktopCopySuffix: true);
        if (desktopDescriptor is null)
        {
            return [];
        }

        var matches = new List<MatchedWidgetShortcut>();
        var seenWidgetShortcutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (WidgetConfig widget in widgets)
        {
            if (widget.WidgetKind != WidgetKind.File ||
                widget.IsDisabled ||
                deletedWidgetIds.Contains(widget.Id) ||
                string.IsNullOrWhiteSpace(widget.MappedFolderPath) ||
                StoreVirtualizedPathPolicy.IsWriteBlockedDestination(
                    widget.MappedFolderPath,
                    isPackagedStoreOverride))
            {
                continue;
            }

            int maxDepth = widget.FollowsDefaultStoragePath
                ? ManagedWidgetMaxScanDepth
                : ExternalWidgetMaxScanDepth;
            IReadOnlyList<string> candidateFiles = ShortcutAutoUpdateFileOps.EnumerateWidgetShortcutFiles(
                widget.MappedFolderPath,
                maxDepth,
                excludedDesktopDirectories);

            foreach (string widgetShortcutPath in candidateFiles)
            {
                if (string.Equals(widgetShortcutPath, fullDesktopShortcutPath, StringComparison.OrdinalIgnoreCase) ||
                    StoreVirtualizedPathPolicy.IsWriteBlockedDestination(
                        Path.GetDirectoryName(widgetShortcutPath),
                        isPackagedStoreOverride) ||
                    !seenWidgetShortcutPaths.Add(widgetShortcutPath))
                {
                    continue;
                }

                NormalizedShortcutDescriptor? existingDescriptor =
                    TryBuildDescriptor(widgetShortcutPath, stripDesktopCopySuffix: false);
                if (existingDescriptor is null)
                {
                    continue;
                }

                if (TryMatchDescriptors(desktopDescriptor, existingDescriptor, out ShortcutMatchTier tier))
                {
                    matches.Add(new MatchedWidgetShortcut(widget, widgetShortcutPath, tier));
                }
            }
        }

        return matches;
    }

    public async Task<DesktopShortcutAutoUpdateResult?> TryUpdateMatchingShortcutsAsync(
        string desktopShortcutPath,
        DesktopOrganizationSourceScope sourceScope,
        Func<OrganizationHistoryEntry, Task> commitHistoryAsync,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _settingsService.RequireWritableProfile();
        var original = FileService.TryCaptureSourceIdentity(desktopShortcutPath);
        if (original is not { FileId: not null }) return null;
        AppSettings settings = _settingsService.Settings;
        var deletedIds = settings.WidgetLayout.DeletedWidgetIds.ToHashSet(StringComparer.Ordinal);
        var excludedDesktopDirs = BuildExcludedDesktopDirectorySet(desktopShortcutPath);

        IReadOnlyList<MatchedWidgetShortcut> matches = await Task.Run(
            () => FindMatchingWidgetShortcuts(
                desktopShortcutPath,
                settings.WidgetLayout.Widgets,
                deletedIds,
                excludedDesktopDirs),
            cancellationToken);
        if (matches.Count == 0)
        {
            return null;
        }

        string fullDesktopPath = Path.GetFullPath(desktopShortcutPath);
        if (!File.Exists(fullDesktopPath))
        {
            return null;
        }

        string entryId = Guid.NewGuid().ToString("N");
        string entryBackupDir = Path.Combine(_backupRootDirectory, entryId);
        string desktopExtension = Path.GetExtension(fullDesktopPath);
        string desktopBackupFileName = $"desktop-source{desktopExtension}";
        string desktopBackupPath = Path.Combine(entryBackupDir, desktopBackupFileName);

        var manifest = new ShortcutAutoUpdateUndoManifest
        {
            EntryId = entryId,
            DesktopShortcutPath = fullDesktopPath,
            DesktopBackupFileName = desktopBackupFileName,
            SourceScope = sourceScope,
            SourceReceipt = original
        };

        var overwrittenTargets = new List<(string WidgetShortcutPath, string BackupPath)>(matches.Count);
        // Set once the desktop source is handed to the irreversible delete
        // below: from that point its staged copy is the only place the
        // shortcut still exists, so a later failure must put it back.
        bool desktopDeletionAttempted = false;
        try
        {
            await Task.Run(() =>
            {
                EnsureSameShortcut(fullDesktopPath, original);
                Directory.CreateDirectory(entryBackupDir);
                ShortcutAutoUpdateFileOps.StageBackupFile(fullDesktopPath, desktopBackupPath);

                for (int i = 0; i < matches.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MatchedWidgetShortcut match = matches[i];
                    if (!File.Exists(match.ShortcutPath))
                    {
                        continue;
                    }

                    string ext = Path.GetExtension(match.ShortcutPath);
                    string backupFileName = $"widget-{i}{ext}";
                    string backupPath = Path.Combine(entryBackupDir, backupFileName);
                    var prior = FileService.TryCaptureSourceIdentity(match.ShortcutPath);
                    EnsureSameShortcut(match.ShortcutPath, prior);
                    ShortcutAutoUpdateFileOps.StageBackupFile(match.ShortcutPath, backupPath);
                    EnsureSameShortcut(fullDesktopPath, original);
                    ShortcutAutoUpdateFileOps.ReplaceShortcutAtomically(desktopBackupPath, match.ShortcutPath,
                        verifyTarget: () => SameShortcut(match.ShortcutPath, prior));
                    overwrittenTargets.Add((match.ShortcutPath, backupPath));
                    InvalidateShortcutCaches(match.ShortcutPath);

                    manifest.Targets.Add(new ShortcutAutoUpdateUndoTargetEntry
                    {
                        WidgetId = match.Widget.Id,
                        WidgetName = match.Widget.Name,
                        WidgetShortcutPath = match.ShortcutPath,
                        BackupFileName = backupFileName,
                        AppliedReceipt = FileService.TryCaptureSourceIdentity(match.ShortcutPath)
                    });
                }
            }, cancellationToken);

            if (manifest.Targets.Count == 0)
            {
                ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(entryBackupDir, _backupRootDirectory);
                return null;
            }

            EnsureSameShortcut(fullDesktopPath, original);
            bool accessDenied = FileService.NeedsPublicShortcutApproval(fullDesktopPath);
            desktopDeletionAttempted = !accessDenied;
            bool desktopRemoved = !accessDenied && await Task.Run(
                () => FileService.TryDeleteFileByIdentity(fullDesktopPath, original.Value), CancellationToken.None);
            if (!desktopRemoved)
            {
                EnsureSameShortcut(fullDesktopPath, original);
                accessDenied |= FileService.NeedsPublicShortcutApproval(fullDesktopPath);
                if (!accessDenied) throw new IOException("The desktop shortcut is busy.");
            }
            manifest.DesktopWasRemoved = desktopRemoved;

            if (!desktopRemoved && accessDenied)
            {
                // Suppress the undeleted Public Desktop shortcut so the watcher
                // does not loop on it while waiting for user-confirmed cleanup.
                string suppressOpId = Guid.NewGuid().ToString("N");
                var plan = new FileService.FileTransferPlan(fullDesktopPath, fullDesktopPath);
                _suppressions.BeginOperation(suppressOpId, [plan]);
                _suppressions.CompleteOperation(suppressOpId, [fullDesktopPath]);
            }

            await WriteManifestAsync(manifest);

            var historyItems = await Task.Run(() =>
                manifest.Targets.Select(target => new OrganizationHistoryItem
                {
                    Name = Path.GetFileName(target.WidgetShortcutPath),
                    SourcePath = fullDesktopPath,
                    DestinationPath = target.WidgetShortcutPath,
                    TargetWidgetId = target.WidgetId,
                    TargetWidgetName = target.WidgetName,
                    SourceScope = sourceScope,
                    DestinationIdentity = FileService.CaptureUndoReceiptIdentity(target.WidgetShortcutPath)
                }).ToList(),
                CancellationToken.None);

            var historyTargets = matches
                .Select(m => m.Widget)
                .DistinctBy(w => w.Id, StringComparer.Ordinal)
                .Select(w => new OrganizationHistoryTarget
                {
                    WidgetId = w.Id,
                    WidgetName = w.Name,
                    DirectoryPath = w.MappedFolderPath ?? string.Empty
                })
                .ToList();

            MatchedWidgetShortcut primary = matches[0];
            var historyEntry = new OrganizationHistoryEntry
            {
                Id = entryId,
                TimestampUtc = DateTime.UtcNow,
                WidgetId = primary.Widget.Id,
                WidgetName = primary.Widget.Name,
                ActionType = OrganizationActionType.ShortcutAutoUpdate,
                TransferMode = "Replace",
                CanUndo = true,
                TotalItemCount = historyItems.Count,
                Items = historyItems,
                Targets = historyTargets
            };

            await commitHistoryAsync(historyEntry);
            PruneOrphanedBackups();

            return new DesktopShortcutAutoUpdateResult(
                historyEntry,
                fullDesktopPath,
                Path.GetFileNameWithoutExtension(fullDesktopPath),
                sourceScope,
                matches,
                DesktopSourceRemoved: desktopRemoved,
                RequiresPublicDesktopCleanup: !desktopRemoved && accessDenied &&
                    sourceScope == DesktopOrganizationSourceScope.Public);
        }
        catch
        {
            // Roll back any in-place widget replacements if a pre-commit step threw.
            bool rollbackComplete = true;
            foreach ((string widgetPath, string backupPath) in overwrittenTargets)
            {
                try
                {
                    var target = manifest.Targets.FirstOrDefault(t =>
                        string.Equals(t.WidgetShortcutPath, widgetPath, StringComparison.OrdinalIgnoreCase));
                    if (!File.Exists(backupPath) || !SameShortcut(widgetPath, target?.AppliedReceipt) ||
                        !ShortcutAutoUpdateFileOps.TryRestoreShortcutToPath(backupPath, widgetPath, out _))
                        rollbackComplete = false;
                    else InvalidateShortcutCaches(widgetPath);
                }
                catch (Exception ex)
                {
                    rollbackComplete = false;
                    App.Log($"[DesktopShortcutAutoUpdate] Rollback retained: {ex.Message}");
                }
            }

            // The desktop source may already be deleted by now (a manifest
            // write or the history commit failed afterwards). The rollbacks
            // above put the pre-update shortcuts back, so its staged copy is
            // then the last one anywhere: restore it before the staging
            // directory goes away, and keep that directory when it cannot be
            // put back instead of discarding the only remaining copy.
            bool desktopSourcePreserved = !desktopDeletionAttempted || SameShortcut(fullDesktopPath, original);
            if (desktopDeletionAttempted && !File.Exists(fullDesktopPath))
            {
                try
                {
                    desktopSourcePreserved =
                        File.Exists(desktopBackupPath) &&
                        ShortcutAutoUpdateFileOps.TryRestoreShortcutToPath(
                            desktopBackupPath,
                            fullDesktopPath,
                            out _, overwrite: false);
                }
                catch (Exception ex)
                {
                    desktopSourcePreserved = false;
                    App.Log(
                        $"[DesktopShortcutAutoUpdate] Could not restore the deleted desktop " +
                        $"shortcut '{fullDesktopPath}' while rolling back: {ex.Message}");
                }

                if (desktopSourcePreserved)
                {
                    InvalidateShortcutCaches(fullDesktopPath);
                }
            }

            if (desktopSourcePreserved && rollbackComplete)
            {
                ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(entryBackupDir, _backupRootDirectory);
            }
            else
            {
                try { await File.WriteAllTextAsync(Path.Combine(entryBackupDir, "recovery-required"), "1"); }
                catch (Exception ex) { App.Log($"[DesktopShortcutAutoUpdate] Retention marker failed: {ex.Message}"); }
                App.Log(
                    $"[DesktopShortcutAutoUpdate] Keeping rollback staging '{entryBackupDir}' " +
                    $"because the deleted desktop shortcut could not be restored.");
            }

            throw;
        }
    }

    private static bool SameShortcut(string path, FileService.FileTransferSourceIdentity? expected) =>
        expected is { FileId: not null } receipt && IsCandidateShortcutExtension(path) &&
        File.Exists(path) && StorageMigrationNativeMethods.IsSafeTraversablePath(path) &&
        FileService.TryCaptureSourceIdentity(path) is { } current &&
        FileService.SourceIdentityMatches(current, receipt) && current.CreationTimeUtc == receipt.CreationTimeUtc;

    private static void EnsureSameShortcut(string path, FileService.FileTransferSourceIdentity? expected)
    {
        if (!SameShortcut(path, expected)) throw new IOException("The shortcut was changed or replaced.");
    }

    private string BackupPath(string id, string fileName)
    {
        if (!Guid.TryParseExact(id, "N", out _) || string.IsNullOrEmpty(fileName) ||
            fileName != Path.GetFileName(fileName) || fileName is "." or ".." ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid shortcut backup receipt.");
        return Path.Combine(_backupRootDirectory, id, fileName);
    }

    private Task WriteManifestAsync(ShortcutAutoUpdateUndoManifest manifest) =>
        ResilientJsonStore.SaveAsync(BackupPath(manifest.EntryId, UndoManifestFileName),
            JsonSerializer.Serialize(manifest, DesktopShortcutAutoUpdateJsonContext.Default.UndoManifest));

    private async Task<ShortcutAutoUpdateUndoManifest> ReadManifestAsync(OrganizationHistoryEntry history)
    {
        if (history.ActionType != OrganizationActionType.ShortcutAutoUpdate || history.IsUndone ||
            history.IsFailed || !history.CanUndo || history.Items.Count == 0)
            throw new InvalidOperationException("This shortcut operation is no longer active.");
        string path = BackupPath(history.Id, UndoManifestFileName);
        var manifest = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path),
            DesktopShortcutAutoUpdateJsonContext.Default.UndoManifest);
        if (manifest is null || manifest.EntryId != history.Id || manifest.Targets.Count != history.Items.Count ||
            !IsCandidateShortcutExtension(manifest.DesktopShortcutPath) ||
            history.Items.Any(i => !string.Equals(i.SourcePath, manifest.DesktopShortcutPath, StringComparison.OrdinalIgnoreCase) ||
                i.SourceScope != manifest.SourceScope || !manifest.Targets.Any(t =>
                    string.Equals(t.WidgetShortcutPath, i.DestinationPath, StringComparison.OrdinalIgnoreCase) &&
                    t.WidgetId == i.TargetWidgetId)))
            throw new InvalidDataException("Shortcut history and backup do not match.");
        return manifest;
    }

    internal async Task<bool> CleanupPublicAsync(OrganizationHistoryEntry entry, string publicDesktop,
        Func<string, Func<string, bool>, Task<IReadOnlySet<string>>> recycle)
    {
        await DesktopOrganizationTransaction.OperationGate.WaitAsync();
        try
        {
            _settingsService.RequireWritableProfile();
            var manifest = await ReadManifestAsync(entry);
            string source = manifest.DesktopShortcutPath;
            if (manifest.SourceScope != DesktopOrganizationSourceScope.Public || manifest.DesktopWasRemoved ||
                entry.UndoStarted || string.IsNullOrWhiteSpace(publicDesktop) ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(publicDesktop)), StringComparison.OrdinalIgnoreCase))
                return false;
            bool Verify(string candidate) =>
                !entry.IsUndone && !entry.UndoStarted && entry.CanUndo &&
                string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) &&
                SameShortcut(candidate, manifest.SourceReceipt);
            // Legacy notifications without an identity cannot authorize deletion.
            if (!Verify(source)) return false;
            manifest.CleanupStarted = true;
            await WriteManifestAsync(manifest);
            var removed = await recycle(source, Verify);
            if (!removed.Contains(source) || File.Exists(source) || Directory.Exists(source)) return false;
            manifest.DesktopWasRemoved = true;
            manifest.CleanupStarted = false;
            await WriteManifestAsync(manifest);
            return true;
        }
        finally { DesktopOrganizationTransaction.OperationGate.Release(); }
    }

    public async Task UndoAsync(OrganizationHistoryEntry historyEntry,
        FileService? files = null, IntPtr ownerWindowHandle = default)
    {
        await DesktopOrganizationTransaction.OperationGate.WaitAsync();
        try
        {
            _settingsService.RequireWritableProfile();
            var manifest = await ReadManifestAsync(historyEntry);
            foreach (var target in manifest.Targets)
            {
                var item = historyEntry.Items.Single(i =>
                    string.Equals(i.DestinationPath, target.WidgetShortcutPath, StringComparison.OrdinalIgnoreCase));
                StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(Path.GetDirectoryName(target.WidgetShortcutPath));
                if (target.RestoredReceipt is { } restored)
                {
                    EnsureSameShortcut(target.WidgetShortcutPath, restored);
                    continue;
                }
                if (!TargetMatches(target, item) || !File.Exists(BackupPath(historyEntry.Id, target.BackupFileName)))
                    throw new IOException("A widget shortcut changed or its backup is missing.");
            }

            // Restore the desktop copy first. A denied UAC prompt leaves every
            // widget, the receipt and all backups available for retry.
            string desktop = manifest.DesktopShortcutPath;
            if (manifest.RestoredDesktopReceipt is { } previous)
                EnsureSameShortcut(desktop, previous);
            else if (manifest.DesktopWasRemoved || (manifest.CleanupStarted && !File.Exists(desktop)))
            {
                if (File.Exists(desktop) || Directory.Exists(desktop) ||
                    !Directory.Exists(Path.GetDirectoryName(desktop)))
                    throw new IOException("The original desktop location is not available.");
                string backup = BackupPath(historyEntry.Id, manifest.DesktopBackupFileName);
                if (!File.Exists(backup)) throw new FileNotFoundException("Missing desktop shortcut backup.", backup);
                string op = Guid.NewGuid().ToString("N");
                var plan = new FileService.FileTransferPlan(backup, desktop);
                _suppressions.BeginOperation(op, [plan]);
                bool restored = false;
                try
                {
                    restored = await Task.Run(() =>
                        ShortcutAutoUpdateFileOps.TryRestoreShortcutToPath(backup, desktop, out _, overwrite: false));
                    if (!restored && manifest.SourceScope == DesktopOrganizationSourceScope.Public &&
                        ownerWindowHandle != IntPtr.Zero && files is not null && !File.Exists(desktop) && !Directory.Exists(desktop))
                    {
                        var copied = await files.ExecuteTransferPlanAsync([plan], move: false, useShellProgress: true,
                            ownerWindowHandle: ownerWindowHandle, allowShellElevation: true);
                        restored = copied.Any(c => string.Equals(c.DestinationPath, desktop, StringComparison.OrdinalIgnoreCase));
                    }
                    if (!restored || FileService.TryCaptureSourceIdentity(desktop) is not { FileId: not null } receipt)
                        throw new UnauthorizedAccessException("Desktop restore is incomplete. Retry with permission.");
                    manifest.RestoredDesktopReceipt = receipt;
                    await WriteManifestAsync(manifest);
                    InvalidateShortcutCaches(desktop);
                }
                finally { _suppressions.CompleteOperation(op, restored ? [desktop] : []); }
            }
            foreach (var target in manifest.Targets)
            {
                if (target.RestoredReceipt is not null) continue;
                var item = historyEntry.Items.Single(i =>
                    string.Equals(i.DestinationPath, target.WidgetShortcutPath, StringComparison.OrdinalIgnoreCase));
                await Task.Run(() => ShortcutAutoUpdateFileOps.ReplaceShortcutAtomically(
                    BackupPath(historyEntry.Id, target.BackupFileName), target.WidgetShortcutPath,
                    verifyTarget: () => TargetMatches(target, item)));
                InvalidateShortcutCaches(target.WidgetShortcutPath);
                target.RestoredReceipt = FileService.TryCaptureSourceIdentity(target.WidgetShortcutPath)
                    ?? throw new IOException("Could not verify the restored widget shortcut.");
                await WriteManifestAsync(manifest);
            }

            foreach (var item in historyEntry.Items)
            {
                item.IsRestored = true;
                item.RestoredPath = desktop;
            }
            historyEntry.IsUndone = true;
            historyEntry.CanUndo = false;
            if (!await _settingsService.OrganizationHistory.SaveCheckedAsync())
            {
                historyEntry.IsUndone = false;
                historyEntry.CanUndo = true;
                foreach (var item in historyEntry.Items) { item.IsRestored = false; item.RestoredPath = null; }
                throw new IOException("Shortcut undo receipts could not be saved.");
            }
            ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(Path.Combine(_backupRootDirectory, historyEntry.Id), _backupRootDirectory);
        }
        finally { DesktopOrganizationTransaction.OperationGate.Release(); }

        static bool TargetMatches(ShortcutAutoUpdateUndoTargetEntry target, OrganizationHistoryItem item) =>
            target.AppliedReceipt is { } expected ? SameShortcut(target.WidgetShortcutPath, expected)
            : FileService.UndoReceiptStillMatches(target.WidgetShortcutPath, item.DestinationIdentity);
    }

    internal void PruneOrphanedBackups()
    {
        if (!Directory.Exists(_backupRootDirectory))
        {
            return;
        }

        HashSet<string> activeEntryIds = _settingsService.OrganizationHistory.Entries
            .Where(entry =>
                entry.ActionType == OrganizationActionType.ShortcutAutoUpdate &&
                entry.CanUndo &&
                !entry.IsUndone &&
                !entry.IsFailed)
            .Select(entry => entry.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(_backupRootDirectory))
            {
                string folderName = Path.GetFileName(subDir);
                if (!activeEntryIds.Contains(folderName) &&
                    !File.Exists(Path.Combine(subDir, "recovery-required")))
                {
                    ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(subDir, _backupRootDirectory);
                }
            }
        }
        catch
        {
            // Best-effort pruning.
        }
    }

    private static void InvalidateShortcutCaches(string shortcutPath)
    {
        ShortcutHelper.InvalidateStoredMetadataCache(shortcutPath);
        IconHelper.ClearIconCache(shortcutPath);
    }

    private static IReadOnlySet<string> BuildExcludedDesktopDirectorySet(string desktopShortcutPath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        TryAddDirectory(set, Path.GetDirectoryName(desktopShortcutPath));
        TryAddDirectory(set, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        TryAddDirectory(set, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        return set;

        static void TryAddDirectory(HashSet<string> target, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            try
            {
                target.Add(Path.GetFullPath(dir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch
            {
            }
        }
    }

    private NormalizedShortcutDescriptor? TryBuildDescriptor(
        string shortcutPath,
        bool stripDesktopCopySuffix)
    {
        ShortcutMetadataSnapshot? snapshot = _metadataReader(shortcutPath);
        if (snapshot is null ||
            snapshot.TargetIsDirectory ||
            string.IsNullOrWhiteSpace(snapshot.TargetOrUrl))
        {
            return null;
        }

        string rawStem = Path.GetFileNameWithoutExtension(shortcutPath).Trim();
        string normalizedStem = stripDesktopCopySuffix
            ? StripTrailingShortcutSuffix(rawStem)
            : rawStem;

        if (snapshot.IsInternetShortcut)
        {
            return new NormalizedShortcutDescriptor(
                IsInternetShortcut: true,
                NormalizedStem: normalizedStem,
                CanonicalTargetKey: snapshot.TargetOrUrl.Trim(),
                ProgramFilesCounterpartKey: null,
                EffectiveExecutableName: string.Empty,
                NormalizedEffectiveArguments: string.Empty,
                InstallFamilyKey: string.Empty,
                TargetExists: true);
        }

        string expandedTarget = ExpandAndNormalizeFileSystemPath(snapshot.TargetOrUrl);
        if (string.IsNullOrWhiteSpace(expandedTarget))
        {
            return null;
        }

        (string effectiveExe, string remainingArgs) = ExtractEffectiveExecutableAndArgs(
            expandedTarget,
            snapshot.Arguments);
        if (string.IsNullOrWhiteSpace(effectiveExe))
        {
            return null;
        }

        return new NormalizedShortcutDescriptor(
            IsInternetShortcut: false,
            NormalizedStem: normalizedStem,
            CanonicalTargetKey: expandedTarget,
            ProgramFilesCounterpartKey: BuildProgramFilesCounterpartKey(expandedTarget),
            EffectiveExecutableName: effectiveExe,
            NormalizedEffectiveArguments: remainingArgs,
            InstallFamilyKey: BuildInstallFamilyKey(expandedTarget),
            TargetExists: snapshot.TargetExists);
    }

    private static bool TryMatchDescriptors(
        NormalizedShortcutDescriptor desktop,
        NormalizedShortcutDescriptor existing,
        out ShortcutMatchTier tier)
    {
        tier = default;

        if (desktop.IsInternetShortcut != existing.IsInternetShortcut)
        {
            return false;
        }

        if (desktop.IsInternetShortcut)
        {
            if (string.Equals(
                    desktop.CanonicalTargetKey,
                    existing.CanonicalTargetKey,
                    StringComparison.OrdinalIgnoreCase))
            {
                tier = ShortcutMatchTier.ExactTarget;
                return true;
            }

            return false;
        }

        // Custom launch flags (for example Chrome --profile-directory="Profile 1")
        // represent distinct user shortcuts and must never be overwritten by a
        // bare or differently-parameterized installer shortcut.
        if (!string.Equals(
                desktop.NormalizedEffectiveArguments,
                existing.NormalizedEffectiveArguments,
                StringComparison.Ordinal))
        {
            return false;
        }

        bool sameExactTarget =
            string.Equals(
                desktop.CanonicalTargetKey,
                existing.CanonicalTargetKey,
                StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(desktop.ProgramFilesCounterpartKey) &&
             string.Equals(
                 desktop.ProgramFilesCounterpartKey,
                 existing.ProgramFilesCounterpartKey,
                 StringComparison.OrdinalIgnoreCase));

        if (sameExactTarget)
        {
            tier = ShortcutMatchTier.ExactTarget;
            return true;
        }

        // Tier 2: Same shortcut stem + same effective executable + either the
        // old widget target is missing (uninstalled old version path) or both
        // belong to the same version-stripped install family directory.
        if (!string.Equals(
                desktop.NormalizedStem,
                existing.NormalizedStem,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(
                desktop.EffectiveExecutableName,
                existing.EffectiveExecutableName,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool sameInstallFamily =
            !string.IsNullOrEmpty(desktop.InstallFamilyKey) &&
            string.Equals(
                desktop.InstallFamilyKey,
                existing.InstallFamilyKey,
                StringComparison.OrdinalIgnoreCase);

        if (!existing.TargetExists || sameInstallFamily)
        {
            tier = ShortcutMatchTier.VersionedTarget;
            return true;
        }

        return false;
    }

    private static ShortcutMetadataSnapshot? ReadDefaultShortcutMetadata(string shortcutPath)
    {
        if (ShortcutHelper.IsInternetShortcutPath(shortcutPath))
        {
            ShortcutInfo? urlInfo = ShortcutHelper.ReadStoredMetadata(shortcutPath);
            if (urlInfo is null || string.IsNullOrWhiteSpace(urlInfo.TargetPath))
            {
                return null;
            }

            return new ShortcutMetadataSnapshot(
                IsInternetShortcut: true,
                TargetOrUrl: urlInfo.TargetPath,
                Arguments: string.Empty,
                TargetIsDirectory: false,
                TargetExists: true);
        }

        if (!ShortcutHelper.IsShellLinkPath(shortcutPath))
        {
            return null;
        }

        ShortcutInfo? stored = ShortcutHelper.ReadStoredMetadata(shortcutPath);
        string? effectiveTarget = ShortcutHelper.TryReadEffectiveTargetPath(shortcutPath);
        string chosenTarget = !string.IsNullOrWhiteSpace(effectiveTarget)
            ? effectiveTarget!
            : stored?.TargetPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(chosenTarget))
        {
            return null;
        }

        string expanded = ExpandAndNormalizeFileSystemPath(chosenTarget);
        bool isDirectory = !string.IsNullOrWhiteSpace(expanded) &&
            Directory.Exists(StorageMigrationNativeMethods.Extended(expanded));
        bool fileExists = !isDirectory &&
            !string.IsNullOrWhiteSpace(expanded) &&
            File.Exists(StorageMigrationNativeMethods.Extended(expanded));

        return new ShortcutMetadataSnapshot(
            IsInternetShortcut: false,
            TargetOrUrl: expanded,
            Arguments: stored?.Arguments ?? string.Empty,
            TargetIsDirectory: isDirectory,
            TargetExists: fileExists);
    }

    private static string ExpandAndNormalizeFileSystemPath(string rawPath)
    {
        string trimmed = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        string expanded = Environment.ExpandEnvironmentVariables(trimmed)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        try
        {
            return Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar)
                : expanded.TrimEnd(Path.DirectorySeparatorChar);
        }
        catch
        {
            return expanded.TrimEnd(Path.DirectorySeparatorChar);
        }
    }

    private static (string ExecutableName, string NormalizedArguments) ExtractEffectiveExecutableAndArgs(
        string expandedTargetPath,
        string? rawArguments)
    {
        string exeName = Path.GetFileName(expandedTargetPath);
        string args = NormalizeArguments(rawArguments);

        if (exeName.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(args))
        {
            Match squirrel = SquirrelProcessStartRegex().Match(args);
            if (squirrel.Success)
            {
                string innerExe = Path.GetFileName(squirrel.Groups["exe"].Value.Trim());
                string innerArgs = NormalizeArguments(
                    $"{squirrel.Groups["args"].Value} {squirrel.Groups["tail"].Value}");
                if (!string.IsNullOrWhiteSpace(innerExe))
                {
                    return (innerExe, innerArgs);
                }
            }
        }

        return (exeName, args);
    }

    private static string NormalizeArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return string.Empty;
        }

        return WhitespaceCollapseRegex().Replace(arguments.Trim(), " ");
    }

    private static string StripTrailingShortcutSuffix(string stem)
    {
        ReadOnlySpan<string> suffixes =
        [
            " - 快捷方式",
            " - Shortcut",
            " - 捷徑",
            " - ショートカット",
            " - 바로 가기",
            " - Verknüpfung",
            " - Raccourci",
            " - Kısayol"
        ];
        foreach (string suffix in suffixes)
        {
            if (stem.Length > suffix.Length &&
                stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return stem[..^suffix.Length].TrimEnd();
            }
        }

        return stem;
    }

    private static string? BuildProgramFilesCounterpartKey(string normalizedPath)
    {
        string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            .TrimEnd(Path.DirectorySeparatorChar);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            .TrimEnd(Path.DirectorySeparatorChar);

        if (!string.IsNullOrEmpty(pf86) &&
            normalizedPath.StartsWith(pf86 + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return "%PF%" + normalizedPath[pf86.Length..];
        }

        if (!string.IsNullOrEmpty(pf64) &&
            normalizedPath.StartsWith(pf64 + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return "%PF%" + normalizedPath[pf64.Length..];
        }

        return null;
    }

    private static string BuildInstallFamilyKey(string normalizedTargetPath)
    {
        string? directory = Path.GetDirectoryName(normalizedTargetPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return string.Empty;
        }

        string normalizedDir = BuildProgramFilesCounterpartKey(directory) ?? directory;
        string[] rawSegments = normalizedDir.Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        var familySegments = new List<string>(rawSegments.Length);
        foreach (string segment in rawSegments)
        {
            if (PureVersionSegmentRegex().IsMatch(segment))
            {
                continue;
            }

            string stripped = TrailingVersionSuffixRegex().Replace(segment, string.Empty).Trim();
            if (!string.IsNullOrEmpty(stripped))
            {
                familySegments.Add(stripped);
            }
        }

        return familySegments.Count == 0
            ? string.Empty
            : string.Join('\\', familySegments);
    }

    private sealed record NormalizedShortcutDescriptor(
        bool IsInternetShortcut,
        string NormalizedStem,
        string CanonicalTargetKey,
        string? ProgramFilesCounterpartKey,
        string EffectiveExecutableName,
        string NormalizedEffectiveArguments,
        string InstallFamilyKey,
        bool TargetExists);
}
