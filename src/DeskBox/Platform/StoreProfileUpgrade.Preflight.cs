using System.IO.Compression;
using DeskBox.Services;

namespace DeskBox.Platform;

internal static partial class StoreProfileUpgrade
{
    internal static bool HasPendingSplit(string root) => Exists(Path.Combine(root, SplitReceipt + ".pending"));
    internal static bool HasPendingCache(string root) => Exists(Path.Combine(root, CacheReceipt + ".pending"));

    internal static bool NeedsLegacyFill(string root, bool split = false) =>
        !Exists(Path.Combine(root, SelectedProfile)) &&
        Exists(Path.Combine(root, split ? StoreUserAssetMigrationFileOps.RootSplitMigrationInProgressMarkerFileName
                                       : StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName));

    internal static string? PreferredSettingsFile(string data)
    {
        string path = Path.Combine(data, "settings.json");
        if (IsSettings(path)) return path;
        return IsSettings(path + ".bak") ? path + ".bak" : null;
    }

    // Read only known document names and enumerated entries. The journal is a
    // set of names to compare, never a list of paths to open.
    internal static void CheckImportReadiness(string source, string target, string? recovery,
        bool split, bool pending, bool preflight)
    {
        CheckDistinct(source, target);
        string from = Path.Combine(source, "data");
        CheckAncestors(from);
        if (pending)
        {
            string inventory = Path.Combine(target, (split ? SplitReceipt : CacheReceipt) + ".pending.required");
            if (Exists(inventory))
            {
                var entries = RequiredEntries(from, includeBackups: true).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (File.ReadLines(inventory).Any(name => !entries.Contains(name))) throw MissingSource();
            }
        }
        if (!preflight) return;
        long bytes = 0;
        foreach (string entry in RequiredEntries(from))
        {
            string path = Path.Combine(from, entry);
            if (!Attributes(path).HasFlag(FileAttributes.Directory))
                bytes = checked(bytes + new FileInfo(path).Length);
        }
        var volume = new DriveInfo(Path.GetPathRoot(StoreMigrationPaths.Physical(target))!);
        if (volume.AvailableFreeSpace < checked(bytes + 16L * 1024 * 1024))
            throw new IOException("Not enough disk space to switch profiles.", unchecked((int)0x80070070));

        string layout = Path.Combine(from, "widget-layout.json");
        bool layoutBroken = (Exists(layout) || Exists(layout + ".bak")) &&
            !IsLayout(layout) && !IsLayout(layout + ".bak");
        bool settingsBroken = HasSettingsFiles(from) && PreferredSettingsFile(from) == null &&
            (!HasIndependentData(from) || layoutBroken);
        if ((layoutBroken || settingsBroken) && !HasRecoveryCandidate(source, recovery))
            throw new InvalidDataException("The selected profile requires recovery.")
                { Data = { ["StoreEntry"] = layoutBroken ? "widget-layout.json" : "settings.json" } };

        DeskBoxDataBackupService.CheckFeatureDocuments(from, repairStage: false);

        // Probe required payloads before asking Direct to close. Optional files
        // such as a locked .bak with a usable primary must not block a handoff.
        foreach (string entry in Directory.EnumerateFileSystemEntries(from))
        {
            string name = Path.GetFileName(entry);
            if (Same(name, "cache") && Directory.Exists(entry)) continue;
            if (Same(name, "settings.json.bak") && IsSettings(Path.Combine(from, "settings.json"))) continue;
            if (Same(name, "widget-layout.json.bak") && IsLayout(layout)) continue;
            CheckReadable(entry);
        }
    }

    private static void CheckReadable(string path)
    {
        if (!Attributes(path).HasFlag(FileAttributes.Directory))
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return;
        }
        foreach (var child in Directory.EnumerateFileSystemEntries(path)) CheckReadable(child);
    }

    // The offer and full archive validation happen only after acquiring the
    // mutex. Never extract a snapshot into the live tree during preflight.
    private static bool HasRecoveryCandidate(string source, string? recovery)
    {
        if (recovery == null) return false;
        var backups = new DeskBoxDataBackupService(source, recovery);
        foreach (string path in SnapshotPaths(backups))
        {
            try
            {
                CheckAncestors(path);
                using var zip = ZipFile.OpenRead(path);
                var peek = RecoverySnapshotPeekReader.Read(zip);
                if (RecoverySnapshotCandidatePolicy.Evaluate(peek) == RecoverySnapshotCandidateVerdict.Valid &&
                    !DeskBoxDataBackupService.IsBackupFromNewerApp(peek.AppVersion)) return true;
            }
            catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException or System.Text.Json.JsonException or NotSupportedException)
            {
                App.Log($"[StoreMigration] Snapshot probe failed: {ex.Message}");
            }
        }
        return false;
    }
}
