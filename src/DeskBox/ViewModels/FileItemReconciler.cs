using System.Buffers;
using System.Collections.ObjectModel;
using DeskBox.Models;

namespace DeskBox.ViewModels;

/// <summary>
/// Reconciles an existing selector source with a stable, bounded projection.
/// Object identity matters: a file recreated under the same name can have new
/// metadata, icon requests and selection state. Never notify for a shifted
/// survivor just because a previous row left the directory.
/// </summary>
internal static class FileItemReconciler
{
    // A full sort or a large filter can genuinely change thousands of
    // positions. Let a willing host publish once, but only after counting
    // actual edits. The length of a shifted run is not its edit cost.
    internal const int BatchThreshold = 128;

    internal static void Apply(
        ObservableCollection<WidgetItem> items,
        IReadOnlyList<WidgetItem> desired,
        int limit = int.MaxValue,
        Func<IReadOnlyList<WidgetItem>, int, bool>? publishBatch = null,
        Func<IDisposable?>? beginReorder = null)
    {
        int end = Math.Clamp(limit, 0, desired.Count);
        int oldEnd = items.Count;
        int targetCount = end;
        int start = 0;
        while (start < oldEnd && start < end && ReferenceEquals(items[start], desired[start]))
            start++;

        // Ordinary scrolling only appends. Truncation and unchanged views
        // also stay allocation-free apart from the actual notifications.
        if (start == oldEnd || start == end)
        {
            if (oldEnd - end >= BatchThreshold && publishBatch?.Invoke(desired, targetCount) == true)
                return;
            for (int i = oldEnd - 1; i >= end; i--) items.RemoveAt(i);
            for (int i = oldEnd; i < end; i++) items.Add(desired[i]);
            return;
        }

        while (oldEnd > start && end > start && ReferenceEquals(items[oldEnd - 1], desired[end - 1]))
        {
            oldEnd--;
            end--;
        }

        if ((start == end || start == oldEnd) &&
            Math.Abs(oldEnd - end) >= BatchThreshold && publishBatch?.Invoke(desired, targetCount) == true)
            return;

        if (start == end)
        {
            for (int i = oldEnd - 1; i >= start; i--) items.RemoveAt(i);
            return;
        }

        if (start == oldEnd)
        {
            for (int i = start; i < end; i++) items.Insert(i, desired[i]);
            return;
        }

        if (oldEnd == end && TrySingleChange(items, desired, start, end, beginReorder))
            return;

        ApplyMixed(items, desired, start, oldEnd, end, publishBatch, beginReorder);
    }

    private static bool TrySingleChange(
        ObservableCollection<WidgetItem> items, IReadOnlyList<WidgetItem> desired, int start, int end,
        Func<IDisposable?>? beginReorder)
    {
        int last = end - 1;
        if (start == last)
        {
            items[start] = desired[start];
            return true;
        }

        // A move inside the prefix and a removal that admits a new last
        // item have the same shifted middle. Verify the *whole* shift
        // before sending any notification, including on a filtered view.
        int i = start;
        while (i < last && ReferenceEquals(items[i + 1], desired[i])) i++;
        if (i == last)
        {
            if (ReferenceEquals(items[start], desired[last]))
            {
                using var selection = beginReorder?.Invoke();
                items.Move(start, last);
            }
            else
            {
                items.RemoveAt(start);
                items.Insert(last, desired[last]);
            }
            return true;
        }

        i = start;
        while (i < last && ReferenceEquals(items[i], desired[i + 1])) i++;
        if (i != last) return false;
        if (ReferenceEquals(items[last], desired[start]))
        {
            using var selection = beginReorder?.Invoke();
            items.Move(last, start);
        }
        else
        {
            items.RemoveAt(last);
            items.Insert(start, desired[start]);
        }
        return true;
    }

    // For a batch, keep a longest increasing subsequence of the old
    // positions. Only survivors outside it need Move. Insertions happen
    // after removals so a bounded prefix never expands to the whole folder.
    private static void ApplyMixed(ObservableCollection<WidgetItem> items,
        IReadOnlyList<WidgetItem> desired, int start, int oldEnd, int end,
        Func<IReadOnlyList<WidgetItem>, int, bool>? publishBatch,
        Func<IDisposable?>? beginReorder)
    {
        int length = end - start;
        var positions = new Dictionary<WidgetItem, int>(length, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < length; i++)
        {
            if (!positions.TryAdd(desired[start + i], i))
            {
                // An overlapping projection can contain the same reference
                // twice. A one-to-one position map cannot represent it.
                using var scope = beginReorder?.Invoke();
                ApplyWithDuplicates(items, desired, start, oldEnd, end);
                return;
            }
        }

        int[] buffer = ArrayPool<int>.Shared.Rent(checked(length * 3));
        try
        {
            Span<int> sources = buffer.AsSpan(0, length);
            sources.Fill(-1);
            int retained = 0;
            for (int i = oldEnd - 1; i >= start; i--)
            {
                if (positions.TryGetValue(items[i], out int slot) && sources[slot] < 0)
                {
                    sources[slot] = i;
                    retained++;
                }
            }

            // Keep original positions until all removals are complete.
            Span<int> stable = buffer.AsSpan(length, length);
            int stableCount = MarkStableItems(sources, stable, buffer.AsSpan(length * 2, length));
            int edits = oldEnd - start - retained + length - stableCount;
            if (edits >= BatchThreshold)
            {
                int targetCount = items.Count - oldEnd + end;
                if (publishBatch?.Invoke(desired, targetCount) == true) return;

                // The unbound directory collection may reset only for a
                // permutation. Real departures still need individual cut,
                // watcher and metadata notifications.
                if (items is FileItemCollection directory && targetCount == desired.Count &&
                    retained == length && retained == oldEnd - start)
                {
                    directory.ReplaceDirectory(desired);
                    return;
                }
            }

            // The selector can lose selected rows on an in-place Move. Only
            // bracket actual permutations, after the batch host has declined.
            // A plain insert, removal, append or unchanged prefix stays cheap.
            using var selection = retained != stableCount ? beginReorder?.Invoke() : null;
            if (retained != oldEnd - start)
            {
                for (int i = oldEnd - 1; i >= start; i--)
                {
                    if (!positions.TryGetValue(items[i], out int index) || sources[index] != i)
                        items.RemoveAt(i);
                }
            }
            int boundary = start + retained;
            int next = -1;
            for (int i = length - 1; i >= 0; i--)
            {
                if (sources[i] == -1) continue;
                if (stable[i] == 0)
                {
                    // Place each moved item just before the next surviving
                    // target. A common suffix is outside this operation.
                    int from = Find(items, desired[start + i], start, boundary);
                    int before = next < 0 ? boundary : Find(items, desired[start + next], start, boundary);
                    int to = from < before ? before - 1 : before;
                    if (from != to) items.Move(from, to);
                }
                next = i;
            }

            for (int i = 0; i < length; i++)
                if (sources[i] == -1) items.Insert(start + i, desired[start + i]);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(buffer);
        }
    }

    private static int Find(ObservableCollection<WidgetItem> items, WidgetItem target, int start, int end)
    {
        for (int i = start; i < end; i++)
            if (ReferenceEquals(items[i], target)) return i;
        throw new InvalidOperationException("The file projection was changed during reconciliation.");
    }

    // -1 denotes a new object. Tails becomes the stable-item bitmap once
    // the chain has been identified. Only integers go into the shared pool.
    private static int MarkStableItems(ReadOnlySpan<int> sources, Span<int> tails, Span<int> parents)
    {
        int size = 0;
        for (int i = 0; i < sources.Length; i++)
        {
            if (sources[i] < 0) continue;
            int lo = 0, hi = size;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (sources[tails[mid]] < sources[i]) lo = mid + 1;
                else hi = mid;
            }

            parents[i] = lo == 0 ? -1 : tails[lo - 1];
            tails[lo] = i;
            if (lo == size) size++;
        }

        int last = size == 0 ? -1 : tails[size - 1];
        tails.Clear();
        for (int i = last; i >= 0; i = parents[i])
            tails[i] = 1;
        return size;
    }

    private static void ApplyWithDuplicates(ObservableCollection<WidgetItem> items,
        IReadOnlyList<WidgetItem> desired, int start, int oldEnd, int end)
    {
        for (int i = start; i < end; i++)
        {
            int j = i;
            while (j < oldEnd && !ReferenceEquals(items[j], desired[i])) j++;
            if (j == oldEnd)
            {
                items.Insert(i, desired[i]);
                oldEnd++;
            }
            else if (i != j) items.Move(j, i);
        }
        while (oldEnd > end) items.RemoveAt(--oldEnd);
    }
}
