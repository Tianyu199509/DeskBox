using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Platform;

// The same verified directory publisher is used by all release channels.
// All mutation is confined to a stage or sibling on the target volume.
internal static partial class StoreProfileUpgrade
{
    // Preserve the other edition's standard backup sets as a separate,
    // manually restorable library. Do not seed automatic wipe recovery with
    // foreign data or recursively re-import archives from a previous switch.
    internal static void ArchiveTransfer(string source, string target, string? recovery, string channel)
    {
        if (channel is not ("Direct" or "Store")) throw new NotSupportedException();
        string archive = Path.Combine(target, "backups", "channel-archive", channel);
        CopyZips(Path.Combine(source, "backups", "pre-restore"), "pre-restore");
        CopyZips(Path.Combine(source, "backups", "automatic"), "automatic");
        if (recovery != null) CopyZips(Path.Combine(recovery, "automatic"), "automatic");

        void CopyZips(string from, string group) => TryOptional(() =>
        {
            CheckAncestors(from);
            if (!Exists(from)) return;
            string to = Path.Combine(archive, group);
            CheckDistinct(from, to);
            CheckAncestors(to);
            foreach (var zip in Directory.EnumerateFiles(from, "*.zip"))
            {
                TryOptional(() =>
                {
                    CheckAncestors(zip);
                    var disk = new DriveInfo(Path.GetPathRoot(StoreMigrationPaths.Physical(to))!);
                    if (disk.AvailableFreeSpace < new FileInfo(zip).Length + 64L * 1024 * 1024)
                        throw new IOException("Not enough room to archive older snapshots.", unchecked((int)0x80070070));
                    Directory.CreateDirectory(to);
                    CopyFile(zip, Path.Combine(to, Path.GetFileName(zip)), keepBoth: true);
                });
            }
        });
    }

    internal static void PromoteStagedBackup(string primary)
    {
        CheckAncestors(primary);
        CheckAncestors(primary + ".bak");
        InstallDocument(primary + ".bak", primary);
    }

    internal static void PrepareTransfer(string from, string stage, string finalData, string? recovery,
        Func<StoreRecoveryOffer, bool>? approveRecovery)
    {
        CheckDistinct(from, finalData);
        CheckDistinct(from, stage);
        CheckAncestors(from);
        CheckAncestors(finalData);
        CheckAncestors(stage);
        if (Exists(stage)) throw new IOException("Transfer staging directory is already in use.");
        var inventory = RequiredEntries(from).ToArray();
        long required = 0;
        foreach (var relative in inventory)
        {
            string path = Path.Combine(from, relative);
            if (!Attributes(path).HasFlag(FileAttributes.Directory))
                required = checked(required + new FileInfo(path).Length);
        }
        string drive = Path.GetPathRoot(StoreMigrationPaths.Physical(finalData))!;
        if (new DriveInfo(drive).AvailableFreeSpace < checked(required + 16L * 1024 * 1024))
            throw new IOException("Not enough space for a verified profile copy.", unchecked((int)0x80070070));
        CopyProfile(from, stage);
        var copied = RequiredEntries(stage, includeBackups: true).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (inventory.Any(name => !copied.Contains(name))) throw MissingSource();
        ValidateDocuments(from, stage, recovery, HasIndependentData(from), approveRecovery);
        bool hadSettings = IsSettings(Path.Combine(stage, "settings.json"));
        bool hadLayout = IsLayout(Path.Combine(stage, "widget-layout.json"));
        if (!hadSettings && HasIndependentData(stage))
        {
            // Preserve damaged settings for diagnosis while allowing an
            // independent layout, notes or attachments to survive the switch.
            foreach (var name in new[] { "settings.json", "settings.json.bak" })
            {
                var path = Path.Combine(stage, name);
                if (Exists(path)) File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N"));
            }
        }
        DeskBoxDataBackupService.CheckFeatureDocuments(stage, repairStage: true);
        SettingsFileCompatibility.CompleteStagedCopy(from, stage);
        StoreUserAssetMigrationFileOps.RebaseMigratedJsonStorePaths(from, stage, finalData);
        if (!HasProfileFiles(stage) || (hadSettings && !IsSettings(Path.Combine(stage, "settings.json"))) ||
            (hadLayout && !IsLayout(Path.Combine(stage, "widget-layout.json"))))
            throw new InvalidDataException("Profile verification after rebasing failed.");
        ProfileCompatibility.RequireSupported(stage);
        DeskBoxDataBackupService.VerifyChannelDocuments(stage, hadSettings);
    }

    internal static void PublishTransfer(string root, ProfileTransferReceipt transfer)
    {
        string stage = Path.Combine(root, ".channel-stage-" + transfer.Token);
        string current = Path.Combine(root, "data");
        string previous = Path.Combine(root, ".channel-previous-" + transfer.Token);
        string marker = Path.Combine(root, ProfileDocuments.PendingName);
        CheckAncestors(current);
        CheckAncestors(stage);
        if (Exists(marker) || Exists(previous) || transfer.HadTarget != Exists(current))
            throw new IOException("The profile changed before handoff.");
        transfer = transfer with
        {
            OriginalDirectoryId = transfer.HadTarget ? DirectoryId(current) : null,
            CandidateDirectoryId = DirectoryId(stage)
        };
        ProfileDocuments.Write(marker, transfer, ProfileJson.Default.ProfileTransferReceipt);
        if (transfer.HadTarget) Directory.Move(current, previous);
        Directory.Move(stage, current);
        // The receipt remains live until a successful load. Never infer a
        // successful activation from the presence of settings.json alone.
    }

    private static string DirectoryId(string path)
    {
        CheckAncestors(path);
        if (!Attributes(path).HasFlag(FileAttributes.Directory) ||
            FileService.TryCaptureSourceIdentity(path) is not { VolumeSerialNumber: > 0, FileId: { } id } entry)
            throw MissingSource();
        return $"{entry.VolumeSerialNumber:X16}{id.High:X16}{id.Low:X16}";
    }

    // Preflight must inspect the exact directory that recovery would restore.
    // An empty value denotes an interrupted first import with no previous data.
    internal static string? InspectTransfer(string root, bool apply = false)
    {
        string marker = Path.Combine(root, ProfileDocuments.PendingName);
        var transfer = ProfileDocuments.Read(marker, ProfileJson.Default.ProfileTransferReceipt);
        if (transfer == null) return null;
        if (!Guid.TryParseExact(transfer.Token, "N", out _) || transfer.Proposed == null ||
            transfer.Proposed.CommittedTransfer != transfer.Token || transfer.Proposed.Format != 1)
            throw new InvalidDataException("Invalid transfer receipt.");
        string live = Path.Combine(root, "data");
        string prior = Path.Combine(root, ".channel-previous-" + transfer.Token);
        string stage = Path.Combine(root, ".channel-stage-" + transfer.Token);
        CheckAncestors(live);
        bool committed = ProfileDocuments.Stamp(root)?.CommittedTransfer == transfer.Token;
        bool priorExists = Exists(prior), stageExists = Exists(stage), liveExists = Exists(live);
        if (stageExists) CheckIdentity(stage, transfer.CandidateDirectoryId);
        if (priorExists) CheckIdentity(prior, transfer.OriginalDirectoryId);
        if (priorExists && !transfer.HadTarget)
            throw new InvalidDataException("Unexpected prior profile in a first import.");
        string effective;
        if (committed)
        {
            if (!liveExists) throw MissingSource();
            CheckIdentity(live, transfer.CandidateDirectoryId);
            effective = live;
        }
        else if (priorExists || !transfer.HadTarget)
        {
            if (liveExists)
            {
                if (stageExists) throw MissingSource();
                CheckIdentity(live, transfer.CandidateDirectoryId);
                if (apply) Directory.Move(live, Path.Combine(root, ".channel-incomplete-" + Guid.NewGuid().ToString("N")));
            }
            if (apply && priorExists) Directory.Move(prior, live);
            effective = priorExists ? prior : string.Empty;
        }
        else
        {
            // Crash before the first rename or after returning the prior data.
            if (!liveExists) throw MissingSource();
            CheckIdentity(live, transfer.OriginalDirectoryId);
            effective = live;
        }
        if (apply)
        {
            if (stageExists) RemoveScratch(stage);
            StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(marker);
            if (Exists(marker)) throw new IOException("Cannot retire profile handoff receipt.");
        }
        return effective;

        static void CheckIdentity(string path, string? expected)
        {
            if (expected != null && !string.Equals(DirectoryId(path), expected, StringComparison.Ordinal))
                throw MissingSource();
        }
    }

    internal static void RecoverTransfer(string root) => InspectTransfer(root, apply: true);

    internal static void RequirePublishedTransfer(string root, ProfileTransferReceipt expected)
    {
        var actual = ProfileDocuments.Read(Path.Combine(root, ProfileDocuments.PendingName),
            ProfileJson.Default.ProfileTransferReceipt);
        string live = Path.Combine(root, "data");
        if (actual == null || actual.Token != expected.Token || actual.Proposed != expected.Proposed ||
            (actual.CandidateDirectoryId != null && DirectoryId(live) != actual.CandidateDirectoryId) ||
            !HasProfileFiles(live))
            throw new IOException("The profile was not activated.");
    }

    internal static void RemoveTransferStage(string root, string token)
    {
        if (!Guid.TryParseExact(token, "N", out _)) throw new ArgumentException(nameof(token));
        string stage = Path.Combine(root, ".channel-stage-" + token);
        CheckAncestors(stage);
        if (Exists(stage)) RemoveScratch(stage);
    }
}
