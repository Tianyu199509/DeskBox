using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>A parent that lost one or more direct children in this edit.</summary>
/// <param name="ParentId">Element (or graph-root sentinel) that referenced the children in the reference version.</param>
/// <param name="Key">Reference key (children / child / pane …).</param>
/// <param name="LostChildren">Directly detached children with their previous index (-1 for single-valued keys).</param>
/// <param name="DescendantCount">Additional elements detached transitively beneath the lost children.</param>
/// <param name="ParentExists">Whether the parent is still declared in the candidate.</param>
/// <param name="ParentReachable">Whether the parent is still reachable in the candidate.</param>
/// <param name="CurrentRefCount">Number of references the parent's key holds in the candidate (-1 when the key is gone).</param>
internal sealed record StudioOrphanAttribution(
    string ParentId,
    string Key,
    IReadOnlyList<(string Id, int Index)> LostChildren,
    int DescendantCount,
    bool ParentExists,
    bool ParentReachable,
    int CurrentRefCount);

/// <summary>Edit-induced regressions of a candidate relative to the pre-turn baseline / best in-turn candidate.</summary>
internal sealed record StudioEditRegressionReport(
    IReadOnlyList<string> EditInducedOrphanIds,
    IReadOnlyList<StudioOrphanAttribution> Attributions,
    IReadOnlyList<string> LostFeatures,
    IReadOnlyList<StudioDanglingRef> DanglingRefs)
{
    public static StudioEditRegressionReport Empty { get; } = new([], [], [], []);

    public bool HasOrphans => EditInducedOrphanIds.Count > 0;

    public bool HasFixableGraphIssues =>
        DanglingRefs.Count > 0 ||
        Attributions.Any(static a => a.ParentExists && a.ParentReachable);

    public string FormatAttribution(bool isChinese, int maxParents = 24, int maxIdsPerParent = 120)
    {
        if (Attributions.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        int shown = 0;
        foreach (StudioOrphanAttribution a in Attributions)
        {
            if (shown++ >= maxParents)
            {
                sb.AppendLine(isChinese
                    ? $"  …以及另外 {Attributions.Count - maxParents} 个父节点"
                    : $"  … and {Attributions.Count - maxParents} more parent(s)");
                break;
            }

            string children = StudioDiagnosticAggregator.FormatIdList(
                a.LostChildren.Select(static c => c.Index >= 0 ? $"{c.Id}@{c.Index}" : c.Id).ToList(),
                maxIdsPerParent);
            string parentLabel = a.ParentId.StartsWith('$') ? a.ParentId : $"#{a.ParentId}";
            string state = !a.ParentExists
                ? (isChinese ? "父节点已被删除" : "parent element was deleted")
                : !a.ParentReachable
                    ? (isChinese ? "父节点自身也已脱离视图树" : "parent itself is detached")
                    : a.CurrentRefCount < 0
                        ? (isChinese ? $"`{a.Key}` 字段被整体丢弃" : $"`{a.Key}` was dropped entirely")
                        : (isChinese ? $"当前 `{a.Key}` 只剩 {a.CurrentRefCount} 项" : $"`{a.Key}` now has {a.CurrentRefCount} ref(s)");
            string desc = a.DescendantCount > 0
                ? (isChinese ? $"（连带 {a.DescendantCount} 个后代节点）" : $" (+{a.DescendantCount} descendant(s))")
                : string.Empty;
            sb.Append("  - ").Append(parentLabel).Append('.').Append(a.Key)
              .Append(isChinese ? " 丢失了子节点 [" : " lost children [").Append(children).Append(']')
              .Append(desc).Append(isChinese ? "；" : "; ").AppendLine(state);
        }

        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Diffs a candidate manifest against reference manifests (pre-turn baseline, best in-turn candidate) to find
/// edit-induced orphans with parent attribution, dangling references and silently lost features (P1-2).
/// </summary>
internal static partial class StudioEditRegressionAnalyzer
{
    [GeneratedRegex(@"\bexport\s+(?:async\s+)?function\s*\*?\s*([A-Za-z_$][A-Za-z0-9_$]*)|\bexport\s+(?:const|let|var)\s+([A-Za-z_$][A-Za-z0-9_$]*)")]
    private static partial Regex ExportRegex();

    [GeneratedRegex(@"\b(remove|delete|drop|get\s+rid\s+of|strip|simplify|clean\s*up|redesign|rebuild|rewrite|replace)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemovalIntentEnRegex();

    private static readonly string[] RemovalIntentKeywordsZh =
    [
        "删除", "删掉", "移除", "去掉", "去除", "拿掉", "砍掉", "精简", "简化", "清理", "重做", "重新设计", "重写", "替换", "换成"
    ];

    public static bool RequestsRemoval(string? userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage) || StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage))
        {
            return false;
        }

        foreach (string kw in RemovalIntentKeywordsZh)
        {
            if (userMessage.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return RemovalIntentEnRegex().IsMatch(userMessage);
    }

    /// <param name="baselineRoot">Pre-turn manifest (also the reference for lost features).</param>
    /// <param name="bestCandidateRoot">Best in-turn candidate manifest so far (orphan reference only), or null.</param>
    /// <param name="candidateRoot">Candidate manifest to analyze.</param>
    public static StudioEditRegressionReport Analyze(
        JsonObject? baselineRoot,
        JsonObject? bestCandidateRoot,
        JsonObject? candidateRoot,
        string? baselineLogicJs = null,
        string? candidateLogicJs = null,
        bool removalRequested = false)
    {
        if (candidateRoot is null)
        {
            return StudioEditRegressionReport.Empty;
        }

        StudioElementGraph cand = StudioElementGraph.Build(candidateRoot);
        if (!cand.IsFlatGraph)
        {
            return StudioEditRegressionReport.Empty;
        }

        var references = new List<StudioElementGraph>(2);
        if (bestCandidateRoot is not null)
        {
            references.Add(StudioElementGraph.Build(bestCandidateRoot));
        }
        if (baselineRoot is not null)
        {
            references.Add(StudioElementGraph.Build(baselineRoot));
        }

        // Reference reachability: union over references, first reference wins for parent attribution.
        var refParent = new Dictionary<string, StudioElementParentRef>(StringComparer.Ordinal);
        var refOrder = new List<string>();
        foreach (StudioElementGraph g in references)
        {
            foreach (string id in g.ReachableOrder)
            {
                if (refParent.TryAdd(id, g.Parents[id]))
                {
                    refOrder.Add(id);
                }
            }
        }

        var orphanSet = new HashSet<string>(StringComparer.Ordinal);
        var orphans = new List<string>();
        foreach (string id in refOrder)
        {
            if (cand.Elements.ContainsKey(id) && !cand.Reachable.Contains(id) && orphanSet.Add(id))
            {
                orphans.Add(id);
            }
        }

        var attributions = BuildAttributions(orphans, orphanSet, refParent, cand);
        IReadOnlyList<string> lost = removalRequested || baselineRoot is null
            ? []
            : DetectLostFeatures(baselineRoot, candidateRoot, baselineLogicJs, candidateLogicJs);

        return new StudioEditRegressionReport(orphans, attributions, lost, cand.DanglingRefs.ToList());
    }

    private static List<StudioOrphanAttribution> BuildAttributions(
        List<string> orphans,
        HashSet<string> orphanSet,
        Dictionary<string, StudioElementParentRef> refParent,
        StudioElementGraph cand)
    {
        // Top-level orphan = its reference parent is not itself an orphan.
        var groups = new Dictionary<(string Parent, string Key), List<(string Id, int Index)>>();
        var groupOrder = new List<(string Parent, string Key)>();
        var topOf = new Dictionary<string, (string Parent, string Key)>(StringComparer.Ordinal);
        foreach (string id in orphans)
        {
            StudioElementParentRef p = refParent[id];
            if (orphanSet.Contains(p.ParentId) && ParentStillDirectlyReferences(cand, p.ParentId, id))
            {
                continue;
            }

            var gk = (p.ParentId, p.Key);
            if (!groups.TryGetValue(gk, out var list))
            {
                list = [];
                groups[gk] = list;
                groupOrder.Add(gk);
            }

            list.Add((id, p.Index));
            topOf[id] = gk;
        }

        var descendantCounts = new Dictionary<(string Parent, string Key), int>();
        foreach (string id in orphans)
        {
            if (topOf.ContainsKey(id))
            {
                continue;
            }

            string cursor = id;
            for (int guard = 0; guard < 64 && refParent.TryGetValue(cursor, out StudioElementParentRef pr); guard++)
            {
                if (topOf.TryGetValue(pr.ParentId, out var gk))
                {
                    descendantCounts[gk] = descendantCounts.GetValueOrDefault(gk) + 1;
                    break;
                }

                cursor = pr.ParentId;
            }
        }

        var result = new List<StudioOrphanAttribution>(groupOrder.Count);
        foreach (var gk in groupOrder)
        {
            bool isSentinel = gk.Parent.StartsWith('$');
            bool exists = isSentinel || cand.Elements.ContainsKey(gk.Parent);
            bool reachable = isSentinel || cand.Reachable.Contains(gk.Parent);
            int currentRefs = -1;
            if (!isSentinel && cand.Elements.TryGetValue(gk.Parent, out JsonObject? parentObj) &&
                parentObj.TryGetPropertyValue(gk.Key, out JsonNode? keyNode) && keyNode is not null)
            {
                currentRefs = keyNode is JsonArray a ? a.Count : 1;
            }

            List<(string Id, int Index)> lostChildren = groups[gk];
            lostChildren.Sort(static (x, y) => x.Index.CompareTo(y.Index));
            result.Add(new StudioOrphanAttribution(
                gk.Parent,
                gk.Key,
                lostChildren,
                descendantCounts.GetValueOrDefault(gk),
                exists,
                reachable,
                currentRefs));
        }

        return result;
    }

    private static bool ParentStillDirectlyReferences(StudioElementGraph cand, string parentId, string childId)
    {
        if (!cand.Elements.TryGetValue(parentId, out JsonObject? parentObj))
        {
            return false;
        }

        foreach ((_, _, string refId) in StudioElementGraph.EnumerateDirectRefs(parentObj))
        {
            if (string.Equals(refId, childId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> DetectLostFeatures(
        JsonObject baselineRoot,
        JsonObject candidateRoot,
        string? baselineLogicJs,
        string? candidateLogicJs)
    {
        var lost = new List<string>();
        CompareKeySets(lost, "state key", CollectKeys(baselineRoot["state"]), CollectKeys(candidateRoot["state"]));
        CompareKeySets(lost, "collection", CollectKeys(baselineRoot["collections"], "name", "id"), CollectKeys(candidateRoot["collections"], "name", "id"));
        CompareKeySets(lost, "source", CollectKeys(baselineRoot["sources"], "id", "name"), CollectKeys(candidateRoot["sources"], "id", "name"));
        CompareKeySets(lost, "setting", CollectKeys(baselineRoot["settings"], "key", "id"), CollectKeys(candidateRoot["settings"], "key", "id"));
        CompareKeySets(lost, "popover", CollectKeys(baselineRoot["popovers"]), CollectKeys(candidateRoot["popovers"]));
        CompareKeySets(lost, "binding", CollectBindings(baselineRoot), CollectBindings(candidateRoot));

        if (!string.IsNullOrWhiteSpace(baselineLogicJs))
        {
            if (string.IsNullOrWhiteSpace(candidateLogicJs))
            {
                lost.Add("logic.js (script removed)");
            }
            else
            {
                string baselineManifestText = baselineRoot.ToJsonString();
                HashSet<string> candExports = CollectExports(candidateLogicJs);
                foreach (string export in CollectExports(baselineLogicJs))
                {
                    if (!candExports.Contains(export))
                    {
                        bool referencedInManifest = baselineManifestText.Contains(export, StringComparison.Ordinal);
                        lost.Add(referencedInManifest
                            ? $"script export '{export}' (referenced by manifest)"
                            : $"script export '{export}'");
                    }
                }
            }
        }

        return lost;
    }

    private static void CompareKeySets(List<string> lost, string label, IReadOnlyCollection<string> baseline, IReadOnlyCollection<string> candidate)
    {
        if (baseline.Count == 0)
        {
            return;
        }

        var cand = candidate as HashSet<string> ?? new HashSet<string>(candidate, StringComparer.Ordinal);
        foreach (string key in baseline)
        {
            if (!cand.Contains(key))
            {
                lost.Add($"{label} '{key}'");
            }
        }
    }

    private static HashSet<string> CollectKeys(JsonNode? node, params string[] arrayItemKeyProps)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string k, _) in obj)
            {
                keys.Add(k);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonObject itemObj)
                {
                    foreach (string prop in arrayItemKeyProps)
                    {
                        if (StudioElementGraph.TryGetString(itemObj[prop], out string? k))
                        {
                            keys.Add(k!);
                            break;
                        }
                    }
                }
                else if (StudioElementGraph.TryGetString(item, out string? s))
                {
                    keys.Add(s!);
                }
            }
        }

        return keys;
    }

    private static HashSet<string> CollectBindings(JsonObject root)
    {
        var binds = new HashSet<string>(StringComparer.Ordinal);
        if (root["elements"] is JsonObject elements)
        {
            foreach ((_, JsonNode? node) in elements)
            {
                CollectBindingsRecursive(node, binds, 0);
            }
        }

        return binds;
    }

    private static void CollectBindingsRecursive(JsonNode? node, HashSet<string> binds, int depth)
    {
        if (depth > 24)
        {
            return;
        }

        if (node is JsonObject obj)
        {
            foreach ((string k, JsonNode? v) in obj)
            {
                if ((k is "bind" or "stateKey") && StudioElementGraph.TryGetString(v, out string? b))
                {
                    binds.Add(b!);
                }
                else if (v is JsonObject or JsonArray)
                {
                    CollectBindingsRecursive(v, binds, depth + 1);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                CollectBindingsRecursive(item, binds, depth + 1);
            }
        }
    }

    private static HashSet<string> CollectExports(string logicJs)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in ExportRegex().Matches(logicJs))
        {
            string name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                set.Add(name);
            }
        }

        return set;
    }
}
