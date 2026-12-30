using System.Runtime.CompilerServices;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class QuickCaptureService
{
    // Keep the proof on this session's tombstone object only. A restored
    // tombstone, a failed save or an Undo cannot authorize another sweep.
    private readonly ConditionalWeakTable<QuickCaptureItem, string[]> _releasedCopies = new();
    private sealed record AttachmentSweep(
        HashSet<string> Referenced, HashSet<string> Tombstones, HashSet<string>? Released);

    private bool IsOwnedItemCopy(QuickCaptureItem item, TodoAttachment attachment)
    {
        if (attachment is not { IsManagedCopy: true } || string.IsNullOrWhiteSpace(attachment.FilePath) ||
            string.IsNullOrWhiteSpace(item.Id) || item.Id is "." or ".." ||
            item.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        string path = NormalizePath(attachment.FilePath);
        return Path.IsPathFullyQualified(path) && path.StartsWith(
            Path.Combine(_store.AttachmentDirectory, item.Id) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task RecycleExactCopyAsync(string path)
    {
        try
        {
            if (!IsPathInsideDirectory(path, _store.AttachmentDirectory)) return;
            ManagedPath.CheckTree(StoreMigrationPaths.Physical(Path.GetFullPath(path)));
            await AttachmentStorageService.TryDeleteManagedCopyAsync(
                path, _store.AttachmentDirectory, _recycleAttachmentFileAsync);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            App.Log($"[QuickCapture] Kept an unverified managed attachment hr=0x{error.HResult:X8}");
        }
    }

    private async Task RecycleAttachmentSweepAsync(AttachmentSweep? sweep, TimeSpan grace)
    {
        if (sweep is null || _store.IsReadOnly) return;
        if (sweep.Released is { } released)
        {
            foreach (string path in released)
                if (!sweep.Referenced.Contains(path)) await RecycleExactCopyAsync(path);
            return;
        }
        if (!_store.RequiresExplicitAttachmentRelease)
            await AttachmentStorageService.RecycleUnreferencedManagedCopiesAsync(
                _store.AttachmentDirectory, sweep.Referenced, _recycleAttachmentFileAsync, sweep.Tombstones, grace);
    }
}
