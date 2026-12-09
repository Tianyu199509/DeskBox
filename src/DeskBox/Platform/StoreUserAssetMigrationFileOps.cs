using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Features.Clipboard;
using DeskBox.Helpers;
using DeskBox.Services;

namespace DeskBox.Platform;

/// <summary>
/// Non-destructive Store data root migrations:
/// - v1: MSIX-virtualized <c>%LOCALAPPDATA%\DeskBox</c> (<c>Packages\&lt;PFN&gt;\LocalCache\Local\DeskBox</c>)
///   and <c>%LOCALAPPDATA%\DeskBox-Recovery</c> into durable unvirtualized user storage.
/// - v2: Legacy v1.6.0 Store <c>%USERPROFILE%\DeskBox\.appdata</c> and <c>.appdata-recovery</c>
///   into standalone <c>%USERPROFILE%\.deskbox</c> and <c>%USERPROFILE%\.deskbox-recovery</c> so
///   the user-facing <c>%USERPROFILE%\DeskBox</c> file-widget folder stays 100% clean.
/// </summary>
internal static class StoreUserAssetMigrationFileOps
{
    internal const string MigrationSentinelFileName = ".store-localcache-migrated.v1";
    internal const string MigrationInProgressMarkerFileName = ".store-localcache-migrating.v1";
    internal const string RootSplitMigrationSentinelFileName = ".store-root-migrated.v2";
    internal const string RootSplitMigrationInProgressMarkerFileName = ".store-root-migrating.v2";

    internal static void EnsureStoreDurableRootInitialized(
        string legacyLocalAppDataRoot,
        string durableRootPath,
        string legacyRecoveryRoot,
        string durableRecoveryPath,
        string? legacyStoreAppDataRoot = null,
        string? legacyStoreRecoveryRoot = null)
    {
        if (string.IsNullOrWhiteSpace(durableRootPath))
        {
            return;
        }

        try
        {
            string normalizedDurableRoot = TrimTrailingSeparators(Path.GetFullPath(durableRootPath));
            string durableDataDir = Path.Combine(normalizedDurableRoot, "data");
            string durableSettingsPath = Path.Combine(durableDataDir, "settings.json");

            // Step 1: Migrate v1.6.0 %USERPROFILE%\DeskBox\.appdata -> %USERPROFILE%\.deskbox first when present.
            if (!string.IsNullOrWhiteSpace(legacyStoreAppDataRoot))
            {
                TryMigrateLegacyStoreSubfolderRoot(
                    legacyStoreAppDataRoot,
                    legacyStoreRecoveryRoot,
                    normalizedDurableRoot,
                    durableRecoveryPath);
            }

            if (string.IsNullOrWhiteSpace(legacyLocalAppDataRoot))
            {
                return;
            }

            string normalizedLegacyRoot = TrimTrailingSeparators(Path.GetFullPath(legacyLocalAppDataRoot));
            if (string.Equals(normalizedLegacyRoot, normalizedDurableRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string legacyDataDir = Path.Combine(normalizedLegacyRoot, "data");
            string legacySettingsPath = Path.Combine(legacyDataDir, "settings.json");

            string sentinelPath = Path.Combine(normalizedDurableRoot, MigrationSentinelFileName);
            // A stale sentinel left behind by an earlier empty Store run must not
            // block migrating real Direct data when the Store profile has no settings yet.
            if (File.Exists(sentinelPath) &&
                (File.Exists(durableSettingsPath) || !File.Exists(legacySettingsPath)))
            {
                if (File.Exists(durableSettingsPath) && Directory.Exists(legacyDataDir))
                {
                    // Retry retiring any previously locked MSIX LocalCache shadow directory.
                    TryRetireMigratedLegacyLocalCacheDataDirectory(legacyDataDir, durableSettingsPath);
                }

                return;
            }

            Directory.CreateDirectory(normalizedDurableRoot);
            string inProgressPath = Path.Combine(normalizedDurableRoot, MigrationInProgressMarkerFileName);
            bool allCopiedCleanly = true;

            if (Directory.Exists(legacyDataDir) &&
                (!File.Exists(durableSettingsPath) || File.Exists(inProgressPath)))
            {
                if (!File.Exists(inProgressPath))
                {
                    File.WriteAllText(inProgressPath, "v1\n", Encoding.UTF8);
                }

                allCopiedCleanly &= CopyDirectoryNonDestructive(legacyDataDir, durableDataDir);
                RebaseMigratedJsonStorePaths(legacyDataDir, durableDataDir);
            }

            if (!string.IsNullOrWhiteSpace(legacyRecoveryRoot) &&
                !string.IsNullOrWhiteSpace(durableRecoveryPath))
            {
                string normalizedLegacyRecovery = TrimTrailingSeparators(Path.GetFullPath(legacyRecoveryRoot));
                string normalizedDurableRecovery = TrimTrailingSeparators(Path.GetFullPath(durableRecoveryPath));
                if (!string.Equals(normalizedLegacyRecovery, normalizedDurableRecovery, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(normalizedLegacyRecovery))
                {
                    Directory.CreateDirectory(normalizedDurableRecovery);
                    allCopiedCleanly &= CopyDirectoryNonDestructive(normalizedLegacyRecovery, normalizedDurableRecovery);
                }
            }

            if (allCopiedCleanly)
            {
                File.WriteAllText(sentinelPath, "v1\n", Encoding.UTF8);
                if (File.Exists(inProgressPath))
                {
                    File.Delete(inProgressPath);
                }

                // Retire the physical MSIX LocalCache\Local\DeskBox\data directory
                // after verified migration so Win10 bindflt virtualization no longer
                // shadows real %LOCALAPPDATA%\DeskBox\data for Direct re-imports and
                // cross-channel orphan-folder protection. Never touches Direct's real
                // %LOCALAPPDATA%\DeskBox\data path.
                TryRetireMigratedLegacyLocalCacheDataDirectory(legacyDataDir, durableSettingsPath);
            }
        }
        catch
        {
            // Never block or crash startup if migration encounters a locked file or read-only volume.
        }
    }

    internal static bool TryMigrateLegacyStoreSubfolderRoot(
        string legacyStoreAppDataRoot,
        string? legacyStoreRecoveryRoot,
        string durableRootPath,
        string? durableRecoveryPath)
    {
        if (string.IsNullOrWhiteSpace(legacyStoreAppDataRoot) ||
            string.IsNullOrWhiteSpace(durableRootPath))
        {
            return false;
        }

        string normalizedOldRoot = TrimTrailingSeparators(Path.GetFullPath(legacyStoreAppDataRoot));
        string normalizedNewRoot = TrimTrailingSeparators(Path.GetFullPath(durableRootPath));
        if (string.Equals(normalizedOldRoot, normalizedNewRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string oldDataDir = Path.Combine(normalizedOldRoot, "data");
        string newDataDir = Path.Combine(normalizedNewRoot, "data");
        string oldSettingsPath = Path.Combine(oldDataDir, "settings.json");
        string newSettingsPath = Path.Combine(newDataDir, "settings.json");
        string v2SentinelPath = Path.Combine(normalizedNewRoot, RootSplitMigrationSentinelFileName);
        string v2InProgressPath = Path.Combine(normalizedNewRoot, RootSplitMigrationInProgressMarkerFileName);

        bool hasOldRecovery = !string.IsNullOrWhiteSpace(legacyStoreRecoveryRoot) &&
                              Directory.Exists(legacyStoreRecoveryRoot);

        // If already migrated, still retry cleaning up any residual locked .appdata / .appdata-recovery directories.
        if (File.Exists(v2SentinelPath) && File.Exists(newSettingsPath) && !File.Exists(v2InProgressPath))
        {
            if (Directory.Exists(normalizedOldRoot) || hasOldRecovery)
            {
                TryCleanupRetiredLegacyStoreSubfolders(normalizedOldRoot, legacyStoreRecoveryRoot, newSettingsPath);
            }

            return false;
        }

        bool needsDataCopy = File.Exists(oldSettingsPath) &&
                             (!File.Exists(newSettingsPath) || File.Exists(v2InProgressPath));
        if (!needsDataCopy && !hasOldRecovery)
        {
            return false;
        }

        Directory.CreateDirectory(normalizedNewRoot);
        if (!File.Exists(v2InProgressPath))
        {
            File.WriteAllText(v2InProgressPath, "v2\n", Encoding.UTF8);
        }

        bool allCopiedCleanly = true;
        if (Directory.Exists(oldDataDir) && needsDataCopy)
        {
            allCopiedCleanly &= CopyDirectoryNonDestructive(oldDataDir, newDataDir);
            RebaseMigratedJsonStorePaths(oldDataDir, newDataDir);
        }

        // Preserve Direct sync watermark & legacy LocalCache sentinel across the root split.
        foreach (string metaFile in new[] { ".direct-sync-watermark.v1", MigrationSentinelFileName })
        {
            string srcMeta = Path.Combine(normalizedOldRoot, metaFile);
            string dstMeta = Path.Combine(normalizedNewRoot, metaFile);
            if (File.Exists(srcMeta) && !File.Exists(dstMeta))
            {
                try
                {
                    File.Copy(srcMeta, dstMeta, overwrite: false);
                }
                catch
                {
                    allCopiedCleanly = false;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(legacyStoreRecoveryRoot) &&
            !string.IsNullOrWhiteSpace(durableRecoveryPath))
        {
            string normalizedOldRec = TrimTrailingSeparators(Path.GetFullPath(legacyStoreRecoveryRoot));
            string normalizedNewRec = TrimTrailingSeparators(Path.GetFullPath(durableRecoveryPath));
            if (!string.Equals(normalizedOldRec, normalizedNewRec, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(normalizedOldRec))
            {
                Directory.CreateDirectory(normalizedNewRec);
                allCopiedCleanly &= CopyDirectoryNonDestructive(normalizedOldRec, normalizedNewRec);
            }
        }

        if (allCopiedCleanly && (!File.Exists(oldSettingsPath) || File.Exists(newSettingsPath)))
        {
            File.WriteAllText(v2SentinelPath, "v2\n", Encoding.UTF8);
            TryDeleteFileQuietly(v2InProgressPath);
            TryCleanupRetiredLegacyStoreSubfolders(normalizedOldRoot, legacyStoreRecoveryRoot, newSettingsPath);
            return needsDataCopy;
        }

        return false;
    }

    internal static void TryCleanupRetiredLegacyStoreSubfolders(
        string legacyStoreAppDataRoot,
        string? legacyStoreRecoveryRoot,
        string verifiedDurableSettingsPath)
    {
        if (!File.Exists(verifiedDurableSettingsPath))
        {
            return;
        }

        string? parentDeskBoxDir = Path.GetDirectoryName(TrimTrailingSeparators(legacyStoreAppDataRoot));

        TryDeleteDirectoryTreeClearAttributes(legacyStoreAppDataRoot);
        if (!string.IsNullOrWhiteSpace(legacyStoreRecoveryRoot))
        {
            TryDeleteDirectoryTreeClearAttributes(legacyStoreRecoveryRoot);
        }

        // Remove %USERPROFILE%\DeskBox ONLY if it is now completely empty and is NOT the
        // user's configured defaultManagedStorageRootPath. Never touch non-empty folders.
        if (!string.IsNullOrWhiteSpace(parentDeskBoxDir) &&
            Directory.Exists(parentDeskBoxDir) &&
            string.Equals(Path.GetFileName(TrimTrailingSeparators(parentDeskBoxDir)), "DeskBox", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (IsConfiguredManagedStorageRoot(verifiedDurableSettingsPath, parentDeskBoxDir))
                {
                    return;
                }

                if (!Directory.EnumerateFileSystemEntries(parentDeskBoxDir).Any())
                {
                    Directory.Delete(parentDeskBoxDir, recursive: false);
                }
            }
            catch
            {
            }
        }
    }

    private static bool IsConfiguredManagedStorageRoot(string settingsPath, string candidateDir)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(settingsPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                (doc.RootElement.TryGetProperty("defaultManagedStorageRootPath", out JsonElement prop) ||
                 doc.RootElement.TryGetProperty("DefaultManagedStorageRootPath", out prop)) &&
                prop.ValueKind == JsonValueKind.String &&
                prop.GetString() is { Length: > 0 } configured)
            {
                string normCandidate = TrimTrailingSeparators(Path.GetFullPath(candidateDir));
                string normConfigured = TrimTrailingSeparators(Path.GetFullPath(configured.Trim()));
                return string.Equals(normCandidate, normConfigured, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
        }

        return false;
    }

    private static void TryDeleteDirectoryTreeClearAttributes(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            DirectoryInfo root = new(directoryPath);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                }
            }

            foreach (string subDir in Directory.EnumerateDirectories(directoryPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    DirectoryInfo di = new(subDir);
                    if ((di.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        di.Attributes = FileAttributes.Normal;
                    }
                }
                catch
                {
                }
            }

            root.Attributes = FileAttributes.Normal;
            Directory.Delete(directoryPath, recursive: true);
        }
        catch
        {
            // Retry on next launch if an indexer or AV handle temporarily holds a file.
        }
    }

    internal static void EnsureHiddenDirectory(string directoryPath)
    {
        DirectoryInfo info = Directory.CreateDirectory(directoryPath);
        try
        {
            if ((info.Attributes & FileAttributes.Hidden) == 0)
            {
                info.Attributes |= FileAttributes.Hidden;
            }
        }
        catch
        {
            // Attribute stamping is cosmetic and best-effort.
        }
    }

    internal static bool CopyDirectoryNonDestructive(
        string sourceDir,
        string destinationDir,
        bool overwriteExisting = false)
    {
        DirectoryInfo rootInfo = new(sourceDir);
        if (!rootInfo.Exists || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return true;
        }

        Directory.CreateDirectory(destinationDir);
        bool allCopiedCleanly = true;

        foreach (string filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(filePath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                string targetFile = Path.Combine(destinationDir, Path.GetFileName(filePath));
                if (overwriteExisting || !File.Exists(targetFile))
                {
                    File.Copy(filePath, targetFile, overwrite: overwriteExisting);
                }
            }
            catch
            {
                // Skip individual unreadable or locked files and retry on next launch.
                allCopiedCleanly = false;
            }
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                DirectoryInfo subInfo = new(subDir);
                if ((subInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                allCopiedCleanly &= CopyDirectoryNonDestructive(
                    subDir,
                    Path.Combine(destinationDir, subInfo.Name),
                    overwriteExisting);
            }
            catch
            {
                // Skip unreadable subdirectories and retry on next launch.
                allCopiedCleanly = false;
            }
        }

        return allCopiedCleanly;
    }

    internal static void RebaseMigratedJsonStorePaths(string legacyDataDir, string durableDataDir)
    {
        var oldPrefixes = new List<string>(2)
        {
            EnsureTrailingBackslash(legacyDataDir)
        };

        if (Win32Helper.TryGetFinalPath(legacyDataDir, out string physicalLegacyDataDir) &&
            !string.IsNullOrWhiteSpace(physicalLegacyDataDir))
        {
            string withSep = EnsureTrailingBackslash(physicalLegacyDataDir);
            if (!oldPrefixes.Contains(withSep, StringComparer.OrdinalIgnoreCase))
            {
                oldPrefixes.Add(withSep);
            }
        }

        string newPrefix = EnsureTrailingBackslash(durableDataDir);

        string settingsJson = Path.Combine(durableDataDir, "settings.json");
        RewriteJsonPathPrefixesIfPresent(settingsJson, oldPrefixes, newPrefix);
        RewriteJsonPathPrefixesIfPresent(settingsJson + ".bak", oldPrefixes, newPrefix);

        string widgetLayoutJson = Path.Combine(durableDataDir, "widget-layout.json");
        RewriteJsonPathPrefixesIfPresent(widgetLayoutJson, oldPrefixes, newPrefix);
        RewriteJsonPathPrefixesIfPresent(widgetLayoutJson + ".bak", oldPrefixes, newPrefix);

        string quickCaptureJson = Path.Combine(durableDataDir, "quick-capture", "quick-capture.json");
        RewriteJsonPathPrefixesIfPresent(quickCaptureJson, oldPrefixes, newPrefix);
        RewriteJsonPathPrefixesIfPresent(quickCaptureJson + ".bak", oldPrefixes, newPrefix);

        string widgetsDir = Path.Combine(durableDataDir, "widgets");
        if (Directory.Exists(widgetsDir))
        {
            foreach (string todoJson in Directory.EnumerateFiles(widgetsDir, "todo.json*", SearchOption.AllDirectories))
            {
                RewriteJsonPathPrefixesIfPresent(todoJson, oldPrefixes, newPrefix);
            }
        }

        string customWidgetsDir = Path.Combine(durableDataDir, "custom-widgets");
        if (Directory.Exists(customWidgetsDir))
        {
            foreach (string storeJson in Directory.EnumerateFiles(customWidgetsDir, "store.json*", SearchOption.AllDirectories))
            {
                RewriteJsonPathPrefixesIfPresent(storeJson, oldPrefixes, newPrefix);
            }
        }

        string glanceCacheCatalogJson = Path.Combine(durableDataDir, "cache", "glance", "catalog.json");
        RewriteJsonPathPrefixesIfPresent(glanceCacheCatalogJson, oldPrefixes, newPrefix);
        RewriteJsonPathPrefixesIfPresent(glanceCacheCatalogJson + ".bak", oldPrefixes, newPrefix);

        string glanceDir = Path.Combine(durableDataDir, "glance");
        if (Directory.Exists(glanceDir))
        {
            foreach (string glanceJson in Directory.EnumerateFiles(glanceDir, "*.json*", SearchOption.AllDirectories))
            {
                RewriteJsonPathPrefixesIfPresent(glanceJson, oldPrefixes, newPrefix);
            }
        }

        RebaseClipboardStoreFiles(durableDataDir, durableDataDir, oldPrefixes, tryUseMigratedHmacKey: true);
    }

    internal static void RebaseClipboardStoreFiles(
        string stagedDataDirectory,
        string targetDataDirectory,
        IReadOnlyList<string> oldPrefixes,
        bool tryUseMigratedHmacKey)
    {
        string clipboardDir = Path.Combine(stagedDataDirectory, "clipboard");
        string clipboardJson = Path.Combine(clipboardDir, "clipboard.json");
        bool hasPrimary = File.Exists(clipboardJson);
        bool hasBackup = File.Exists(clipboardJson + ".bak");
        if (!hasPrimary && !hasBackup)
        {
            return;
        }

        byte[]? hmacKey = tryUseMigratedHmacKey ? TryLoadMigratedClipboardHmacKey(clipboardDir) : null;
        string normalizedStagedData = TrimTrailingSeparators(Path.GetFullPath(stagedDataDirectory));
        string normalizedTargetData = TrimTrailingSeparators(Path.GetFullPath(targetDataDirectory));

        if (hasPrimary)
        {
            TryRebaseSingleClipboardFile(clipboardJson, normalizedStagedData, normalizedTargetData, oldPrefixes, hmacKey);
        }

        if (hasBackup)
        {
            TryRebaseSingleClipboardFile(clipboardJson + ".bak", normalizedStagedData, normalizedTargetData, oldPrefixes, hmacKey);
        }
    }

    private static byte[]? TryLoadMigratedClipboardHmacKey(string clipboardDir)
    {
        try
        {
            string keyPath = Path.Combine(clipboardDir, "hmac-key.bin");
            if (!File.Exists(keyPath))
            {
                return null;
            }

            string plainBase64 = DpapiSecretProtector.UnprotectBase64ToUtf8(File.ReadAllText(keyPath, Encoding.UTF8));
            if (string.IsNullOrEmpty(plainBase64))
            {
                return null;
            }

            byte[] restored = Convert.FromBase64String(plainBase64);
            return restored.Length == 32 ? restored : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryRebaseSingleClipboardFile(
        string jsonPath,
        string normalizedStagedData,
        string normalizedTargetData,
        IReadOnlyList<string> oldPrefixes,
        byte[]? hmacKey)
    {
        try
        {
            string raw = File.ReadAllText(jsonPath, Encoding.UTF8);
            if (JsonNode.Parse(raw) is not JsonObject rootObj ||
                rootObj["items"] is not JsonArray itemsArr)
            {
                return;
            }

            bool changed = false;
            List<string>? migratedPayloadFilesToDelete = null;
            foreach (JsonNode? node in itemsArr)
            {
                if (node is not JsonObject itemObj ||
                    itemObj["filePaths"] is not JsonArray fpArr ||
                    fpArr.Count == 0)
                {
                    continue;
                }

                bool itemChanged = false;
                var updatedPaths = new List<string>(fpArr.Count);
                for (int i = 0; i < fpArr.Count; i++)
                {
                    string? path = fpArr[i] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        updatedPaths.Add(string.Empty);
                        continue;
                    }

                    string? rebased = TryRebaseMigratedClipboardFilePath(path, normalizedStagedData, normalizedTargetData, oldPrefixes);
                    if (!string.IsNullOrWhiteSpace(rebased) && !string.Equals(rebased, path, StringComparison.Ordinal))
                    {
                        fpArr[i] = rebased;
                        updatedPaths.Add(rebased);
                        itemChanged = true;
                        changed = true;
                    }
                    else
                    {
                        updatedPaths.Add(path);
                    }
                }

                if (!itemChanged)
                {
                    continue;
                }

                List<string> nonEmpty = updatedPaths.Where(static x => x.Length > 0).ToList();
                if (nonEmpty.Count > 0)
                {
                    string? existingHash = itemObj["contentHash"] is JsonValue hv && hv.TryGetValue(out string? hs) ? hs : null;
                    bool useHmac = hmacKey is not null &&
                                   (string.IsNullOrEmpty(existingHash) || existingHash.StartsWith("files:h1:", StringComparison.Ordinal));
                    itemObj["contentHash"] = ClipboardContentHashing.ComputeFilesContentHash(nonEmpty, useHmac ? hmacKey : null);
                }

                string joinedPaths = string.Join(Environment.NewLine, nonEmpty);
                bool isSensitive = itemObj["isSensitive"] is JsonValue sv && sv.TryGetValue(out bool sb) && sb;
                string? payloadLeaf = itemObj["textPayloadFileName"] is JsonValue pv && pv.TryGetValue(out string? ps) ? ps : null;
                if (!string.IsNullOrWhiteSpace(payloadLeaf))
                {
                    itemObj["textContent"] = isSensitive
                        ? ClipboardStore.DpapiPayloadPrefix + DpapiSecretProtector.ProtectUtf8ToBase64(joinedPaths)
                        : joinedPaths;
                    itemObj["textPayloadFileName"] = null;
                    string safeLeaf = Path.GetFileName(payloadLeaf);
                    if (!string.IsNullOrWhiteSpace(safeLeaf) &&
                        Path.GetDirectoryName(jsonPath) is { Length: > 0 } clipboardDir)
                    {
                        migratedPayloadFilesToDelete ??= [];
                        migratedPayloadFilesToDelete.Add(Path.Combine(clipboardDir, "payloads", safeLeaf));
                    }
                }
                else if (itemObj["textContent"] is JsonValue tv && tv.TryGetValue(out string? existingText) &&
                         !string.IsNullOrEmpty(existingText))
                {
                    if (isSensitive || existingText.StartsWith(ClipboardStore.DpapiPayloadPrefix, StringComparison.Ordinal))
                    {
                        itemObj["textContent"] = ClipboardStore.DpapiPayloadPrefix +
                                                 DpapiSecretProtector.ProtectUtf8ToBase64(joinedPaths);
                    }
                    else
                    {
                        itemObj["textContent"] = joinedPaths;
                    }
                }
            }

            if (changed)
            {
                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms))
                {
                    rootObj.WriteTo(writer);
                }

                WriteTextAtomically(jsonPath, Encoding.UTF8.GetString(ms.ToArray()));
                if (migratedPayloadFilesToDelete is not null)
                {
                    foreach (string stalePayloadPath in migratedPayloadFilesToDelete)
                    {
                        ClipboardStorageFileOps.TryDeleteFile(stalePayloadPath);
                    }
                }
            }
        }
        catch
        {
            // Best-effort clipboard rebase; preserve existing JSON if malformed.
        }
    }

    private static string? TryRebaseMigratedClipboardFilePath(
        string rawPath,
        string normalizedStagedData,
        string normalizedTargetData,
        IReadOnlyList<string> oldPrefixes)
    {
        string normalizedSlash = rawPath.Replace('\\', '/');
        const string droppedMarker = "/clipboard/dropped/";
        int idx = normalizedSlash.IndexOf(droppedMarker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string tail = normalizedSlash[(idx + droppedMarker.Length)..].TrimStart('/');
            if (tail.Length > 0 && !tail.Split('/').Any(static seg => seg is "." or ".."))
            {
                string tailNative = tail.Replace('/', Path.DirectorySeparatorChar);
                string stagedCandidate = Path.Combine(normalizedStagedData, "clipboard", "dropped", tailNative);
                if (File.Exists(stagedCandidate) || Directory.Exists(stagedCandidate))
                {
                    return Path.Combine(normalizedTargetData, "clipboard", "dropped", tailNative);
                }
            }
        }

        foreach (string oldPrefix in oldPrefixes)
        {
            string prefixSlash = oldPrefix.Replace('\\', '/');
            if (!prefixSlash.EndsWith('/'))
            {
                prefixSlash += "/";
            }

            if (normalizedSlash.StartsWith(prefixSlash, StringComparison.OrdinalIgnoreCase))
            {
                string rel = normalizedSlash[prefixSlash.Length..].TrimStart('/');
                if (rel.Length > 0 && !rel.Split('/').Any(static seg => seg is "." or ".."))
                {
                    string relNative = rel.Replace('/', Path.DirectorySeparatorChar);
                    string stagedCandidate = Path.Combine(normalizedStagedData, relNative);
                    if (File.Exists(stagedCandidate) || Directory.Exists(stagedCandidate))
                    {
                        return Path.Combine(normalizedTargetData, relNative);
                    }
                }
            }
        }

        return null;
    }

    private static void WriteTextAtomically(string filePath, string updated)
    {
        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, updated, Encoding.UTF8);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static void RewriteJsonPathPrefixesIfPresent(
        string filePath,
        IReadOnlyList<string> oldPrefixes,
        string newPrefix)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            string content = File.ReadAllText(filePath, Encoding.UTF8);
            string updated = RewriteJsonPathPrefixesContent(content, oldPrefixes, newPrefix);

            if (string.Equals(content, updated, StringComparison.Ordinal))
            {
                return;
            }

            string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, updated, Encoding.UTF8);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            // Best-effort path rebase; backup/restore path rebasing remains available as fallback.
        }
    }

    internal static string RewriteJsonPathPrefixesContent(
        string content,
        IReadOnlyList<string> oldPrefixes,
        string newPrefix)
    {
        string updated = content;
        string escapedNew = EscapeJsonBackslashes(newPrefix);
        string slashNew = newPrefix.Replace('\\', '/');
        string defaultEncodedNew = System.Text.Json.JsonEncodedText.Encode(
            newPrefix,
            System.Text.Encodings.Web.JavaScriptEncoder.Default).ToString();
        string defaultEncodedSlashNew = System.Text.Json.JsonEncodedText.Encode(
            slashNew,
            System.Text.Encodings.Web.JavaScriptEncoder.Default).ToString();

        foreach (string oldPrefix in oldPrefixes)
        {
            string oldSlash = oldPrefix.Replace('\\', '/');
            // 1. Default System.Text.Json JavaScriptEncoder escaping (\uXXXX for non-ASCII & HTML chars).
            string defaultEncodedOld = System.Text.Json.JsonEncodedText.Encode(
                oldPrefix,
                System.Text.Encodings.Web.JavaScriptEncoder.Default).ToString();
            updated = updated.Replace(
                defaultEncodedOld,
                defaultEncodedNew,
                StringComparison.OrdinalIgnoreCase);

            string defaultEncodedSlashOld = System.Text.Json.JsonEncodedText.Encode(
                oldSlash,
                System.Text.Encodings.Web.JavaScriptEncoder.Default).ToString();
            updated = updated.Replace(
                defaultEncodedSlashOld,
                defaultEncodedSlashNew,
                StringComparison.OrdinalIgnoreCase);

            // 2. Raw Unicode escaped-backslash and forward-slash forms.
            updated = updated.Replace(
                EscapeJsonBackslashes(oldPrefix),
                escapedNew,
                StringComparison.OrdinalIgnoreCase);
            updated = updated.Replace(
                oldSlash,
                slashNew,
                StringComparison.OrdinalIgnoreCase);
        }

        return updated;
    }

    internal static void TryRetireMigratedLegacyLocalCacheDataDirectory(
        string legacyDataDir,
        string durableSettingsPath)
    {
        try
        {
            if (!File.Exists(durableSettingsPath))
            {
                return;
            }

            string? physicalDataDir = null;
            string legacySettingsPath = Path.Combine(legacyDataDir, "settings.json");
            if (File.Exists(legacySettingsPath) &&
                Win32Helper.TryGetFinalPath(legacySettingsPath, out string physicalSettingsPath) &&
                !string.IsNullOrWhiteSpace(physicalSettingsPath) &&
                IsLegacyLocalCachePath(physicalSettingsPath))
            {
                physicalDataDir = Path.GetDirectoryName(physicalSettingsPath);
            }
            else if (Directory.Exists(legacyDataDir) &&
                     Win32Helper.TryGetFinalPath(legacyDataDir, out string resolvedDataDir) &&
                     !string.IsNullOrWhiteSpace(resolvedDataDir) &&
                     IsLegacyLocalCachePath(resolvedDataDir))
            {
                physicalDataDir = resolvedDataDir;
            }

            if (string.IsNullOrWhiteSpace(physicalDataDir) ||
                !Directory.Exists(physicalDataDir) ||
                !IsLegacyLocalCachePath(physicalDataDir))
            {
                return;
            }

            string trimmedPhysicalDataDir = TrimTrailingSeparators(physicalDataDir);
            string? parentDir = Path.GetDirectoryName(trimmedPhysicalDataDir);
            if (string.IsNullOrWhiteSpace(parentDir))
            {
                return;
            }

            string retiredPath = Path.Combine(parentDir, "data.migrated-to-appdata");
            if (Directory.Exists(retiredPath))
            {
                retiredPath = Path.Combine(parentDir, $"data.migrated-to-appdata.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            }

            Directory.Move(trimmedPhysicalDataDir, retiredPath);
        }
        catch
        {
            // Non-fatal: if an antivirus or shell handle holds LocalCache open,
            // leave it intact rather than failing startup.
        }
    }

    internal static bool IsLegacyLocalCachePath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.Contains(@"\Packages\", StringComparison.OrdinalIgnoreCase) &&
        path.Contains(@"\LocalCache\", StringComparison.OrdinalIgnoreCase);

    private static string EscapeJsonBackslashes(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal);

    private static string EnsureTrailingBackslash(string path) =>
        TrimTrailingSeparators(path) + "\\";

    internal static string StageTemporaryDragExportCopy(
        string sourcePath,
        string categoryFolder)
    {
        DropStagingFileOps.TriggerThrottledStaleStagingCleanup();
        string resolvedSourcePath = Win32Helper.ResolveUnvirtualizedPhysicalPath(sourcePath);
        string stagingRoot = DropStagingFileOps.GetStagingRootDirectory();
        DropStagingFileOps.EnsureSafeStagingRootDirectory(stagingRoot);
        string stageDir = Win32Helper.ResolveUnvirtualizedPhysicalPath(
            Path.Combine(
                stagingRoot,
                categoryFolder,
                Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(stageDir);
        string stagedPath = Path.Combine(stageDir, Path.GetFileName(resolvedSourcePath));
        ClipboardStorageFileOps.CopyFileOverwrite(resolvedSourcePath, stagedPath);
        File.SetAttributes(stagedPath, FileAttributes.Normal);
        return Win32Helper.ResolveUnvirtualizedPhysicalPath(stagedPath);
    }

    private static string TrimTrailingSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static void TryDeleteFileQuietly(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
        }
    }

    // Throw-preserving primitives for the data-root bootstrap pointer and the
    // verified relocation copy, so that Services code carries no raw file
    // mutation: the temp-file-then-replace publish, an overwriting file copy
    // and a recursive directory delete.
    internal static void MoveFileOverwrite(string sourcePath, string destinationPath) =>
        File.Move(sourcePath, destinationPath, overwrite: true);

    internal static void CopyFileOverwrite(string sourcePath, string destinationPath) =>
        File.Copy(sourcePath, destinationPath, overwrite: true);

    internal static void DeleteDirectoryTree(string directoryPath) =>
        Directory.Delete(directoryPath, recursive: true);

    internal static bool TryMirrorShortcutFileQuietly(string sourcePath, string destinationPath)
    {
        try
        {
            if (!File.Exists(sourcePath) || File.Exists(destinationPath))
            {
                return false;
            }

            File.Copy(sourcePath, destinationPath, overwrite: false);
            File.SetAttributes(destinationPath, FileAttributes.Normal);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
