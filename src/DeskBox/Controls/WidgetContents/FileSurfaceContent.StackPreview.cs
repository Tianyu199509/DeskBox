using System.ComponentModel;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private readonly HashSet<Border> _stackSurfaceDataContextSubscriptions = [];
    private readonly Dictionary<Border, (WidgetStackItem Stack, PropertyChangedEventHandler Handler)>
        _stackSurfacePropertyChangedHandlers = [];

    private void StackIcon_ImageFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image { DataContext: WidgetStackItem stack, Source: { } failed } image) return;

        // A recycled preview must not invalidate the member that replaced it.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(image.DataContext, stack) || !ReferenceEquals(image.Source, failed)) return;
            foreach (var item in stack.Members.Take(4))
                if (ReferenceEquals(item.Icon, failed)) ViewModel.OnFileIconFailed(item);
        });
    }

    private void StackSurface_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is Border border)
        {
            RestoreStackAnimationElement(border);
            if (_stackSurfaceDataContextSubscriptions.Add(border))
            {
                border.DataContextChanged += StackSurface_DataContextChanged;
            }
            SubscribeStackSurfacePropertyChanges(border);
            ApplyStackFolderPreviewMode(border);
            ApplyStackSurfaceVisual(border, hovered: false);
        }
    }

    private void StackSurface_Unloaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is Border border)
        {
            RestoreStackAnimationElement(border);
            if (_stackSurfaceDataContextSubscriptions.Remove(border))
                border.DataContextChanged -= StackSurface_DataContextChanged;
            UnsubscribeStackSurfacePropertyChanges(border);
            if (ReferenceEquals(border, _stackMemberDropTarget))
            {
                _stackMemberDropTarget = null;
                _stackMemberDropVisualActive = false;
            }
        }
    }

    private void StackSurface_DataContextChanged(
        FrameworkElement sender,
        DataContextChangedEventArgs args)
    {
        if (sender is not Border border)
        {
            return;
        }

        SubscribeStackSurfacePropertyChanges(border);
        ApplyStackFolderPreviewMode(border);
        if (border.XamlRoot is not null)
        {
            ApplyStackSurfaceVisual(border, hovered: false);
        }
    }

    private void SubscribeStackSurfacePropertyChanges(Border border)
    {
        UnsubscribeStackSurfacePropertyChanges(border);
        if (border.DataContext is not WidgetStackItem stack)
        {
            return;
        }

        PropertyChangedEventHandler handler = (_, e) =>
        {
            // The folder-style preview sets the fourth miniature's Visibility
            // directly so it can switch between the inline and popover
            // compositions. That local value does not get replaced by a
            // binding notification when a stack grows. Reapply the preview
            // layout as soon as the stack publishes its new member list.
            if (e.PropertyName != nameof(WidgetStackItem.Members) ||
                border.XamlRoot is null)
            {
                return;
            }

            ApplyStackFolderPreviewMode(border);
        };

        stack.PropertyChanged += handler;
        _stackSurfacePropertyChangedHandlers[border] = (stack, handler);
    }

    private void UnsubscribeStackSurfacePropertyChanges(Border border)
    {
        if (_stackSurfacePropertyChangedHandlers.Remove(
                border,
                out (WidgetStackItem Stack, PropertyChangedEventHandler Handler) subscription))
        {
            subscription.Stack.PropertyChanged -= subscription.Handler;
        }
    }

    private void DisposeStackSurfacePropertyChanges()
    {
        foreach (Border border in _stackSurfaceDataContextSubscriptions)
        {
            border.DataContextChanged -= StackSurface_DataContextChanged;
        }
        _stackSurfaceDataContextSubscriptions.Clear();

        foreach (Border border in _stackSurfacePropertyChangedHandlers.Keys.ToArray())
        {
            UnsubscribeStackSurfacePropertyChanges(border);
        }
    }
}
