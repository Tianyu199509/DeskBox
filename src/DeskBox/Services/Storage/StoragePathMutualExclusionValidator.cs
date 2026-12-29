using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services;

public enum StoragePathSlot
{
    FileWidgetStorage = 0,
    AppDataRoot = 1,
    AutomaticBackup = 2,
    CustomWidgetExport = 3,
}

public enum StoragePathValidationProblem
{
    None = 0,
    InvalidPath = 1,
    DriveOrShareRoot = 2,
    DesktopOverlap = 3,
    SystemOrProfileRoot = 4,
    StoreVirtualizedAppData = 5,
    LowIntegrityAppData = 6,
    NetworkPath = 7,
    RemovableOrTransientDrive = 8,
    CloudSyncedDirectory = 9,
    ReparsePointInChain = 10,
    OverlapsFileWidgetStorage = 11,
    OverlapsAppDataRoot = 12,
    OverlapsAutomaticBackup = 13,
    OverlapsCustomWidgetExport = 14,
}

public readonly record struct StoragePathSlotSnapshot(
    string? FileWidgetStorageRoot,
    string? AppDataRoot,
    string? AutomaticBackupRoot,
    string? CustomWidgetExportRoot);

public readonly record struct StoragePathValidationResult(
    StoragePathValidationProblem Problem,
    string NormalizedPath,
    string? ConflictingPath = null)
{
    public bool IsValid => Problem == StoragePathValidationProblem.None;
}

/// <summary>
/// Enforces mutual disjointness (never equal, ancestor, or descendant) across all
/// four DeskBox storage roots alongside per-slot OS, security, and drive constraints.
/// </summary>
internal static class StoragePathMutualExclusionValidator
{
    public static StoragePathValidationResult ValidateCandidate(
        StoragePathSlot targetSlot,
        string? candidatePath,
        StoragePathSlotSnapshot activePaths,
        bool isStoreChannel,
        string? userDesktopOverride = null,
        string? commonDesktopOverride = null,
        string? userProfileOverride = null,
        string? localAppDataOverride = null,
        string? roamingAppDataOverride = null,
        DriveType? driveTypeOverride = null,
        bool? isTransientBusOverride = null,
        IEnumerable<string>? cloudSyncRootsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return new StoragePathValidationResult(StoragePathValidationProblem.InvalidPath, string.Empty);
        }

        string rawTrimmed = candidatePath.Trim();
        // The local-file engine cannot use UNC export roots. Reject them
        // before probing the share or turning the choice into a default reset.
        if (targetSlot == StoragePathSlot.CustomWidgetExport &&
            rawTrimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return new(StoragePathValidationProblem.NetworkPath, rawTrimmed);

        if (rawTrimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return new StoragePathValidationResult(StoragePathValidationProblem.InvalidPath, rawTrimmed);
        }

        string userDesktop = userDesktopOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        string commonDesktop = commonDesktopOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        string userProfile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = localAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roamingAppData = roamingAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        ManagedStorageRootValidationResult baseResult = ManagedStoragePathService.ValidateStorageRootCandidate(
            rawTrimmed,
            isStoreChannel,
            userDesktop,
            commonDesktop,
            userProfile,
            localAppData,
            roamingAppData);

        if (!baseResult.IsValid)
        {
            bool isCanonicalStoreAnchorForAppData =
                targetSlot == StoragePathSlot.AppDataRoot &&
                isStoreChannel &&
                baseResult.Problem == ManagedStorageRootValidationProblem.SystemOrProfileRoot &&
                !string.IsNullOrWhiteSpace(userProfile) &&
                TryNormalizeSlot(
                    Path.Combine(userProfile, DeskBoxDataPathService.StoreDurableRootDirectoryName),
                    out string canonicalStoreRoot) &&
                string.Equals(baseResult.NormalizedPath, canonicalStoreRoot, StringComparison.OrdinalIgnoreCase);

            if (!isCanonicalStoreAnchorForAppData)
            {
                StoragePathValidationProblem mapped = baseResult.Problem switch
                {
                    ManagedStorageRootValidationProblem.DriveOrShareRoot => StoragePathValidationProblem.DriveOrShareRoot,
                    ManagedStorageRootValidationProblem.DesktopOverlap => StoragePathValidationProblem.DesktopOverlap,
                    ManagedStorageRootValidationProblem.SystemOrProfileRoot => StoragePathValidationProblem.SystemOrProfileRoot,
                    ManagedStorageRootValidationProblem.StoreVirtualizedAppData => StoragePathValidationProblem.StoreVirtualizedAppData,
                    _ => StoragePathValidationProblem.InvalidPath,
                };
                return new StoragePathValidationResult(mapped, baseResult.NormalizedPath);
            }
        }

        string normalized = baseResult.NormalizedPath;

        StorageOutputAliases? aliases;
        try
        {
            // Compare both ways: moving a backup into an existing redirected
            // export root must be rejected just like the reverse operation.
            aliases = StorageOutputAliases.Capture();
            if (targetSlot is StoragePathSlot.FileWidgetStorage or StoragePathSlot.CustomWidgetExport)
            {
                ManagedOutputDirectory.CheckDirectory(normalized);
                if (aliases is not null)
                {
                    string physical = aliases.Resolve(normalized);
                    if (!ManagedPath.Same(normalized, physical)) ManagedOutputDirectory.CheckDirectory(physical);
                    var resolved = ManagedStoragePathService.ValidateStorageRootCandidate(
                        physical, isStoreChannel, aliases.Resolve(userDesktop), aliases.Resolve(commonDesktop),
                        aliases.Resolve(userProfile), aliases.Resolve(localAppData), aliases.Resolve(roamingAppData));
                    if (!resolved.IsValid)
                        return new(StoragePathValidationProblem.ReparsePointInChain, normalized);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return new(StoragePathValidationProblem.ReparsePointInChain, normalized);
        }

        bool Overlaps(string path) => PathsOverlap(normalized, path) ||
            (aliases is not null && aliases.Overlap(normalized, path));

        // Even when AppDataRoot is relocated to a custom drive, keep non-AppData slots out of the
        // channel anchor directory (%LOCALAPPDATA%\DeskBox / %USERPROFILE%\.deskbox) that stores data-root.json
        // and updater staging.
        if (targetSlot != StoragePathSlot.AppDataRoot)
        {
            string anchorRoot = AppDataRootBootstrapStore.GetAnchorRootPath(isStoreChannel, localAppData, userProfile);
            if (TryNormalizeSlot(anchorRoot, out string normalizedAnchor) &&
                Overlaps(normalizedAnchor))
            {
                return new StoragePathValidationResult(
                    StoragePathValidationProblem.OverlapsAppDataRoot,
                    normalized,
                    normalizedAnchor);
            }
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string localLow = Path.Combine(userProfile, "AppData", "LocalLow");
            if (Overlaps(localLow))
            {
                return new StoragePathValidationResult(
                    StoragePathValidationProblem.LowIntegrityAppData,
                    normalized,
                    localLow);
            }
        }

        if (targetSlot is not (StoragePathSlot.FileWidgetStorage or StoragePathSlot.CustomWidgetExport) &&
            AppDataRootBootstrapStore.HasReparsePointInExistingAncestors(normalized))
            return new(StoragePathValidationProblem.ReparsePointInChain, normalized);

        // AppDataRoot carries extra stability/concurrency rules: fixed internal local disk only, no cloud sync.
        if (targetSlot == StoragePathSlot.AppDataRoot)
        {
            if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return new StoragePathValidationResult(StoragePathValidationProblem.NetworkPath, normalized);
            }

            DriveType? effectiveDriveType = driveTypeOverride;
            bool isTransientBus = isTransientBusOverride ?? false;
            if (effectiveDriveType is null || isTransientBusOverride is null)
            {
                string? pathRoot = Path.GetPathRoot(normalized);
                if (!string.IsNullOrWhiteSpace(pathRoot))
                {
                    if (effectiveDriveType is null)
                    {
                        try
                        {
                            effectiveDriveType = new DriveInfo(pathRoot).DriveType;
                        }
                        catch
                        {
                        }
                    }

                    if (isTransientBusOverride is null)
                    {
                        isTransientBus = StorageBusTypeHelper.IsTransientBus(
                            StorageBusTypeHelper.TryGetBusType(pathRoot));
                    }
                }
            }

            if (effectiveDriveType == DriveType.Network)
            {
                return new StoragePathValidationResult(StoragePathValidationProblem.NetworkPath, normalized);
            }

            if (effectiveDriveType is not null && effectiveDriveType != DriveType.Fixed || isTransientBus)
            {
                return new StoragePathValidationResult(
                    StoragePathValidationProblem.RemovableOrTransientDrive,
                    normalized);
            }

            IEnumerable<string> cloudRoots = cloudSyncRootsOverride ?? EnumerateSystemCloudSyncRoots();
            foreach (string cloudRoot in cloudRoots)
            {
                if (!string.IsNullOrWhiteSpace(cloudRoot) &&
                    ManagedStoragePathService.IsSameOrDescendant(normalized, cloudRoot))
                {
                    return new StoragePathValidationResult(
                        StoragePathValidationProblem.CloudSyncedDirectory,
                        normalized,
                        cloudRoot);
                }
            }

            // Relocation copies <current>\data and <current>\backups into the new root. A
            // candidate nested inside the running root would copy the tree into itself (the
            // destination then is a source subdirectory), so it is refused like any other
            // overlap. Equality stays valid: the caller treats it as a no-op change.
            if (TryNormalizeSlot(activePaths.AppDataRoot, out string activeAppDataRoot) &&
                !string.Equals(normalized, activeAppDataRoot, StringComparison.OrdinalIgnoreCase) &&
                ManagedStoragePathService.IsSameOrDescendant(normalized, activeAppDataRoot))
            {
                return new StoragePathValidationResult(
                    StoragePathValidationProblem.OverlapsAppDataRoot,
                    normalized,
                    activeAppDataRoot);
            }
        }

        // Four-way mutual exclusion against all other active slots.
        if (targetSlot != StoragePathSlot.FileWidgetStorage &&
            TryNormalizeSlot(activePaths.FileWidgetStorageRoot, out string fileRoot) &&
            Overlaps(fileRoot))
        {
            return new StoragePathValidationResult(
                StoragePathValidationProblem.OverlapsFileWidgetStorage,
                normalized,
                fileRoot);
        }

        if (targetSlot != StoragePathSlot.AppDataRoot &&
            TryNormalizeSlot(activePaths.AppDataRoot, out string appDataRoot) &&
            Overlaps(appDataRoot))
        {
            return new StoragePathValidationResult(
                StoragePathValidationProblem.OverlapsAppDataRoot,
                normalized,
                appDataRoot);
        }

        if (targetSlot != StoragePathSlot.AutomaticBackup &&
            TryNormalizeSlot(activePaths.AutomaticBackupRoot, out string backupRoot) &&
            Overlaps(backupRoot))
        {
            return new StoragePathValidationResult(
                StoragePathValidationProblem.OverlapsAutomaticBackup,
                normalized,
                backupRoot);
        }

        if (targetSlot != StoragePathSlot.CustomWidgetExport &&
            TryNormalizeSlot(activePaths.CustomWidgetExportRoot, out string exportRoot) &&
            Overlaps(exportRoot))
        {
            return new StoragePathValidationResult(
                StoragePathValidationProblem.OverlapsCustomWidgetExport,
                normalized,
                exportRoot);
        }

        return new StoragePathValidationResult(StoragePathValidationProblem.None, normalized);
    }

    internal static IEnumerable<string> EnumerateSystemCloudSyncRoots()
    {
        string[] vars = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in vars)
        {
            string? val = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(val) && TryNormalizeSlot(val, out string norm) && seen.Add(norm))
            {
                yield return norm;
            }
        }
    }

    internal static bool PathsOverlap(string left, string right) =>
        ManagedStoragePathService.IsSameOrDescendant(left, right) ||
        ManagedStoragePathService.IsSameOrDescendant(right, left);

    private static bool TryNormalizeSlot(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim()));
            return !string.IsNullOrWhiteSpace(normalized);
        }
        catch
        {
            return false;
        }
    }
}
