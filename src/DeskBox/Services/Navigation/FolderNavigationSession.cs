using DeskBox.Models;

namespace DeskBox.Services;

internal enum FolderVisit { New, Back, Forward, Recovery, Reset }

internal sealed record FolderLocation(string Path, string Name);

internal sealed record FolderViewport(
    string? Anchor, int Index, double Top, double Offset, double Width, bool List, bool AtEnd = false)
{
    internal static bool IsAtEnd(double offset, double scrollableHeight, bool canGrow) =>
        !canGrow && scrollableHeight > 0.5 && offset >= scrollableHeight - 1;

    internal bool RestoreEnd(int index, int count) => AtEnd && count > 0 && index == count - 1;

    internal static FolderViewport? ResolveReturn(FolderViewport? saved,
        IReadOnlyList<WidgetItem> entries, string? exitedFolder)
    {
        // Invoking the last row can scroll it to focus just before Save runs.
        // Prefer that exact folder to a provisional first-visible row.
        if (entries.Count == 0 || string.IsNullOrEmpty(exitedFolder) ||
            !StringComparer.OrdinalIgnoreCase.Equals(entries[^1].Path, exitedFolder))
            return saved;
        return new(exitedFolder, entries.Count - 1, 0, 0, 0, false, AtEnd: true);
    }

    // The file may have moved after a sort or a change on disk. A missing
    // anchor falls back to its previous position within the remaining range.
    internal (WidgetItem? Item, int Index) Locate(IReadOnlyList<WidgetItem> items)
    {
        if (items.Count == 0) return (null, 0);
        int index = Math.Clamp(Index, 0, items.Count - 1);
        if (!string.IsNullOrEmpty(Anchor))
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(items[index].Path, Anchor))
                return (items[index], index);
            for (int i = 0; i < items.Count; i++)
                if (StringComparer.OrdinalIgnoreCase.Equals(items[i].Path, Anchor))
                    return (items[i], i);
        }
        return (null, index);
    }

    internal int RequiredPrefix(IReadOnlyList<WidgetItem> items, int viewportSize)
    {
        if (Index == 0 && Offset <= 0 && items.Count != 0 &&
            StringComparer.OrdinalIgnoreCase.Equals(items[0].Path, Anchor)) return viewportSize;
        return Math.Min(items.Count, Locate(items).Index + viewportSize);
    }
}

/// <summary>Owned by one widget view model, independent of its XAML view and never persisted.</summary>
internal sealed class FolderNavigationSession
{
    // Reuse ordering only after validating a new directory snapshot.
    // Never hold WidgetItems, XAML trees or file handles for prior folders.
    private sealed record Order(string Folder, WidgetSortMode Mode, bool Descending, string Culture,
        Dictionary<string, (int Index, string Name, bool Folder, long Size, DateTime Modified)> Entries);
    private readonly List<Order> _orders = new(3);

    internal void RememberOrder(string? folder, List<WidgetItem> items, (WidgetSortMode Mode, bool Descending) sort)
    {
        if (folder is null || items.Count is < 48 or > 4096 || sort.Mode == WidgetSortMode.Manual) return;
        var order = new Order(folder, sort.Mode, sort.Descending, System.Globalization.CultureInfo.CurrentCulture.Name,
            new(items.Count, StringComparer.Ordinal));
        for (int i = 0; i < items.Count; ++i)
        {
            var item = items[i];
            if (!order.Entries.TryAdd(item.Path, (i, item.Name, item.IsFolder, item.FileSize, item.LastModified))) return;
        }
        _orders.RemoveAll(entry => entry.Folder == folder);
        _orders.Insert(0, order);
        while (_orders.Count > 3 || _orders.Sum(entry => entry.Entries.Count) > 6144)
            _orders.RemoveAt(_orders.Count - 1);
    }

    internal bool TryRestoreOrder(string? folder, List<WidgetItem> items, (WidgetSortMode Mode, bool Descending) sort)
    {
        var order = _orders.Find(entry => entry.Folder == folder && entry.Mode == sort.Mode &&
            entry.Descending == sort.Descending && entry.Entries.Count == items.Count &&
            entry.Culture == System.Globalization.CultureInfo.CurrentCulture.Name);
        if (order is null) return false;
        var restored = new WidgetItem[items.Count];
        foreach (var item in items)
        {
            if (!order.Entries.TryGetValue(item.Path, out var slot) || restored[slot.Index] is not null ||
                slot.Name != item.Name || slot.Folder != item.IsFolder ||
                slot.Size != item.FileSize || slot.Modified != item.LastModified) return false;
            restored[slot.Index] = item;
        }
        items.Clear();
        items.AddRange(restored);
        _orders.Remove(order);
        _orders.Insert(0, order);
        return true;
    }

    internal const int Capacity = 64;
    private readonly List<string> _back = [];
    private readonly List<string> _forward = [];
    private readonly Dictionary<string, FolderViewport> _positions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _saved = new();
    private string? _root;

    internal void Bind(string? root)
    {
        if (string.Equals(root, _root, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _root = root;
        _back.Clear();
        _forward.Clear();
        _orders.Clear();
        _positions.Clear();
        _saved.Clear();
    }

    internal void Save(string path, FolderViewport viewport)
    {
        if (!_positions.ContainsKey(path))
        {
            if (_saved.Count == Capacity)
            {
                _positions.Remove(_saved.Dequeue());
            }
            _saved.Enqueue(path);
        }
        _positions[path] = viewport;
    }

    internal FolderViewport? Position(string path) => _positions.GetValueOrDefault(path);

    internal string? Peek(bool forward) => (forward ? _forward : _back).LastOrDefault();

    internal void DiscardMissing(bool forward, string path)
    {
        List<string> stack = forward ? _forward : _back;
        if (FolderNavigationPathPolicy.ArePathsEqual(stack.LastOrDefault(), path))
        {
            stack.RemoveAt(stack.Count - 1);
        }
    }

    // Update stacks only after the destination was successfully loaded.
    internal void Commit(string previous, string current, FolderVisit visit)
    {
        if (visit == FolderVisit.Reset)
        {
            Bind(null);
            return;
        }
        if (FolderNavigationPathPolicy.ArePathsEqual(previous, current))
        {
            return;
        }

        if (visit == FolderVisit.New || visit == FolderVisit.Recovery)
        {
            _forward.Clear();
        }
        else
        {
            DiscardMissing(visit == FolderVisit.Forward, current);
        }

        if (visit != FolderVisit.Recovery)
        {
            List<string> stack = visit == FolderVisit.Back ? _forward : _back;
            if (stack.Count == Capacity)
            {
                stack.RemoveAt(0);
            }
            stack.Add(previous);
        }
        // A parent reached via recovery can already be on top of the back stack.
        DiscardMissing(false, current);
        DiscardMissing(true, current);
    }

    internal static IReadOnlyList<FolderLocation> Trail(string root, string name, string path)
    {
        if (!FileService.IsPathUnderDirectory(path, root))
        {
            return [];
        }

        List<FolderLocation> nodes = [];
        for (var item = new DirectoryInfo(path); item is not null; item = item.Parent)
        {
            if (FolderNavigationPathPolicy.ArePathsEqual(item.FullName, root))
            {
                nodes.Add(new(root, string.IsNullOrWhiteSpace(name) ? item.Name : name));
                nodes.Reverse();
                return nodes;
            }
            nodes.Add(new(item.FullName, item.Name));
        }
        return [];
    }
}
