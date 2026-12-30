using DeskBox.Services;
using DeskBox.Models;
using DeskBox.ViewModels;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private readonly record struct DragCandidate(string Path, long Length, long Modified)
    {
        internal DragCandidate(WidgetItem item) : this(item.Path, item.FileSize, item.LastWriteTimeUtcTicks) { }
    }

    // Only realized cells and the current selection are considered. While
    // classification is pending WinUI still owns the entire input sequence.
    private readonly Dictionary<DragCandidate, FileTransferSources.Entry?> _mouseCandidates = new();
    private string? _mouseFolder;
    private bool? _localFolder;
    private int _probeRevision;
    private bool _probeRunning;
    private long _nativeRetryAfter;

    private void ResetMouseCandidates()
    {
        ++_probeRevision;
        _mouseFolder = null;
        _localFolder = null;
        _mouseCandidates.Clear();
        _probeRunning = false;
    }

    private void RetryViaPlatform(bool notify = false)
    {
        // Never replay input. In particular, a Shell failure or missing
        // completion receipt cannot tell us whether the target took the data.
        bool first = Environment.TickCount64 >= _nativeRetryAfter;
        _nativeRetryAfter = Environment.TickCount64 + 15000;
        HideGestureCells();
        ResetMouseCandidates();
        if (_isDisposed || !_useMouseDrag) return;
        _ = ResumeNativeAfterRetryAsync(_nativeRetryAfter, _lifetimeCancellation.Token);
        if (notify && first && _isWindowVisible)
            ShowFeedback(new WidgetFeedbackRequest(T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Warning, "native-drag-retry"));
    }

    private async Task ResumeNativeAfterRetryAsync(long deadline, CancellationToken token)
    {
        try
        {
            while (deadline == _nativeRetryAfter && deadline > Environment.TickCount64)
                await Task.Delay((int)Math.Max(1, deadline - Environment.TickCount64), token);
            if (deadline == _nativeRetryAfter && !_isDisposed && _useMouseDrag && IsLoaded)
                CheckNativeMouseLayout(null, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private bool ReadyForMouse(WidgetItem item) =>
        !item.IsCloudUnhydrated && item is not WidgetStackItem &&
        _mouseCandidates.TryGetValue(new DragCandidate(item), out var entry) && entry.HasValue;

    private void FilterNativeCells(ListViewBase view, string folder)
    {
        if (!string.Equals(folder, _mouseFolder, StringComparison.OrdinalIgnoreCase))
        {
            ResetMouseCandidates();
            _mouseFolder = folder;
        }
        if (_localFolder == false || view.SelectedItems.Count > Win10FileDragPolicy.SelectionLimit)
        {
            _nextCells.Clear();
            return;
        }

        HashSet<DragCandidate>? missing = null;
        bool Ready(WidgetItem item)
        {
            if (item.IsCloudUnhydrated || item is WidgetStackItem ||
                !Win10FileDragPolicy.Matches(item.Path, folder)) return false;
            var key = new DragCandidate(item);
            if (_mouseCandidates.TryGetValue(key, out var entry)) return entry.HasValue;
            if (!_probeRunning) (missing ??= []).Add(key);
            return false;
        }

        // A mixed selection must not be reduced to just the eligible subset.
        bool complete = true;
        if (view.SelectedItems.Count > 1)
            foreach (object item in view.SelectedItems)
                if (item is not WidgetItem file || !Ready(file)) complete = false;

        int count = 0;
        for (int i = 0; i < _nextCells.Count; i++)
        {
            var cell = _nextCells[i];
            if (Ready(cell.Item) && complete) _nextCells[count++] = cell;
        }
        if (count < _nextCells.Count) _nextCells.RemoveRange(count, _nextCells.Count - count);
        if (missing is not null)
        {
            _probeRunning = true;
            _ = ProbeMouseCandidatesAsync(folder, missing.ToArray(), _probeRevision);
        }
    }

    private async Task ProbeMouseCandidatesAsync(string folder, DragCandidate[] batch, int revision)
    {
        try
        {
            var token = _lifetimeCancellation.Token;
            var results = new FileTransferSources.Entry?[batch.Length];
            bool local = await Task.Run(() =>
            {
                if (!Win10FileDragPolicy.CanUseFolder(folder)) return false;
                for (int i = 0; i < batch.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _probeRevision) != revision) return false;
                    if (Win10FileDragPolicy.CanUseItem(batch[i].Path))
                        results[i] = FileDragSelectionStamp.ReadLocal(batch[i].Path);
                }
                return true;
            }, token);

            if (revision != _probeRevision || _isDisposed) return;
            _probeRunning = false;
            _localFolder = local;
            if (!local) return;
            if (_mouseCandidates.Count + batch.Length > 1024) _mouseCandidates.Clear();
            for (int i = 0; i < batch.Length; i++) _mouseCandidates[batch[i]] = results[i];
            // A tiny batch may finish inline while the caller is still
            // building its list. Re-enter only on a fresh dispatcher turn.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isDisposed && revision == _probeRevision) CheckNativeMouseLayout(null, null);
            });
        }
        catch (OperationCanceledException) when (_isDisposed || revision != _probeRevision) { }
        catch (Exception ex)
        {
            if (revision != _probeRevision || _isDisposed) return;
            _probeRunning = false;
            _localFolder = false;
            App.LogVerbose($"[DragProtocol] stage=EligibilityUnavailable hr={ex.HResult:X8}");
        }
    }
}
