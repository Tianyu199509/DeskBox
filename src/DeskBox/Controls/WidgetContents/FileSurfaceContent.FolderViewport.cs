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

        int index = view.ItemsPanelRoot switch
        {
            ItemsWrapGrid grid => grid.FirstVisibleIndex,
            ItemsStackPanel stack => stack.FirstVisibleIndex,
            _ => -1
        };
        if (index < 0 || index >= view.Items.Count || view.Items[index] is not WidgetItem anchor)
        {
            return;
        }

        double top = view.ContainerFromIndex(index) is FrameworkElement element && element.IsLoaded
            ? element.TransformToVisual(viewer).TransformPoint(default).Y : 0;
        ViewModel.FolderSession.Save(path, new FolderViewport(anchor.Path, index, top,
            viewer.VerticalOffset, viewer.ViewportWidth, ViewModel.IsListMode, view.Items.Count));
    }

    private void QueueFolderViewportRestore(string? exitedFolderPath = null)
    {
        int revision = ++_viewportRevision;
        if (_isDisposed || ViewModel.CurrentFolderPath is not { } path)
        {
            return;
        }
        var saved = ViewModel.FolderSession.Position(path);
        if (saved is null && exitedFolderPath is null)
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
                ScrollExitedFolderIntoView(exitedFolderPath!);
                return;
            }

            // The old visible row may be beyond the first render window. Resolve
            // against the sorted projection, not the first 30 realized items.
            var projection = ViewModel.GroupBy == FileGrouping.None ? ViewModel.VisibleItems :
                ViewModel.Sections.Where(group => !ViewModel.SectionFolded(group.Key)).SelectMany(group => group.Members);
            int index = 0;
            WidgetItem? anchor = null;
            foreach (var item in projection)
            {
                if (string.Equals(item.Path, saved.Anchor, StringComparison.OrdinalIgnoreCase))
                {
                    anchor = item;
                    break;
                }
                index++;
            }
            if (anchor is null)
            {
                index = saved.Index;
            }
            if (index > 0)
            {
                ViewModel.CompleteProgressiveRematerializationNow();
                ViewModel.EnsureRenderWindowCoversViewport(Math.Max(index + 1, saved.Rendered));
            }

            if (anchor is not null && view.Items.Contains(anchor))
            {
                view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
            }
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!StillCurrent() || !ReferenceEquals(view, GetMainItemsView()) ||
                    GetRenderWindowScrollViewer(view) is not { } viewer)
                {
                    return;
                }

                double offset = saved.Offset;
                if (anchor is not null && view.ContainerFromItem(anchor) is FrameworkElement { IsLoaded: true } element)
                {
                    double top = element.TransformToVisual(viewer).TransformPoint(default).Y;
                    bool sameLayout = ViewModel.IsListMode == saved.List && Math.Abs(viewer.ViewportWidth - saved.Width) < 1;
                    offset = viewer.VerticalOffset + top - (sameLayout ? saved.Top : 0);
                }
                viewer.ChangeView(null, Math.Clamp(offset, 0, viewer.ScrollableHeight), null, true);
            });
        });
    }
}
