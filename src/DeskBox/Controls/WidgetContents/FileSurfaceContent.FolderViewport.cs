using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private int _viewportRevision;
    private bool _restoreFolderOnExpand;

    private void SaveFolderViewport()
    {
        if (_isDisposed || _restoreFolderOnExpand || !ViewModel.IsEmbeddedFolderNavigationEnabled ||
            ViewModel.CurrentFolderPath is not { } path)
        {
            return;
        }
        var view = GetMainItemsView();
        var viewer = GetRenderWindowScrollViewer(view);
        if (viewer is null || viewer.ViewportHeight <= 0 || view.Items.Count == 0)
        {
            return;
        }

        bool atEnd = FolderViewport.IsAtEnd(viewer.VerticalOffset, viewer.ScrollableHeight, ViewModel.CanGrowRenderWindow);
        int index = atEnd ? view.Items.Count - 1 : VisibleItemRange(view, viewer).First;
        if (index < 0 || index >= view.Items.Count || view.Items[index] is not WidgetItem anchor)
        {
            return;
        }

        double top = view.ContainerFromIndex(index) is FrameworkElement element && element.IsLoaded
            ? element.TransformToVisual(viewer).TransformPoint(default).Y : 0;
        ViewModel.FolderSession.Save(path, new FolderViewport(anchor.Path, index, top,
            viewer.VerticalOffset, viewer.ViewportWidth, ViewModel.IsListMode, atEnd));
    }

    private void QueueFolderViewportRestore(string? exitedFolderPath = null, bool directoryChanged = false)
    {
        int revision = ++_viewportRevision;
        if (_isDisposed || ViewModel.CurrentFolderPath is not { } path)
        {
            return;
        }
        var position = ViewModel.FolderSession.Position(path);
        if (position is null && !directoryChanged)
        {
            return;
        }

        bool StillCurrent() => !_isDisposed && IsLoaded && !_restoreFolderOnExpand && revision == _viewportRevision &&
            !_isFolderNavigationOperationActive && FolderNavigationPathPolicy.ArePathsEqual(path, ViewModel.CurrentFolderPath);

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!StillCurrent())
            {
                return;
            }
            var view = GetMainItemsView();
            var projection = ViewModel.DisplayedItems as IReadOnlyList<WidgetItem> ?? ViewModel.DisplayedItems.ToArray();
            var saved = FolderViewport.ResolveReturn(position, projection, exitedFolderPath);
            if (saved is null)
            {
                if (exitedFolderPath is not null)
                    ScrollExitedFolderIntoView(exitedFolderPath);
                else if (GetRenderWindowScrollViewer(view) is { VerticalOffset: > 0.5 } scrolled)
                    scrolled.ChangeView(null, 0, null, true);
                return;
            }

            if (GetRenderWindowScrollViewer(view) is not { } viewer) return;
            var (anchor, index) = saved.Locate(projection);
            if (index == 0 && saved.Offset <= 0)
            {
                if (viewer.VerticalOffset > 0.5) viewer.ChangeView(null, 0, null, true);
                return;
            }
            if (index >= view.Items.Count && projection.Count != 0)
            {
                ViewModel.CompleteProgressiveRematerializationNow();
                ViewModel.EnsureRenderWindowCoversViewport(index + 1);
            }

            if (anchor is null)
            {
                AlignFolderOffset(viewer, saved.Offset);
                return;
            }
            App.SafeFireAndForget(() => RestoreAnchorAsync(view, viewer, saved, index, anchor, StillCurrent),
                nameof(RestoreAnchorAsync));
        });
    }

    private static bool AlignFolderOffset(ScrollViewer viewer, double offset)
    {
        double target = Math.Clamp(offset, 0, viewer.ScrollableHeight);
        if (Math.Abs(target - viewer.VerticalOffset) <= 0.5) return true;
        viewer.ChangeView(null, target, null, true);
        return false;
    }

    // A virtualizing panel estimates the extent until it measures the destination
    // rows. An absolute offset from a previous layout can be several pages off.
    // Only a nonzero saved position takes this path. Never force UpdateLayout.
    private async Task RestoreAnchorAsync(ListViewBase view, ScrollViewer viewer, FolderViewport saved,
        int index, WidgetItem anchor, Func<bool> current)
    {
        bool interrupted = false;
        PointerEventHandler pointer = (_, _) => interrupted = true;
        KeyEventHandler key = (_, _) => interrupted = true;
        view.AddHandler(UIElement.PointerPressedEvent, pointer, true);
        view.AddHandler(UIElement.PointerWheelChangedEvent, pointer, true);
        view.AddHandler(UIElement.PreviewKeyDownEvent, key, true);
        try
        {
            bool end = saved.RestoreEnd(index, ViewModel.RenderedItems.Count);
            // A list estimates its extent again when metadata and row heights
            // arrive. Follow the live end for a bounded interval, without
            // holding the navigation gate or scrolling on each layout event.
            for (int pass = 0; pass < (end ? 7 : 4); pass++)
            {
                if (pass > 0) await Task.Delay(40 * pass);
                if (interrupted || !current() || !ReferenceEquals(view, GetMainItemsView()) ||
                    index >= ViewModel.RenderedItems.Count || !ReferenceEquals(ViewModel.RenderedItems[index], anchor)) return;
                if (end)
                {
                    if (index != ViewModel.RenderedItems.Count - 1) return;
                    if (pass == 0) view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Default);
                    else AlignFolderOffset(viewer, viewer.ScrollableHeight);
                    continue;
                }
                if (view.ContainerFromIndex(index) is not FrameworkElement { IsLoaded: true, ActualHeight: > 0 } row)
                {
                    view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
                    continue;
                }
                double top = row.TransformToVisual(viewer).TransformPoint(default).Y;
                bool sameLayout = ViewModel.IsListMode == saved.List && Math.Abs(viewer.ViewportWidth - saved.Width) < 1;
                double offset = viewer.VerticalOffset + top - (sameLayout ? saved.Top : 0);
                if (AlignFolderOffset(viewer, offset)) return;
            }
        }
        finally
        {
            view.RemoveHandler(UIElement.PreviewKeyDownEvent, key);
            view.RemoveHandler(UIElement.PointerWheelChangedEvent, pointer);
            view.RemoveHandler(UIElement.PointerPressedEvent, pointer);
        }
    }
}
