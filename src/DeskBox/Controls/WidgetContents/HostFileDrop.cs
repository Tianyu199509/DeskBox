using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

/// <summary>
/// One routed host drop. The caller keeps the materialized batch alive while
/// the file adapter imports it. A handoff never takes ownership of staging.
/// </summary>
internal sealed class HostFileDrop
{
    private readonly DroppedFilePath[] _files;
    private readonly Func<bool> _targetIsCurrent;
    private FileDropIntent _applied;
    private int _completed;
    private int _moved;

    private readonly WidgetItem? _item;
    internal bool Accepts(WidgetItem? item) => ReferenceEquals(_item, item) && CanCommit;

    internal HostFileDrop(DroppedFileBatch batch, Func<bool> targetIsCurrent, WidgetItem? item = null)
    {
        _item = item;
        _files = batch.SkippedCount == 0 ? batch.Files.ToArray() : [];
        _targetIsCurrent = targetIsCurrent;
    }

    // Called on the dispatcher. No paths are looked up on this thread.
    internal bool CanCommit => _files.Length != 0 && _targetIsCurrent();

    // Runs on the transfer worker. Keep the original file IDs, even if the
    // current pathname resolves to an equally sized replacement.
    internal DroppedFileBatch Borrow(
        IReadOnlyList<string> paths,
        IReadOnlyList<DroppedItemOriginKind>? origins)
    {
        if (_files.Length == 0 || paths.Count != _files.Length ||
            origins?.Count != paths.Count)
            return Refuse();

        for (int i = 0; i < _files.Length; i++)
        {
            var item = _files[i];
            if (item.OriginalSource is null || origins[i] != item.OriginKind ||
                !StringComparer.OrdinalIgnoreCase.Equals(paths[i], item.Path))
                return Refuse();
        }

        return new DroppedFileBatch(_files, null, 0);

        DroppedFileBatch Refuse() => new([], null, Math.Max(1, paths.Count));
    }

    internal void Record(FileDropIntent intent, int completed, int moved)
    {
        _applied = intent;
        _completed = completed;
        _moved = moved;
    }

    internal DataPackageOperation Completion(
        bool imported, DataPackageView view, DataPackageOperation allowed)
    {
        if (!imported || _completed <= 0 || _completed > _files.Length ||
            _moved < 0 || _moved > _completed)
            return DataPackageOperation.None;

        var operation = FileSurfaceContent.ResolveSafeDropCompletionOperation(
            FileSurfaceContent.ToDataPackageOperation(_applied),
            DeskBoxDragData.IsInternalFileDrag(view),
            requestedMoveCount: _files.Count(static item => !item.IsProviderTemporary),
            completedMoveCount: _moved,
            canReportCopy: allowed.HasFlag(DataPackageOperation.Copy));
        return DeskBoxDragData.ResolveFileDropCompletionFeedbackOperation(view, operation, allowed);
    }
}
