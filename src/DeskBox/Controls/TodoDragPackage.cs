using DeskBox.ViewModels;

namespace DeskBox.Controls;

/// <summary>
/// Resolves Todo row-drop positions without asking WinUI to mutate the
/// Native AOT object-array projection used by the ListView.
/// </summary>
public static class TodoDragPackage
{
    public static int ResolveManualDropTargetIndex(
        IReadOnlyList<TodoItemViewModel> currentItems,
        string? draggedItemId,
        string? targetItemId,
        bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(draggedItemId) ||
            string.IsNullOrWhiteSpace(targetItemId))
        {
            return -1;
        }

        TodoItemViewModel? draggedItem = null;
        TodoItemViewModel? targetItem = null;
        int currentIndex = -1;
        int targetIndex = -1;
        for (int index = 0; index < currentItems.Count; index++)
        {
            TodoItemViewModel item = currentItems[index];
            if (string.Equals(item.Id, draggedItemId, StringComparison.Ordinal))
            {
                draggedItem = item;
                currentIndex = index;
            }

            if (string.Equals(item.Id, targetItemId, StringComparison.Ordinal))
            {
                targetItem = item;
                targetIndex = index;
            }
        }

        if (currentIndex < 0 || targetIndex < 0 || draggedItem is null || targetItem is null)
        {
            return -1;
        }

        string? targetGroupKey = targetItem.ActiveRecurringHistoryGroupKey;
        int targetFirstIndex = targetIndex;
        int targetLastIndex = targetIndex;
        if (!string.IsNullOrEmpty(targetGroupKey))
        {
            for (int index = 0; index < currentItems.Count; index++)
            {
                if (string.Equals(currentItems[index].ActiveRecurringHistoryGroupKey, targetGroupKey, StringComparison.Ordinal))
                {
                    targetFirstIndex = Math.Min(targetFirstIndex, index);
                    targetLastIndex = Math.Max(targetLastIndex, index);
                }
            }
        }

        int insertionBoundary = insertAfter ? (targetLastIndex + 1) : targetFirstIndex;
        string? draggedGroupKey = draggedItem.ActiveRecurringHistoryGroupKey;
        int movingCountBeforeBoundary = 0;
        for (int index = 0; index < insertionBoundary && index < currentItems.Count; index++)
        {
            TodoItemViewModel candidate = currentItems[index];
            bool belongsToDraggedUnit = !string.IsNullOrEmpty(draggedGroupKey)
                ? string.Equals(candidate.ActiveRecurringHistoryGroupKey, draggedGroupKey, StringComparison.Ordinal)
                : string.Equals(candidate.Id, draggedItemId, StringComparison.Ordinal);
            if (belongsToDraggedUnit)
            {
                movingCountBeforeBoundary++;
            }
        }

        return insertionBoundary - movingCountBeforeBoundary;
    }
}
