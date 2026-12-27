using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    private sealed record EntryPath(string Live, string Other, FileService.HistoryStamp Stamp,
        FileService.FileTransferSourceIdentity LiveParent, FileService.FileTransferSourceIdentity? OtherParent,
        FolderCopyReceipt? Tree)
    {
        internal FileService.FileTransferSourceIdentity Identity => Stamp.Identity;
    }
    private sealed record Edit(FolderEditToken Token, EntryPath[] Files, LayoutUndoState? Layout = null, TagEdit? Tags = null);
    private readonly List<Edit> _fileUndo = [];
    private readonly List<Edit> _fileRedo = [];
    private bool _historyRunning;

    private static bool SameScope(string? left, string? right) =>
        FolderNavigationPathPolicy.ArePathsEqual(left, right);
    private static FolderEditToken Token(FolderEditKind kind, string directory) =>
        new(Guid.NewGuid().ToString("N"), kind, DateTimeOffset.UtcNow, directory);

    private void ClearFolderRedo(string? directory)
    {
        if (!_historyRunning) _fileRedo.RemoveAll(x => SameScope(x.Token.Directory, directory));
    }

    // A new write branches the history even when the user cancels a later
    // collision. The request's folder, not a newly navigated view, owns it.
    // Do not discard redo for a refusal, skip-all or zero-result cancel.
    internal async Task<T> TrackFolderTransferAsync<T>(
        string directory, Task<T> transfer, Func<T, int> countCompleted)
    {
        T result;
        try
        {
            result = await transfer;
        }
        catch (Exception ex) when (ex is FileService.IFileTransferWithCompletedResults
            { CompletedResults.Count: > 0 })
        {
            ClearFolderRedo(directory);
            throw;
        }

        if (countCompleted(result) > 0) ClearFolderRedo(directory);
        return result;
    }

    private static void PushEdit(List<Edit> stack, Edit edit)
    {
        stack.Add(edit);
        if (stack.Count > MaxLayoutUndoSnapshots) stack.RemoveAt(0);
    }

    private void RememberLayoutRedo()
    {
        if (CurrentFolderPath is { } path)
            PushEdit(_fileRedo, new Edit(Token(FolderEditKind.Layout, path), [], CaptureLayoutUndoState()));
    }

    internal FolderEditToken? NextFolderEdit(bool redo)
    {
        if (_historyRunning || CurrentFolderPath is not { } path) return null;
        var stack = redo ? _fileRedo : _fileUndo;
        var result = stack.LastOrDefault(x => SameScope(x.Token.Directory, path))?.Token;
        if (redo) return result;
        if (GetLatestUndoableHistory() is { } move)
        {
            var time = new DateTimeOffset(DateTime.SpecifyKind(move.TimestampUtc, DateTimeKind.Utc));
            if (result is null || time > result.Created)
                result = new(move.Id, FolderEditKind.Move, time, path);
        }
        if (GetLatestLayoutUndoTimestampForCurrentScopeUtc() is { } layout &&
            (result is null || layout >= result.Created))
            result = new("layout", FolderEditKind.Layout, layout, path);
        return result;
    }

    private static FileService.FileTransferSourceIdentity? ParentOf(string path)
    {
        return Path.GetDirectoryName(path) is { } directory &&
            FileService.TryResolveExistingPathForTraversal(directory, out string target) &&
            FileService.TryCaptureSourceIdentity(target) is { FileId: not null, VolumeSerialNumber: not 0 } identity
            ? identity : null;
    }

    private static EntryPath? Capture(string live, string other, bool protectTree = false,
        bool needDestination = true)
    {
        if (FileService.ReadHistoryStamp(live) is not { } stamp || ParentOf(live) is not { } parent) return null;
        var destination = needDestination ? ParentOf(other) : null;
        if (needDestination && destination is null) return null;
        FolderCopyReceipt? tree = null;
        if (protectTree && Directory.Exists(live))
        {
            tree = FolderCopyReceipt.Capture(live);
            if (tree is null || FileService.ReadHistoryStamp(live) != stamp) return null;
        }
        return new EntryPath(live, other, stamp, parent, destination, tree);
    }

    private async Task RememberRenameAsync(string oldPath, string newPath,
        FileService.FileTransferSourceIdentity? original)
    {
        string directory = Path.GetDirectoryName(oldPath)!;
        ClearFolderRedo(directory);
        if (original is { } previous &&
            await Task.Run(() => Capture(newPath, oldPath, protectTree: true)) is { } receipt &&
            FileService.DirectoryFileIdMatches(previous, receipt.Identity))
            PushEdit(_fileUndo, new Edit(Token(FolderEditKind.Rename, directory), [receipt]));
    }

    internal async Task RememberCopiesAsync(IReadOnlyList<FileService.FileTransferResult> results)
    {
        if (results.Count == 0 || Path.GetDirectoryName(results[0].DestinationPath) is not { } folder)
            return;
        ClearFolderRedo(folder);
        if (results.Count > 512) return;
        var receipts = await Task.Run(() =>
        {
            var batch = new List<EntryPath>();
            foreach (var item in results)
            {
                // Folder merges and pre-existing objects do not belong to this
                // copy. Never recycle a directory containing subsequent edits.
                if (item.WrittenStamp is not { } stamp || item.HadOverwrite || item.MergedLeafResults is not null ||
                    !FileHistoryScope.InFolder(item.DestinationPath, folder) ||
                    (Directory.Exists(item.DestinationPath) && (!item.FreshFolderCopy ||
                        item.CopiedTree is null || !item.CopiedTree.Matches(item.DestinationPath))) ||
                    Capture(item.DestinationPath, item.SourcePath, needDestination: false) is not { } receipt ||
                    receipt.Stamp != stamp) return null;
                batch.Add(receipt with { Tree = item.CopiedTree });
            }
            return batch.ToArray();
        });
        if (receipts is not null)
            PushEdit(_fileUndo, new Edit(Token(FolderEditKind.Copy, folder), receipts));
    }

    private static EntryPath[] RecycleReceipts(FileService.ShellDeleteOutcome result)
    {
        var receipts = new List<EntryPath>();
        foreach (var (original, recycled) in result.RecycleLocations)
        {
            if (!result.RecycledPaths.Contains(original) || result.PermanentlyDeletedPaths.Contains(original) ||
                !recycled.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) ||
                Capture(recycled, original, protectTree: true) is not { } receipt) continue;
            receipts.Add(receipt);
        }
        return receipts.ToArray();
    }

    private async Task RememberRecycledAsync(FileService.ShellDeleteOutcome result)
    {
        var receipts = await Task.Run(() => RecycleReceipts(result));
        foreach (var batch in receipts.GroupBy(x => Path.GetDirectoryName(x.Other)!, StringComparer.OrdinalIgnoreCase))
        {
            ClearFolderRedo(batch.Key);
            PushEdit(_fileUndo, new Edit(Token(FolderEditKind.Delete, batch.Key), batch.ToArray()));
        }
    }

    private async Task RememberRestoredMoveAsync(OrganizationHistoryEntry entry, string[] destinations)
    {
        if (entry.WidgetId != Config.Id || entry.Items.Count == 0 ||
            entry.ActionType is not (OrganizationActionType.ManagedDrop or OrganizationActionType.MoveBackToDesktop)) return;
        if (destinations.Length != entry.Items.Count) return;
        string[] scoped = entry.ActionType == OrganizationActionType.MoveBackToDesktop
            ? entry.Items.Select(item => item.SourcePath).ToArray() : destinations;
        string? scope = Path.GetDirectoryName(scoped[0]);
        if (scope is null || !scoped.All(path => FileHistoryScope.InFolder(path, scope))) return;
        var moves = await Task.Run(() => entry.Items.Select((item, i) =>
            Capture(item.RestoredPath ?? item.SourcePath, destinations[i], protectTree: true)).OfType<EntryPath>().ToArray());
        if (moves.Length == entry.Items.Count)
            PushEdit(_fileRedo, new Edit(Token(FolderEditKind.Move, scope), moves));
    }

    private static bool Valid(EntryPath item) =>
        ParentOf(item.Live) is { } parent && FileService.DirectoryFileIdMatches(parent, item.LiveParent) &&
        FileService.ReadHistoryStamp(item.Live) == item.Stamp &&
        (item.Tree is null || item.Tree.Matches(item.Live));

    private static bool Available(EntryPath item, bool allowCaseOnly = false) =>
        item.OtherParent is { } expected && ParentOf(item.Other) is { } current &&
        FileService.DirectoryFileIdMatches(current, expected) &&
        ((allowCaseOnly && FileService.IsCaseOnlyPathChange(item.Live, item.Other)) ||
         FileService.DestinationIsVacant(item.Other));

    internal async Task<bool> ReplayFolderEditAsync(FolderEditToken token, bool redo, IntPtr owner)
    {
        if (token is null || token != NextFolderEdit(redo)) return false;
        var stack = redo ? _fileRedo : _fileUndo;
        var opposite = redo ? _fileUndo : _fileRedo;
        _historyRunning = true;
        try
        {
            if (!redo && token.Kind == FolderEditKind.Layout)
                return TryUndoLatestLayoutChangeForCurrentScope();
            if (!redo && token.Kind == FolderEditKind.Move)
                return await UndoHistoryEntryAsync(token.Id) > 0;
            var edit = stack.LastOrDefault(x => x.Token == token);
            if (edit is null) return false;
            if (edit.Tags is { } tags) return ReplayTags(edit, tags, stack, opposite);
            if (edit.Layout is { } layout)
            {
                PushLayoutUndoSnapshot(CaptureLayoutUndoState());
                RestoreLayoutUndoState(layout);
                stack.Remove(edit);
                return true;
            }

            var files = edit.Files;
            bool relocating = token.Kind is FolderEditKind.Rename or FolderEditKind.Move;
            bool recycling = !relocating && ((token.Kind == FolderEditKind.Copy) != redo);
            if (!await Task.Run(() => files.All(item => Valid(item) &&
                    (recycling || (relocating ? Available(item, token.Kind == FolderEditKind.Rename)
                        : CanRestore(item))))) || _isDisposed || !stack.Contains(edit) ||
                !SameScope(CurrentFolderPath, token.Directory)) return false;
            var inverse = new List<EntryPath>();
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (relocating)
            {
                if (token.Kind == FolderEditKind.Rename)
                {
                    var item = files.Single();
                    await _fileService.RenameEntryAsync(item.Live, item.Other);
                    TransferFileAddedAt(item.Live, item.Other);
                    UpdateStackMemberOverridePath(item.Live, item.Other);
                    completed.Add(item.Live);
                    if (await Task.Run(() => Capture(item.Other, item.Live, protectTree: true)) is { } changed &&
                        FileService.DirectoryFileIdMatches(item.Identity, changed.Identity))
                        inverse.Add(changed);
                }
                else
                {
                    var plans = files.Select(item => new FileService.FileTransferPlan(item.Live, item.Other)
                    {
                        VerifyBeforeMove = () => Valid(item) && Available(item)
                    }).ToArray();
                    var moved = await _fileService.ExecuteTransferPlanAsync(plans, move: true);
                    if (moved.Count == 0) return false;
                    completed.UnionWith(moved.Select(result => result.SourcePath));
                    await _organizerService.RecordCompletedMoveHistoryAsync(Config, Name, moved,
                        actionType: FileHistoryScope.InFolder(files[0].Other, token.Directory)
                            ? OrganizationActionType.ManagedDrop : OrganizationActionType.MoveBackToDesktop);
                }
            }
            else if (recycling)
            {
                var byPath = files.ToDictionary(item => item.Live, StringComparer.OrdinalIgnoreCase);
                var outcome = await FileService.RecycleUnchangedAsync(
                    files.Select(item => (item.Live, item.Identity)).ToArray(),
                    path => byPath.TryGetValue(path, out var item) && Valid(item));
                if (outcome is null || outcome.DeletedPaths.Count == 0) return false;
                completed.UnionWith(outcome.DeletedPaths);
                inverse.AddRange(await Task.Run(() => RecycleReceipts(outcome)));
            }
            else
            {
                // Both the original location and the recycled object must be
                // unambiguous. Never guess from a name or replace an existing file.
                foreach (var item in files)
                {
                    var restored = await Task.Run(() => RestoreFromRecycleBin(item));
                    if (restored is null) break;
                    inverse.Add(restored);
                    completed.Add(item.Live);
                }
                if (inverse.Count == 0) return false;
            }

            var remaining = files.Where(item => !completed.Contains(item.Live)).ToArray();
            if (remaining.Length == 0) stack.Remove(edit);
            else
            {
                int index = stack.IndexOf(edit);
                if (index >= 0) stack[index] = edit with { Files = remaining, Token = Token(token.Kind, token.Directory) };
            }
            if (inverse.Count > 0)
                PushEdit(opposite, new Edit(Token(token.Kind, token.Directory), inverse.ToArray()));
            await RefreshFolderContentsAsync();
            return remaining.Length == 0 && (token.Kind == FolderEditKind.Move || inverse.Count == files.Length);
        }
        finally
        {
            _historyRunning = false;
        }
    }

    private static bool CanRestore(EntryPath item)
    {
        if (!Available(item)) return false;
        string directory = Path.GetDirectoryName(item.Other)!;
        string name = Path.GetFileName(item.Other);
        var query = RecycleBinNativeBackend.Invoke(RecycleBinNativeOperation.Query, directory, name);
        return query.Success && query.MatchedCount == 1;
    }

    private static EntryPath? RestoreFromRecycleBin(EntryPath item)
    {
        string directory = Path.GetDirectoryName(item.Other)!;
        string name = Path.GetFileName(item.Other);
        if (!Valid(item) || !Available(item)) return null;
        var restore = RecycleBinNativeBackend.Invoke(RecycleBinNativeOperation.Restore, directory, name);
        if (!restore.Success) return null;
        // InvokeVerb completes before Shell has finished setting attributes.
        // Wait off the UI thread for two matching samples, including children.
        // From then on, require the exact change stamps again for all replays.
        EntryPath? previous = null;
        for (int i = 0; i < 40; i++)
        {
            if (FileService.DestinationIsVacant(item.Live) &&
                Capture(item.Other, item.Live, protectTree: true) is { } result)
            {
                if (item.OtherParent is not { } parent ||
                    !FileService.DirectoryFileIdMatches(result.LiveParent, parent) ||
                    (item.Stamp.ContentDigest is not null && item.Stamp.ContentDigest != result.Stamp.ContentDigest) ||
                    !FileService.MatchesRestoredEntry(item.Identity, item.Tree, result.Stamp, result.Tree))
                    return null;
                if (previous?.Stamp == result.Stamp &&
                    (result.Tree is null || result.Tree.MatchesSnapshot(previous.Tree!)))
                    return result;
                previous = result;
            }
            else previous = null;
            Thread.Sleep(50);
        }
        return null;
    }
}
