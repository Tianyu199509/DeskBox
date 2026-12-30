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
///   into standalone <c>%USERPROFILE%\.deskbox</c> and <c>%USERPROFILE%\.deskbox-recovery</c>.
/// Both generations retain their original files as rollback copies.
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

        if (!string.IsNullOrWhiteSpace(legacyStoreAppDataRoot))
        {
            TryMigrateLegacyStoreSubfolderRoot(legacyStoreAppDataRoot, legacyStoreRecoveryRoot,
                durableRootPath, durableRecoveryPath);
        }

        if (string.IsNullOrWhiteSpace(legacyLocalAppDataRoot)) return;
        if (StoreProfileUpgrade.HasSelectedProfile(durableRootPath) &&
            !File.Exists(Path.Combine(durableRootPath, MigrationInProgressMarkerFileName))) return;
        StoreProfileUpgrade.Import(legacyLocalAppDataRoot, legacyRecoveryRoot,
            durableRootPath, durableRecoveryPath, split: false);
    }

    internal static bool TryMigrateLegacyStoreSubfolderRoot(
        string legacyStoreAppDataRoot,
        string? legacyStoreRecoveryRoot,
        string durableRootPath,
        string? durableRecoveryPath) =>
        !string.IsNullOrWhiteSpace(legacyStoreAppDataRoot) &&
        !string.IsNullOrWhiteSpace(durableRootPath) &&
        StoreProfileUpgrade.Import(legacyStoreAppDataRoot, legacyStoreRecoveryRoot,
            durableRootPath, durableRecoveryPath, split: true);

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

    internal static void RebaseMigratedJsonStorePaths(string legacyDataDir, string durableDataDir,
        string? finalDataDir = null, string? logicalDataDir = null, string? cacheAliasDataDir = null)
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

        string newPrefix = EnsureTrailingBackslash(finalDataDir ?? durableDataDir);

        if (logicalDataDir is not null) oldPrefixes.Add(EnsureTrailingBackslash(logicalDataDir));
        if (cacheAliasDataDir is not null) oldPrefixes.Add(EnsureTrailingBackslash(cacheAliasDataDir));
        void Rebase(string file) =>
            RewriteJsonPathPrefixesIfPresent(file, oldPrefixes, newPrefix, strict: finalDataDir is not null);

        string settingsJson = Path.Combine(durableDataDir, "settings.json");
        Rebase(settingsJson);
        Rebase(settingsJson + ".bak");

        string widgetLayoutJson = Path.Combine(durableDataDir, "widget-layout.json");
        Rebase(widgetLayoutJson);
        Rebase(widgetLayoutJson + ".bak");

        string quickCaptureJson = Path.Combine(durableDataDir, "quick-capture", "quick-capture.json");
        Rebase(quickCaptureJson);
        Rebase(quickCaptureJson + ".bak");

        // Only DeskBox stores are path-bearing documents. A user can attach
        // a file named todo.json, store.json.bak, etc. at any depth below them.
        void RebaseWidgetStores(string folder, string document)
        {
            string root = Path.Combine(durableDataDir, folder);
            if (!Directory.Exists(root)) return;
            foreach (string widget in Directory.EnumerateDirectories(root))
            {
                string file = Path.Combine(widget, document);
                Rebase(file);
                Rebase(file + ".bak");
            }
        }
        RebaseWidgetStores("widgets", "todo.json");
        RebaseWidgetStores("custom-widgets", "store.json");

        string glanceCacheCatalogJson = Path.Combine(durableDataDir, "cache", "glance", "catalog.json");
        Rebase(glanceCacheCatalogJson);
        Rebase(glanceCacheCatalogJson + ".bak");

        string glanceDir = Path.Combine(durableDataDir, "glance");
        Rebase(Path.Combine(glanceDir, "glance.json"));
        Rebase(Path.Combine(glanceDir, "glance.json.bak"));
        string glanceWidgets = Path.Combine(glanceDir, "widgets");
        if (Directory.Exists(glanceWidgets))
        {
            foreach (string file in Directory.EnumerateFiles(glanceWidgets, "*.json*"))
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase)) Rebase(file);
        }

        RebaseClipboardStoreFiles(durableDataDir, finalDataDir ?? durableDataDir, oldPrefixes, tryUseMigratedHmacKey: true, strict: finalDataDir is not null);
    }

    internal static void RebaseClipboardStoreFiles(
        string stagedDataDirectory,
        string targetDataDirectory,
        IReadOnlyList<string> oldPrefixes,
        bool tryUseMigratedHmacKey, bool strict = false)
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
            TryRebaseSingleClipboardFile(clipboardJson, normalizedStagedData, normalizedTargetData, oldPrefixes, hmacKey, strict);
        }

        if (hasBackup)
        {
            TryRebaseSingleClipboardFile(clipboardJson + ".bak", normalizedStagedData, normalizedTargetData, oldPrefixes, hmacKey, strict);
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
        byte[]? hmacKey, bool strict)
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
        catch (Exception ex) when (!strict || ex is JsonException)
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
        string tempPath = Path.Combine(Path.GetDirectoryName(filePath)!, Path.GetRandomFileName());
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
        string newPrefix, bool strict)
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

            WriteTextAtomically(filePath, updated);
        }
        catch when (!strict)
        {
            // Best-effort path rebase; backup/restore path rebasing remains available as fallback.
        }
    }

    // Match only fields that carry paths. A note, title, tag or script may
    // contain a path (even as its entire value) and is not a storage reference.
    // Includes the old background aliases used by pre-1.6 profiles.
    private static readonly HashSet<string> PathFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "imagePath", "filePath", "localPath", "path", "localFolderPath", "mappedFolderPath",
        "mirrorFolderPath", "widgetBackgroundUnifiedImage", "widgetBackgroundPanoramaImage",
        "backgroundImagePath", "backgroundImage", "titleIconImage", "customAsset",
        "clipboardImagePath", "cover", "bg"
    };

    internal static string RewriteJsonPathPrefixesContent(
        string content,
        IReadOnlyList<string> oldPrefixes,
        string newPrefix)
    {
        // Splice changed tokens only, retaining unknown fields, formatting and
        // exact numeric literals. A malformed primary must still reach .bak recovery.
        byte[] utf8 = Encoding.UTF8.GetBytes(content);
        var reader = new Utf8JsonReader(utf8);
        using var output = new MemoryStream();
        int copied = 0;
        string? field = null;
        int pathArrayDepth = -1;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    field = reader.GetString();
                    continue;
                }
                if (reader.TokenType == JsonTokenType.StartArray &&
                    field is "localImagePaths" or "filePaths")
                    pathArrayDepth = reader.CurrentDepth + 1;
                if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth < pathArrayDepth)
                    pathArrayDepth = -1;

                bool isPath = (field is not null && PathFields.Contains(field)) ||
                    reader.CurrentDepth == pathArrayDepth;
                field = null;
                if (!isPath || reader.TokenType != JsonTokenType.String) continue;

                string value = reader.GetString()!;
                foreach (string prefix in oldPrefixes)
                {
                    if (prefix.Length == 0) continue;
                    bool slash = value.StartsWith(prefix.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
                    if (!slash && !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string replacement = (slash ? newPrefix.Replace('\\', '/') : newPrefix) + value[prefix.Length..];
                    output.Write(utf8.AsSpan(copied, (int)reader.TokenStartIndex - copied));
                    output.WriteByte((byte)'"');
                    output.Write(JsonEncodedText.Encode(replacement).EncodedUtf8Bytes);
                    output.WriteByte((byte)'"');
                    copied = (int)reader.BytesConsumed;
                    break;
                }
            }
        }
        catch (JsonException)
        {
            return content;
        }
        if (copied == 0) return content;
        output.Write(utf8.AsSpan(copied));
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    internal static bool IsLegacyLocalCachePath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.Contains(@"\Packages\", StringComparison.OrdinalIgnoreCase) &&
        path.Contains(@"\LocalCache\", StringComparison.OrdinalIgnoreCase);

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
