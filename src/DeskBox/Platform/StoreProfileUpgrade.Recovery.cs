using System.Text.Json;
using DeskBox.Services;

namespace DeskBox.Platform;

internal sealed record StoreRecoveryOffer(DateTimeOffset Created, int WidgetCount, string Documents);

internal static partial class StoreProfileUpgrade
{
    private static void ValidateDocuments(string from, string stage, string? recovery, bool independent,
        Func<StoreRecoveryOffer, bool>? approve)
    {
        var damaged = new List<string>();
        bool layoutBroken = !SelectReadableDocument(stage, "widget-layout.json", IsLayout);
        if (layoutBroken) damaged.Add("widget-layout.json");

        // An independent layout still loads even if settings were damaged.
        // Let the normal resilient loader quarantine those settings when possible.
        bool settingsBroken = !SelectReadableDocument(stage, "settings.json", IsSettings);
        if (settingsBroken && (!independent || layoutBroken)) damaged.Add("settings.json");
        if (damaged.Count == 0) return;

        if (approve != null && recovery != null &&
            TryRestoreDocuments(from, stage, recovery, damaged, approve)) return;

        var error = new InvalidDataException(layoutBroken ? "Invalid widget-layout.json" :
            "Neither the old settings nor their backup can be read.");
        error.Data["StoreEntry"] = string.Join(", ", damaged);
        throw error;
    }

    private static bool SelectReadableDocument(string stage, string name, Func<string, bool> valid)
    {
        string path = Path.Combine(stage, name);
        if (valid(path)) return true;
        if (!valid(path + ".bak")) return !Exists(path) && !Exists(path + ".bak");
        InstallDocument(path + ".bak", path);
        return true;
    }

    private static void InstallDocument(string source, string path)
    {
        if (Exists(path)) File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N"));
        CopyFile(source, path, false);
    }

    private static List<string> SnapshotPaths(DeskBoxDataBackupService backups)
    {
        var paths = new List<string>();
        // Only snapshots owned by this source, never a co-installed edition,
        // shared target archive, or a path supplied by a damaged document.
        foreach (string root in new[] { backups.AutomaticSnapshotDirectory, backups.LegacyAutomaticSnapshotDirectory })
        {
            TryOptional(() =>
            {
                CheckAncestors(root);
                if (Exists(root)) paths.AddRange(Directory.GetFiles(root, "DeskBox-Auto-*.zip"));
            });
        }

        return paths;
    }

    private static bool TryRestoreDocuments(string from, string stage, string recovery,
        List<string> damaged, Func<StoreRecoveryOffer, bool> approve)
    {
        string source = Path.GetDirectoryName(from)!;
        var backups = new DeskBoxDataBackupService(source, recovery);
        foreach (string zip in SnapshotPaths(backups).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            string scratch = Path.Combine(Path.GetDirectoryName(stage)!, ".store-restore-" + Guid.NewGuid().ToString("N"));
            try
            {
                RecoverySnapshotPeek? peek;
                string extracted = Path.Combine(scratch, "data");
                try
                {
                    CheckAncestors(zip);
                    Directory.CreateDirectory(scratch);
                    // Startup runs before the UI dispatcher can service async continuations.
                    peek = Task.Run(() => backups.ValidateUpgradeSnapshotAsync(zip, scratch)).GetAwaiter().GetResult();
                    if (peek == null || damaged.Any(name => name == "widget-layout.json"
                        ? !IsLayout(Path.Combine(extracted, name)) : !IsSettings(Path.Combine(extracted, name))))
                        continue;
                }
                catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException or JsonException or NotSupportedException)
                {
                    App.Log($"[StoreMigration] Unusable recovery snapshot: {ex.Message}");
                    continue;
                }

                var offer = new StoreRecoveryOffer(peek.CreatedAtUtc!.Value, peek.LiveWidgetCount, string.Join(", ", damaged));
                if (!approve(offer)) return false;
                // Only touch the staging copy. Keep newer notes, credentials,
                // attachments and every valid document from the live source.
                foreach (string name in damaged)
                    InstallDocument(Path.Combine(extracted, name), Path.Combine(stage, name));
                App.Log($"[StoreMigration] Recovered {offer.Documents} from snapshot {offer.Created:O}.");
                return true;
            }
            finally { RemoveScratch(scratch); }
        }
        return false;
    }
}
