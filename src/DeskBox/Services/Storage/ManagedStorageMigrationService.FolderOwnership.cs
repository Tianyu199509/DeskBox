using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Storage;

namespace DeskBox.Services;

internal sealed partial class ManagedStorageMigrationService
{
    internal static void RequireManagedSource(
        WidgetConfig widget, string source, string oldRoot, IReadOnlyList<WidgetConfig> widgets)
    {
        bool direct = ManagedStoragePathService.IsDirectChildOfRoot(source, oldRoot);
        bool persisted = WidgetFolderIdentityService.TryGetPersistedIdentity(widget, out var expected);
        if (direct && !persisted) return;

        // Missing/offline paths are classified separately by RequireSourceFolder.
        if (!WidgetFolderIdentityService.TryCaptureDirectoryIdentity(source, out var current)) return;
        if (persisted && current == expected) return;
        if (persisted && current.VolumeSerialNumber == expected.VolumeSerialNumber)
            throw new StorageMigrationException(StorageMigrationProblem.SourceChanged,
                "The widget's original directory was replaced.", blockingPath: source);

        // A restored profile can refer to a different volume, or its settings
        // file can have been reset while its entire widget layout survived.
        if (direct || ManagedStoragePathService.TryInferUnanimousManagedStorageRoot(
            widgets, null, oldRoot, AppDistributionService.Current.IsMicrosoftStore,
            requireExistingDirectory: true, out _)) return;
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source));
        if (WidgetFolderIdentityService.TryCaptureDirectoryIdentity(parent, out var actualParent) &&
            WidgetFolderIdentityService.TryCaptureDirectoryIdentity(oldRoot, out var root) &&
            root == actualParent) return;

        throw new StorageMigrationException(StorageMigrationProblem.SourceChanged,
            "A managed widget points outside the current storage root.", blockingPath: source);
    }

    private static void RequireEmptySwitchUnchanged(ManagedStorageMigrationOptions options, bool unchanged)
    {
        if (options.EmptySwitchPlan is not null && !unchanged)
            throw new StorageMigrationException(StorageMigrationProblem.SourceChanged,
                "Storage is no longer empty. Preview the migration before continuing.");
    }

    private static bool IsEmptyDirectory(string path) =>
        !Directory.EnumerateFileSystemEntries(StorageMigrationNativeMethods.Extended(path)).Any() &&
        StorageMigrationNativeMethods.ReadStreams(path).Count == 0;

    private static bool CanReuseEmptyDestination(string root, ManagedStorageMigrationFolder folder)
    {
        string path = folder.DestinationFolder;
        if (!ManagedStoragePathService.IsDirectChildOfRoot(path, root) ||
            !Same(Path.GetFileName(path), folder.ManagedFolderName)) return false;
        using var pin = ManagedOutputDirectory.TryPin(path, create: false);
        if (pin is null || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        var ownership = ManagedStorageOwnershipFileOps.ReadMigrationSnapshot(root);
        return ownership.HasManifest && ownership.ManagedFolders.Contains(folder.ManagedFolderName) &&
               !ownership.ForeignFolders.Contains(folder.ManagedFolderName) && IsEmptyDirectory(path);
    }

    private static void CaptureSourceOwnership(StorageMigrationJournal journal)
    {
        foreach (var folder in journal.Folders)
            journal.SourceIdentities.Add(FileService.TryCaptureSourceIdentity(folder.SourceFolder));

        string root = journal.OldRootPath;
        if (journal.Folders.Count == 0 ||
            !journal.Folders.All(f => ManagedStoragePathService.IsDirectChildOfRoot(f.SourceFolder, root)))
            return;
        journal.OldRootIdentity = FileService.TryCaptureSourceIdentity(root);
        journal.OldManifestIdentity = FileService.TryCaptureSourceIdentity(
            Path.Combine(root, ManagedStorageOwnershipFileOps.ManifestFileName));
    }

    private static void RequireOriginalDirectory(string path, FileService.FileTransferSourceIdentity? expected)
    {
        RequireSourceFolder(path);
        if (expected is { FileId: not null } identity &&
            !(FileService.TryCaptureSourceIdentity(path) is { } current &&
              FileService.DirectoryFileIdMatches(current, identity)))
            throw new StorageMigrationException(StorageMigrationProblem.SourceChanged,
                "The storage directory changed during migration.", blockingPath: path);
    }

    internal static bool AllMovedFoldersInPlace(StorageMigrationJournal journal, bool destination) =>
        Enumerable.Range(0, journal.Folders.Count).All(i => MovedFolderInPlace(journal, i, destination));

    internal static bool AllMoveEndpointsVerified(StorageMigrationJournal journal) =>
        Enumerable.Range(0, journal.Folders.Count).All(i =>
            MovedFolderInPlace(journal, i, destination: true) || MovedFolderInPlace(journal, i, destination: false));

    private static FileService.FileTransferSourceIdentity? MoveIdentity(StorageMigrationJournal journal, int index) =>
        journal.SourceIdentities.ElementAtOrDefault(index) is { FileId: not null } source
            ? source : journal.DestinationIdentities.ElementAtOrDefault(index);

    // Older Moving journals were saved before the first rename, without any
    // directory IDs. Only a widget still bound to the recorded source can
    // supply the missing pre-move ID. Never learn it from a current namesake.
    internal static bool TryRecoverMoveIdentities(StorageMigrationJournal journal, IReadOnlyList<WidgetConfig?> widgets)
    {
        if (journal.Folders.Count == 0) return false;
        for (int i = 0; i < journal.Folders.Count; ++i)
        {
            if (MoveIdentity(journal, i) is { FileId: not null }) continue;
            var folder = journal.Folders[i];
            var widget = widgets.FirstOrDefault(w => w?.Id == folder.WidgetId);
            if (folder.IsOrphan || widget is not { WidgetKind: WidgetKind.File, FollowsDefaultStoragePath: true } ||
                !Same(widget.MappedFolderPath, folder.OriginalMappedFolderPath) ||
                string.IsNullOrWhiteSpace(widget.MappedFolderPath) ||
                !ManagedPath.Same(widget.MappedFolderPath, folder.SourceFolder) ||
                !WidgetFolderIdentityService.TryGetPersistedIdentity(widget, out var expected) ||
                journal.TargetVolumeSerialNumber is { } volume && expected.VolumeSerialNumber != volume)
                return false;

            // DirectoryFileIdMatches uses only the volume and 128-bit ID.
            while (journal.SourceIdentities.Count <= i) journal.SourceIdentities.Add(null);
            journal.SourceIdentities[i] = new FileService.FileTransferSourceIdentity(
                0, default, expected.VolumeSerialNumber, new FileService.FileId128(expected.FileIdHigh, expected.FileIdLow));
        }
        return true;
    }

    // Verification precedes an asynchronous journal write and a progress
    // notification. Pin the names and recheck the exact objects before
    // changing the live layout. Release all pins before a physical rollback.
    internal sealed class CommitDirectories : IDisposable
    {
        private readonly List<IDisposable> _pins = [];
        private readonly Dictionary<string, WidgetFolderObjectIdentity> _identities = new(StringComparer.Ordinal);

        internal WidgetFolderObjectIdentity this[string widgetId] => _identities[widgetId];

        internal static CommitDirectories Pin(StorageMigrationJournal journal, bool requireEmpty)
        {
            var lease = new CommitDirectories();
            try
            {
                string root = journal.NewRootPath;
                lease._pins.Add(ManagedOutputDirectory.Pin(root, create: false));
                FileService.RequireStoragePath(root, directory: true);
                if (journal.DestinationRootIdentity is not { } expectedRoot ||
                    FileService.TryCaptureSourceIdentity(root) is not { } currentRoot ||
                    !FileService.DirectoryFileIdMatches(currentRoot, expectedRoot))
                    throw Changed(root);

                for (int i = 0; i < journal.Folders.Count; ++i)
                {
                    var folder = journal.Folders[i];
                    string path = folder.DestinationFolder;
                    var handle = ManagedPath.OpenDirectory(
                        StorageMigrationNativeMethods.Extended(path), follow: false, pinName: true);
                    lease._pins.Add(handle);
                    FileService.RequireStoragePath(path, directory: true);
                    if (!WidgetFolderIdentityService.TryCaptureDirectoryIdentityFromHandle(handle, out var actual) ||
                        journal.DestinationIdentities.ElementAtOrDefault(i) is not { FileId: { } id } expected ||
                        actual != new WidgetFolderObjectIdentity(expected.VolumeSerialNumber, id.High, id.Low) ||
                        (requireEmpty && !IsEmptyDirectory(path)))
                        throw Changed(path);
                    if (requireEmpty && journal.Mode == nameof(ManagedStorageMigrationMode.CrossVolumeCopy))
                    {
                        RequireOriginalDirectory(folder.SourceFolder, journal.SourceIdentities.ElementAtOrDefault(i));
                        if (!IsEmptyDirectory(folder.SourceFolder))
                            throw new StorageMigrationException(StorageMigrationProblem.SourceChanged,
                                "The original folder is no longer empty.", blockingPath: folder.SourceFolder);
                    }
                    if (!folder.IsOrphan) lease._identities.Add(folder.WidgetId, actual);
                }
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }

            static StorageMigrationException Changed(string path) =>
                new(StorageMigrationProblem.DestinationChanged,
                    "The verified destination changed before commit.", blockingPath: path);
        }

        public void Dispose()
        {
            for (int i = _pins.Count - 1; i >= 0; --i) _pins[i].Dispose();
            _pins.Clear();
        }
    }

    internal static void RestoreSourceIdentity(
        StorageMigrationJournal journal, ManagedStorageMigrationFolder folder, WidgetConfig widget)
    {
        int index = journal.Folders.IndexOf(folder);
        if (!WidgetFolderIdentityService.TryGetPersistedIdentity(widget, out var current) ||
            journal.DestinationIdentities.ElementAtOrDefault(index) is not { FileId: { } id } destination ||
            current != new WidgetFolderObjectIdentity(destination.VolumeSerialNumber, id.High, id.Low)) return;
        if (journal.SourceIdentities.ElementAtOrDefault(index) is { FileId: { } sourceId } source)
            WidgetFolderIdentityService.SetPersistedIdentity(widget,
                new(source.VolumeSerialNumber, sourceId.High, sourceId.Low));
        else
            WidgetFolderIdentityService.ClearPersistedIdentity(widget);
    }

    private static bool MovedFolderInPlace(StorageMigrationJournal journal, int index, bool destination)
    {
        try
        {
            var folder = journal.Folders[index];
            string path = destination ? folder.DestinationFolder : folder.SourceFolder;
            string other = destination ? folder.SourceFolder : folder.DestinationFolder;
            FileService.RequireStorageDestinationAncestry(other);
            if (PathPresent(other)) return false;
            // Atomic moves retain the original file ID. A path alone must
            // never authorize a rollback or a change to a widget mapping.
            if (MoveIdentity(journal, index) is not { FileId: not null } expected) return false;
            RequireOriginalDirectory(path, expected);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void RecordCopyContentReceipt(StorageMigrationEntry entry, string destination, string hash)
    {
        entry.DestinationUsn = StorageMigrationNativeMethods.TryReadFileUsn(destination, out long usn) ? usn : null;
        // Retain a content receipt only on volumes where a change cannot be
        // detected by USN. Ordinary NTFS cleanup needs no additional file read.
        entry.VerifiedCopyHash = entry.DestinationUsn is null || entry.SourceUsn is null ? hash : null;
    }

    private static bool TryRemoveVerifiedFile(
        StorageMigrationJournal journal, StorageMigrationEntry entry, bool deleteSource, CancellationToken token)
    {
        try
        {
            // A plan includes files that were never published. This also
            // covers interrupted legacy jobs with no saved publication ID.
            // Only a known object may be removed from the destination.
            if (!deleteSource && entry.DestinationIdentity is not { FileId: not null, VolumeSerialNumber: not 0 })
                return false;
            if (entry.SourceIdentity is not { } original ||
                entry.FolderIndex >= journal.DestinationIdentities.Count ||
                !DestinationFolderMatchesIdentity(journal, entry.FolderIndex)) return false;
            string source = Source(journal, entry);
            string destination = Destination(journal, entry);
            FileService.RequireStoragePath(source, directory: false);
            FileService.RequireStoragePath(destination, directory: false);

            // Keep the survivor in place. Deny writes to BOTH files from
            // receipt validation through disposition. Only the candidate
            // allows the identity-checked delete handle to open.
            using var sourceLease = File.OpenHandle(StorageMigrationNativeMethods.Extended(source),
                FileMode.Open, FileAccess.Read, deleteSource ? FileShare.Read | FileShare.Delete : FileShare.Read);
            using var copyLease = File.OpenHandle(StorageMigrationNativeMethods.Extended(destination),
                FileMode.Open, FileAccess.Read, deleteSource ? FileShare.Read : FileShare.Read | FileShare.Delete);
            if (FileService.IdentityFromHandle(sourceLease) is not { } sourceId ||
                !FileService.DirectoryFileIdMatches(sourceId, original) ||
                FileService.IdentityFromHandle(copyLease) is not { } current) return false;
            if (entry.DestinationIdentity is { } expected &&
                !FileService.SourceIdentityMatches(current, expected)) return false;

            if (entry.DestinationUsn is { } expectedUsn)
            {
                if (!StorageMigrationNativeMethods.TryReadFileUsn(destination, out long usn) || usn != expectedUsn)
                    return false;
            }
            else if (entry.VerifiedCopyHash is { } hash && FileService.HashStorageFile(destination, token) != hash)
                return false;

            // Old interrupted copies may have a file ID but no change
            // receipt. Recheck their bytes and streams before deletion too.
            if (deleteSource || (entry.DestinationUsn is null && entry.VerifiedCopyHash is null))
            {
                if (!CanSafelyDeleteVerifiedSource(entry, source)) return false;
                if (entry.VerifiedCopyHash is { } verified)
                {
                    if (entry.SourceUsn is null && FileService.HashStorageFile(source, token) != verified)
                        return false;
                }
                else if (entry.DestinationUsn is null || entry.SourceUsn is null ||
                         entry.DestinationIdentity is null)
                {
                    // Older journals may lack change receipts. They can be
                    // retried safely by comparing both files, including ADS.
                    if (FileService.HashStorageFile(source, token) != FileService.HashStorageFile(destination, token))
                        return false;
                }
            }
            token.ThrowIfCancellationRequested();
            return deleteSource ? FileService.TryDeleteFileByIdentity(source, original)
                                : FileService.TryDeleteFileByIdentity(destination, current);
        }
        catch (OperationCanceledException) when (deleteSource) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // A fresh walk would also find directories created after verification.
    // Use the recorded inventory bottom-up, including when retrying cleanup.
    private static void PruneVerifiedDirectories(StorageMigrationJournal journal, bool source)
    {
        var identities = source ? journal.SourceIdentities : journal.DestinationIdentities;
        var children = journal.Entries.Where(e => e.IsDirectory).ToLookup(e => e.FolderIndex);
        for (int i = 0; i < journal.Folders.Count && i < identities.Count; i++)
        {
            var folder = journal.Folders[i];
            string path = source ? folder.SourceFolder : folder.DestinationFolder;
            if (source && (i >= journal.DestinationIdentities.Count || !DestinationFolderMatchesIdentity(journal, i)))
                continue;
            if (identities[i] is not { } expected ||
                FileService.TryCaptureSourceIdentity(path) is not { } current ||
                !FileService.DirectoryFileIdMatches(current, expected)) continue;
            foreach (var entry in children[i].OrderByDescending(e => e.RelativePath.Length))
            {
                TryRemoveRecordedEmptyDirectory(
                    source ? Source(journal, entry) : Destination(journal, entry),
                    source ? entry.SourceIdentity : entry.DestinationIdentity);
            }
            if (source || !journal.ReusedDestinationIndices.Contains(i))
                TryRemoveRecordedEmptyDirectory(path, expected);
        }
    }

    internal static void TryPruneEmptyAbandonedOriginRoot(StorageMigrationJournal journal)
    {
        string root = journal.OldRootPath;
        try
        {
            // Never prune an old child merely by name. An atomic move has
            // already removed it, and a newly created namesake is unrelated.
            using (var pin = ManagedOutputDirectory.TryPin(root, create: false))
            {
                if (pin is null || journal.OldRootIdentity is not { } expected ||
                    FileService.TryCaptureSourceIdentity(root) is not { } current ||
                    !FileService.DirectoryFileIdMatches(current, expected) ||
                    StorageMigrationNativeMethods.ReadStreams(root).Count != 0) return;

                string marker = Path.Combine(root, ManagedStorageOwnershipFileOps.ManifestFileName);
                if (Directory.EnumerateFileSystemEntries(root).Any(item => !Same(item, marker))) return;
                if (PathPresent(marker))
                {
                    var snapshot = ManagedStorageOwnershipFileOps.ReadMigrationSnapshot(root);
                    if (!snapshot.HasManifest || snapshot.ForeignFolders.Count != 0 ||
                        !snapshot.ManagedFolders.IsSubsetOf(journal.Folders.Select(f => f.ManagedFolderName)) ||
                        journal.OldManifestIdentity is not { } previous ||
                        !FileService.TryDeleteFileByIdentity(marker, previous)) return;
                }
            }
            TryRemoveRecordedEmptyDirectory(root, journal.OldRootIdentity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryRemoveRecordedEmptyDirectory(
        string path, FileService.FileTransferSourceIdentity? expected)
    {
        if (expected is not { FileId: { } id } stamp || Path.GetDirectoryName(path) is not { } parent)
            return;
        try
        {
            bool volumeRoot = Path.GetDirectoryName(parent) is null;
            using var pin = volumeRoot ? null : ManagedOutputDirectory.TryPin(parent, create: false);
            if (!volumeRoot && pin is null) return;
            // The existing removal primitive verifies the final object, checks
            // named streams and applies a non-recursive disposition on that handle.
            FileService.TryRemoveEmptyManagedFolder(new ManagedFolderCloseTarget(
                "", parent, path, new(stamp.VolumeSerialNumber, id.High, id.Low), null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
