using System.Runtime.CompilerServices;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class TodoWidgetStore
{
    // A recovered backup can be older than the quarantined primary. Its
    // tombstones, or an empty replacement list, cannot prove an attachment
    // was discarded. Retain only the exact paths explicitly released by
    // this session, without persisting payload on tombstones.
    private readonly ConditionalWeakTable<TodoItem, string[]> _releasedCopies = new();

    internal void StripDeletedItem(TodoItem item)
    {
        if (item.Attachments is { Count: > 0 } && HasQuarantinedList())
        {
            _releasedCopies.AddOrUpdate(item, item.Attachments
                .Where(a => a is { IsManagedCopy: true } && !string.IsNullOrWhiteSpace(a.FilePath))
                .Select(a => a.FilePath).ToArray());
        }
        StripTombstonePayload(item);
    }

    internal Task<int> RecycleUnreferencedAttachmentsAsync(
        IReadOnlySet<string> referencedPaths, Func<string, Task<bool>> recycleFileAsync,
        IEnumerable<TodoItem> tombstones, TimeSpan grace)
    {
        if (IsReadOnly || !Directory.Exists(AttachmentDirectory)) return Task.FromResult(0);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? released = HasQuarantinedList() ? new(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var item in tombstones)
        {
            if (item is not { IsDeleted: true } || string.IsNullOrWhiteSpace(item.Id)) continue;
            ids.Add(item.Id);
            if (released is not null && _releasedCopies.TryGetValue(item, out var paths))
                released.UnionWith(paths);
        }

        if (released is { Count: 0 }) return Task.FromResult(0);
        // The normal containment, Undo and live-reference checks still apply.
        return AttachmentStorageService.RecycleUnreferencedManagedCopiesAsync(
            AttachmentDirectory, referencedPaths,
            released is null ? recycleFileAsync : path =>
                released.Contains(path) ? recycleFileAsync(path) : Task.FromResult(false),
            ids, grace);
    }

    private bool HasQuarantinedList() => AttachmentRecoveryGuard.RequiresExplicitRelease(_storePath);
}
