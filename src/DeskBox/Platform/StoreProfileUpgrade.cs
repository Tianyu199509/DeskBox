using System.Security.Cryptography;
using System.Text.Json;
using DeskBox.Core.Persistence;
using DeskBox.Services;

namespace DeskBox.Platform;

/// <summary>
/// Runs before the Store host opens its settings. The old tree stays in place
/// for rollback. A completion marker is never authority to delete a source.
/// </summary>
internal static class StoreProfileUpgrade
{
    private const string SplitReceipt = ".store-profile-verified.v3";
    private const string CacheReceipt = ".store-cache-verified.v3";
    private const string Swap = ".store-swap.v3";

    // During a replacement there is a crash window between two same-volume
    // renames. Only accept a locally named prior directory, never an absolute
    // path from the journal. Run before deciding which channel owns the data.
    internal static void RecoverInterruptedSwap(string root)
    {
        string journal = Path.Combine(root, Swap);
        if (!Exists(journal)) return;
        CheckAncestors(root);
        if (!Guid.TryParseExact(File.ReadAllText(journal), "N", out var token))
            throw new InvalidDataException("Unknown Store migration journal.");
        string previous = Path.Combine(root, ".store-previous-" + token.ToString("N"));
        string live = Path.Combine(root, "data");
        if (!Exists(live))
        {
            if (!Exists(previous)) throw new IOException("Missing previous profile.");
            Directory.Move(previous, live);
        }
        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(journal);
    }

    internal static bool Import(string source, string? recovery, string target, string? targetRecovery,
        bool split, bool replace = false, string? logicalData = null)
    {
        source = Normalize(source);
        target = Normalize(target);
        if (Same(source, target)) return false;
        RecoverInterruptedSwap(target);
        string from = Path.Combine(source, "data");
        string to = Path.Combine(target, "data");
        string receipt = Path.Combine(target, split ? SplitReceipt : CacheReceipt);
        string pending = receipt + ".pending";
        string oldPending = Path.Combine(target, split ? StoreUserAssetMigrationFileOps.RootSplitMigrationInProgressMarkerFileName
            : StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName);
        if (!replace && Exists(receipt) && !Exists(oldPending) && !Exists(pending) &&
            Same(File.ReadAllText(receipt), source) && File.Exists(Path.Combine(to, "settings.json")))
            return false;

        bool hasData = Exists(from);
        bool hasRecovery = !string.IsNullOrWhiteSpace(recovery) && Exists(recovery);
        string backups = Path.Combine(source, "backups");
        bool hasBackups = Exists(backups);
        string[] retired = logicalData is not null && Exists(source)
            ? Directory.GetDirectories(source, "data.migrated-to-appdata*") : [];
        if (!hasData && !hasRecovery && !hasBackups && retired.Length == 0)
        {
            if (Exists(pending) && File.ReadAllText(pending) == source)
                throw new IOException("The previous profile is unavailable.");
            return false;
        }

        CheckDistinct(source, target);
        if (hasRecovery)
        {
            CheckDistinct(recovery!, target);
            CheckAncestors(recovery!);
        }
        if (targetRecovery is not null)
        {
            CheckDistinct(source, targetRecovery);
            CheckDistinct(target, targetRecovery);
        }
        CheckAncestors(source);
        CheckAncestors(target);
        Directory.CreateDirectory(target);
        _ = Exists(to);
        bool resume = Exists(oldPending);
        bool targetHasSettings = HasUsableSettings(to);
        bool sourceHasSettings = hasData && HasUsableSettings(from);
        bool sourceHasFiles = hasData && Directory.EnumerateFileSystemEntries(from).Any();
        bool canAdopt = sourceHasSettings && (replace || !targetHasSettings);

        // A v1/v2 build could have published settings before the last file.
        // A new valid profile is authoritative, including edits after a crash.
        // Only fill missing files when the old in-progress marker proves this
        // is the same migration. Never mix two independent sets of databases.
        if (!targetHasSettings && !sourceHasSettings && hasData &&
            (Exists(Path.Combine(from, "settings.json")) || Exists(Path.Combine(from, "settings.json.bak"))))
            throw new InvalidDataException("Neither the old settings nor their backup can be read.");
        if (replace && !sourceHasSettings) throw new InvalidDataException("No usable source settings.");

        // Some early Store releases renamed LocalCache data after migrating.
        // Preserve those snapshots outside MSIX without making them live again.
        if (targetRecovery is not null)
            foreach (string saved in retired)
                CopyTree(saved, Path.Combine(targetRecovery, "legacy-cache", Path.GetFileName(saved)), keepBoth: true);
        if (hasBackups) CopyTree(backups, Path.Combine(target, "backups"), keepBoth: true);
        if (hasRecovery && !string.IsNullOrWhiteSpace(targetRecovery))
        {
            CheckDistinct(recovery!, targetRecovery);
            CopyTree(recovery!, targetRecovery, keepBoth: true);
        }

        if (split)
        {
            foreach (var name in new[] { ".direct-sync-watermark.v1", StoreUserAssetMigrationFileOps.MigrationSentinelFileName })
            {
                string path = Path.Combine(source, name);
                if (Exists(path) && !Exists(Path.Combine(target, name))) CopyFile(path, Path.Combine(target, name), false);
            }
        }

        if (canAdopt || (sourceHasFiles && resume && targetHasSettings))
        {
            WriteMarker(pending, source);
            string stage = Path.Combine(target, ".store-stage-" + Guid.NewGuid().ToString("N"));
            try
            {
                CopyTree(from, stage, keepBoth: false);
                StoreUserAssetMigrationFileOps.RebaseMigratedJsonStorePaths(from, stage, to, logicalData);
                SelectReadableDocument(stage, "settings.json", IsSettings);
                SelectReadableDocument(stage, "widget-layout.json", IsLayout);
                if (canAdopt)
                {
                    // Promote a complete directory in one filesystem rename.
                    // A prior incomplete/corrupt destination is kept intact.
                    string? previous = null;
                    if (Exists(to))
                    {
                        string token = Guid.NewGuid().ToString("N");
                        previous = Path.Combine(target, ".store-previous-" + token);
                        WriteMarker(Path.Combine(target, Swap), token);
                        Directory.Move(to, previous);
                    }
                    try { Directory.Move(stage, to); }
                    catch
                    {
                        if (previous is not null && !Directory.Exists(to)) Directory.Move(previous, to);
                        throw;
                    }
                    if (previous is not null)
                        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(Path.Combine(target, Swap));
                }
                else
                {
                    CopyTree(stage, to, keepBoth: false, fillMissing: true);
                }
            }
            finally
            {
                // Only this invocation's private scratch copy can be removed.
                try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        else if (sourceHasFiles && targetRecovery is not null)
        {
            // In particular LocalCache can disappear at uninstall. Preserve
            // the entire alternate profile without overwriting the live one.
            CopyTree(from, Path.Combine(targetRecovery, split ? "legacy-store" : "legacy-cache", "data"), keepBoth: true);
        }

        if (sourceHasSettings && !HasUsableSettings(to)) throw new InvalidDataException("Missing migrated settings.");
        WriteMarker(receipt, source);
        WriteMarker(Path.Combine(target, split ? StoreUserAssetMigrationFileOps.RootSplitMigrationSentinelFileName
            : StoreUserAssetMigrationFileOps.MigrationSentinelFileName), split ? "v2\n" : "v1\n");
        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(oldPending);
        if (Exists(pending) && File.ReadAllText(pending) == source)
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(pending);
        return canAdopt;
    }

    private static void SelectReadableDocument(string stage, string name, Func<string, bool> valid)
    {
        string path = Path.Combine(stage, name);
        if (valid(path)) return;
        if (!valid(path + ".bak"))
        {
            if (Exists(path) || Exists(path + ".bak")) throw new InvalidDataException("Invalid " + name);
            return;
        }
        if (Exists(path)) File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N"));
        CopyFile(path + ".bak", path, false);
    }

    private static bool IsLayout(string path)
    {
        if (!Exists(path)) return false;
        try { _ = WidgetLayoutStore.ParseLayoutDocument(File.ReadAllText(path)); return true; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    private static bool HasUsableSettings(string directory) =>
        IsSettings(Path.Combine(directory, "settings.json")) || IsSettings(Path.Combine(directory, "settings.json.bak"));

    private static bool IsSettings(string path)
    {
        if (!Exists(path)) return false;
        string json = File.ReadAllText(path);
        if (ResilientJsonStore.TryReadSchemaVersion(json, out int schema) &&
            schema > SettingsMigrationPipeline.CurrentSchemaVersion)
            return true; // SettingsService opens future schemas read-only.
        try { return JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings) is not null; }
        catch (JsonException) { return false; }
    }

    internal static void CopyTree(string from, string to, bool keepBoth, bool fillMissing = false)
    {
        CheckDistinct(from, to);
        CheckAncestors(from);
        CheckAncestors(to);
        CopyDirectory(from, to, keepBoth, fillMissing);
    }

    private static void CopyDirectory(string from, string to, bool keepBoth, bool fillMissing)
    {
        Directory.CreateDirectory(to);
        foreach (string entry in Directory.EnumerateFileSystemEntries(from))
        {
            string dest = Path.Combine(to, Path.GetFileName(entry));
            FileAttributes attrs = Attributes(entry);
            if (Exists(dest) && fillMissing && !attrs.HasFlag(FileAttributes.Directory)) continue;
            if (attrs.HasFlag(FileAttributes.Directory)) CopyDirectory(entry, dest, keepBoth, fillMissing);
            else CopyFile(entry, dest, keepBoth);
        }
    }

    private static void CopyFile(string from, string to, bool keepBoth)
    {
        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(input);
        if (Exists(to))
        {
            if (Matches(to, hash)) return;
            if (!keepBoth) throw new IOException("Destination changed while copying.");
            to = Path.Combine(Path.GetDirectoryName(to)!, Path.GetFileNameWithoutExtension(to) +
                "-legacy-" + Convert.ToHexString(hash.AsSpan(0, 8)) + Path.GetExtension(to));
            if (Exists(to) && Matches(to, hash)) return;
        }

        string tmp = to + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.Position = 0;
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (!Matches(tmp, hash)) throw new IOException("Profile copy verification failed.");
            File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(from));
            File.Move(tmp, to);
        }
        finally { StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(tmp); }
    }

    private static bool Matches(string file, byte[] hash)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream).AsSpan().SequenceEqual(hash);
    }

    private static void WriteMarker(string path, string value)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, value);
            File.Move(temp, path, overwrite: true);
        }
        finally { StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(temp); }
    }

    private static FileAttributes Attributes(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Cannot migrate a redirected profile entry: " + path);
        return attributes;
    }

    private static bool Exists(string path)
    {
        try { _ = Attributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void CheckAncestors(string path)
    {
        for (DirectoryInfo? dir = new(path); dir is not null; dir = dir.Parent)
            _ = Exists(dir.FullName);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void CheckDistinct(string a, string b)
    {
        string first = Normalize(a) + Path.DirectorySeparatorChar;
        string second = Normalize(b) + Path.DirectorySeparatorChar;
        if (first.StartsWith(second, StringComparison.OrdinalIgnoreCase) ||
            second.StartsWith(first, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Overlapping profile directories.");
    }
}
