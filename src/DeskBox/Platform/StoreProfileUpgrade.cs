using System.Text.Json;
using DeskBox.Core.Persistence;
using DeskBox.Services;

namespace DeskBox.Platform;

/// <summary>
/// Runs before the Store host opens its settings. The old tree stays in place
/// for rollback. A completion marker is never authority to delete a source.
/// </summary>
internal static partial class StoreProfileUpgrade
{
    private const string SplitReceipt = ".store-profile-verified.v3";
    private const string CacheReceipt = ".store-cache-verified.v3";
    private const string SelectedProfile = ".store-profile-selected.v1";
    private const string Swap = ".store-swap.v3";

    // During a replacement there is a crash window between two same-volume
    // renames. Only accept a locally named prior directory, never an absolute
    // path from the journal. Run before deciding which channel owns the data.
    internal static void RecoverInterruptedSwap(string root, string? legacyStore = null) =>
        InspectSwap(root, legacyStore, apply: true);

    internal static string? InspectSwap(string root, string? legacyStore, bool apply = false)
    {
        string journal = Path.Combine(root, Swap);
        if (!Exists(journal)) return null;
        CheckAncestors(root);
        string live = Path.Combine(root, "data");
        if (!Guid.TryParseExact(ReadRequired(journal), "N", out var token))
        {
            // Never guess which previous directory is authoritative. A validated
            // committed profile or an intact, unopposed old Store profile is safe.
            bool canContinue = Exists(Path.Combine(root, SelectedProfile)) && Exists(live) && HasUsableSettings(live);
            if (!canContinue && legacyStore != null && !Exists(live) &&
                !Exists(Path.Combine(root, SelectedProfile)) &&
                !Directory.EnumerateFileSystemEntries(root, ".store-previous-*").Any())
            {
                string original = Path.Combine(legacyStore, "data");
                CheckAncestors(original);
                canContinue = HasUsableSettings(original) || IsLayout(Path.Combine(original, "widget-layout.json"));
            }
            if (!canContinue)
                throw new InvalidDataException("Unknown Store migration journal.") { Data = { ["StoreEntry"] = Swap } };
            if (apply) File.Move(journal, journal + ".invalid-" + Guid.NewGuid().ToString("N"));
            return null;
        }
        string previous = Path.Combine(root, ".store-previous-" + token.ToString("N"));
        if (!Exists(live))
        {
            if (!Exists(previous) || !Attributes(previous).HasFlag(FileAttributes.Directory))
                throw new IOException("Missing previous profile.");
            if (!apply) return previous;
            Directory.Move(previous, live);
        }
        if (apply) StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(journal);
        return null;
    }

    // settings.json and widget-layout.json have been independent stores
    // since before 1.6.2. Logs/cache folders alone do not identify a profile.
    internal static bool HasProfileFiles(string data) =>
        Exists(Path.Combine(data, "settings.json")) ||
        Exists(Path.Combine(data, "settings.json.bak")) ||
        HasIndependentData(data);

    internal static bool HasSelectionReceipt(string root) => Exists(Path.Combine(root, SelectedProfile));

    internal static bool HasSelectedProfile(string root) =>
        Exists(Path.Combine(root, SelectedProfile)) || HasProfileFiles(Path.Combine(root, "data"));

    private static bool HasIndependentData(string data)
    {
        if (Exists(Path.Combine(data, "widget-layout.json")) ||
            Exists(Path.Combine(data, "widget-layout.json.bak"))) return true;

        foreach (string name in new[] { "widgets", "quick-capture", "custom-widgets", "clipboard", "glance", "widget-assets" })
        {
            string folder = Path.Combine(data, name);
            if (Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) return true;
        }
        return false;
    }

    internal enum PendingSource { None, Store, Cache, Direct }

    internal static bool IsPendingDirect(string root, string direct)
    {
        string pending = Path.Combine(root, CacheReceipt + ".pending");
        return !HasSelectedProfile(root) && Exists(pending) && Same(ReadRequired(pending), Normalize(direct));
    }

    internal static PendingSource ResolvePendingSource(string root, string? legacy, string? cache, string direct,
        string? cacheAlias = null)
    {
        if (HasSelectedProfile(root)) return PendingSource.None;
        string split = Path.Combine(root, SplitReceipt + ".pending");
        string other = Path.Combine(root, CacheReceipt + ".pending");
        if (Exists(split))
        {
            if (!Exists(other) && legacy != null && Same(ReadRequired(split), Normalize(legacy)))
                return PendingSource.Store;
            throw MissingSource();
        }
        if (!Exists(other)) return PendingSource.None;
        string owner = ReadRequired(other);
        if (cache != null && (Same(owner, Normalize(cache)) || (cacheAlias != null && Same(owner, Normalize(cacheAlias))))) return PendingSource.Cache;
        if (Same(owner, Normalize(direct))) return PendingSource.Direct;
        throw MissingSource();
    }

    internal static IOException MissingSource(bool offline = false) =>
        new("The previous profile is unavailable.")
            { Data = { ["MissingSource"] = true, ["VolumeUnavailable"] = offline } };

    internal static string DescribeFailure(Exception ex, string culture)
    {
        string T(string key) => LocalizationService.TranslateForCulture(culture, key);
        if (ex is Services.Distribution.ProfileVersionException) return T("Channel.Incompatible");
        if (ex.Data.Contains("ProfileBusy")) return T("Channel.PendingWork");
        string reason = ex switch
        {
            InvalidDataException => "Store.Upgrade.Invalid",
            UnauthorizedAccessException => "Settings.Dialog.MigrateReasonAccessDenied",
            PathTooLongException => "Settings.Dialog.MigrateReasonPathTooLong",
            IOException when ex.Data["StoreEntry"] as string == "LocalCache" => "Store.Upgrade.CacheUnavailable",
            IOException when ex.Data["VolumeUnavailable"] is true => "Settings.Dialog.SafeMigrationError.VolumeUnavailable",
            IOException when ex.Data.Contains("StoreRedirect") => "DesktopOrganization.Exclusion.ReparsePoint",
            IOException when (ex.HResult & 0xffff) is 32 or 33 => "DesktopOrganization.Layout.RetentionHelp.InUse",
            IOException when (ex.HResult & 0xffff) is 39 or 112 => "Settings.Dialog.MigrateReasonDiskFull",
            IOException when ex is FileNotFoundException or DirectoryNotFoundException ||
                ex.Data.Contains("MissingSource") => "Settings.Dialog.MigrateReasonNotFound",
            _ => "Settings.Dialog.MigrateReasonUnknown"
        };
        // Never put exception messages, usernames, paths or user text in
        // the copyable diagnostics. The local log keeps the full exception.
        return $"{T("Channel.Paused")}\n\n{T(reason)}\n{ex.Data["StoreEntry"] ?? "data"} · " +
            $"0x{ex.HResult:X8}\n\n{T("Store.Upgrade.Actions")}";
    }

    // The pending file belongs to the source, never to the collection of
    // optional archives. It stays in place until a usable profile is live.
    internal static bool Import(string source, string? recovery, string target, string? targetRecovery,
        bool split, bool replace = false, string? logicalData = null,
        Func<StoreRecoveryOffer, bool>? approveRecovery = null, string? sourceAlias = null, bool archiveOnly = false)
    {
        source = Normalize(source);
        string journalSource = sourceAlias == null ? source : Normalize(sourceAlias);
        target = Normalize(target);
        if (Same(source, target)) return false;
        CheckDistinct(source, target);
        if (targetRecovery is not null)
        {
            CheckDistinct(source, targetRecovery);
            CheckDistinct(target, targetRecovery);
            if (!string.IsNullOrWhiteSpace(recovery)) CheckDistinct(recovery, targetRecovery);
        }
        if (!string.IsNullOrWhiteSpace(recovery)) CheckDistinct(recovery, target);
        RecoverInterruptedSwap(target);
        string from = Path.Combine(source, "data");
        string to = Path.Combine(target, "data");
        string selected = Path.Combine(target, SelectedProfile);
        string receipt = Path.Combine(target, split ? SplitReceipt : CacheReceipt);
        string pending = receipt + ".pending";
        string oldPending = Path.Combine(target, split ? StoreUserAssetMigrationFileOps.RootSplitMigrationInProgressMarkerFileName
            : StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName);
        CheckAncestors(target);
        _ = Exists(to);
        bool established = Exists(selected);
        if (established && !HasProfileFiles(to) && !replace) return false;
        bool resume = !archiveOnly && !established && Exists(oldPending);
        bool interrupted = Exists(pending);
        if (!replace && !resume && !interrupted && HasProfileFiles(to) && ReceiptMatches(receipt, source, journalSource))
            return false;

        bool hasProfile = established || HasIndependentData(to) || HasUsableSettings(to);
        bool adopted = false;
        if (!archiveOnly && (!hasProfile || replace || resume))
        {
            if (interrupted && !MatchesSource(ReadRequired(pending), source, journalSource))
                throw MissingSource();
            CheckAncestors(source);
            bool hasData = Exists(from);
            bool hasSettings = hasData && HasSettingsFiles(from);
            bool independent = hasData && HasIndependentData(from);
            if (interrupted && !hasSettings && !independent)
                throw MissingSource();
            if (replace && !hasSettings) throw new InvalidDataException("No usable source settings.");

            if (hasSettings || independent || (resume && hasData))
            {
                Directory.CreateDirectory(target);
                if (!interrupted) WriteMarker(pending, journalSource);
                string inventory = pending + ".required";
                if (!interrupted || !Exists(inventory))
                    WriteMarker(inventory, string.Join('\n', RequiredEntries(from)));
                adopted = replace || !hasProfile;
                StageAndPublish(from, to, target, logicalData, recovery, adopted, independent && !replace,
                    inventory, approveRecovery, sourceAlias);
                if (adopted) WriteMarker(selected, journalSource);
            }
        }

        // A committed profile must never become unbootable just because
        // probing an obsolete tree (including its ancestors) fails.
        bool activeSource = adopted || (established && ReceiptMatches(selected, source, journalSource));
        if (!archiveOnly && (adopted || hasProfile))
        {
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(oldPending);
            if (interrupted || adopted || resume)
            {
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(pending);
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(pending + ".required");
            }
        }

        bool archived = ArchivePriorData(source, recovery, target, targetRecovery, split,
            logicalData is not null, activeSource || resume, out bool found);
        if (adopted || found || resume)
        {
            if (archived) TryOptional(() => WriteMarker(receipt, journalSource));
            string sentinel = Path.Combine(target, split ? StoreUserAssetMigrationFileOps.RootSplitMigrationSentinelFileName
                : StoreUserAssetMigrationFileOps.MigrationSentinelFileName);
            TryOptional(() => WriteMarker(sentinel, split ? "v2\n" : "v1\n"));
        }
        return adopted;
    }

    private static bool HasSettingsFiles(string data) =>
        Exists(Path.Combine(data, "settings.json")) || Exists(Path.Combine(data, "settings.json.bak"));

    // Save only relative names. Treat the manifest as comparison data,
    // never as paths to open. An old v3 pending file acquires this on retry.
    private static IEnumerable<string> RequiredEntries(string data, bool includeBackups = false)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(data))
        {
            string name = Path.GetFileName(entry);
            if (Same(name, "cache") && Directory.Exists(entry)) continue;
            if (!includeBackups && (Same(name, "settings.json.bak") || Same(name, "widget-layout.json.bak")) &&
                File.Exists(entry[..^4])) continue;
            yield return name;
            if (!Attributes(entry).HasFlag(FileAttributes.Directory)) continue;
            foreach (string child in Directory.EnumerateFiles(entry, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
            }))
                yield return Path.GetRelativePath(data, child);
        }
    }

    private static void StageAndPublish(string from, string to, string target, string? logicalData,
        string? recovery, bool adopt, bool independent, string inventory, Func<StoreRecoveryOffer, bool>? approve, string? sourceAlias)
    {
        string stage = Path.Combine(target, ".store-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyProfile(from, stage);
            var copied = RequiredEntries(stage, includeBackups: true).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (File.ReadLines(inventory).Any(name => !copied.Contains(name))) throw MissingSource();
            ValidateDocuments(from, stage, recovery, independent, approve);
            bool hadSettings = IsSettings(Path.Combine(stage, "settings.json"));
            bool hadLayout = IsLayout(Path.Combine(stage, "widget-layout.json"));
            if (hadSettings) SettingsFileCompatibility.CompleteStagedCopy(from, stage);
            StoreUserAssetMigrationFileOps.RebaseMigratedJsonStorePaths(from, stage, to, logicalData,
                sourceAlias == null ? null : Path.Combine(sourceAlias, "data"));
            if ((hadSettings && !IsSettings(Path.Combine(stage, "settings.json"))) ||
                (hadLayout && !IsLayout(Path.Combine(stage, "widget-layout.json"))))
                throw new InvalidDataException("Rebased Store profile did not pass validation.");
            if (adopt)
            {
                if (!HasProfileFiles(stage)) throw new InvalidDataException("Empty migration staging directory.");
                Promote(target, stage, to);
            }
            else
            {
                // Only the old v1/v2 progress flag permits filling holes.
                CopyTree(stage, to, keepBoth: false, fillMissing: true);
            }
        }
        finally { RemoveScratch(stage); }
    }

    private static void Promote(string target, string stage, string to)
    {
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

    private static void RemoveScratch(string stage)
    {
        try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
        catch (Exception ex) when (IsFileError(ex)) { App.Log($"[StoreMigration] Staging cleanup deferred: {ex.Message}"); }
    }

    private static bool IsLayout(string path)
    {
        if (!Exists(path)) return false;
        try { _ = WidgetLayoutStore.ParseLayoutDocument(ReadRequired(path)); return true; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    private static bool HasUsableSettings(string directory) =>
        IsSettings(Path.Combine(directory, "settings.json")) || IsSettings(Path.Combine(directory, "settings.json.bak"));

    private static bool IsSettings(string path)
    {
        if (!Exists(path)) return false;
        string json = ReadRequired(path);
        if (ResilientJsonStore.TryReadSchemaVersion(json, out int schema) &&
            schema > SettingsMigrationPipeline.CurrentSchemaVersion)
            return true; // SettingsService opens future schemas read-only.
        try { return JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings) is not null; }
        catch (JsonException) { return false; }
    }
}
