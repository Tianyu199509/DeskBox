using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace DeskBox.Controls.WidgetContents;

internal static class ContentRowSource
{
    // Older WinRT projections can accept a collection but present zero rows
    // or miss its Reset. Verify through the native control after binding.
    // The fallback lasts for this widget and never modifies the user's list.
    internal static void Check<T>(ListView control, IReadOnlyList<T> rows, string snapshotProperty) where T : class
    {
        if (!control.IsLoaded || control.ItemsSource is object[]) return;
        int count = rows.Count;
        var items = control.Items;
        if (items.Count == count && (count == 0 ||
            ReferenceEquals(items[0], rows[0]) && ReferenceEquals(items[count - 1], rows[count - 1]))) return;
        App.Log("[ContentRows] Using the array compatibility binding.");
        control.SetBinding(ItemsControl.ItemsSourceProperty, new Binding
        {
            Path = new PropertyPath(snapshotProperty),
            Mode = BindingMode.OneWay
        });
    }
}

/// <summary>One stable anchor per tab. Never keep a row or a control alive.</summary>
internal sealed class ReadingPositions<T> where T : class
{
    private readonly Dictionary<int, string> _anchors = [];
    private readonly Func<T, string> _identity;
    private int? _pending;
    private long _request;

    internal ReadingPositions(Func<T, string> identity) => _identity = identity;

    internal void Leave(int scope, ListView list, IReadOnlyList<T> rows)
    {
        _request++;
        if (list.ItemsPanelRoot is not ItemsStackPanel panel) return;
        int first = panel.FirstVisibleIndex;
        if (first == 0) _anchors.Remove(scope);
        else if (first > 0 && first < rows.Count) _anchors[scope] = _identity(rows[first]);
    }

    internal void Enter(int scope)
    {
        _request++;
        _pending = scope;
    }

    internal void Restore(ListView list, IReadOnlyList<T> rows)
    {
        if (_pending is not { } scope) return;
        _pending = null;
        long current = ++_request;
        list.DispatcherQueue.TryEnqueue(() =>
        {
            if (_request != current || !list.IsLoaded || rows.Count == 0) return;
            var row = _anchors.TryGetValue(scope, out var id)
                ? rows.FirstOrDefault(candidate => _identity(candidate) == id) ?? rows[0]
                : rows[0];
            list.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        });
    }
}
