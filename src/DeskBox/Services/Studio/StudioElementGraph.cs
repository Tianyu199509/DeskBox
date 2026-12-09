using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Where an element is referenced from in the flat element graph.</summary>
/// <param name="ParentId">Owning element ID, or <c>$root</c> / <c>$popover:&lt;name&gt;</c> for graph roots.</param>
/// <param name="Key">Reference key on the parent (children, child, pane, …).</param>
/// <param name="Index">Array index, or -1 for single-valued keys.</param>
internal readonly record struct StudioElementParentRef(string ParentId, string Key, int Index);

internal readonly record struct StudioDanglingRef(string ParentId, string Key, int Index, string MissingId);

/// <summary>
/// Lightweight read-only view over a canonical Flat Element Graph manifest (<c>root</c> + <c>elements</c> +
/// <c>popovers</c>): declared IDs, reachability from roots in discovery order, first-parent map and dangling refs.
/// Mirrors the reference keys walked by <c>CustomWidgetManifestParser</c>.
/// </summary>
internal sealed class StudioElementGraph
{
    public const string RootSentinel = "$root";
    public const string PopoverSentinelPrefix = "$popover:";

    internal static readonly string[] ReferenceKeys =
        ["children", "child", "itemTemplate", "actionButton", "pane", "hoverActions", "items", "tabs"];

    /// <summary>Keys whose string values are always element references (others, like items/tabs, may hold literal data).</summary>
    internal static readonly HashSet<string> StrictReferenceKeys = new(StringComparer.Ordinal)
    {
        "children", "child", "itemTemplate", "actionButton", "pane", "hoverActions"
    };

    internal static readonly HashSet<string> ArrayReferenceKeys = new(StringComparer.Ordinal)
    {
        "children", "hoverActions", "items", "tabs"
    };

    private readonly Dictionary<string, JsonObject> _elements = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reachable = new(StringComparer.Ordinal);
    private readonly List<string> _reachableOrder = [];
    private readonly Dictionary<string, StudioElementParentRef> _parents = new(StringComparer.Ordinal);
    private readonly List<StudioDanglingRef> _dangling = [];

    private StudioElementGraph()
    {
    }

    public IReadOnlyDictionary<string, JsonObject> Elements => _elements;

    public IReadOnlySet<string> Reachable => _reachable;

    /// <summary>Reachable IDs in breadth-first discovery order (stable for attribution output).</summary>
    public IReadOnlyList<string> ReachableOrder => _reachableOrder;

    public IReadOnlyDictionary<string, StudioElementParentRef> Parents => _parents;

    public IReadOnlyList<StudioDanglingRef> DanglingRefs => _dangling;

    public bool IsFlatGraph { get; private set; }

    public static StudioElementGraph Build(JsonObject? manifestRoot)
    {
        var graph = new StudioElementGraph();
        if (manifestRoot?["elements"] is not JsonObject elementsObj)
        {
            return graph;
        }

        graph.IsFlatGraph = true;
        foreach ((string id, JsonNode? node) in elementsObj)
        {
            if (!string.IsNullOrWhiteSpace(id) && node is JsonObject obj)
            {
                graph._elements[id.Trim()] = obj;
            }
        }

        var queue = new Queue<string>();
        if (TryGetString(manifestRoot["root"], out string? rootId))
        {
            graph.HandleRef(new StudioElementParentRef(RootSentinel, "root", -1), rootId!, strict: true, queue);
        }

        if (manifestRoot["popovers"] is JsonObject popovers)
        {
            foreach ((string popName, JsonNode? popNode) in popovers)
            {
                if (popNode is JsonObject popObj && TryGetString(popObj["root"], out string? popRoot))
                {
                    graph.HandleRef(new StudioElementParentRef(PopoverSentinelPrefix + popName, "root", -1), popRoot!, strict: true, queue);
                }
            }
        }

        while (queue.Count > 0)
        {
            string id = queue.Dequeue();
            if (graph._elements.TryGetValue(id, out JsonObject? element))
            {
                graph.Visit(id, element, queue, depth: 0);
            }
        }

        return graph;
    }

    /// <summary>Enumerates every (key, index, id) element reference directly owned by <paramref name="node"/> (including inline sub-nodes).</summary>
    internal static IEnumerable<(string Key, int Index, string Id)> EnumerateDirectRefs(JsonObject node)
    {
        foreach (string key in ReferenceKeys)
        {
            if (!node.TryGetPropertyValue(key, out JsonNode? value) || value is null)
            {
                continue;
            }

            if (TryGetString(value, out string? single))
            {
                yield return (key, -1, single!);
            }
            else if (value is JsonArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (TryGetString(arr[i], out string? item))
                    {
                        yield return (key, i, item!);
                    }
                    else if (arr[i] is JsonObject inline)
                    {
                        foreach (var nested in EnumerateDirectRefs(inline))
                        {
                            yield return nested;
                        }
                    }
                }
            }
            else if (value is JsonObject inlineObj)
            {
                foreach (var nested in EnumerateDirectRefs(inlineObj))
                {
                    yield return nested;
                }
            }
        }
    }

    private void Visit(string ownerId, JsonObject node, Queue<string> queue, int depth)
    {
        if (depth > 32)
        {
            return;
        }

        foreach (string key in ReferenceKeys)
        {
            if (!node.TryGetPropertyValue(key, out JsonNode? value) || value is null)
            {
                continue;
            }

            bool strict = StrictReferenceKeys.Contains(key);
            if (TryGetString(value, out string? single))
            {
                HandleRef(new StudioElementParentRef(ownerId, key, -1), single!, strict, queue);
            }
            else if (value is JsonArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (TryGetString(arr[i], out string? item))
                    {
                        HandleRef(new StudioElementParentRef(ownerId, key, i), item!, strict, queue);
                    }
                    else if (arr[i] is JsonObject inline)
                    {
                        Visit(ownerId, inline, queue, depth + 1);
                    }
                }
            }
            else if (value is JsonObject inlineObj)
            {
                Visit(ownerId, inlineObj, queue, depth + 1);
            }
        }
    }

    private void HandleRef(StudioElementParentRef parent, string rawId, bool strict, Queue<string> queue)
    {
        string id = rawId.Trim();
        if (id.Length == 0)
        {
            return;
        }

        if (_elements.ContainsKey(id))
        {
            if (_reachable.Add(id))
            {
                _reachableOrder.Add(id);
                _parents[id] = parent;
                queue.Enqueue(id);
            }

            return;
        }

        if (strict)
        {
            _dangling.Add(new StudioDanglingRef(parent.ParentId, parent.Key, parent.Index, id));
        }
    }

    internal static bool TryGetString(JsonNode? node, out string? value)
    {
        value = null;
        if (node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
        {
            value = s.Trim();
            return true;
        }

        return false;
    }
}
