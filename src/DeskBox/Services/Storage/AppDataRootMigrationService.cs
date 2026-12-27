using DeskBox.Services.Distribution;
using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed record AppDataStorageOverviewSnapshot(
    string EffectiveRootPath,
    string DefaultRootPath,
    bool IsCustomRoot,
    long TotalBytes,
    long ClipboardBytes,
    long QuickCaptureBytes,
    long TodoBytes,
    long CustomWidgetsBytes,
    long CacheAndOtherBytes,
    string? LegacyCopyRootPath,
    long LegacyCopyBytes,
    long? AvailableFreeSpaceBytes);

public sealed record AppDataRootTargetPreview(
    bool IsValid,
    StoragePathValidationProblem Problem,
    string NormalizedTargetPath,
    string? ConflictingPath,
    bool ExistingProfileDetected,
    bool ExistingProfileSchemaTooNew,
    int SourceFileCount,
    long SourceBytes,
    long? TargetAvailableFreeSpaceBytes,
    bool HasSufficientSpace);

public sealed record AppDataRootCommitRequest(
    string TargetRootPath,
    bool ConnectExistingProfile,
    bool ResetToDefault);

public sealed record AppDataRootCommitResult(
    bool Succeeded,
    string FinalRootPath,
    int CopiedFileCount,
    long CopiedBytes,
    string? ErrorCode,
    string? ErrorDetail);

public sealed record AppDataLegacyCopyCleanupResult(
    bool Succeeded,
    long FreedBytes,
    int RemainingLockedFiles);

/// <summary>
/// Computes per-domain storage statistics for the application/feature-widget data root,
/// validates candidate relocation targets under 4-way mutual exclusion, stages verified
/// data migrations or existing-profile reconnections, updates the bootstrap pointer for
/// restart-to-commit handoff, and cleans up retained old-location copies on user request.
/// </summary>
internal sealed class AppDataRootMigrationService
{
    private const long MinimumReserveBytes = 64L * 1024 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<StoragePathSlotSnapshot> _activeSlotsProvider;
    private readonly Func<Task>? _quiesceBeforeCommitAsync;
    private readonly bool _isMicrosoftStore;
    private readonly string _localAppDataPath;
    private readonly string _userProfilePath;
    private readonly Func<string> _currentRootProvider;
    private readonly bool _writeRegistryMirror;

    public AppDataRootMigrationService(
        Func<StoragePathSlotSnapshot> activeSlotsProvider,
        Func<Task>? quiesceBeforeCommitAsync = null,
        bool? isMicrosoftStoreOverride = null,
        string? localAppDataOverride = null,
        string? userProfileOverride = null,
        Func<string>? currentRootProviderOverride = null,
        bool writeRegistryMirror = true)
    {
        _activeSlotsProvider = activeSlotsProvider ?? throw new ArgumentNullException(nameof(activeSlotsProvider));
        _quiesceBeforeCommitAsync = quiesceBeforeCommitAsync;
        _isMicrosoftStore = isMicrosoftStoreOverride ?? AppDistributionService.Current.IsMicrosoftStore;
        _localAppDataPath = localAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _userProfilePath = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _currentRootProvider = currentRootProviderOverride ?? (() => DeskBoxDataPathService.Current.RootPath);
        _writeRegistryMirror = writeRegistryMirror;
    }

    public Task<AppDataStorageOverviewSnapshot> GetOverviewAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => ComputeOverview(cancellationToken), cancellationToken);

    public Task<AppDataRootTargetPreview> PreviewTargetAsync(
        string? rawPickedPath,
        bool isResetToDefault = false,
        DriveType? driveTypeOverride = null,
        bool? isTransientBusOverride = null,
        IEnumerable<string>? cloudSyncRootsOverride = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(
            () => PreviewTargetCore(
                rawPickedPath,
                isResetToDefault,
                driveTypeOverride,
                isTransientBusOverride,
                cloudSyncRootsOverride,
                cancellationToken),
            cancellationToken);

    public async Task<AppDataRootCommitResult> CommitChangeAsync(
        AppDataRootCommitRequest request,
        DriveType? driveTypeOverride = null,
        bool? isTransientBusOverride = null,
        IEnumerable<string>? cloudSyncRootsOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_quiesceBeforeCommitAsync is not null)
            {
                await _quiesceBeforeCommitAsync().ConfigureAwait(false);
            }

            return await Task.Run(
                () => ExecuteCommitCore(
                    request,
                    driveTypeOverride,
                    isTransientBusOverride,
                    cloudSyncRootsOverride,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AppDataLegacyCopyCleanupResult> CleanupLegacyCopyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => CleanupLegacyCopyCore(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private AppDataStorageOverviewSnapshot ComputeOverview(CancellationToken cancellationToken)
    {
        string defaultRoot = AppDataRootBootstrapStore.GetAnchorRootPath(
            _isMicrosoftStore,
            _localAppDataPath,
            _userProfilePath);
        string currentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_currentRootProvider()));
        bool isCustom = !PathsEqual(currentRoot, defaultRoot);
        string dataDir = Path.Combine(currentRoot, "data");

        long clipboardBytes = MeasureDirectoryBytes(Path.Combine(dataDir, "clipboard"), cancellationToken);
        long quickCaptureBytes = MeasureDirectoryBytes(Path.Combine(dataDir, "quick-capture"), cancellationToken);
        long todoBytes = MeasureDirectoryBytes(Path.Combine(dataDir, "widgets"), cancellationToken);
        long customWidgetsBytes = MeasureDirectoryBytes(Path.Combine(dataDir, "custom-widgets"), cancellationToken);
        long totalDataBytes = MeasureDirectoryBytes(dataDir, cancellationToken);
        long accounted = clipboardBytes + quickCaptureBytes + todoBytes + customWidgetsBytes;
        long cacheAndOtherBytes = Math.Max(0L, totalDataBytes - accounted);

        AppDataRootBootstrapDocument? doc = AppDataRootBootstrapStore.ReadCurrentDocument(
            _isMicrosoftStore,
            _localAppDataPath,
            _userProfilePath);
        // A malformed pointer value must read as "no legacy copy", never fault the numbers.
        string? legacyCopyRoot = TryNormalizeLegacyCopyRoot(doc?.LegacyCopyRootPath);
        long legacyCopyBytes = 0L;
        if (!string.IsNullOrWhiteSpace(legacyCopyRoot))
        {
            string normalizedLegacy = legacyCopyRoot;
            if (PathsEqual(normalizedLegacy, currentRoot) || !Directory.Exists(Path.Combine(normalizedLegacy, "data")))
            {
                legacyCopyRoot = null;
            }
            else
            {
                legacyCopyRoot = normalizedLegacy;
                legacyCopyBytes = MeasureDirectoryBytes(Path.Combine(normalizedLegacy, "data"), cancellationToken)
                                  + MeasureDirectoryBytes(Path.Combine(normalizedLegacy, "backups"), cancellationToken);
                if (legacyCopyBytes <= 0)
                {
                    legacyCopyRoot = null;
                }
            }
        }

        return new AppDataStorageOverviewSnapshot(
            EffectiveRootPath: currentRoot,
            DefaultRootPath: Path.TrimEndingDirectorySeparator(defaultRoot),
            IsCustomRoot: isCustom,
            TotalBytes: totalDataBytes,
            ClipboardBytes: clipboardBytes,
            QuickCaptureBytes: quickCaptureBytes,
            TodoBytes: todoBytes,
            CustomWidgetsBytes: customWidgetsBytes,
            CacheAndOtherBytes: cacheAndOtherBytes,
            LegacyCopyRootPath: legacyCopyRoot,
            LegacyCopyBytes: legacyCopyBytes,
            AvailableFreeSpaceBytes: TryGetAvailableFreeSpace(currentRoot));
    }

    private AppDataRootTargetPreview PreviewTargetCore(
        string? rawPickedPath,
        bool isResetToDefault,
        DriveType? driveTypeOverride,
        bool? isTransientBusOverride,
        IEnumerable<string>? cloudSyncRootsOverride,
        CancellationToken cancellationToken)
    {
        string defaultRoot = Path.TrimEndingDirectorySeparator(
            AppDataRootBootstrapStore.GetAnchorRootPath(_isMicrosoftStore, _localAppDataPath, _userProfilePath));
        string currentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_currentRootProvider()));

        string resolvedCandidate = isResetToDefault
            ? defaultRoot
            : AppDataRootBootstrapStore.ResolvePickedAppDataRootPath(rawPickedPath ?? string.Empty);

        StoragePathSlotSnapshot slots = _activeSlotsProvider();
        StoragePathValidationResult validation = StoragePathMutualExclusionValidator.ValidateCandidate(
            StoragePathSlot.AppDataRoot,
            resolvedCandidate,
            slots,
            _isMicrosoftStore,
            userProfileOverride: _userProfilePath,
            localAppDataOverride: _localAppDataPath,
            driveTypeOverride: driveTypeOverride,
            isTransientBusOverride: isTransientBusOverride,
            cloudSyncRootsOverride: cloudSyncRootsOverride);

        if (validation.IsValid && ProfileOwnership.Conflict(validation.NormalizedPath,
                _isMicrosoftStore, _localAppDataPath, _userProfilePath, _writeRegistryMirror) is { } conflict)
            validation = new StoragePathValidationResult(StoragePathValidationProblem.OverlapsAppDataRoot,
                validation.NormalizedPath, conflict);

        if (!validation.IsValid)
        {
            return new AppDataRootTargetPreview(
                IsValid: false,
                Problem: validation.Problem,
                NormalizedTargetPath: validation.NormalizedPath,
                ConflictingPath: validation.ConflictingPath,
                ExistingProfileDetected: false,
                ExistingProfileSchemaTooNew: false,
                SourceFileCount: 0,
                SourceBytes: 0L,
                TargetAvailableFreeSpaceBytes: null,
                HasSufficientSpace: false);
        }

        string targetRoot = validation.NormalizedPath;
        bool existingProfile = !PathsEqual(targetRoot, currentRoot) &&
            StoreProfileUpgrade.HasProfileFiles(Path.Combine(targetRoot, "data"));
        bool schemaTooNew = false;
        if (existingProfile)
        {
            try { ProfileCompatibility.RequireSupported(Path.Combine(targetRoot, "data")); }
            catch (ProfileVersionException) { schemaTooNew = true; }
        }

        (int srcCount, long srcBytes) = MeasureCopyablePayload(currentRoot, cancellationToken);
        long? freeBytes = TryGetAvailableFreeSpace(targetRoot);
        long requiredBytes = srcBytes + Math.Max(MinimumReserveBytes, srcBytes / 20);
        bool sufficientSpace = freeBytes is null || freeBytes.Value >= requiredBytes;

        return new AppDataRootTargetPreview(
            IsValid: true,
            Problem: StoragePathValidationProblem.None,
            NormalizedTargetPath: targetRoot,
            ConflictingPath: null,
            ExistingProfileDetected: existingProfile,
            ExistingProfileSchemaTooNew: schemaTooNew,
            SourceFileCount: srcCount,
            SourceBytes: srcBytes,
            TargetAvailableFreeSpaceBytes: freeBytes,
            HasSufficientSpace: sufficientSpace);
    }

    private AppDataRootCommitResult ExecuteCommitCore(
        AppDataRootCommitRequest request,
        DriveType? driveTypeOverride,
        bool? isTransientBusOverride,
        IEnumerable<string>? cloudSyncRootsOverride,
        CancellationToken cancellationToken)
    {
        string defaultRoot = Path.TrimEndingDirectorySeparator(
            AppDataRootBootstrapStore.GetAnchorRootPath(_isMicrosoftStore, _localAppDataPath, _userProfilePath));
        string currentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_currentRootProvider()));

        AppDataRootTargetPreview preview = PreviewTargetCore(
            request.ResetToDefault ? defaultRoot : request.TargetRootPath,
            isResetToDefault: request.ResetToDefault,
            driveTypeOverride: driveTypeOverride,
            isTransientBusOverride: isTransientBusOverride,
            cloudSyncRootsOverride: cloudSyncRootsOverride,
            cancellationToken: cancellationToken);

        if (!preview.IsValid)
        {
            return new AppDataRootCommitResult(
                Succeeded: false,
                FinalRootPath: preview.NormalizedTargetPath,
                CopiedFileCount: 0,
                CopiedBytes: 0,
                ErrorCode: preview.Problem.ToString(),
                ErrorDetail: preview.ConflictingPath);
        }

        string targetRoot = preview.NormalizedTargetPath;
        if (PathsEqual(targetRoot, currentRoot))
        {
            return new AppDataRootCommitResult(
                Succeeded: true,
                FinalRootPath: targetRoot,
                CopiedFileCount: 0,
                CopiedBytes: 0,
                ErrorCode: null,
                ErrorDetail: null);
        }

        string currentDataDir = Path.Combine(currentRoot, "data");
        string targetDataDir = Path.Combine(targetRoot, "data");
        string? legacyCopyToRecord = File.Exists(Path.Combine(currentDataDir, "settings.json"))
            ? currentRoot
            : null;

        if (preview.ExistingProfileSchemaTooNew)
            return new(false, targetRoot, 0, 0, "ExistingProfileSchemaTooNew", targetDataDir);
        ProfileSession.ValidateOwner(targetRoot);
        ProfileTransfer.CheckIdle(currentRoot);
        using var lease = ChannelRegistry.Lock(targetRoot, ".deskbox-writer.lock");
        StoreProfileUpgrade.RecoverTransfer(targetRoot);
        ProfileTransfer.CheckIdle(targetRoot);

        if (request.ConnectExistingProfile && !request.ResetToDefault)
        {
            string targetSettings = Path.Combine(targetDataDir, "settings.json");
            if (!File.Exists(targetSettings))
            {
                return new AppDataRootCommitResult(
                    false, targetRoot, 0, 0, "MissingExistingProfile", targetSettings);
            }

            ProfileTransfer.Reconnect(targetRoot, RebaseConnectedProfile);
            ProfileOwnership.Retire(legacyCopyToRecord, targetRoot);

            AppDataRootBootstrapStore.SaveCustomRoot(
                _isMicrosoftStore,
                _localAppDataPath,
                _userProfilePath,
                customRootPath: PathsEqual(targetRoot, defaultRoot) ? null : targetRoot,
                legacyCopyRootPath: legacyCopyToRecord,
                writeRegistryMirror: _writeRegistryMirror);

            (int existingFiles, long existingBytes) = MeasureCopyablePayload(targetRoot, cancellationToken);
            return new AppDataRootCommitResult(
                Succeeded: true,
                FinalRootPath: targetRoot,
                CopiedFileCount: existingFiles,
                CopiedBytes: existingBytes,
                ErrorCode: null,
                ErrorDetail: null);
        }

        if (!preview.HasSufficientSpace)
        {
            return new AppDataRootCommitResult(
                false, targetRoot, 0, 0, "InsufficientDiskSpace", null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var (copiedCount, copiedBytes) = MeasureCopyablePayload(currentRoot, cancellationToken);
        if (StoreProfileUpgrade.HasProfileFiles(currentDataDir))
        {
            string sourceBackups = Path.Combine(currentRoot, "backups");
            if (Directory.Exists(sourceBackups))
                StoreProfileUpgrade.CopyTree(sourceBackups, Path.Combine(targetRoot, "backups"), keepBoth: true);
            var original = ProfileFingerprint.Observe(currentRoot);
            var previous = StoreProfileUpgrade.HasProfileFiles(targetDataDir)
                ? ProfileFingerprint.Observe(targetRoot) : null;
            var receipt = ProfileTransfer.Publish(currentRoot, targetRoot, original, previous, null, null);
            try
            {
                ProfileTransfer.Confirm(targetRoot, receipt);
                // Relocation preserves the logical profile across paths.
                ProfileDocuments.Save(targetRoot, original with
                {
                    Digest = receipt.Proposed.Digest, Revision = receipt.Proposed.Revision,
                    OwnerSid = ChannelRegistry.UserSid, CommittedTransfer = receipt.Token
                });
            }
            catch
            {
                StoreProfileUpgrade.RecoverTransfer(targetRoot);
                throw;
            }
        }
        else if (preview.ExistingProfileDetected)
            return new(false, targetRoot, 0, 0, "MissingExistingProfile", currentDataDir);

        ProfileOwnership.Retire(legacyCopyToRecord, targetRoot);
        AppDataRootBootstrapStore.SaveCustomRoot(
            _isMicrosoftStore,
            _localAppDataPath,
            _userProfilePath,
            customRootPath: PathsEqual(targetRoot, defaultRoot) ? null : targetRoot,
            legacyCopyRootPath: legacyCopyToRecord,
            writeRegistryMirror: _writeRegistryMirror);

        return new AppDataRootCommitResult(
            Succeeded: true,
            FinalRootPath: targetRoot,
            CopiedFileCount: copiedCount,
            CopiedBytes: copiedBytes,
            ErrorCode: null,
            ErrorDetail: null);
    }

    private AppDataLegacyCopyCleanupResult CleanupLegacyCopyCore(CancellationToken cancellationToken)
    {
        AppDataRootBootstrapDocument? doc = AppDataRootBootstrapStore.ReadCurrentDocument(
            _isMicrosoftStore,
            _localAppDataPath,
            _userProfilePath);
        string currentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_currentRootProvider()));
        string defaultRoot = Path.TrimEndingDirectorySeparator(
            AppDataRootBootstrapStore.GetAnchorRootPath(_isMicrosoftStore, _localAppDataPath, _userProfilePath));

        string? legacyRoot = TryNormalizeLegacyCopyRoot(doc?.LegacyCopyRootPath);
        if (string.IsNullOrWhiteSpace(legacyRoot))
        {
            return new AppDataLegacyCopyCleanupResult(true, 0L, 0);
        }

        string normalizedLegacy = legacyRoot;
        if (PathsEqual(normalizedLegacy, currentRoot) ||
            AppDataRootBootstrapStore.HasReparsePointInExistingAncestors(normalizedLegacy))
        {
            AppDataRootBootstrapStore.SaveCustomRoot(
                _isMicrosoftStore,
                _localAppDataPath,
                _userProfilePath,
                doc?.CustomRootPath,
                legacyCopyRootPath: null,
                writeRegistryMirror: _writeRegistryMirror);
            return new AppDataLegacyCopyCleanupResult(true, 0L, 0);
        }

        if (!ProfileOwnership.MayClean(normalizedLegacy, currentRoot, _isMicrosoftStore, _localAppDataPath,
                _userProfilePath, _writeRegistryMirror))
            return new AppDataLegacyCopyCleanupResult(false, 0, 1);
        using var legacyLease = ChannelRegistry.Lock(normalizedLegacy, ".deskbox-writer.lock");
        if (!ProfileOwnership.TryGetVerifiedFiles(normalizedLegacy, currentRoot, _isMicrosoftStore, _localAppDataPath,
                _userProfilePath, _writeRegistryMirror, out var verified)) return new(false, 0, 1);

        long freedBytes = 0L;
        int lockedCount = 0;

        // Only delete DeskBox-owned subdirectories ("data", "backups", "cache") and logs;
        // if normalizedLegacy is the default anchor root, preserve data-root.json & updates!
        foreach (string subName in new[] { "data", "backups", "cache" })
        {
            string subPath = Path.Combine(normalizedLegacy, subName);
            DeleteDirectoryFilesCounting(subPath, ref freedBytes, ref lockedCount, cancellationToken, verified);
        }

        if (!PathsEqual(normalizedLegacy, defaultRoot))
        {
            foreach (string logName in new[]
                     {
                         "DeskBox.log", "DeskBox.log.1",
                         "DeskBox.Settings.log", "DeskBox.Studio.log",
                         "startup-ledger.json", "pending-protocol-uri.txt"
                     })
            {
                TryDeleteSingleFileCounting(Path.Combine(normalizedLegacy, logName), ref freedBytes, ref lockedCount);
            }

            if (lockedCount == 0)
            {
                foreach (string name in new[] { ProfileDocuments.StampName, ProfileDocuments.StampName + ".bak",
                    ProfileOwnership.Retirement, ProfileOwnership.Retirement + ".bak" })
                    TryDeleteSingleFileCounting(Path.Combine(normalizedLegacy, name), ref freedBytes, ref lockedCount);
                legacyLease.Dispose();
                TryDeleteSingleFileCounting(Path.Combine(normalizedLegacy, ".deskbox-writer.lock"), ref freedBytes, ref lockedCount);
                // Non-recursive: a user file beside the managed data always wins.
                StorageMigrationNativeMethods.TryDeleteEmptyDirectory(normalizedLegacy);
            }
        }

        if (lockedCount == 0)
        {
            AppDataRootBootstrapStore.SaveCustomRoot(
                _isMicrosoftStore,
                _localAppDataPath,
                _userProfilePath,
                doc?.CustomRootPath,
                legacyCopyRootPath: null,
                writeRegistryMirror: _writeRegistryMirror);
        }

        return new AppDataLegacyCopyCleanupResult(lockedCount == 0, freedBytes, lockedCount);
    }

    // The retained old-location copy is read from data-root.json or the registry
    // mirror, both user-writable: a malformed value must read as "no legacy copy"
    // instead of faulting the overview or the cleanup out of Path.GetFullPath.
    private static string? TryNormalizeLegacyCopyRoot(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
        }
        catch
        {
            return null;
        }
    }

    private static void RebaseConnectedProfile(string stage, string finalData)
    {
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string jsonFile in Directory.EnumerateFiles(stage, "*.json", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(jsonFile);
            if (name is not ("settings.json" or "widget-layout.json" or "todo.json" or "quick-capture.json"))
                continue;
            ExtractEmbeddedDataPrefixes(File.ReadAllText(jsonFile, Encoding.UTF8), prefixes);
        }
        prefixes.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(finalData)) + "\\");
        foreach (string prefix in prefixes)
            StoreUserAssetMigrationFileOps.RebaseMigratedJsonStorePaths(prefix.TrimEnd('\\'), stage, finalData);
    }

    private static void ExtractEmbeddedDataPrefixes(string rawJson, HashSet<string> prefixes)
    {
        ReadOnlySpan<string> markers = [@"\\data\\widgets\\", @"\\data\\quick-capture\\", @"\\data\\clipboard\\", @"\\data\\custom-widgets\\", @"\\data\\widget-assets\\"];
        foreach (string marker in markers)
        {
            int idx = rawJson.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx <= 2)
            {
                continue;
            }

            int quoteStart = rawJson.LastIndexOf('"', idx);
            if (quoteStart < 0)
            {
                continue;
            }

            string rawPrefix = rawJson[(quoteStart + 1)..(idx + "\\\\data\\\\".Length)]
                .Replace("\\\\", "\\", StringComparison.Ordinal);
            if (Path.IsPathFullyQualified(rawPrefix))
            {
                prefixes.Add(rawPrefix);
            }
        }
    }

    private static (int FileCount, long TotalBytes) MeasureCopyablePayload(string rootPath, CancellationToken cancellationToken)
    {
        int count = 0;
        long bytes = 0;
        foreach (string sub in new[] { "data", "backups" })
        {
            string dir = Path.Combine(rootPath, sub);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        FileInfo fi = new(file);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            count++;
                            bytes += fi.Length;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        return (count, bytes);
    }

    private static long MeasureDirectoryBytes(
        string directoryPath,
        CancellationToken cancellationToken,
        string? excludeTopFileName = null)
    {
        if (!Directory.Exists(directoryPath))
        {
            return 0L;
        }

        long total = 0L;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (excludeTopFileName is not null &&
                        string.Equals(Path.GetFileName(file), excludeTopFileName, StringComparison.OrdinalIgnoreCase) &&
                        PathsEqual(Path.GetDirectoryName(file) ?? string.Empty, directoryPath))
                    {
                        continue;
                    }

                    FileInfo fi = new(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        total += fi.Length;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return total;
    }

    private static void DeleteDirectoryFilesCounting(
        string dirPath,
        ref long freedBytes,
        ref int lockedCount,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, FileService.FileTransferSourceIdentity> verified)
    {
        if (!Directory.Exists(dirPath))
        {
            return;
        }

        try
        {
            ManagedPath.RejectLink(dirPath);
            foreach (string path in Directory.EnumerateFileSystemEntries(dirPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ManagedPath.RejectLink(path);
                if (Directory.Exists(path))
                    DeleteDirectoryFilesCounting(path, ref freedBytes, ref lockedCount, cancellationToken, verified);
                else if (verified.TryGetValue(path, out var expected))
                    TryDeleteSingleFileCounting(path, ref freedBytes, ref lockedCount, expected);
                else lockedCount++;
            }
            if (lockedCount == 0) StorageMigrationNativeMethods.TryDeleteEmptyDirectory(dirPath);
            if (Directory.Exists(dirPath) && lockedCount == 0) lockedCount++;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            lockedCount++;
        }
    }

    private static void TryDeleteSingleFileCounting(string filePath, ref long freedBytes, ref int lockedCount,
        FileService.FileTransferSourceIdentity? expected = null)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            ManagedPath.RejectLink(filePath);
            expected ??= FileService.TryCaptureSourceIdentity(filePath);
            if (expected is not { } stamp || !FileService.TryDeleteFileByIdentity(filePath, stamp))
            {
                lockedCount++;
                return;
            }
            freedBytes += stamp.Length;
        }
        catch
        {
            lockedCount++;
        }
    }


    private static long? TryGetAvailableFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(left),
            Path.TrimEndingDirectorySeparator(right),
            StringComparison.OrdinalIgnoreCase);
}
