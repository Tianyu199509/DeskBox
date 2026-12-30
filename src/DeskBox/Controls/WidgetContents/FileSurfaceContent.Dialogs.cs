using DeskBox.Services.DragDrop;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private long _modalPopoverGeneration;
    private int _modalDepth;
    private bool _restorePopoverTopMost;
    private int _stackPopoverModalDialogOpenCount =>
        _modalPopoverGeneration == _stackPopoverShowGeneration ? _modalDepth : 0;

    internal Task<T> RunWithDialogOwnerAsync<T>(WidgetItem? item,
        Func<IntPtr, Task<T>> operation, WidgetInteractionKind kind = WidgetInteractionKind.Shell) =>
        RunFileOperationAsync(IsItemHostedInStackPopover(item), operation, kind);

    private async Task<T> RunFileOperationAsync<T>(bool fromPopover, Func<IntPtr, Task<T>> operation,
        WidgetInteractionKind kind = WidgetInteractionKind.Shell)
    {
        long generation = _stackPopoverShowGeneration;
        var popover = fromPopover && _stackPopoverPopupOpen ? _stackPopoverHostWindow : null;
        IntPtr owner = popover?.WindowHandle ?? _hostWindowHandle;
        using var ticket = InteractionManager?.BeginWidgetInteraction("file-command", kind, _hostWindowHandle);
        if (popover is null)
        {
            if (CallbackDepth.Depth != 0) await Task.Yield();
            if (_isDisposed || ticket is { IsCurrent: false } || owner != _hostWindowHandle)
                throw new OperationCanceledException();
            return await operation(owner);
        }

        // The XAML list and its HWND are reused. An old finally must not
        // release a newer stack's input guard or bring it to the foreground.
        if (_modalPopoverGeneration != generation)
        {
            _modalPopoverGeneration = generation;
            _modalDepth = 0;
            _restorePopoverTopMost = false;
        }
        _modalDepth++;
        try
        {
            if (CallbackDepth.Depth != 0) await Task.Yield();
            if (_isDisposed || ticket is { IsCurrent: false } ||
                generation != _stackPopoverShowGeneration || !_stackPopoverPopupOpen ||
                !ReferenceEquals(popover, _stackPopoverHostWindow))
                throw new OperationCanceledException();

            if (Win32Helper.IsWindowTopMost(owner))
            {
                _restorePopoverTopMost |= SetPopoverBand(owner, Win32Helper.HWND_NOTOPMOST);
            }
            return await operation(owner);
        }
        finally
        {
            if (_modalPopoverGeneration == generation && --_modalDepth == 0 &&
                !_isDisposed && generation == _stackPopoverShowGeneration && _stackPopoverPopupOpen &&
                ReferenceEquals(popover, _stackPopoverHostWindow))
            {
                if (_restorePopoverTopMost && ticket is not { IsCurrent: false } &&
                    Win32Helper.GetForegroundWindow() == owner)
                    SetPopoverBand(owner, Win32Helper.HWND_TOPMOST);
                _restorePopoverTopMost = false;
                SchedulePopoverDismissIfDeactivated();
            }
        }
    }

    private static bool SetPopoverBand(IntPtr handle, IntPtr anchor) =>
        Win32Helper.IsWindowInCurrentProcess(handle) && Win32Helper.IsWindowVisible(handle) &&
        Win32Helper.SetWindowPos(handle, anchor, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE |
            Win32Helper.SWP_NOOWNERZORDER);

    private async Task<string[]> RecycleDropAsync(IReadOnlyList<string> paths, string binPath, long generation,
        FileDragSelectionStamp? original, Func<bool>? currentBin)
    {
        bool fromPopover = _stackPopoverPopupOpen && (_stackPopoverDragActive ||
            _stackPopoverItemsView?.Items.OfType<WidgetItem>().Any(item =>
                string.Equals(item.Path, binPath, StringComparison.OrdinalIgnoreCase)) == true);
        return await RunFileOperationAsync(fromPopover, async owner =>
        {
            string[] snapshot = paths.ToArray();
            var batch = await Task.Run(() => original == null ||
                FileDragSelectionStamp.IsUnchangedLocalBatch(snapshot, original)
                ? RecycleDropPolicy.Capture(snapshot, binPath) : null);
            if (batch is null || _isDisposed || generation != _openStateGeneration || owner == IntPtr.Zero ||
                currentBin?.Invoke() == false || original?.MatchesRecycle(batch) == false)
            {
                if (!_isDisposed) ShowUnavailableDropFeedback();
                return Array.Empty<string>();
            }

            var (result, deletedPaths) = await ViewModel.DeleteDroppedPathsForBinAsync(batch, owner);
            if (!_isDisposed && generation == _openStateGeneration) await ReportRecycleDropAsync(result);
            return deletedPaths;
        });
    }
}
