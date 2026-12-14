using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// Path-addressed manifest operation (legacy <c>patch_manifest</c> compatibility and <c>edit_manifest.ops</c>).
/// Paths accept <c>#elemId[.prop]</c>, <c>$.elements.&lt;id&gt;[.prop]</c>, root keys (<c>$.state.key</c>),
/// RFC 6901 pointers (<c>/elements/id/prop</c>) and legacy index paths (<c>$.view.children[2]</c>) that are
/// resolved against the flat element graph.
/// </summary>
public sealed record StudioManifestPathOp(string Op, string Path, JsonNode? Value = null);

/// <summary>
/// What the Studio prompt showed the model for a given manifest: either the whole manifest verbatim or a
/// folded topology in which only some elements were rendered with their complete JSON.
/// </summary>
public sealed record StudioPromptVisibility(bool AllElementsVisible, IReadOnlySet<string> FullyVisibleElementIds);

/// <summary>
/// Process-wide, content-addressed record of what the most recent Studio prompt showed for a manifest.
/// <see cref="StudioWorkspaceEngine.BuildManifestPromptSection"/> records it; the workspace engine consults it for
/// read-before-write checks so the orchestrator does not need to thread visibility state explicitly.
/// </summary>
public static class StudioPromptVisibilityRegistry
{
    private const int Capacity = 32;
    private static readonly object s_gate = new();
    private static readonly LinkedList<KeyValuePair<string, StudioPromptVisibility>> s_entries = new();

    public static string? ComputeKey(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            return null;
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson.Trim()));
        return Convert.ToHexString(hash, 0, 16);
    }

    public static void Record(string? manifestJson, StudioPromptVisibility visibility)
    {
        string? key = ComputeKey(manifestJson);
        if (key is null)
        {
            return;
        }

        lock (s_gate)
        {
            for (LinkedListNode<KeyValuePair<string, StudioPromptVisibility>>? node = s_entries.First; node is not null; node = node.Next)
            {
                if (string.Equals(node.Value.Key, key, StringComparison.Ordinal))
                {
                    s_entries.Remove(node);
                    break;
                }
            }

            s_entries.AddFirst(new KeyValuePair<string, StudioPromptVisibility>(key, visibility));
            while (s_entries.Count > Capacity)
            {
                s_entries.RemoveLast();
            }
        }
    }

    public static bool TryGet(string? key, out StudioPromptVisibility? visibility)
    {
        visibility = null;
        if (key is null)
        {
            return false;
        }

        lock (s_gate)
        {
            foreach (KeyValuePair<string, StudioPromptVisibility> entry in s_entries)
            {
                if (string.Equals(entry.Key, key, StringComparison.Ordinal))
                {
                    visibility = entry.Value;
                    return true;
                }
            }
        }

        return false;
    }
}

/// <summary>
/// <c>edit_manifest</c> semantics: shallow merge by default, explicit <c>"$replace": true</c> / <c>"$unset": [...]</c>
/// meta keys, structural-loss guard, orphan guard and read-before-write tracking.
/// </summary>
public sealed partial class StudioWorkspaceEngine
{
    public const string ReplaceMetaKey = "$replace";
    public const string UnsetMetaKey = "$unset";

    /// <summary>Keys that must never disappear from an existing element unless explicitly unset/removed.</summary>
    public static IReadOnlyList<string> StructuralElementKeys { get; } =
    [
        "children", "columns", "rows", "itemTemplate", "bind", "row", "column", "columnSpan", "rowSpan",
        "items", "collection", "pane", "popover"
    ];

    private static readonly FrozenSet<string> StructuralRefElementKeys = new[]
    {
        "children", "itemTemplate", "pane"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] ElementRefArrayKeys = ["children", "hoverActions", "child"];
    private static readonly string[] ElementRefScalarKeys = ["itemTemplate", "pane", "actionButton", "child"];
    private const int MaxElementJsonCharsInError = 4000;

    [GeneratedRegex(@"^\$\.elements\.(?<id>[^.\[\]]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeElementPathRegex();

    [GeneratedRegex(@"^\$\.elements\.(?<id>[^.\[\]]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ElementPathPrefixRegex();

    private readonly HashSet<string> _elementsSeenInFull = new(StringComparer.Ordinal);
    private readonly HashSet<string> _initialElementIds = new(StringComparer.Ordinal);
    private bool _allElementsSeenInFull;
    private string? _initialManifestVisibilityKey;
    private StudioPromptVisibility? _explicitPromptVisibility;

    /// <summary>
    /// True when the model has seen this element's complete JSON during the current turn (verbatim manifest in the
    /// prompt, a full element block in the folded topology, a <c>read_workspace</c> node read, an error that echoed it,
    /// or because the model created it this turn). Callers without a recorded Studio prompt are unrestricted.
    /// </summary>
    public bool IsElementSeenInFull(string elementId)
    {
        if (string.IsNullOrWhiteSpace(elementId))
        {
            return false;
        }

        string id = elementId.Trim().TrimStart('#');
        if (_allElementsSeenInFull || _elementsSeenInFull.Contains(id) || !_initialElementIds.Contains(id))
        {
            return true;
        }

        StudioPromptVisibility? visibility = _explicitPromptVisibility;
        if (visibility is null &&
            !StudioPromptVisibilityRegistry.TryGet(_initialManifestVisibilityKey, out visibility))
        {
            return true;
        }

        if (visibility is null)
        {
            return true;
        }

        return visibility.AllElementsVisible || visibility.FullyVisibleElementIds.Contains(id);
    }

    public void SetPromptVisibility(StudioPromptVisibility? visibility)
    {
        _explicitPromptVisibility = visibility;
    }

    public void MarkElementsSeenInFull(IEnumerable<string> elementIds)
    {
        foreach (string raw in elementIds)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                _elementsSeenInFull.Add(raw.Trim().TrimStart('#'));
            }
        }
    }

    public void MarkAllElementsSeenInFull() => _allElementsSeenInFull = true;

    private void ResetEditVisibilityState(string? manifestJson)
    {
        _elementsSeenInFull.Clear();
        _initialElementIds.Clear();
        _allElementsSeenInFull = false;
        _explicitPromptVisibility = null;
        _initialManifestVisibilityKey = StudioPromptVisibilityRegistry.ComputeKey(manifestJson);
        if (_manifestRoot?["elements"] is JsonObject elems)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in elems)
            {
                _initialElementIds.Add(kv.Key);
            }
        }
    }

    private void CopyEditVisibilityStateTo(StudioWorkspaceEngine clone)
    {
        clone._elementsSeenInFull.UnionWith(_elementsSeenInFull);
        clone._initialElementIds.Clear();
        clone._initialElementIds.UnionWith(_initialElementIds);
        clone._allElementsSeenInFull = _allElementsSeenInFull;
        clone._initialManifestVisibilityKey = _initialManifestVisibilityKey;
        clone._explicitPromptVisibility = _explicitPromptVisibility;
    }

    private sealed record DeferredRefKeyLossCheck(
        string ElemId,
        string OpLabel,
        JsonObject ExistingSnapshot,
        IReadOnlyList<string> CandidateLostRefKeys);

    private sealed class FlatEditContext(JsonObject elementsObj)
    {
        public JsonObject Elements { get; } = elementsObj;
        public List<string> Touched { get; } = [];
        public List<string> Violations { get; } = [];
        public HashSet<string> PlannedRemovedIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RemovedIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExplicitlyDetachedParents { get; } = new(StringComparer.Ordinal);
        public List<DeferredRefKeyLossCheck> DeferredRefChecks { get; } = [];
        public List<string> Notes { get; } = [];
    }

    public StudioWorkspaceOpResult ApplyManifestPatch(IReadOnlyList<StudioManifestPathOp> ops) =>
        ApplyFlatManifestEdit(new StudioFlatManifestEditRequest(Ops: ops));

    private StudioWorkspaceOpResult ApplyFlatManifestEditCore(StudioFlatManifestEditRequest request)
    {
        if (_manifestRoot is null)
        {
            return new StudioWorkspaceOpResult(
                false,
                "edit_manifest failed",
                "Workspace does not have an initialized manifest.json yet. Call write_bundle first to create the initial manifest.");
        }

        if (request is null ||
            ((request.UpsertElements is null || request.UpsertElements.Count == 0) &&
             (request.RemoveElements is null || request.RemoveElements.Count == 0) &&
             (request.PatchRoot is null || request.PatchRoot.Count == 0) &&
             (request.RemoveRootKeys is null || request.RemoveRootKeys.Count == 0) &&
             (request.Ops is null || request.Ops.Count == 0)))
        {
            return new StudioWorkspaceOpResult(
                false,
                "edit_manifest failed",
                "Provide at least one of upsertElements, removeElements, patchRoot, removeRootKeys, or ops.");
        }

        if (_manifestRoot["elements"] is not JsonObject elementsObj)
        {
            return new StudioWorkspaceOpResult(
                false,
                "edit_manifest failed",
                "Workspace manifest does not have a canonical schemaVersion 1 flat 'elements' object (root + elements). Call write_bundle with a canonical schemaVersion 1 flat element graph manifest first.");
        }

        StudioWorkspaceCheckpoint checkpoint = CaptureCheckpoint();
        var elementsBefore = (JsonObject)elementsObj.DeepClone();
        HashSet<string> reachableBefore = ComputeReachableElementIds(_manifestRoot);
        var ctx = new FlatEditContext(elementsObj);
        PopulatePlannedRemovedIds(ctx, request);

        try
        {
            _manifestRoot["schemaVersion"] = JsonValue.Create(1);

            if (request.RemoveRootKeys is { Count: > 0 })
            {
                foreach (string rawKey in request.RemoveRootKeys)
                {
                    string key = (rawKey ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(key) ||
                        key is "schemaVersion" or "id" or "elements" or "root")
                    {
                        continue;
                    }

                    if (_manifestRoot.Remove(key))
                    {
                        ctx.Touched.Add($"$.{key}");
                        _mutations.Add(new StudioMutationRecord("remove", $"$.{key}", null, key));
                    }
                }
            }

            if (request.PatchRoot is { Count: > 0 })
            {
                foreach (KeyValuePair<string, JsonNode?> kv in request.PatchRoot)
                {
                    string key = kv.Key.Trim();
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    if (string.Equals(key, "schemaVersion", StringComparison.Ordinal))
                    {
                        _manifestRoot["schemaVersion"] = JsonValue.Create(1);
                        continue;
                    }

                    if (string.Equals(key, "minSize", StringComparison.OrdinalIgnoreCase))
                    {
                        _manifestRoot.Remove("minSize");
                        ctx.Notes.Add("Ignored host-managed 'minSize' (DeskBox enforces unified minimum widget size; use 'defaultSize' for initial dimensions).");
                        continue;
                    }

                    if (string.Equals(key, "elements", StringComparison.Ordinal) && kv.Value is JsonObject nestedElems)
                    {
                        foreach (KeyValuePair<string, JsonNode?> ekv in nestedElems)
                        {
                            string nestedId = ekv.Key.Trim().TrimStart('#');
                            if (string.IsNullOrEmpty(nestedId))
                            {
                                continue;
                            }

                            if (ekv.Value is null)
                            {
                                RemoveElementForEdit(ctx, nestedId);
                            }
                            else if (ekv.Value is JsonObject eObj)
                            {
                                TryApplyElementUpsert(ctx, nestedId, eObj, $"patchRoot.elements.{nestedId}");
                            }
                            else
                            {
                                RestoreCheckpoint(checkpoint);
                                return new StudioWorkspaceOpResult(
                                    false,
                                    $"edit_manifest failed at patchRoot.elements.{nestedId}",
                                    $"Element '{nestedId}' must be a JSON object or null to remove.");
                            }
                        }
                        continue;
                    }

                    if (kv.Value is null)
                    {
                        if (key is not ("schemaVersion" or "id" or "elements" or "root") && _manifestRoot.Remove(key))
                        {
                            ctx.Touched.Add($"$.{key}");
                            _mutations.Add(new StudioMutationRecord("remove", $"$.{key}", null, key));
                        }
                    }
                    else
                    {
                        if (key is "design" or "components" or "computed" or "events" &&
                            _manifestRoot[key] is JsonObject currentMap && kv.Value is JsonObject changes)
                            MergeNamedEntries(currentMap, changes);
                        else _manifestRoot[key] = kv.Value.DeepClone();
                        ctx.Touched.Add($"$.{key}");
                        _mutations.Add(new StudioMutationRecord("set", $"$.{key}", null, key));
                    }
                }
            }

            if (request.UpsertElements is { Count: > 0 })
            {
                foreach (KeyValuePair<string, JsonNode?> kv in request.UpsertElements)
                {
                    string elemId = kv.Key.Trim().TrimStart('#');
                    if (string.IsNullOrEmpty(elemId))
                    {
                        continue;
                    }

                    if (kv.Value is null)
                    {
                        RemoveElementForEdit(ctx, elemId);
                        continue;
                    }

                    if (kv.Value is not JsonObject elemObj)
                    {
                        RestoreCheckpoint(checkpoint);
                        return new StudioWorkspaceOpResult(
                            false,
                            $"edit_manifest failed at upsertElements.{elemId}",
                            $"Element '{elemId}' must be a JSON object (with properties to merge, or \"$replace\": true for full replacement) or null to remove.");
                    }

                    TryApplyElementUpsert(ctx, elemId, elemObj, $"upsertElements.{elemId}");
                }
            }

            if (request.RemoveElements is { Count: > 0 })
            {
                foreach (string rawId in request.RemoveElements)
                {
                    string elemId = (rawId ?? string.Empty).Trim().TrimStart('#');
                    if (!string.IsNullOrEmpty(elemId))
                    {
                        RemoveElementForEdit(ctx, elemId);
                    }
                }
            }

            if (request.Ops is { Count: > 0 })
            {
                for (int i = 0; i < request.Ops.Count; i++)
                {
                    if (!TryApplyPathOp(ctx, request.Ops[i], i, out string? hardError) && hardError is not null)
                    {
                        RestoreCheckpoint(checkpoint);
                        return new StudioWorkspaceOpResult(
                            false,
                            $"edit_manifest failed at ops[{i}]",
                            hardError);
                    }
                }
            }

            // Clean dangling element ID references from remaining elements after removals
            if (ctx.RemovedIds.Count > 0)
            {
                CleanDanglingRemovedReferencesInPlace(elementsObj, ctx.RemovedIds);
            }

            EvaluateDeferredRefKeyLossChecks(ctx);
            if (ctx.Violations.Count == 0)
            {
                CollectNewlyOrphanedViolations(ctx, elementsBefore, reachableBefore);
            }

            if (ctx.Violations.Count > 0)
            {
                RestoreCheckpoint(checkpoint);
                return new StudioWorkspaceOpResult(
                    false,
                    "edit_manifest rejected by structural/read-before-write guard",
                    string.Join("\n\n", ctx.Violations));
            }

            string summary = $"Applied flat manifest edit ({ctx.Touched.Count} target(s) updated).";
            if (ctx.Notes.Count > 0)
            {
                summary = $"{summary} Note: {string.Join(" ", ctx.Notes)}";
            }

            return new StudioWorkspaceOpResult(
                true,
                summary,
                TouchedPaths: ctx.Touched);
        }
        catch (Exception ex)
        {
            RestoreCheckpoint(checkpoint);
            return new StudioWorkspaceOpResult(
                false,
                "edit_manifest rolled back due to unexpected error",
                ex.Message);
        }
    }

    private static void PopulatePlannedRemovedIds(FlatEditContext ctx, StudioFlatManifestEditRequest request)
    {
        if (request.RemoveElements is { Count: > 0 })
        {
            foreach (string raw in request.RemoveElements)
            {
                string id = (raw ?? string.Empty).Trim().TrimStart('#');
                if (id.Length > 0)
                {
                    ctx.PlannedRemovedIds.Add(id);
                }
            }
        }

        if (request.UpsertElements is { Count: > 0 })
        {
            foreach (KeyValuePair<string, JsonNode?> kv in request.UpsertElements)
            {
                if (kv.Value is null)
                {
                    string id = kv.Key.Trim().TrimStart('#');
                    if (id.Length > 0)
                    {
                        ctx.PlannedRemovedIds.Add(id);
                    }
                }
            }
        }

        if (request.PatchRoot?["elements"] is JsonObject nestedElems)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in nestedElems)
            {
                if (kv.Value is null)
                {
                    string id = kv.Key.Trim().TrimStart('#');
                    if (id.Length > 0)
                    {
                        ctx.PlannedRemovedIds.Add(id);
                    }
                }
            }
        }

        if (request.Ops is { Count: > 0 })
        {
            foreach (StudioManifestPathOp op in request.Ops)
            {
                string normOp = (op.Op ?? string.Empty).Trim().ToLowerInvariant();
                if (normOp is "remove" or "delete" or "unset")
                {
                    string p = NormalizeEditPath(op.Path);
                    if (p.StartsWith('#') && !p.Contains('.') && !p.Contains('['))
                    {
                        ctx.PlannedRemovedIds.Add(p[1..].Trim());
                    }
                    else if (WholeElementPathRegex().Match(p) is { Success: true } m)
                    {
                        ctx.PlannedRemovedIds.Add(m.Groups["id"].Value);
                    }
                }
            }
        }
    }

    private static void CleanDanglingRemovedReferencesInPlace(JsonObject elementsObj, HashSet<string> removedIds)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in elementsObj)
        {
            if (kv.Value is not JsonObject elemObj)
            {
                continue;
            }

            foreach (string arrProp in (ReadOnlySpan<string>)["children", "hoverActions"])
            {
                if (elemObj[arrProp] is JsonArray arr)
                {
                    for (int idx = arr.Count - 1; idx >= 0; idx--)
                    {
                        if (arr[idx] is JsonValue v &&
                            v.TryGetValue<string>(out string? refId) &&
                            !string.IsNullOrWhiteSpace(refId) &&
                            removedIds.Contains(refId.Trim()))
                        {
                            arr.RemoveAt(idx);
                        }
                    }
                }
            }

            foreach (string refProp in (ReadOnlySpan<string>)["itemTemplate", "pane", "actionButton", "child"])
            {
                if (elemObj[refProp] is JsonValue v &&
                    v.TryGetValue<string>(out string? refId) &&
                    !string.IsNullOrWhiteSpace(refId) &&
                    removedIds.Contains(refId.Trim()))
                {
                    elemObj.Remove(refProp);
                }
            }
        }
    }

    /// <summary>
    /// Applies one element upsert with merge/replace/unset semantics and the structural + read-before-write guards.
    /// Returns false (and records a violation that embeds the element's current JSON) when the op is rejected.
    /// </summary>
    private static void MergeNamedEntries(JsonObject existing, JsonObject changes)
    {
        foreach (var (property, token) in changes)
        {
            if (token is null) existing.Remove(property);
            else existing[property] = token.DeepClone();
        }
    }

    private bool TryApplyElementUpsert(
        FlatEditContext ctx,
        string elemId,
        JsonObject patch,
        string opLabel,
        bool forceReplace = false)
    {
        bool replace = forceReplace || ReadReplaceFlag(patch[ReplaceMetaKey]);
        var explicitUnsetKeys = new HashSet<string>(ReadUnsetKeys(patch[UnsetMetaKey]), StringComparer.Ordinal);
        var nullUnsetKeys = new HashSet<string>(StringComparer.Ordinal);
        var clean = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> kv in patch)
        {
            if (kv.Key is ReplaceMetaKey or UnsetMetaKey)
            {
                continue;
            }

            if (kv.Value is null)
            {
                nullUnsetKeys.Add(kv.Key);
                continue;
            }

            clean[kv.Key] = kv.Value.DeepClone();
        }

        if (ctx.Elements[elemId] is not JsonObject existing)
        {
            ctx.Elements[elemId] = clean;
            _elementsSeenInFull.Add(elemId);
            ctx.Touched.Add($"#{elemId}");
            _mutations.Add(new StudioMutationRecord("upsert_element", $"#{elemId}", clean["type"]?.ToString(), null));
            return true;
        }

        if (replace && !IsElementSeenInFull(elemId))
        {
            ctx.Violations.Add(
                $"{opLabel}: \"$replace\": true was requested for #{elemId}, but its full JSON was not shown to you this turn " +
                "(the manifest context was folded), so a full replacement would silently drop properties you cannot see. " +
                "Either drop \"$replace\" (default shallow merge only changes the keys you send) or resend the complete element based on its current JSON below." +
                FormatCurrentElementJsonAndMarkIfComplete(elemId, existing));
            return false;
        }

        JsonObject next;
        if (replace)
        {
            next = clean;
        }
        else
        {
            next = (JsonObject)existing.DeepClone();
            foreach (KeyValuePair<string, JsonNode?> kv in clean.ToList())
            {
                if (kv.Key == "props" && existing["type"]?.ToString() == "Component" &&
                    (clean["component"] is null || JsonNode.DeepEquals(existing["component"],clean["component"])) &&
                    next["props"] is JsonObject props && kv.Value is JsonObject changes)
                    MergeNamedEntries(props,changes);
                else next[kv.Key] = kv.Value?.DeepClone();
            }
        }

        foreach (string key in nullUnsetKeys)
        {
            next.Remove(key);
        }

        foreach (string key in explicitUnsetKeys)
        {
            next.Remove(key);
        }

        var immediateLostKeys = new List<string>();
        var deferredRefLostKeys = new List<string>();
        foreach (string key in StructuralElementKeys)
        {
            if (!existing.ContainsKey(key) || next.ContainsKey(key) || explicitUnsetKeys.Contains(key))
            {
                continue;
            }

            if (StructuralRefElementKeys.Contains(key) && !nullUnsetKeys.Contains(key))
            {
                deferredRefLostKeys.Add(key);
            }
            else
            {
                immediateLostKeys.Add(key);
            }
        }

        if (immediateLostKeys.Count > 0)
        {
            ctx.Violations.Add(
                $"{opLabel}: rejected because #{elemId} would lose structural key(s) [{string.Join(", ", immediateLostKeys)}] that were not explicitly removed. " +
                "Send only the keys you want to change (default shallow merge keeps the rest), or list deliberate deletions in \"$unset\": [\"key\"]." +
                FormatCurrentElementJsonAndMarkIfComplete(elemId, existing));
            return false;
        }

        if (deferredRefLostKeys.Count > 0)
        {
            ctx.DeferredRefChecks.Add(new DeferredRefKeyLossCheck(
                elemId,
                opLabel,
                (JsonObject)existing.DeepClone(),
                deferredRefLostKeys));
        }

        foreach (string refKey in ElementRefArrayKeys.Concat(ElementRefScalarKeys))
        {
            if (explicitUnsetKeys.Contains(refKey))
            {
                ctx.ExplicitlyDetachedParents.Add(elemId);
                break;
            }
        }

        ctx.Elements[elemId] = next;
        if (replace)
        {
            _elementsSeenInFull.Add(elemId);
        }

        ctx.Touched.Add($"#{elemId}");
        _mutations.Add(new StudioMutationRecord(replace ? "replace_element" : "merge_element", $"#{elemId}", next["type"]?.ToString(), null));
        return true;
    }

    private void EvaluateDeferredRefKeyLossChecks(FlatEditContext ctx)
    {
        if (ctx.DeferredRefChecks.Count == 0 || _manifestRoot is null)
        {
            return;
        }

        HashSet<string> reachableAfter = ComputeReachableElementIds(_manifestRoot);
        foreach (DeferredRefKeyLossCheck check in ctx.DeferredRefChecks)
        {
            var unexcusedKeys = new List<string>();
            foreach (string key in check.CandidateLostRefKeys)
            {
                List<string> prevRefIds = ReadReferencedIdsFromProperty(check.ExistingSnapshot[key]);
                if (prevRefIds.Count == 0)
                {
                    continue;
                }

                bool allAccountedFor = prevRefIds.All(id =>
                    ctx.RemovedIds.Contains(id) ||
                    ctx.PlannedRemovedIds.Contains(id) ||
                    reachableAfter.Contains(id));
                if (!allAccountedFor)
                {
                    unexcusedKeys.Add(key);
                }
            }

            if (unexcusedKeys.Count > 0)
            {
                ctx.Violations.Add(
                    $"{check.OpLabel}: rejected because #{check.ElemId} would lose structural key(s) [{string.Join(", ", unexcusedKeys)}] without removing or re-parenting its referenced child element(s). " +
                    "Send only the keys you want to change (default shallow merge keeps the rest), include the removed children in removeElements, re-parent them in the same call, or list deliberate deletions in \"$unset\": [\"key\"]." +
                    FormatCurrentElementJsonAndMarkIfComplete(check.ElemId, check.ExistingSnapshot));
            }
        }
    }

    private static List<string> ReadReferencedIdsFromProperty(JsonNode? propNode)
    {
        var ids = new List<string>();
        if (propNode is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                {
                    ids.Add(s.Trim());
                }
            }
        }
        else if (propNode is JsonValue v && v.TryGetValue(out string? single) && !string.IsNullOrWhiteSpace(single))
        {
            ids.Add(single.Trim());
        }

        return ids;
    }

    private void RemoveElementForEdit(FlatEditContext ctx, string elemId)
    {
        if (ctx.Elements.Remove(elemId))
        {
            ctx.RemovedIds.Add(elemId);
            ctx.Touched.Add($"#{elemId}");
            _mutations.Add(new StudioMutationRecord("remove_element", $"#{elemId}", null, null));
        }
    }

    private static bool ReadReplaceFlag(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return false;
        }

        if (v.TryGetValue(out bool b))
        {
            return b;
        }

        return v.TryGetValue(out string? s) && string.Equals(s?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> ReadUnsetKeys(JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                {
                    yield return s.Trim();
                }
            }
        }
        else if (node is JsonValue single && single.TryGetValue(out string? one) && !string.IsNullOrWhiteSpace(one))
        {
            foreach (string part in one.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return part;
            }
        }
    }

    private string FormatCurrentElementJsonAndMarkIfComplete(string elemId, JsonObject element)
    {
        string json = SerializeNode(element, indented: true);
        if (json.Length > MaxElementJsonCharsInError)
        {
            json = json[..MaxElementJsonCharsInError] + "\n… (truncated; use read_workspace(section=\"node\", nodePath=\"#" + elemId + "\") for the rest)";
        }
        else
        {
            _elementsSeenInFull.Add(elemId);
        }

        return $"\nCurrent JSON of #{elemId}:\n```json\n{json}\n```";
    }

    /// <summary>
    /// Element IDs reachable from <c>root</c> and every <c>popovers[*].root</c> through
    /// <c>children</c>/<c>child</c>/<c>hoverActions</c>/<c>itemTemplate</c>/<c>pane</c>/<c>actionButton</c> references.
    /// </summary>
    public static HashSet<string> ComputeReachableElementIds(JsonObject manifestRoot)
    {
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        if (manifestRoot["elements"] is not JsonObject elements)
        {
            return reachable;
        }

        var queue = new Queue<string>();
        void Enqueue(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                string trimmed = id.Trim();
                if (elements.ContainsKey(trimmed) && reachable.Add(trimmed))
                {
                    queue.Enqueue(trimmed);
                }
            }
        }

        if (manifestRoot["root"] is JsonValue rv && rv.TryGetValue(out string? rootId))
        {
            Enqueue(rootId);
        }

        if (manifestRoot["popovers"] is JsonObject pops)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in pops)
            {
                if (kv.Value is JsonObject pop && pop["root"] is JsonValue prv && prv.TryGetValue(out string? popRoot))
                {
                    Enqueue(popRoot);
                }
            }
        }

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (elements[current] is JsonObject elem)
            {
                foreach ((string _, string childId) in EnumerateElementRefs(elem))
                {
                    Enqueue(childId);
                }
            }
        }

        return reachable;
    }

    /// <summary>Enumerates (refKey, elementId) pairs referenced by a flat element.</summary>
    public static IEnumerable<(string Key, string Id)> EnumerateElementRefs(JsonObject element)
    {
        foreach (string key in ElementRefArrayKeys)
        {
            if (element[key] is JsonArray arr)
            {
                foreach (JsonNode? item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue(out string? id) && !string.IsNullOrWhiteSpace(id))
                    {
                        yield return (key, id.Trim());
                    }
                }
            }
        }

        foreach (string key in ElementRefScalarKeys)
        {
            if (element[key] is JsonValue v && v.TryGetValue(out string? id) && !string.IsNullOrWhiteSpace(id))
            {
                yield return (key, id.Trim());
            }
        }
    }

    /// <summary>Element IDs referenced by containers (or root/popover roots) that do not exist in <c>elements</c>.</summary>
    public static IReadOnlyList<string> FindDanglingElementReferences(JsonObject manifestRoot)
    {
        var missing = new List<string>();
        if (manifestRoot["elements"] is not JsonObject elements)
        {
            return missing;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Check(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id) && !elements.ContainsKey(id.Trim()) && seen.Add(id.Trim()))
            {
                missing.Add(id.Trim());
            }
        }

        if (manifestRoot["root"] is JsonValue rv && rv.TryGetValue(out string? rootId))
        {
            Check(rootId);
        }

        foreach (KeyValuePair<string, JsonNode?> kv in elements)
        {
            if (kv.Value is JsonObject elem)
            {
                foreach ((string _, string refId) in EnumerateElementRefs(elem))
                {
                    Check(refId);
                }
            }
        }

        return missing;
    }

    private static Dictionary<string, List<string>> BuildParentIndex(JsonObject elements)
    {
        var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> kv in elements)
        {
            if (kv.Value is not JsonObject elem)
            {
                continue;
            }

            foreach ((string _, string childId) in EnumerateElementRefs(elem))
            {
                if (!parents.TryGetValue(childId, out List<string>? list))
                {
                    parents[childId] = list = [];
                }

                if (!list.Contains(kv.Key, StringComparer.Ordinal))
                {
                    list.Add(kv.Key);
                }
            }
        }

        return parents;
    }

    /// <summary>
    /// Rejects edits that make previously reachable elements unreachable without an explicit
    /// <c>$unset</c> of the parent's reference key or a matching <c>removeElements</c> entry.
    /// </summary>
    private void CollectNewlyOrphanedViolations(
        FlatEditContext ctx,
        JsonObject elementsBefore,
        HashSet<string> reachableBefore)
    {
        if (_manifestRoot is null || _manifestRoot["elements"] is not JsonObject elementsAfter)
        {
            return;
        }

        HashSet<string> reachableAfter = ComputeReachableElementIds(_manifestRoot);
        var orphans = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in reachableBefore)
        {
            if (elementsAfter.ContainsKey(id) && !reachableAfter.Contains(id))
            {
                orphans.Add(id);
            }
        }

        if (orphans.Count == 0)
        {
            return;
        }

        Dictionary<string, List<string>> formerParents = BuildParentIndex(elementsBefore);
        var byRemovedAncestor = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var byDetachingParent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string orphan in orphans.OrderBy(static o => o, StringComparer.Ordinal))
        {
            List<string> parents = formerParents.TryGetValue(orphan, out List<string>? p) ? p : [];
            if (parents.Any(orphans.Contains))
            {
                continue; // reported under its orphan-root ancestor
            }

            if (parents.Count > 0 && parents.All(ctx.ExplicitlyDetachedParents.Contains))
            {
                ctx.Notes.Add($"#{orphan} is now unreachable because its parent's reference key was explicitly unset; attach it elsewhere or remove it.");
                continue;
            }

            List<string> subtree = CollectOrphanSubtree(elementsBefore, orphan, orphans);
            string? removedParent = parents.FirstOrDefault(ctx.RemovedIds.Contains);
            if (removedParent is not null)
            {
                AddGroup(byRemovedAncestor, removedParent, subtree);
            }
            else
            {
                string parent = parents.FirstOrDefault(elementsAfter.ContainsKey) ?? parents.FirstOrDefault() ?? "$.root";
                AddGroup(byDetachingParent, parent, subtree);
            }
        }

        foreach (KeyValuePair<string, List<string>> group in byRemovedAncestor)
        {
            ctx.Violations.Add(
                $"removeElements: deleting #{group.Key} would orphan its descendants [{string.Join(", ", group.Value)}] " +
                "(they would stay in 'elements' but become unreachable). Add them to removeElements as well, or re-parent them in the same edit_manifest call.");
        }

        foreach (KeyValuePair<string, List<string>> group in byDetachingParent)
        {
            if (string.Equals(group.Key, "$.root", StringComparison.Ordinal))
            {
                ctx.Violations.Add(
                    $"patchRoot.root: changing 'root' would detach existing element(s) [{string.Join(", ", group.Value)}], leaving them unreachable. " +
                    "Attach them under the new root container or delete them via removeElements.");
                continue;
            }

            string detail = elementsBefore[group.Key] is JsonObject parentBefore
                ? FormatCurrentElementJsonAndMarkIfComplete(group.Key, parentBefore)
                : string.Empty;
            ctx.Violations.Add(
                $"upsertElements.{group.Key}: this edit would detach existing element(s) [{string.Join(", ", group.Value)}] from #{group.Key}, leaving them unreachable. " +
                "Keep their IDs in the container's 'children', move them under another container in the same call, delete them via removeElements, or explicitly \"$unset\" the reference key." +
                detail);
        }

        static void AddGroup(Dictionary<string, List<string>> map, string key, List<string> ids)
        {
            if (!map.TryGetValue(key, out List<string>? list))
            {
                map[key] = list = [];
            }

            foreach (string id in ids)
            {
                if (!list.Contains(id, StringComparer.Ordinal))
                {
                    list.Add(id);
                }
            }
        }
    }

    private static List<string> CollectOrphanSubtree(JsonObject elementsBefore, string rootId, HashSet<string> orphans)
    {
        var result = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(rootId);
        while (stack.Count > 0)
        {
            string id = stack.Pop();
            if (!visited.Add(id) || !orphans.Contains(id))
            {
                continue;
            }

            result.Add(id);
            if (elementsBefore[id] is JsonObject elem)
            {
                foreach ((string _, string childId) in EnumerateElementRefs(elem))
                {
                    stack.Push(childId);
                }
            }
        }

        return result;
    }

    internal static string NormalizeEditPath(string rawPath)
    {
        string path = (rawPath ?? string.Empty).Trim();
        if (path.StartsWith("/#", StringComparison.Ordinal))
        {
            path = path[1..];
        }

        if (path.StartsWith('#') && path.Contains('/'))
        {
            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var hSb = new StringBuilder(parts[0]);
            for (int i = 1; i < parts.Length; i++)
            {
                string seg = parts[i].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (int.TryParse(seg, out int idx))
                {
                    hSb.Append('[').Append(idx).Append(']');
                }
                else if (seg == "-")
                {
                    hSb.Append("[-1]");
                }
                else
                {
                    hSb.Append('.').Append(seg);
                }
            }

            return hSb.ToString();
        }

        if (path.StartsWith('/'))
        {
            var sb = new StringBuilder("$");
            foreach (string rawSeg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                string seg = rawSeg.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (int.TryParse(seg, out int idx))
                {
                    sb.Append('[').Append(idx).Append(']');
                }
                else if (seg == "-")
                {
                    sb.Append("[-1]");
                }
                else
                {
                    sb.Append('.').Append(seg);
                }
            }

            return sb.ToString();
        }

        if (path.StartsWith("elements.", StringComparison.Ordinal) || path.StartsWith("elements[", StringComparison.Ordinal))
        {
            return "$." + path;
        }

        return path;
    }

    internal static string? TryExtractElementIdFromPath(string? resolvedPath)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return null;
        }

        Match m = ElementPathPrefixRegex().Match(resolvedPath);
        return m.Success ? m.Groups["id"].Value : null;
    }

    /// <summary>
    /// Builds the "address elements by ID" hint used in path failures, naming the nearest element ID.
    /// </summary>
    internal static string BuildIdAddressingHint(JsonObject? manifestRoot, string? lastValidPath)
    {
        string? nearestId = TryExtractElementIdFromPath(lastValidPath);
        if (nearestId is null && manifestRoot?["root"] is JsonValue rv && rv.TryGetValue(out string? rootId))
        {
            nearestId = rootId?.Trim();
        }

        return string.IsNullOrWhiteSpace(nearestId)
            ? " Hint: address elements by ID, e.g. '#elemId.prop' or '$.elements.<id>.prop', and prefer edit_manifest(upsertElements) by element ID."
            : $" Hint: address elements by ID instead of array indexes — nearest element is '#{nearestId}' (also '$.elements.{nearestId}'); prefer edit_manifest(upsertElements: {{ \"{nearestId}\": {{ ... }} }}).";
    }

    private bool TryApplyPathOp(FlatEditContext ctx, StudioManifestPathOp op, int index, out string? hardError)
    {
        hardError = null;
        JsonObject root = _manifestRoot!;
        string opName = (op.Op ?? string.Empty).Trim().ToLowerInvariant().Replace("_", string.Empty, StringComparison.Ordinal);
        opName = opName switch
        {
            "set" or "replace" or "add" or "update" or "put" or "assign" => "set",
            "remove" or "delete" or "unset" => "remove",
            "merge" or "patch" or "assignmerge" => "merge",
            "append" or "push" => "append",
            "insertbefore" or "before" => "insertbefore",
            "insertafter" or "after" => "insertafter",
            _ => opName
        };
        string label = $"ops[{index}] ({opName} '{op.Path}')";
        string path = NormalizeEditPath(op.Path);
        if (string.IsNullOrWhiteSpace(path))
        {
            hardError = $"{label}: 'path' is required.";
            return false;
        }

        if (string.Equals(path, "minSize", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, "$.minSize", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("$.minSize.", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("minSize.", StringComparison.OrdinalIgnoreCase))
        {
            root.Remove("minSize");
            ctx.Notes.Add("Ignored host-managed 'minSize' (DeskBox enforces unified minimum widget size; use 'defaultSize' for initial dimensions).");
            return true;
        }

        bool resolved = TryResolveNodeWithParent(
            root,
            path,
            out JsonNode? target,
            out JsonObject? parentObj,
            out string? parentProp,
            out JsonArray? parentArr,
            out string lastValidPath,
            out JsonNode? _,
            out string failureReason,
            out string resolvedPath);

        Match wholeElement = resolved ? WholeElementPathRegex().Match(resolvedPath) : Match.Empty;
        if (resolved && wholeElement.Success && target is JsonObject)
        {
            string elemId = wholeElement.Groups["id"].Value;
            switch (opName)
            {
                case "set":
                    if (op.Value is JsonValue slotIdVal &&
                        slotIdVal.TryGetValue(out string? newSlotId) &&
                        !string.IsNullOrWhiteSpace(newSlotId) &&
                        parentArr is not null)
                    {
                        int slotIdx = IndexOfIdString(parentArr, elemId);
                        if (slotIdx >= 0)
                        {
                            parentArr[slotIdx] = JsonValue.Create(newSlotId.Trim());
                            ctx.Touched.Add(resolvedPath);
                            _mutations.Add(new StudioMutationRecord("set", resolvedPath, null, null));
                            return true;
                        }
                    }

                    goto case "merge_or_set_obj";
                case "merge":
                case "merge_or_set_obj":
                    if (op.Value is not JsonObject elemPatch)
                    {
                        hardError = $"{label}: value for a whole element must be a JSON object.";
                        return false;
                    }

                    return TryApplyElementUpsert(ctx, elemId, elemPatch, label, forceReplace: opName == "set");
                case "remove":
                    RemoveElementForEdit(ctx, elemId);
                    return true;
                case "insertbefore":
                case "insertafter":
                    if (parentArr is null)
                    {
                        hardError = $"{label}: target is not an item of a children array.";
                        return false;
                    }

                    int at = IndexOfIdString(parentArr, elemId);
                    if (!TryInsertIntoArray(ctx, parentArr, opName == "insertbefore" ? Math.Max(0, at) : at + 1, op.Value, label, out hardError))
                    {
                        return false;
                    }

                    ctx.Touched.Add(resolvedPath);
                    return true;
            }
        }

        if (resolved)
        {
            string? ownerElem = TryExtractElementIdFromPath(resolvedPath);
            string? targetNodeType = ownerElem is not null && ctx.Elements[ownerElem] is JsonObject ownerObj
                ? ownerObj["type"]?.ToString()
                : null;
            switch (opName)
            {
                case "set":
                    if (op.Value is null)
                    {
                        goto case "remove";
                    }

                    if (parentObj is not null && parentProp is not null)
                    {
                        parentObj[parentProp] = op.Value.DeepClone();
                    }
                    else if (parentArr is not null && target is not null)
                    {
                        int idx = IndexOfNode(parentArr, target);
                        if (idx < 0)
                        {
                            hardError = $"{label}: could not locate the array item to replace.";
                            return false;
                        }

                        parentArr[idx] = op.Value.DeepClone();
                    }
                    else
                    {
                        hardError = $"{label}: replacing the manifest root is not allowed; use write_bundle.";
                        return false;
                    }

                    break;
                case "remove":
                    if (parentObj is not null && parentProp is not null)
                    {
                        if (ReferenceEquals(parentObj, root) && parentProp is "schemaVersion" or "id" or "elements" or "root")
                        {
                            hardError = $"{label}: '{parentProp}' cannot be removed.";
                            return false;
                        }

                        parentObj.Remove(parentProp);
                        if (ownerElem is not null && (ElementRefArrayKeys.Contains(parentProp) || ElementRefScalarKeys.Contains(parentProp)))
                        {
                            ctx.ExplicitlyDetachedParents.Add(ownerElem);
                        }
                    }
                    else if (parentArr is not null && target is not null)
                    {
                        int idx = IndexOfNode(parentArr, target);
                        if (idx >= 0)
                        {
                            parentArr.RemoveAt(idx);
                        }
                    }

                    break;
                case "merge":
                    if (target is not JsonObject targetObj || op.Value is not JsonObject mergeObj)
                    {
                        hardError = $"{label}: merge requires an object target and an object value.";
                        return false;
                    }

                    foreach (KeyValuePair<string, JsonNode?> kv in mergeObj.ToList())
                    {
                        if (kv.Value is null)
                        {
                            targetObj.Remove(kv.Key);
                        }
                        else
                        {
                            targetObj[kv.Key] = kv.Value.DeepClone();
                        }
                    }

                    break;
                case "append":
                    if (target is not JsonArray appendArr)
                    {
                        hardError = $"{label}: append requires an array target.";
                        return false;
                    }

                    if (!TryInsertIntoArray(ctx, appendArr, appendArr.Count, op.Value, label, out hardError))
                    {
                        return false;
                    }

                    break;
                case "insertbefore":
                case "insertafter":
                    if (parentArr is null || target is null)
                    {
                        hardError = $"{label}: insertBefore/insertAfter must target an array item.";
                        return false;
                    }

                    int pos = IndexOfNode(parentArr, target);
                    if (!TryInsertIntoArray(ctx, parentArr, opName == "insertbefore" ? Math.Max(0, pos) : pos + 1, op.Value, label, out hardError))
                    {
                        return false;
                    }

                    break;
                default:
                    hardError = $"{label}: unsupported op. Use set, remove, merge, append, insertBefore or insertAfter.";
                    return false;
            }

            ctx.Touched.Add(resolvedPath);
            _mutations.Add(new StudioMutationRecord(opName, resolvedPath, targetNodeType, parentProp));
            return true;
        }

        // Target does not exist yet: allow set/merge/append to create a missing element in 'elements' or missing property on an existing parent.
        if (opName is "set" or "merge")
        {
            if (path.StartsWith('#') && !path.Contains('.') && !path.Contains('['))
            {
                string newElemId = path[1..].Trim();
                if (newElemId.Length > 0 && op.Value is JsonObject newElemObj)
                {
                    return TryApplyElementUpsert(ctx, newElemId, newElemObj, label);
                }
            }
            else if (WholeElementPathRegex().Match(path) is { Success: true } newElemMatch && op.Value is JsonObject newElemObj2)
            {
                return TryApplyElementUpsert(ctx, newElemMatch.Groups["id"].Value, newElemObj2, label);
            }
        }

        if (opName is "set" or "merge" or "append" &&
            TryTrimLastSelectorSegment(path, out string parentPath) &&
            !path.EndsWith(']') &&
            TryResolveNodeWithParent(root, parentPath, out JsonNode? parentNode, out _, out _, out _, out _, out _, out _, out string parentResolved) &&
            parentNode is JsonObject createParent)
        {
            string newKey = path[(path.LastIndexOf('.') + 1)..].Trim();
            if (newKey.Length > 0 && !newKey.StartsWith('#'))
            {
                JsonNode? value = opName == "append"
                    ? new JsonArray(op.Value?.DeepClone())
                    : op.Value?.DeepClone();
                createParent[newKey] = value;
                string createdPath = $"{parentResolved}.{newKey}";
                string? createdElemId = TryExtractElementIdFromPath(createdPath);
                string? createdNodeType = createdElemId is not null && ctx.Elements[createdElemId] is JsonObject ownerObj2
                    ? ownerObj2["type"]?.ToString()
                    : null;
                ctx.Touched.Add(createdPath);
                _mutations.Add(new StudioMutationRecord("set", createdPath, createdNodeType, newKey));
                return true;
            }
        }

        hardError = $"{label}: {failureReason}{(string.IsNullOrWhiteSpace(lastValidPath) ? string.Empty : $" Nearest valid path: '{lastValidPath}'.")}{BuildIdAddressingHint(root, lastValidPath)}";
        return false;
    }

    private bool TryInsertIntoArray(FlatEditContext ctx, JsonArray arr, int index, JsonNode? value, string label, out string? error)
    {
        error = null;
        int clamped = Math.Clamp(index, 0, arr.Count);
        bool isIdArray = arr.Count == 0 || arr.All(static n => n is JsonValue v && v.TryGetValue(out string? _));
        if (isIdArray && value is JsonObject newElem && arr.Parent is JsonObject)
        {
            string? newId = (newElem["id"] as JsonValue)?.TryGetValue(out string? s) == true ? s?.Trim() : null;
            if (string.IsNullOrWhiteSpace(newId))
            {
                error = $"{label}: children arrays hold element ID strings. Give the new element an \"id\" or create it with edit_manifest.upsertElements and insert its ID.";
                return false;
            }

            var elemBody = (JsonObject)newElem.DeepClone();
            elemBody.Remove("id");
            if (!TryApplyElementUpsert(ctx, newId!, elemBody, label))
            {
                return false;
            }

            arr.Insert(clamped, JsonValue.Create(newId));
            return true;
        }

        arr.Insert(clamped, value?.DeepClone());
        return true;
    }

    private static int IndexOfIdString(JsonArray arr, string id)
    {
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonValue v && v.TryGetValue(out string? s) && string.Equals(s?.Trim(), id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOfNode(JsonArray arr, JsonNode node)
    {
        for (int i = 0; i < arr.Count; i++)
        {
            if (ReferenceEquals(arr[i], node))
            {
                return i;
            }
        }

        return -1;
    }
}
