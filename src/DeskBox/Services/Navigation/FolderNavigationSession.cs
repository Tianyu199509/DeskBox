namespace DeskBox.Services;

internal enum FolderVisit { New, Back, Forward, Recovery, Reset }

internal sealed record FolderLocation(string Path, string Name);

internal sealed record FolderViewport(
    string? Anchor, int Index, double Top, double Offset, double Width, bool List, int Rendered);

/// <summary>Owned by one widget view model, independent of its XAML view and never persisted.</summary>
internal sealed class FolderNavigationSession
{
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
