using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

internal readonly record struct TodoNoteImportResult(
    string WidgetId, int Created, IReadOnlyList<QuickCaptureItem> Skipped)
{
    internal static TodoNoteImportResult Empty => new(string.Empty, 0, []);

    internal static bool CanImport(QuickCaptureItem? note) => note is { IsDeleted: false } &&
        (!string.IsNullOrWhiteSpace(note.Body) || !string.IsNullOrWhiteSpace(note.Title) ||
         !string.IsNullOrWhiteSpace(note.Url) || note.Attachments is { Count: > 0 } ||
         !string.IsNullOrWhiteSpace(note.ImagePath));
}

public sealed partial class TodoWidgetViewModel
{
    // Non-null only while the loaded editor is copying note attachments.
    // A confirmed end-session write can checkpoint the existing rows before
    // the import publishes its fully staged batch, without releasing the gate.
    private Task? _beforeNoteImportCommit;

    internal async Task<TodoNoteImportResult> ImportNotesAsync(
        IReadOnlyList<QuickCaptureItem> sourceItems, bool applyActiveFilterContext = true, bool allowCopies = false)
    {
        if (_isDisposed || sourceItems is not { Count: > 0 }) return TodoNoteImportResult.Empty;
        var notes = sourceItems.Where(TodoNoteImportResult.CanImport).Select(n => n.CloneForStorage()).ToArray();
        if (notes.Length == 0) return TodoNoteImportResult.Empty;
        bool important = applyActiveFilterContext && SelectedFilter == TodoFilter.Important;
        DateTimeOffset? due = applyActiveFilterContext && SelectedFilter == TodoFilter.Today
            ? TodoWidgetStore.NormalizeAllDayDueDate(_clock()) : null;
        string? color = applyActiveFilterContext ? MapColorFilterToMarker(SelectedColorFilter) : null;
        bool append = NewTaskPosition == SettingsService.TodoNewTaskPositionBottom;

        // Check and commit in the same critical section, including the awaits
        // needed to copy attachments. The source note is never modified.
        await _saveGate.WaitAsync();
        try
        {
            if (_isDisposed) return TodoNoteImportResult.Empty;
            if (!IsInitialized || _store.RequiresReload) await InitializeCoreAsync();
            if (_isDisposed) return TodoNoteImportResult.Empty;
            if (_store.IsReadOnly) throw new InvalidOperationException("todo.read_only");
            var existing = Items.Where(row => !row.Item.IsDeleted)
                .Select(row => row.Item.ConvertedFromNoteId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var skipped = new List<QuickCaptureItem>();
            var pending = new List<TodoItem>();
            string fallbackTitle = _localizationService.T("QuickCapture.Untitled");
            DateTimeOffset now = CurrentUtcNow;
            _beforeNoteImportCommit = Task.CompletedTask;
            foreach (var note in notes)
            {
                string? sourceId = string.IsNullOrWhiteSpace(note.Id) ? null : note.Id;
                if (sourceId is not null && !seen.Add(sourceId)) continue;
                if (!allowCopies && sourceId is not null && existing.Contains(sourceId))
                {
                    skipped.Add(note);
                    continue;
                }

                int first = pending.Count;
                if (string.IsNullOrWhiteSpace(note.Body) && !string.IsNullOrWhiteSpace(note.Url))
                    note.Body = note.Url;
                foreach (var entry in QuickCaptureTagParser.SplitItemsForTodoConversion(note, fallbackTitle))
                {
                    pending.Add(new TodoItem
                    {
                        ConvertedFromNoteId = sourceId, Text = entry.Title, IsCompleted = entry.IsCompleted,
                        CompletedAt = entry.IsCompleted ? now : null, IsImportant = note.IsPinned || important,
                        DueDate = due, HasDueTime = false, ColorMarker = color, Steps = entry.Steps, Notes = entry.Notes,
                        CreatedAt = now, UpdatedAt = now
                    });
                }
                if (pending.Count > first) await CopyNoteAttachmentsAsync(note, pending[first]);
            }

            if (pending.Count == 0) return new(WidgetId, 0, skipped);
            if (_beforeNoteImportCommit is { IsCompletedSuccessfully: false } checkpoint) await checkpoint;
            _beforeNoteImportCommit = null;
            if (_isDisposed) return TodoNoteImportResult.Empty;
            var rows = pending.Select(CreateItemViewModel).ToArray();
            await PersistBatchAsync(pending, append);
            if (!_isDisposed)
            {
                int index = append ? Items.Count : 0;
                foreach (var row in rows) Items.Insert(index++, row);
                _lastSingleCreatedItemId = rows.Length == 1 ? rows[0].Id : null;
                _undoSnapshot = new TodoUndoSnapshot([], _localizationService.T("Todo.Dropped"),
                    AddedItemIdsToRetract: rows.Select(row => row.Id).ToList());
                NormalizeSortOrders();
                RefreshAfterWrite();
                RefreshUndoProperties();
            }
            return new(WidgetId, pending.Count, skipped);
        }
        finally
        {
            _beforeNoteImportCommit = null;
            _saveGate.Release();
        }
    }

    private async Task CopyNoteAttachmentsAsync(QuickCaptureItem note, TodoItem task)
    {
        // Some older image notes carry just ImagePath. Avoid importing the
        // primary image twice for notes that also list it as an attachment.
        var attachments = note.Attachments ?? [];
        if (!string.IsNullOrWhiteSpace(note.ImagePath) &&
            !attachments.Any(a => string.Equals(a.FilePath, note.ImagePath, StringComparison.OrdinalIgnoreCase)))
        {
            await CopyAsync(note.ImagePath);
        }
        foreach (var attachment in attachments)
        {
            if (string.IsNullOrWhiteSpace(attachment.FilePath)) continue;
            if (attachment.IsManagedCopy) await CopyAsync(attachment.FilePath);
            else task.Attachments.Add(attachment.Clone());
        }

        async Task CopyAsync(string path)
        {
            var copy = await AttachmentStorageService.ImportPathAsync(path,
                Path.Combine(_store.AttachmentDirectory, task.Id), copyToManagedStorage: true);
            // Offline placeholders and reparse points can yield a link even
            // when a copy was requested. A note-owned path can disappear
            // when the source is removed, so only accept an independent copy.
            if (copy is not { IsManagedCopy: true } ||
                string.Equals(copy.FilePath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("todo.attachment_import_failed");
            task.Attachments.Add(copy);
        }
    }
}
