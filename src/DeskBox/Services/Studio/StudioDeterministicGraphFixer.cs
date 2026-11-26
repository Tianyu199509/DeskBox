using System.Globalization;
using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>
/// Deterministic (no-LLM) graph repairs applied before spending an LLM repair round (P1-1):
/// removes dangling child references and reattaches edit-induced orphans to their previous parent at their
/// previous index when that parent still exists, is reachable and the reattachment does not collide in a Grid.
/// The caller re-validates and keeps the result only when the candidate score improves.
/// </summary>
internal static class StudioDeterministicGraphFixer
{
    /// <summary>Mutates <paramref name="candidateRoot"/> in place and returns a description of every applied fix.</summary>
    public static IReadOnlyList<string> Apply(JsonObject candidateRoot, StudioEditRegressionReport regression)
    {
        var fixes = new List<string>();
        if (candidateRoot["elements"] is not JsonObject elements)
        {
            return fixes;
        }

        RemoveDanglingRefs(elements, regression.DanglingRefs, fixes);
        ReattachOrphans(candidateRoot, elements, regression.Attributions, fixes);
        return fixes;
    }

    private static void RemoveDanglingRefs(JsonObject elements, IReadOnlyList<StudioDanglingRef> dangling, List<string> fixes)
    {
        foreach (var group in dangling
                     .Where(static d => !d.ParentId.StartsWith('$'))
                     .GroupBy(static d => (d.ParentId, d.Key)))
        {
            if (elements[group.Key.ParentId] is not JsonObject parent ||
                !parent.TryGetPropertyValue(group.Key.Key, out JsonNode? value) ||
                value is null)
            {
                continue;
            }

            var removed = new List<string>();
            if (value is JsonArray arr)
            {
                foreach (StudioDanglingRef d in group.Where(static d => d.Index >= 0).OrderByDescending(static d => d.Index))
                {
                    if (d.Index < arr.Count &&
                        StudioElementGraph.TryGetString(arr[d.Index], out string? s) &&
                        string.Equals(s, d.MissingId, StringComparison.Ordinal))
                    {
                        arr.RemoveAt(d.Index);
                        removed.Add(d.MissingId);
                    }
                }
            }
            else if (StudioElementGraph.TryGetString(value, out string? single) &&
                     group.Any(d => d.Index < 0 && string.Equals(d.MissingId, single, StringComparison.Ordinal)))
            {
                parent.Remove(group.Key.Key);
                removed.Add(single!);
            }

            if (removed.Count > 0)
            {
                removed.Reverse();
                fixes.Add($"removed dangling ref(s) #{group.Key.ParentId}.{group.Key.Key} -> [{string.Join(", ", removed)}]");
            }
        }
    }

    private static void ReattachOrphans(
        JsonObject candidateRoot,
        JsonObject elements,
        IReadOnlyList<StudioOrphanAttribution> attributions,
        List<string> fixes)
    {
        if (attributions.Count == 0)
        {
            return;
        }

        StudioElementGraph graph = StudioElementGraph.Build(candidateRoot);
        var referencedInReachable = new HashSet<string>(StringComparer.Ordinal);
        foreach (string reachId in graph.Reachable)
        {
            if (graph.Elements.TryGetValue(reachId, out JsonObject? el))
            {
                foreach ((_, _, string id) in StudioElementGraph.EnumerateDirectRefs(el))
                {
                    referencedInReachable.Add(id);
                }
            }
        }

        foreach (StudioOrphanAttribution a in attributions)
        {
            if (a.ParentId.StartsWith('$') ||
                !graph.Reachable.Contains(a.ParentId) ||
                elements[a.ParentId] is not JsonObject parent)
            {
                continue;
            }

            bool isArrayKey = StudioElementGraph.ArrayReferenceKeys.Contains(a.Key);
            var reattached = new List<string>();
            var skipped = new List<string>();
            foreach ((string id, int index) in a.LostChildren.OrderBy(static c => c.Index))
            {
                if (referencedInReachable.Contains(id) || elements[id] is not JsonObject child)
                {
                    continue;
                }

                if (WouldCollideInGrid(parent, elements, child))
                {
                    skipped.Add(id);
                    continue;
                }

                if (isArrayKey)
                {
                    if (parent[a.Key] is not JsonArray arr)
                    {
                        if (parent.ContainsKey(a.Key) && parent[a.Key] is not null)
                        {
                            skipped.Add(id);
                            continue;
                        }

                        arr = [];
                        parent[a.Key] = arr;
                    }

                    int insertAt = index < 0 ? arr.Count : Math.Min(index, arr.Count);
                    arr.Insert(insertAt, JsonValue.Create(id));
                }
                else
                {
                    if (StudioElementGraph.TryGetString(parent[a.Key], out _) || parent[a.Key] is JsonObject)
                    {
                        skipped.Add(id);
                        continue;
                    }

                    parent[a.Key] = JsonValue.Create(id);
                }

                referencedInReachable.Add(id);
                reattached.Add(index >= 0 ? $"{id}@{index}" : id);
            }

            if (reattached.Count > 0)
            {
                fixes.Add($"reattached [{string.Join(", ", reattached)}] to #{a.ParentId}.{a.Key}");
                graph = StudioElementGraph.Build(candidateRoot);
                referencedInReachable.Clear();
                foreach (string reachId in graph.Reachable)
                {
                    if (graph.Elements.TryGetValue(reachId, out JsonObject? el))
                    {
                        foreach ((_, _, string id) in StudioElementGraph.EnumerateDirectRefs(el))
                        {
                            referencedInReachable.Add(id);
                        }
                    }
                }
            }

            if (skipped.Count > 0)
            {
                fixes.Add($"skipped reattaching [{string.Join(", ", skipped)}] to #{a.ParentId}.{a.Key} (slot occupied / grid cell collision)");
            }
        }
    }

    /// <summary>
    /// True when <paramref name="parent"/> is a Grid and the child's explicit row/column cell is already
    /// occupied by a sibling with an explicit position. Children without explicit positions are left to the scorer.
    /// </summary>
    internal static bool WouldCollideInGrid(JsonObject parent, JsonObject elements, JsonObject child)
    {
        if (!string.Equals(ReadString(parent["type"]), "Grid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!child.ContainsKey("row") && !child.ContainsKey("column"))
        {
            return false;
        }

        int r = ReadInt(child["row"], 0);
        int c = ReadInt(child["column"], 0);
        if (parent["children"] is not JsonArray siblings)
        {
            return false;
        }

        foreach (JsonNode? s in siblings)
        {
            JsonObject? sib = StudioElementGraph.TryGetString(s, out string? sid) ? elements[sid!] as JsonObject : s as JsonObject;
            if (sib is null || ReferenceEquals(sib, child) || (!sib.ContainsKey("row") && !sib.ContainsKey("column")))
            {
                continue;
            }

            int sr = ReadInt(sib["row"], 0);
            int sc = ReadInt(sib["column"], 0);
            int rs = Math.Max(1, ReadInt(sib["rowSpan"], 1));
            int cs = Math.Max(1, ReadInt(sib["columnSpan"], 1));
            if (r >= sr && r < sr + rs && c >= sc && c < sc + cs)
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadString(JsonNode? node) =>
        StudioElementGraph.TryGetString(node, out string? s) ? s : null;

    private static int ReadInt(JsonNode? node, int fallback)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue(out int i)) return i;
            if (v.TryGetValue(out double d)) return (int)d;
            if (v.TryGetValue(out string? s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)) return p;
        }

        return fallback;
    }
}
