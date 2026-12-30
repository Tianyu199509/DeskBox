using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeskBox.Helpers;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.Todo;

/// <summary>
/// Caches realized visual parts per row container and manages row subscription,
/// hover overlay, completion checkbox sync, and manual-reorder drop borders.
/// </summary>
internal sealed class TodoRowVisualController
{
    internal sealed record RowVisualParts(
        Border? HoverBackground,
        Border? ActionHost,
        CheckBox? CompletionCheckBox);

    private readonly ConditionalWeakTable<DependencyObject, RowVisualParts> _partsCache = new();
    // WinUI can drop an entire data-template tree when the array changes
    // without first assigning a null DataContext. Never pin that native tree
    // from a window-scoped dictionary. Explicit unload handles subscriptions.
    private readonly ConditionalWeakTable<FrameworkElement, TodoItemViewModel> _subscribedRowItems = new();
    private Border? _reorderDropTarget;

    public RowVisualParts GetOrResolveParts(
        DependencyObject container,
        Func<DependencyObject, RowVisualParts> resolver)
    {
        if (_partsCache.TryGetValue(container, out RowVisualParts? cached) &&
            (cached.HoverBackground is not null ||
             cached.ActionHost is not null ||
             cached.CompletionCheckBox is not null))
        {
            return cached;
        }

        RowVisualParts resolved = resolver(container);
        _partsCache.AddOrUpdate(container, resolved);
        return resolved;
    }

    public bool AttachRow(
        FrameworkElement sender,
        PropertyChangedEventHandler propertyChangedHandler,
        out TodoItemViewModel? item)
    {
        if (_subscribedRowItems.TryGetValue(sender, out var previous) &&
            ReferenceEquals(previous, sender.DataContext))
        {
            item = previous;
            return true;
        }
        DetachRow(sender, propertyChangedHandler);
        if (sender.DataContext is not TodoItemViewModel currentItem)
        {
            item = null;
            return false;
        }

        if (sender.IsLoaded)
        {
            currentItem.PropertyChanged -= propertyChangedHandler;
            currentItem.PropertyChanged += propertyChangedHandler;
            _subscribedRowItems.Add(sender, currentItem);
        }
        item = currentItem;
        return true;
    }

    public void DetachRow(FrameworkElement sender, PropertyChangedEventHandler propertyChangedHandler)
    {
        if (ReferenceEquals(sender, _reorderDropTarget)) ClearReorderDropState();
        if (_subscribedRowItems.Remove(sender, out TodoItemViewModel? previousItem) &&
            !_subscribedRowItems.Any(pair => ReferenceEquals(pair.Value, previousItem)))
        {
            previousItem.PropertyChanged -= propertyChangedHandler;
        }
    }

    public void ClearSubscribedRows(PropertyChangedEventHandler propertyChangedHandler)
    {
        foreach (var entry in _subscribedRowItems)
        {
            entry.Value.PropertyChanged -= propertyChangedHandler;
        }

        _subscribedRowItems.Clear();
    }

    public void ApplyReorderDropState(Border border, bool active, bool insertAfter)
    {
        if (active &&
            _reorderDropTarget is { } previousBorder &&
            !ReferenceEquals(previousBorder, border))
        {
            ResetReorderDropBorder(previousBorder);
        }

        if (active)
        {
            border.BorderBrush = new SolidColorBrush(
                NeutralInteractionBrush.Line(border));
            border.BorderThickness = insertAfter
                ? new Thickness(0, 0, 0, 2)
                : new Thickness(0, 2, 0, 0);
            _reorderDropTarget = border;
            return;
        }

        ResetReorderDropBorder(border);
        if (ReferenceEquals(_reorderDropTarget, border))
        {
            _reorderDropTarget = null;
        }
    }

    public void ClearReorderDropState()
    {
        if (_reorderDropTarget is not { } border)
        {
            return;
        }

        _reorderDropTarget = null;
        ResetReorderDropBorder(border);
    }

    private static void ResetReorderDropBorder(Border border)
    {
        border.BorderBrush = new SolidColorBrush(Colors.Transparent);
        border.BorderThickness = new Thickness(0);
    }
}
