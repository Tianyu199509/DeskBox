using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Platform;
using DeskBox.Services.Distribution;
using Microsoft.Win32;

namespace DeskBox.Services;

public sealed class AppDataRootBootstrapDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string? CustomRootPath { get; set; }
    // Optional for bootstrap pointers predating stable profile identities.
    public string? ProfileId { get; set; }

    public string? LegacyCopyRootPath { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(AppDataRootBootstrapDocument))]
internal sealed partial class AppDataRootBootstrapJsonContext : JsonSerializerContext
{
}

internal enum AppDataRootBootstrapState
{
    DefaultRoot = 0,
    CustomRootReady = 1,
    CustomRootOfflineOrUnavailable = 2,
}

internal readonly record struct AppDataRootBootstrapResolution(
    AppDataRootBootstrapState State,
    string EffectiveRootPath,
    string? ConfiguredCustomRootPath,
    string? LegacyCopyRootPath);

/// <summary>
/// Manages the pre-settings bootstrap pointer (<c>data-root.json</c> under the
/// channel's default Medium-IL anchor directory, mirrored to <c>HKCU\Software\DeskBox</c>
/// for self-healing) so users can relocate the application and feature-widget data
/// directory without breaking companion processes, MSIX Store resets, or single-instance locks.
/// </summary>
internal static class AppDataRootBootstrapStore
{
    public const string BootstrapFileName = "data-root.json";
    public const string DefaultCustomFolderName = "DeskBoxData";
    internal const string RegistrySubKeyPath = @"Software\DeskBox";
    internal const string DirectCustomRootRegistryValue = "DirectCustomDataRoot";
    internal const string StoreCustomRootRegistryValue = "StoreCustomDataRoot";
    internal const string DirectLegacyCopyRegistryValue = "DirectLegacyDataCopyRoot";
    internal const string StoreLegacyCopyRegistryValue = "StoreLegacyDataCopyRoot";

    public static string GetAnchorRootPath(
        bool isMicrosoftStore,
        string localAppDataPath,
        string userProfilePath)
    {
        if (isMicrosoftStore && !string.IsNullOrWhiteSpace(userProfilePath))
        {
            return Path.GetFullPath(Path.Combine(
                userProfilePath,
                DeskBoxDataPathService.StoreDurableRootDirectoryName));
        }

        return Path.GetFullPath(Path.Combine(localAppDataPath, "DeskBox"));
    }

    public static string GetBootstrapFilePath(string anchorRootPath) =>
        Path.Combine(anchorRootPath, BootstrapFileName);

    public static AppDataRootBootstrapResolution Resolve(
        bool isMicrosoftStore,
        string localAppDataPath,
        string userProfilePath,
        bool allowRegistrySelfHeal = true)
    {
        string defaultRoot = GetAnchorRootPath(isMicrosoftStore, localAppDataPath, userProfilePath);
        string bootstrapFile = GetBootstrapFilePath(defaultRoot);

        AppDataRootBootstrapDocument? doc;
        try
        {
            string physical = StoreMigrationPaths.Physical(bootstrapFile);
            ManagedPath.CheckTree(physical);
            doc = TryReadBootstrapFile(physical);
            // A registry mirror may recover a missing file. It must not hide
            // a corrupt, unreadable or redirected pointer to another profile.
            if (doc == null && ManagedPath.Attributes(physical) != null)
                return new(AppDataRootBootstrapState.CustomRootOfflineOrUnavailable, defaultRoot, bootstrapFile, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(AppDataRootBootstrapState.CustomRootOfflineOrUnavailable, defaultRoot, bootstrapFile, null);
        }
        bool healedFromRegistry = false;

        if (doc is null && allowRegistrySelfHeal)
        {
            doc = TryReadRegistryMirror(isMicrosoftStore);
            healedFromRegistry = doc is not null;
        }

        if (doc?.SchemaVersion > AppDataRootBootstrapDocument.CurrentSchemaVersion)
            return new(AppDataRootBootstrapState.CustomRootOfflineOrUnavailable, defaultRoot, bootstrapFile, null);

        string? rawCustom = doc?.CustomRootPath?.Trim();
        string? rawLegacyCopy = NormalizeOptionalSafePath(doc?.LegacyCopyRootPath);
        if (string.IsNullOrWhiteSpace(rawCustom))
        {
            return new AppDataRootBootstrapResolution(
                AppDataRootBootstrapState.DefaultRoot,
                defaultRoot,
                ConfiguredCustomRootPath: null,
                LegacyCopyRootPath: rawLegacyCopy);
        }

        if (!IsSafeConfiguredRootSyntax(
                rawCustom,
                isMicrosoftStore,
                localAppDataPath,
                userProfilePath,
                out string normalizedCustomRoot))
        {
            return new AppDataRootBootstrapResolution(
                AppDataRootBootstrapState.CustomRootOfflineOrUnavailable,
                defaultRoot,
                ConfiguredCustomRootPath: bootstrapFile,
                LegacyCopyRootPath: rawLegacyCopy);
        }

        if (PathsEqual(normalizedCustomRoot, defaultRoot))
        {
            return new AppDataRootBootstrapResolution(
                AppDataRootBootstrapState.DefaultRoot,
                defaultRoot,
                ConfiguredCustomRootPath: null,
                LegacyCopyRootPath: rawLegacyCopy);
        }

        if (!IsRootVolumeAccessible(normalizedCustomRoot) ||
            !IsAvailableProfile(normalizedCustomRoot, doc?.ProfileId, isMicrosoftStore))
        {
            return new AppDataRootBootstrapResolution(
                AppDataRootBootstrapState.CustomRootOfflineOrUnavailable,
                defaultRoot,
                ConfiguredCustomRootPath: normalizedCustomRoot,
                LegacyCopyRootPath: rawLegacyCopy);
        }

        if (healedFromRegistry)
        {
            TryWriteBootstrapFileQuietly(bootstrapFile, new AppDataRootBootstrapDocument
            {
                CustomRootPath = normalizedCustomRoot,
                ProfileId = doc?.ProfileId,
                LegacyCopyRootPath = rawLegacyCopy,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
        }

        return new AppDataRootBootstrapResolution(
            AppDataRootBootstrapState.CustomRootReady,
            normalizedCustomRoot,
            ConfiguredCustomRootPath: normalizedCustomRoot,
            LegacyCopyRootPath: rawLegacyCopy);
    }

    private static bool IsAvailableProfile(string root, string? expected, bool requireData)
    {
        try
        {
            var data = Path.Combine(root, "data");
            ManagedPath.CheckTree(StoreMigrationPaths.Physical(data));
            if (expected != null && (!Guid.TryParseExact(expected, "N", out _) ||
                ProfileDocuments.Stamp(root)?.ProfileId != expected)) return false;
            if ((!requireData && expected == null) || Directory.Exists(data)) return true;
            // Crash between renames: the previous profile is recoverable
            // under the writer lease, even though data/ is temporarily absent.
            return StoreProfileUpgrade.InspectTransfer(root) is { Length: > 0 };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The active Direct pointer is authoritative even while its volume is offline.
    // Unlike discovery of other installed editions, migration must never select
    // a retained copy just because its settings file is easier to reach.
    internal static string DirectMigrationRoot(string local, string user, bool allowRegistry) =>
        MigrationRoot(false, local, user, allowRegistry);

    internal static string MigrationRoot(bool store, string local, string user, bool allowRegistry, bool requireAvailable = true)
    {
        string anchor = GetAnchorRootPath(store, local, user);
        string file = GetBootstrapFilePath(StoreMigrationPaths.Physical(anchor));
        ManagedPath.CheckTree(file);
        var document = ManagedPath.Attributes(file) != null
            ? TryReadBootstrapFile(file) ?? throw new InvalidDataException("Cannot read the profile location.")
            : allowRegistry ? TryReadRegistryMirror(store) : null;
        if (document?.SchemaVersion > AppDataRootBootstrapDocument.CurrentSchemaVersion)
            throw new InvalidDataException("The profile location was written by a newer version.");
        if (string.IsNullOrWhiteSpace(document?.CustomRootPath)) return anchor;
        if (!IsSafeConfiguredRootSyntax(document.CustomRootPath, store, local, user, out string configured))
            throw new InvalidDataException("Invalid profile location.");
        if (PathsEqual(configured, anchor)) return anchor;
        if (requireAvailable && !IsAvailableProfile(configured, document.ProfileId, requireData: true))
            throw StoreProfileUpgrade.MissingSource(offline: true);
        return configured;
    }

    public static string? TryPeekCustomRootFromAnchor(
        string anchorRootPath,
        bool isMicrosoftStore,
        string localAppDataPath,
        string userProfilePath)
    {
        AppDataRootBootstrapDocument? doc = TryReadBootstrapFile(GetBootstrapFilePath(anchorRootPath));
        if (doc is null || string.IsNullOrWhiteSpace(doc.CustomRootPath))
        {
            return null;
        }

        return IsSafeConfiguredRootSyntax(
            doc.CustomRootPath,
            isMicrosoftStore,
            localAppDataPath,
            userProfilePath,
            out string normalized) &&
            !PathsEqual(normalized, anchorRootPath) &&
            !HasReparsePointInExistingAncestors(normalized)
            ? normalized
            : null;
    }

    public static AppDataRootBootstrapDocument? ReadCurrentDocument(
        bool isMicrosoftStore,
        string localAppDataPath,
        string userProfilePath)
    {
        string anchorRoot = GetAnchorRootPath(isMicrosoftStore, localAppDataPath, userProfilePath);
        string path = GetBootstrapFilePath(anchorRoot);
        return ManagedPath.Attributes(path) == null ? TryReadRegistryMirror(isMicrosoftStore) : TryReadBootstrapFile(path);
    }

    public static void SaveCustomRoot(
        bool isMicrosoftStore,
        string localAppDataPath,
        string userProfilePath,
        string? customRootPath,
        string? legacyCopyRootPath,
        bool writeRegistryMirror = true)
    {
        string anchorRoot = GetAnchorRootPath(isMicrosoftStore, localAppDataPath, userProfilePath);
        string bootstrapPath = StoreMigrationPaths.Physical(GetBootstrapFilePath(anchorRoot));
        ManagedPath.CheckTree(bootstrapPath);
        string? normalizedCustom = string.IsNullOrWhiteSpace(customRootPath)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(customRootPath.Trim()));
        string? normalizedLegacy = NormalizeOptionalSafePath(legacyCopyRootPath);

        if (normalizedCustom is not null && PathsEqual(normalizedCustom, anchorRoot))
        {
            normalizedCustom = null;
        }

        if (normalizedCustom is null && normalizedLegacy is null)
        {
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(bootstrapPath);
            if (ManagedPath.Attributes(bootstrapPath) != null)
                throw new IOException("Unable to remove the previous data location.");
            if (writeRegistryMirror)
            {
                TryWriteRegistryMirror(isMicrosoftStore, null, null);
            }

            return;
        }

        var doc = new AppDataRootBootstrapDocument
        {
            SchemaVersion = AppDataRootBootstrapDocument.CurrentSchemaVersion,
            CustomRootPath = normalizedCustom,
            ProfileId = normalizedCustom == null || !Directory.Exists(normalizedCustom)
                ? null : ProfileDocuments.Stamp(normalizedCustom)?.ProfileId,
            LegacyCopyRootPath = normalizedLegacy,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        Directory.CreateDirectory(anchorRoot);
        string json = JsonSerializer.Serialize(doc, AppDataRootBootstrapJsonContext.Default.AppDataRootBootstrapDocument);
        string tempPath = $"{bootstrapPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            StoreUserAssetMigrationFileOps.MoveFileOverwrite(tempPath, bootstrapPath);
        }
        finally
        {
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(tempPath);
        }

        if (writeRegistryMirror)
        {
            TryWriteRegistryMirror(isMicrosoftStore, normalizedCustom, normalizedLegacy, doc.ProfileId);
        }
    }

    /// <summary>
    /// Normalizes a folder picked in the folder picker: drive roots (<c>D:\</c>) and
    /// non-empty unrelated directories (<c>D:\Apps</c>) automatically scope to a clean
    /// <c>DeskBoxData</c> child folder unless the folder already holds a DeskBox
    /// <c>data\settings.json</c> profile or is already named <c>DeskBoxData</c> / <c>.deskbox</c>.
    /// </summary>
    public static string ResolvePickedAppDataRootPath(string pickedPath)
    {
        if (string.IsNullOrWhiteSpace(pickedPath))
        {
            return string.Empty;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(pickedPath.Trim());
        }
        catch
        {
            return pickedPath.Trim();
        }

        if (ManagedStoragePathService.IsDriveOrShareRoot(normalized))
        {
            return Path.Combine(normalized, DefaultCustomFolderName);
        }

        string trimmed = Path.TrimEndingDirectorySeparator(normalized);
        string leafName = Path.GetFileName(trimmed);
        if (string.Equals(leafName, DefaultCustomFolderName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(leafName, DeskBoxDataPathService.StoreDurableRootDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            File.Exists(Path.Combine(trimmed, "data", "settings.json")))
        {
            return trimmed;
        }

        try
        {
            if (Directory.Exists(trimmed) && Directory.EnumerateFileSystemEntries(trimmed).Any())
            {
                return Path.Combine(trimmed, DefaultCustomFolderName);
            }
        }
        catch
        {
        }

        return trimmed;
    }

    internal static bool IsSafeConfiguredRootSyntax(
        string? candidatePath,
        bool isMicrosoftStore,
        string localAppDataPath,
        string userProfilePath,
        out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        string trimmed = candidatePath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return false;
            }

            string full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) ||
                ManagedStoragePathService.IsDriveOrShareRoot(full))
            {
                return false;
            }

            normalizedPath = Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return false;
        }

        // Never allow Low-IL writable LocalLow as an execution/settings root.
        if (!string.IsNullOrWhiteSpace(userProfilePath))
        {
            string localLow = Path.Combine(userProfilePath, "AppData", "LocalLow");
            if (PathsOverlap(normalizedPath, localLow))
            {
                return false;
            }

            string legacyStoreAppData = Path.Combine(
                userProfilePath,
                "DeskBox",
                DeskBoxDataPathService.LegacyStoreDurableSubdirectoryName);
            string legacyStoreRecovery = Path.Combine(
                userProfilePath,
                "DeskBox",
                DeskBoxDataPathService.LegacyStoreDurableRecoverySubdirectoryName);
            if (PathsOverlap(normalizedPath, legacyStoreAppData) ||
                PathsOverlap(normalizedPath, legacyStoreRecovery))
            {
                return false;
            }
        }

        // Store MSIX builds cannot use virtualized LocalAppData / RoamingAppData.
        if (isMicrosoftStore)
        {
            if (!string.IsNullOrWhiteSpace(localAppDataPath) &&
                ManagedStoragePathService.IsSameOrDescendant(normalizedPath, localAppDataPath))
            {
                return false;
            }

            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming) &&
                ManagedStoragePathService.IsSameOrDescendant(normalizedPath, roaming))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(userProfilePath))
            {
                string profileLocal = Path.Combine(userProfilePath, "AppData", "Local");
                string profileRoaming = Path.Combine(userProfilePath, "AppData", "Roaming");
                if (ManagedStoragePathService.IsSameOrDescendant(normalizedPath, profileLocal) ||
                    ManagedStoragePathService.IsSameOrDescendant(normalizedPath, profileRoaming))
                {
                    return false;
                }
            }
        }

        // Reject Windows/ProgramFiles/ProgramData/Desktop/UserProfile root itself.
        if (!string.IsNullOrWhiteSpace(userProfilePath) &&
            ManagedStoragePathService.IsSameOrDescendant(userProfilePath, normalizedPath))
        {
            return false;
        }

        ReadOnlySpan<Environment.SpecialFolder> protectedFolders =
        [
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.SystemX86,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles,
            Environment.SpecialFolder.CommonProgramFilesX86,
            Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.CommonDesktopDirectory,
        ];
        foreach (Environment.SpecialFolder folder in protectedFolders)
        {
            string sysPath = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(sysPath) && PathsOverlap(normalizedPath, sysPath))
            {
                return false;
            }
        }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData) &&
            ManagedStoragePathService.IsSameOrDescendant(programData, normalizedPath))
        {
            return false;
        }

        return true;
    }

    internal static bool IsRootVolumeAccessible(string normalizedRootPath)
    {
        try
        {
            string? pathRoot = Path.GetPathRoot(normalizedRootPath);
            if (string.IsNullOrWhiteSpace(pathRoot))
            {
                return false;
            }

            var drive = new DriveInfo(pathRoot);
            if (!drive.IsReady)
            {
                return false;
            }

            // A mounted drive can still have a missing or renamed profile.
            // Never create a new profile at the old location on startup.
            _ = Directory.EnumerateFileSystemEntries(normalizedRootPath).FirstOrDefault();

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasReparsePointInExistingAncestors(string fullPath)
    {
        try
        {
            for (DirectoryInfo? current = new(fullPath); current is not null; current = current.Parent)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    private static AppDataRootBootstrapDocument? TryReadBootstrapFile(string bootstrapFilePath)
    {
        try
        {
            bootstrapFilePath = StoreMigrationPaths.Physical(bootstrapFilePath);
            if (!File.Exists(bootstrapFilePath))
            {
                return null;
            }

            FileInfo info = new(bootstrapFilePath);
            if (info.Length <= 0 || info.Length > 64 * 1024 ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            if (HasReparsePointInExistingAncestors(bootstrapFilePath))
            {
                return null;
            }

            string json = File.ReadAllText(bootstrapFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize(
                json,
                AppDataRootBootstrapJsonContext.Default.AppDataRootBootstrapDocument);
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteBootstrapFileQuietly(string bootstrapPath, AppDataRootBootstrapDocument doc)
    {
        try
        {
            string? dir = Path.GetDirectoryName(bootstrapPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(
                doc,
                AppDataRootBootstrapJsonContext.Default.AppDataRootBootstrapDocument);
            string tempPath = $"{bootstrapPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));
                StoreUserAssetMigrationFileOps.MoveFileOverwrite(tempPath, bootstrapPath);
            }
            finally
            {
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(tempPath);
            }
        }
        catch
        {
        }
    }

    private static AppDataRootBootstrapDocument? TryReadRegistryMirror(bool isMicrosoftStore)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistrySubKeyPath, writable: false);
            if (key is null)
            {
                return null;
            }

            string customKey = isMicrosoftStore ? StoreCustomRootRegistryValue : DirectCustomRootRegistryValue;
            string legacyKey = isMicrosoftStore ? StoreLegacyCopyRegistryValue : DirectLegacyCopyRegistryValue;
            string? customVal = key.GetValue(customKey) as string;
            string? legacyVal = key.GetValue(legacyKey) as string;
            if (string.IsNullOrWhiteSpace(customVal) && string.IsNullOrWhiteSpace(legacyVal))
            {
                return null;
            }

            return new AppDataRootBootstrapDocument
            {
                CustomRootPath = string.IsNullOrWhiteSpace(customVal) ? null : customVal.Trim(),
                ProfileId = key.GetValue(customKey + "ProfileId") as string,
                LegacyCopyRootPath = string.IsNullOrWhiteSpace(legacyVal) ? null : legacyVal.Trim(),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteRegistryMirror(bool isMicrosoftStore, string? customRoot, string? legacyCopyRoot,
        string? profileId = null)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RegistrySubKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            string customKey = isMicrosoftStore ? StoreCustomRootRegistryValue : DirectCustomRootRegistryValue;
            string legacyKey = isMicrosoftStore ? StoreLegacyCopyRegistryValue : DirectLegacyCopyRegistryValue;

            if (string.IsNullOrWhiteSpace(customRoot))
            {
                key.DeleteValue(customKey, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(customKey, customRoot, RegistryValueKind.String);
            }

            if (profileId == null) key.DeleteValue(customKey + "ProfileId", throwOnMissingValue: false);
            else key.SetValue(customKey + "ProfileId", profileId, RegistryValueKind.String);

            if (string.IsNullOrWhiteSpace(legacyCopyRoot))
            {
                key.DeleteValue(legacyKey, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(legacyKey, legacyCopyRoot, RegistryValueKind.String);
            }
        }
        catch
        {
        }
    }

    private static string? NormalizeOptionalSafePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return Path.IsPathFullyQualified(trimmed)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed))
                : null;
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

    private static bool PathsOverlap(string left, string right) =>
        ManagedStoragePathService.IsSameOrDescendant(left, right) ||
        ManagedStoragePathService.IsSameOrDescendant(right, left);
}
