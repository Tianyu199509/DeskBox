using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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

        int index = VisibleItemRange(view, viewer).First;
        if (index < 0 || index >= view.Items.Count || view.Items[index] is not WidgetItem anchor)
        {
            return;
        }

        double top = view.ContainerFromIndex(index) is FrameworkElement element && element.IsLoaded
            ? element.TransformToVisual(viewer).TransformPoint(default).Y : 0;
        ViewModel.FolderSession.Save(path, new FolderViewport(anchor.Path, index, top,
            viewer.VerticalOffset, viewer.ViewportWidth, ViewModel.IsListMode));
    }

    private void QueueFolderViewportRestore(string? exitedFolderPath = null, bool directoryChanged = false)
    {
        int revision = ++_viewportRevision;
        if (_isDisposed || ViewModel.CurrentFolderPath is not { } path)
        {
            return;
        }
        var saved = ViewModel.FolderSession.Position(path);
        if (saved is null && !directoryChanged)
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
            if (saved is null)
            {
                if (exitedFolderPath is not null)
                    ScrollExitedFolderIntoView(exitedFolderPath);
                else if (GetRenderWindowScrollViewer(view) is { VerticalOffset: > 0.5 } scrolled)
                    scrolled.ChangeView(null, 0, null, true);
                return;
            }

            if (GetRenderWindowScrollViewer(view) is not { } viewer) return;
            var projection = ViewModel.DisplayedItems as IReadOnlyList<WidgetItem> ?? ViewModel.DisplayedItems.ToArray();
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

            void Align()
            {
                if (!StillCurrent() || !ReferenceEquals(view, GetMainItemsView())) return;
                double offset = saved.Offset;
                if (anchor is not null && view.ContainerFromItem(anchor) is FrameworkElement { IsLoaded: true } element)
                {
                    double top = element.TransformToVisual(viewer).TransformPoint(default).Y;
                    bool sameLayout = ViewModel.IsListMode == saved.List && Math.Abs(viewer.ViewportWidth - saved.Width) < 1;
                    offset = viewer.VerticalOffset + top - (sameLayout ? saved.Top : 0);
                }
                double target = Math.Clamp(offset, 0, viewer.ScrollableHeight);
                if (Math.Abs(target - viewer.VerticalOffset) > 0.5)
                    viewer.ChangeView(null, target, null, true);
            }

            if (anchor is null || view.ContainerFromItem(anchor) is FrameworkElement { IsLoaded: true })
            {
                Align();
                return;
            }

            // Only an unrealized anchor requires an additional layout pass.
            if (view.Items.Contains(anchor)) view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Align);
        });
    }
}
