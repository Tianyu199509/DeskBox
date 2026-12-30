namespace DeskBox.Models;

/// <summary>
/// Reconciles a complete folder snapshot with the user's manual item order.
/// The live order wins during a running session, but only for paths that
/// survive in this snapshot: after embedded folder navigation the live
/// collection still holds the folder just left, so its foreign paths must
/// not outrank the persisted order for the folder being loaded. The
/// persisted order is the fallback when no live path applies — cold start
/// or a folder switch.
/// </summary>
internal static class WidgetManualOrderPolicy
{
    public static IReadOnlyList<T> Reconcile<T>(
        IReadOnlyList<T> refreshedItems,
        IReadOnlyList<string> liveOrderPaths,
        IReadOnlyList<WidgetItemConfig> persistedItems,
        Func<T, string> pathSelector)
    {
        ArgumentNullException.ThrowIfNull(refreshedItems);
        ArgumentNullException.ThrowIfNull(liveOrderPaths);
        ArgumentNullException.ThrowIfNull(persistedItems);
        ArgumentNullException.ThrowIfNull(pathSelector);

        // Assign each surviving path exactly once. Sorting the complete
        // snapshot by rank used to allocate several per-file buffers even
        // when every item was already in the desired manual order.
        var remaining = new Dictionary<string, T>(refreshedItems.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in refreshedItems)
        {
            string path = pathSelector(item);
            if (!string.IsNullOrWhiteSpace(path)) remaining.TryAdd(path, item);
        }

        var ordered = new List<T>(remaining.Count);
        void Append(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && remaining.Remove(path, out var item))
                ordered.Add(item);
        }

        foreach (var path in liveOrderPaths) Append(path);
        if (ordered.Count == 0)
        {
            IEnumerable<WidgetItemConfig> persisted = persistedItems;
            for (int i = 1; i < persistedItems.Count; i++)
            {
                if (persistedItems[i - 1].SortOrder <= persistedItems[i].SortOrder) continue;
                persisted = persistedItems.OrderBy(static item => item.SortOrder);
                break;
            }
            foreach (var item in persisted) Append(item.Path);
        }
        if (remaining.Count != 0)
            foreach (var item in refreshedItems) Append(pathSelector(item));
        return ordered;
    }
}
