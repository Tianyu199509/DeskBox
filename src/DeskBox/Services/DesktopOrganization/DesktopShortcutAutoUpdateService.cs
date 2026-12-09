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

    public List<ShortcutAutoUpdateUndoTargetEntry> Targets { get; set; } = [];
}

internal sealed class ShortcutAutoUpdateUndoTargetEntry
{
    public string WidgetId { get; set; } = string.Empty;

    public string WidgetName { get; set; } = string.Empty;

    public string WidgetShortcutPath { get; set; } = string.Empty;

    public string BackupFileName { get; set; } = string.Empty;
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
            SourceScope = sourceScope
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
                    ShortcutAutoUpdateFileOps.StageBackupFile(match.ShortcutPath, backupPath);

                    ShortcutAutoUpdateFileOps.ReplaceShortcutAtomically(fullDesktopPath, match.ShortcutPath);
                    overwrittenTargets.Add((match.ShortcutPath, backupPath));
                    InvalidateShortcutCaches(match.ShortcutPath);

                    manifest.Targets.Add(new ShortcutAutoUpdateUndoTargetEntry
                    {
                        WidgetId = match.Widget.Id,
                        WidgetName = match.Widget.Name,
                        WidgetShortcutPath = match.ShortcutPath,
                        BackupFileName = backupFileName
                    });
                }
            }, cancellationToken);

            if (manifest.Targets.Count == 0)
            {
                ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(entryBackupDir, _backupRootDirectory);
                return null;
            }

            bool accessDenied = false;
            desktopDeletionAttempted = true;
            bool desktopRemoved = await Task.Run(
                () => ShortcutAutoUpdateFileOps.TryDeleteDesktopShortcutSilent(fullDesktopPath, out accessDenied),
                CancellationToken.None);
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

            string manifestPath = Path.Combine(entryBackupDir, UndoManifestFileName);
            string manifestJson = JsonSerializer.Serialize(
                manifest,
                DesktopShortcutAutoUpdateJsonContext.Default.UndoManifest);
            await File.WriteAllTextAsync(manifestPath, manifestJson, CancellationToken.None);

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
            foreach ((string widgetPath, string backupPath) in overwrittenTargets)
            {
                if (File.Exists(backupPath))
                {
                    ShortcutAutoUpdateFileOps.TryRestoreShortcutToPath(backupPath, widgetPath, out _);
                    InvalidateShortcutCaches(widgetPath);
                }
            }

            // The desktop source may already be deleted by now (a manifest
            // write or the history commit failed afterwards). The rollbacks
            // above put the pre-update shortcuts back, so its staged copy is
            // then the last one anywhere: restore it before the staging
            // directory goes away, and keep that directory when it cannot be
            // put back instead of discarding the only remaining copy.
            bool desktopSourcePreserved = true;
            if (desktopDeletionAttempted && !File.Exists(fullDesktopPath))
            {
                try
                {
                    desktopSourcePreserved =
                        File.Exists(desktopBackupPath) &&
                        ShortcutAutoUpdateFileOps.TryRestoreShortcutToPath(
                            desktopBackupPath,
                            fullDesktopPath,
                            out _);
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

            if (desktopSourcePreserved)
            {
                ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(entryBackupDir, _backupRootDirectory);
            }
            else
            {
                App.Log(
                    $"[DesktopShortcutAutoUpdate] Keeping rollback staging '{entryBackupDir}' " +
                    $"because the deleted desktop shortcut could not be restored.");
            }

            throw;
        }
    }

    public async Task UndoAsync(OrganizationHistoryEntry historyEntry)
    {
        string entryBackupDir = Path.Combine(_backupRootDirectory, historyEntry.Id);
        string manifestPath = Path.Combine(entryBackupDir, UndoManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException(
                "Shortcut update backup is no longer available to undo.");
        }

        string manifestJson = await File.ReadAllTextAsync(manifestPath);
        ShortcutAutoUpdateUndoManifest manifest = JsonSerializer.Deserialize(
            manifestJson,
            DesktopShortcutAutoUpdateJsonContext.Default.UndoManifest)
            ?? throw new InvalidOperationException("Shortcut update backup manifest is unreadable.");

        foreach (OrganizationHistoryItem item in historyEntry.Items.Where(i => !i.IsRestored))
        {
            if (item.DestinationIdentity is not null &&
                File.Exists(item.DestinationPath) &&
                !FileService.UndoReceiptStillMatches(item.DestinationPath, item.DestinationIdentity))
            {
                throw new InvalidOperationException(
                    $"The shortcut '{item.Name}' changed after auto-update and can no longer be undone safely.");
            }
        }

        await Task.Run(() =>
        {
            foreach (ShortcutAutoUpdateUndoTargetEntry target in manifest.Targets)
            {
                StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(
                    Path.GetDirectoryName(target.WidgetShortcutPath));
                string backupPath = Path.Combine(entryBackupDir, target.BackupFileName);
                if (!File.Exists(backupPath))
                {
                    throw new FileNotFoundException(
                        $"Missing shortcut backup file for '{target.WidgetShortcutPath}'.");
                }

                ShortcutAutoUpdateFileOps.ReplaceShortcutAtomically(backupPath, target.WidgetShortcutPath);
                InvalidateShortcutCaches(target.WidgetShortcutPath);
            }

            string desktopBackupPath = Path.Combine(entryBackupDir, manifest.DesktopBackupFileName);
            if (manifest.DesktopWasRemoved &&
                File.Exists(desktopBackupPath) &&
                !File.Exists(manifest.DesktopShortcutPath))
            {
                string operationId = Guid.NewGuid().ToString("N");
                var plan = new FileService.FileTransferPlan(desktopBackupPath, manifest.DesktopShortcutPath);
                _suppressions.BeginOperation(operationId, [plan]);
                try
                {
                    ShortcutAutoUpdateFileOps.TryRestoreShortcutToPath(
                        desktopBackupPath,
                        manifest.DesktopShortcutPath,
                        out _);
                }
                finally
                {
                    _suppressions.CompleteOperation(operationId, [manifest.DesktopShortcutPath]);
                }
            }
        });

        foreach (OrganizationHistoryItem item in historyEntry.Items)
        {
            item.IsRestored = true;
            item.RestoredPath = manifest.DesktopShortcutPath;
        }

        historyEntry.IsUndone = true;
        historyEntry.CanUndo = false;
        await _settingsService.OrganizationHistory.SaveCheckedAsync();
        await _settingsService.SaveAsync(notifySubscribers: false);

        ShortcutAutoUpdateFileOps.TryDeleteBackupDirectory(entryBackupDir, _backupRootDirectory);
    }

    public async Task MarkDesktopSourceRemovedAsync(string historyEntryId)
    {
        if (string.IsNullOrWhiteSpace(historyEntryId))
        {
            return;
        }

        string manifestPath = Path.Combine(_backupRootDirectory, historyEntryId, UndoManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return;
        }

        try
        {
            string manifestJson = await File.ReadAllTextAsync(manifestPath);
            ShortcutAutoUpdateUndoManifest? manifest = JsonSerializer.Deserialize(
                manifestJson,
                DesktopShortcutAutoUpdateJsonContext.Default.UndoManifest);
            if (manifest is null || manifest.DesktopWasRemoved)
            {
                return;
            }

            manifest.DesktopWasRemoved = true;
            string updatedJson = JsonSerializer.Serialize(
                manifest,
                DesktopShortcutAutoUpdateJsonContext.Default.UndoManifest);
            await File.WriteAllTextAsync(manifestPath, updatedJson);
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopShortcutAutoUpdate] Failed to update undo manifest for '{historyEntryId}': {ex.Message}");
        }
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
                if (!activeEntryIds.Contains(folderName))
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
