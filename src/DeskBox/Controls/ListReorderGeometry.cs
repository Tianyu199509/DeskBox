using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls;

/// <summary>
/// Pure vertical hit-test and nearest-row snapping math for manual list reordering.
/// Bridges inter-row margins, inline group headers, and trailing blank space so
/// dragging between or below items never drops into a dead zone.
/// </summary>
internal static class ListReorderGeometry
{
    public const double DefaultBoundarySnapAllowance = 36.0;

    internal readonly record struct RowBounds(
        int RowIndex,
        double Top,
        double Bottom,
        bool CanReorderWithDragged,
        string? GroupKey = null,
        int? BottomRowIndex = null)
    {
        public int EffectiveBottomRowIndex => BottomRowIndex ?? RowIndex;
        public double Mid => (Top + Bottom) * 0.5;
    }

    internal readonly record struct ReorderSnapTarget(
        int RowIndex,
        bool InsertAfter);

    internal static IReadOnlyList<RowBounds> CoalesceGroupSpans(IReadOnlyList<RowBounds> orderedRows)
    {
        if (orderedRows.Count <= 1)
        {
            return orderedRows;
        }

        bool hasAnyGroup = false;
        for (int i = 0; i < orderedRows.Count; i++)
        {
            if (!string.IsNullOrEmpty(orderedRows[i].GroupKey))
            {
                hasAnyGroup = true;
                break;
            }
        }

        if (!hasAnyGroup)
        {
            return orderedRows;
        }

        var coalesced = new List<RowBounds>(orderedRows.Count);
        for (int i = 0; i < orderedRows.Count; i++)
        {
            RowBounds cur = orderedRows[i];
            if (!string.IsNullOrEmpty(cur.GroupKey) &&
                coalesced.Count > 0 &&
                string.Equals(coalesced[^1].GroupKey, cur.GroupKey, StringComparison.Ordinal))
            {
                RowBounds prev = coalesced[^1];
                coalesced[^1] = prev with
                {
                    Bottom = Math.Max(prev.Bottom, cur.Bottom),
                    BottomRowIndex = cur.EffectiveBottomRowIndex
                };
                continue;
            }

            coalesced.Add(cur);
        }

        return coalesced;
    }

    internal static bool TryResolveNearestTarget(
        IReadOnlyList<RowBounds> orderedRows,
        double pointerY,
        out ReorderSnapTarget target,
        double boundarySnapAllowance = DefaultBoundarySnapAllowance)
    {
        target = default;
        if (orderedRows is null || orderedRows.Count == 0 || !double.IsFinite(pointerY))
        {
            return false;
        }

        orderedRows = CoalesceGroupSpans(orderedRows);

        int firstValid = -1;
        int lastValid = -1;
        for (int i = 0; i < orderedRows.Count; i++)
        {
            if (!orderedRows[i].CanReorderWithDragged)
            {
                continue;
            }

            if (firstValid < 0)
            {
                firstValid = i;
            }

            lastValid = i;
        }

        if (firstValid < 0)
        {
            return false;
        }

        RowBounds firstRow = orderedRows[firstValid];
        if (pointerY <= firstRow.Mid)
        {
            bool isTopMostPartition = firstValid == 0;
            bool withinLeadingAllowance = (firstRow.Top - pointerY) <= boundarySnapAllowance;
            if (!isTopMostPartition && !withinLeadingAllowance)
            {
                return false;
            }

            target = new ReorderSnapTarget(firstRow.RowIndex, InsertAfter: false);
            return true;
        }

        RowBounds lastRow = orderedRows[lastValid];
        if (pointerY >= lastRow.Mid)
        {
            bool isBottomMostPartition = lastValid == orderedRows.Count - 1;
            bool withinTrailingAllowance = (pointerY - lastRow.Bottom) <= boundarySnapAllowance;
            if (!isBottomMostPartition && !withinTrailingAllowance)
            {
                return false;
            }

            target = new ReorderSnapTarget(lastRow.EffectiveBottomRowIndex, InsertAfter: true);
            return true;
        }

        int previousValid = firstValid;
        for (int i = firstValid; i <= lastValid; i++)
        {
            RowBounds candidate = orderedRows[i];
            if (!candidate.CanReorderWithDragged)
            {
                continue;
            }

            if (pointerY <= candidate.Bottom)
            {
                if (i > previousValid)
                {
                    RowBounds prev = orderedRows[previousValid];
                    if (pointerY < candidate.Top)
                    {
                        double seamMid = (prev.Bottom + candidate.Top) * 0.5;
                        target = pointerY < seamMid
                            ? new ReorderSnapTarget(prev.EffectiveBottomRowIndex, InsertAfter: true)
                            : new ReorderSnapTarget(candidate.RowIndex, InsertAfter: false);
                        return true;
                    }
                }

                bool after = pointerY >= candidate.Mid;
                target = new ReorderSnapTarget(
                    after ? candidate.EffectiveBottomRowIndex : candidate.RowIndex,
                    InsertAfter: after);
                return true;
            }

            previousValid = i;
        }

        target = new ReorderSnapTarget(lastRow.RowIndex, InsertAfter: true);
        return true;
    }

    internal static bool TryResolveRealizedListTarget<TItem>(
        ListViewBase listView,
        string rowRootBorderName,
        double pointerY,
        Func<TItem, bool> canReorderWithDragged,
        out Border? targetBorder,
        out TItem? targetItem,
        out bool insertAfter,
        Func<TItem, string?>? groupKeySelector = null)
        where TItem : class
    {
        targetBorder = null;
        targetItem = null;
        insertAfter = false;

        if (listView is null || !double.IsFinite(pointerY))
        {
            return false;
        }

        var realized = new List<(Border Border, TItem Item, double Top, double Bottom)>();
        foreach (object? rawItem in listView.Items)
        {
            if (rawItem is not TItem typedItem ||
                listView.ContainerFromItem(rawItem) is not DependencyObject container)
            {
                continue;
            }

            Border? border = container as Border ?? FindVisualChildByName<Border>(container, rowRootBorderName);
            if (border is null ||
                border.Visibility != Visibility.Visible ||
                !double.IsFinite(border.ActualHeight) ||
                border.ActualHeight <= 0)
            {
                continue;
            }

            Windows.Foundation.Point topLeft;
            try
            {
                topLeft = border.TransformToVisual(listView).TransformPoint(default);
            }
            catch
            {
                continue;
            }

            if (!double.IsFinite(topLeft.Y))
            {
                continue;
            }

            realized.Add((border, typedItem, topLeft.Y, topLeft.Y + border.ActualHeight));
        }

        if (realized.Count == 0)
        {
            return false;
        }

        realized.Sort(static (left, right) => left.Top.CompareTo(right.Top));
        var coalesced = new List<(Border TopBorder, Border BottomBorder, TItem Item, string? GroupKey, double Top, double Bottom)>(realized.Count);
        foreach (var entry in realized)
        {
            string? groupKey = groupKeySelector?.Invoke(entry.Item);
            if (!string.IsNullOrEmpty(groupKey) &&
                coalesced.Count > 0 &&
                string.Equals(coalesced[^1].GroupKey, groupKey, StringComparison.Ordinal))
            {
                var prev = coalesced[^1];
                coalesced[^1] = (prev.TopBorder, entry.Border, prev.Item, prev.GroupKey, prev.Top, Math.Max(prev.Bottom, entry.Bottom));
                continue;
            }

            coalesced.Add((entry.Border, entry.Border, entry.Item, groupKey, entry.Top, entry.Bottom));
        }

        var bounds = new RowBounds[coalesced.Count];
        for (int i = 0; i < coalesced.Count; i++)
        {
            var entry = coalesced[i];
            bounds[i] = new RowBounds(
                i,
                entry.Top,
                entry.Bottom,
                canReorderWithDragged(entry.Item));
        }

        if (!TryResolveNearestTarget(bounds, pointerY, out ReorderSnapTarget snap))
        {
            return false;
        }

        var winner = coalesced[snap.RowIndex];
        targetBorder = snap.InsertAfter ? winner.BottomBorder : winner.TopBorder;
        targetItem = winner.Item;
        insertAfter = snap.InsertAfter;
        return true;
    }

    internal static T? FindVisualChildByName<T>(DependencyObject parent, string name)
        where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed && string.Equals(typed.Name, name, StringComparison.Ordinal))
            {
                return typed;
            }

            if (FindVisualChildByName<T>(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    internal static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed)
            {
                return typed;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
