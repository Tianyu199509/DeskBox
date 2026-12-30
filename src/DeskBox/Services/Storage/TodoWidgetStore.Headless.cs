using System.Text.Json;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class TodoWidgetStore
{
    // A custom widget can have produced a default list before the first
    // native list was created. Prefer the newest ordinary orphan for a
    // fresh target, then merge the default list. Reopening a populated
    // target also retries a previously blocked merge.
    internal static async Task<bool> TryAdoptListsAsync(string root, string targetId, IReadOnlySet<string> claimed)
    {
        const string fallback = CustomWidgetHostSnapshotService.FallbackTodoWidgetId;
        string? adopted = await TryAdoptOrphanedStoreAsync(root, targetId, claimed);
        if (claimed.Contains(fallback) || string.Equals(adopted, fallback, StringComparison.OrdinalIgnoreCase))
            return adopted is not null;
        try { return await TryMergeHeadlessAsync(root, targetId) || adopted is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            App.Log($"[Todo] Default list merge deferred hr=0x{error.HResult:X8}");
            return adopted is not null;
        }
    }

    // Do not use a resilient fallback to authorize removal of either copy.
    internal static async Task<bool> TryMergeHeadlessAsync(string root, string targetId)
    {
        const string fallback = CustomWidgetHostSnapshotService.FallbackTodoWidgetId;
        if (targetId != SanitizeWidgetId(targetId) || targetId.Equals(fallback, StringComparison.OrdinalIgnoreCase))
            return false;
        string from = Path.Combine(root, fallback, "todo.json");
        string to = Path.Combine(root, targetId, "todo.json");
        if (!File.Exists(from) || !File.Exists(to)) return false;

        bool merged = await WithStoreGatesAsync(from, to, CancellationToken.None, async () =>
        {
            string sourceDir = Path.GetDirectoryName(from)!;
            ManagedPath.RejectLink(sourceDir);
            ManagedPath.RejectLink(Path.GetDirectoryName(to)!);
            var source = new TodoWidgetStore(root, fallback);
            var target = new TodoWidgetStore(root, targetId);
            var stamps = new[] { from, to, source.NoteOriginsPath, target.NoteOriginsPath,
                ResilientJsonStore.GetBackupPath(from), ResilientJsonStore.GetBackupPath(to) }
                .ToDictionary(path => path, ReadStamp);
            if (!await source.CanMergeAsync(archiveOriginal: true) ||
                !await target.CanMergeAsync(archiveOriginal: false)) return false;
            InvalidateSnapshotCache(from);
            InvalidateSnapshotCache(to);
            var old = await source.LoadUnderGateAsync(false);
            var combined = CloneData(await target.LoadUnderGateAsync(false));
            if (source.IsReadOnly || target.IsReadOnly || !old.Items.Any(row => !row.IsDeleted)) return false;
            var ids = combined.Items.Select(row => row.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (old.Items.Any(row => !ids.Add(row.Id) || SanitizeWidgetId(row.Id) != row.Id)) return false;

            foreach (var row in old.Items)
            {
                var copy = CloneItem(row);
                copy.SortOrder = combined.Items.Count;
                for (int i = 0; i < copy.Attachments.Count; i++)
                {
                    var attachment = copy.Attachments[i];
                    if (!attachment.IsManagedCopy) continue;
                    if (!File.Exists(attachment.FilePath)) return false;
                    string folder = Path.Combine(target.AttachmentDirectory, copy.Id);
                    ManagedPath.RejectLink(target.AttachmentDirectory);
                    ManagedPath.RejectLink(folder);
                    var imported = await AttachmentStorageService.ImportPathAsync(
                        attachment.FilePath, folder, copyToManagedStorage: true);
                    if (imported is not { IsManagedCopy: true } ||
                        !Path.GetFullPath(imported.FilePath).StartsWith(folder + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase)) return false;
                    copy.Attachments[i] = imported;
                }
                combined.Items.Add(copy);
            }

            if (stamps.Any(pair => ReadStamp(pair.Key) != pair.Value)) return false;
            await target.SaveUnderGateAsync(combined, owned: false);
            // From here on the editor must reload the committed target even
            // if a lock prevents retiring the source. Never delete the only
            // copy of historical attachments or unknown metadata.
            try
            {
                var committed = ReadAdoptionData(ReadAdoptionObject(await File.ReadAllBytesAsync(to)));
                if (committed.Version != 4 || !ids.SetEquals(committed.Items.Select(row => row.Id)) ||
                    stamps.Any(pair => Path.GetDirectoryName(pair.Key) == sourceDir && ReadStamp(pair.Key) != pair.Value))
                    return true;
                string archive = Path.Combine(Directory.GetParent(Path.TrimEndingDirectorySeparator(root))!.FullName,
                    "local-cache", "merged-todo", Guid.NewGuid().ToString("N"));
                ManagedPath.CheckTree(StoreMigrationPaths.Physical(archive));
                Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                StorageMigrationNativeMethods.MoveDirectoryAtomic(sourceDir, archive);
            }
            catch (Exception error) when (InvalidMetadata(error) || error is IOException or UnauthorizedAccessException)
            {
                App.Log($"[Todo] Kept the original default list hr=0x{error.HResult:X8}");
            }
            return true;
        }).ConfigureAwait(false);
        if (merged)
        {
            try { StoreChanged?.Invoke(to, targetId); StoreChanged?.Invoke(from, fallback); }
            catch (Exception ex) { App.Log($"[Todo] Post-merge notification failed hr=0x{ex.HResult:X8}"); }
        }
        return merged;
    }

    private async Task<bool> CanMergeAsync(bool archiveOriginal)
    {
        foreach (string path in new[] { _storePath, ResilientJsonStore.GetBackupPath(_storePath), NoteOriginsPath })
        {
            ManagedPath.RejectLink(path);
            if (!File.Exists(path))
            {
                if (path == _storePath) return false;
                continue;
            }
            try
            {
                bool index = path == NoteOriginsPath;
                if (index && ReadStamp(path)?.Length > MaxNoteOriginsBytes) return false;
                var doc = ReadAdoptionObject(await File.ReadAllBytesAsync(path));
                if (HasFutureVersion(doc, index ? 1 : 4)) return false;
                // The original auxiliary files travel intact to the local
                // archive. The loader independently validates their identity.
                if (archiveOriginal && path != _storePath) continue;
                if (!index) _ = ReadAdoptionData(doc);
                else if (doc.Deserialize(TodoJsonContext.Default.NoteOrigins) is not { Version: 1, Items: not null } origins ||
                         origins.WidgetId != _widgetId) return false;
            }
            catch (Exception error) when (InvalidMetadata(error))
            {
                if (!archiveOriginal || path == _storePath) return false;
            }
        }
        return true;
    }
}
