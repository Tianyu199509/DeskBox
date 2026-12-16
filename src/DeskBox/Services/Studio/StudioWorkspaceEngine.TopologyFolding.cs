using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed record StudioSalvagedWriteBundleResult(
    bool Succeeded,
    string ManifestJson,
    IReadOnlyList<string> SalvagedElementIds,
    IReadOnlyList<string> PrunedDanglingElementIds,
    string ContinuationPrompt);

public sealed partial class StudioWorkspaceEngine
{
    private static readonly string[] OrderedTopologyDisplayKeys =
    [
        "type",
        "rows",
        "columns",
        "row",
        "column",
        "rowSpan",
        "columnSpan",
        "orientation",
        "direction",
        "bind",
        "items",
        "collection",
        "itemTemplate",
        "pane",
        "actionButton",
        "child",
        "children",
        "hoverActions",
        "popover",
        "value",
        "when",
        "$when"
    ];

    private static readonly FrozenSet<string> TopologyDisplayKeySet =
        OrderedTopologyDisplayKeys.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> PlacementOrStructuralKeys = new[]
    {
        "children", "hoverActions", "itemTemplate", "pane", "actionButton", "child",
        "rows", "columns", "row", "column", "rowSpan", "columnSpan",
        "orientation", "direction", "items", "collection", "bind", "popover"
    }.ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"(?:#|\$\.elements\.)(?<id>[A-Za-z0-9_-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticElementIdRefRegex();

    internal static void AppendTopologyPreservingManifestSkeleton(
        StringBuilder sb,
        JsonObject root,
        HashSet<string> fullyVisibleIds,
        int charBudget = 7500)
    {
        if (root["elements"] is not JsonObject flatElems)
        {
            return;
        }

        string? rootId = root["root"]?.GetValue<string?>()?.Trim();
        var orderedIds = CollectOrderedElementIds(root, flatElems);
        var structuralIds = new List<string>(orderedIds.Count);
        var pureLeafIds = new List<string>(orderedIds.Count);

        foreach (string elemId in orderedIds)
        {
            if (flatElems[elemId] is not JsonObject elemObj)
            {
                continue;
            }

            if (ShouldEmitInTopologyBlock(elemObj, string.Equals(elemId, rootId, StringComparison.Ordinal)))
            {
                structuralIds.Add(elemId);
            }
            else
            {
                pureLeafIds.Add(elemId);
            }
        }

        sb.AppendLine();
        sb.AppendLine($"### Container & Layout Topology (root=#{(string.IsNullOrWhiteSpace(rootId) ? "?" : rootId)}, total={flatElems.Count}, structural={structuralIds.Count}, leaves={pureLeafIds.Count})");
        sb.AppendLine("```json");
        sb.AppendLine("{");

        int startLen = sb.Length;
        int structuralEmitted = 0;
        for (int i = 0; i < structuralIds.Count; i++)
        {
            string elemId = structuralIds[i];
            if (flatElems[elemId] is not JsonObject elemObj)
            {
                continue;
            }

            string line = FormatTopologyElementLine(elemId, elemObj, out bool isCompleteElement);
            bool hasMore = i + 1 < structuralIds.Count;
            // Always emit containers that own children/itemTemplate/pane or explicit grid tracks/coordinates;
            // only trim pure bound leaf controls if an extreme manifest exceeds charBudget.
            bool isEssentialTopology = HasEssentialContainerOrGridTopology(elemObj, string.Equals(elemId, rootId, StringComparison.Ordinal));
            if (!isEssentialTopology && sb.Length - startLen + line.Length > charBudget)
            {
                pureLeafIds.Add(elemId);
                continue;
            }

            sb.Append("  ").Append(line);
            if (hasMore)
            {
                sb.Append(',');
            }
            sb.AppendLine();
            structuralEmitted++;

            if (isCompleteElement)
            {
                fullyVisibleIds.Add(elemId);
            }
        }

        sb.AppendLine("}");
        sb.AppendLine("```");

        if (pureLeafIds.Count > 0)
        {
            int remainingBudget = Math.Max(600, charBudget - (sb.Length - startLen));
            sb.Append($"Folded leaf elements ({pureLeafIds.Count} — text/style/actions folded; inspect via `read_workspace(section=\"node\", nodePath=\"#id\")`, or merge individual props directly via `edit_manifest.upsertElements`): ");
            int leafStart = sb.Length;
            int shownLeaves = 0;
            for (int i = 0; i < pureLeafIds.Count; i++)
            {
                string leafId = pureLeafIds[i];
                string leafType = (flatElems[leafId] as JsonObject)?["type"]?.GetValue<string?>()?.Trim() ?? "Node";
                string entry = $"#{leafId}[{leafType}]";
                if (sb.Length - leafStart + entry.Length + 4 > remainingBudget)
                {
                    sb.Append($", … (+{pureLeafIds.Count - shownLeaves} more leaves)");
                    break;
                }

                if (shownLeaves > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(entry);
                shownLeaves++;
            }

            sb.AppendLine();
        }

        _ = structuralEmitted;
    }

    private static List<string> CollectOrderedElementIds(JsonObject root, JsonObject flatElems)
    {
        var ordered = new List<string>(flatElems.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        void Enqueue(string? rawId)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                return;
            }

            string id = rawId.Trim();
            if (flatElems.ContainsKey(id) && seen.Add(id))
            {
                queue.Enqueue(id);
            }
        }

        Enqueue(root["root"]?.GetValue<string?>());
        if (root["popovers"] is JsonObject popMap)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in popMap)
            {
                if (kv.Value is JsonObject popObj)
                {
                    Enqueue(popObj["root"]?.GetValue<string?>());
                }
            }
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            ordered.Add(cur);
            if (flatElems[cur] is JsonObject elem)
            {
                foreach ((string _, string refId) in EnumerateElementRefs(elem))
                {
                    Enqueue(refId);
                }
            }
        }

        foreach (KeyValuePair<string, JsonNode?> kv in flatElems)
        {
            if (seen.Add(kv.Key))
            {
                ordered.Add(kv.Key);
            }
        }

        return ordered;
    }

    private static bool ShouldEmitInTopologyBlock(JsonObject elemObj, bool isRootElement)
    {
        if (isRootElement)
        {
            return true;
        }

        string? nodeType = elemObj["type"]?.GetValue<string?>()?.Trim();
        if (IsLayoutContainerTypeName(nodeType) ||
            string.Equals(nodeType, "Card", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nodeType, "List", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nodeType, "SplitView", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nodeType, "FlipView", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nodeType, "SelectorBar", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nodeType, "Expander", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string key in PlacementOrStructuralKeys)
        {
            if (elemObj.ContainsKey(key) && elemObj[key] is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasEssentialContainerOrGridTopology(JsonObject elemObj, bool isRootElement)
    {
        if (isRootElement)
        {
            return true;
        }

        foreach (string key in (ReadOnlySpan<string>)["children", "itemTemplate", "pane", "rows", "columns", "row", "column", "rowSpan", "columnSpan"])
        {
            if (elemObj.ContainsKey(key) && elemObj[key] is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatTopologyElementLine(string elemId, JsonObject elemObj, out bool isCompleteElement)
    {
        var projected = new JsonObject();
        int omittedCount = 0;

        foreach (string key in OrderedTopologyDisplayKeys)
        {
            if (elemObj.TryGetPropertyValue(key, out JsonNode? val) && val is not null)
            {
                projected[key] = val.DeepClone();
            }
        }

        foreach (KeyValuePair<string, JsonNode?> kv in elemObj)
        {
            if (kv.Value is not null && !TopologyDisplayKeySet.Contains(kv.Key))
            {
                omittedCount++;
            }
        }

        if (omittedCount > 0)
        {
            projected["_foldedProps"] = JsonValue.Create(omittedCount);
        }

        isCompleteElement = omittedCount == 0;
        string compactJson = SerializeNode(projected, indented: false);
        return $"\"{elemId}\": {compactJson}";
    }

    internal static IReadOnlyList<string> CollectActiveDiagnosticElementIds(
        JsonObject root,
        string rawManifestJson,
        IReadOnlyList<CustomWidgetValidationDiagnostic>? activeDiagnostics,
        CustomWidgetHealthReport? healthReport,
        string? userInstruction,
        int maxElements = 8)
    {
        var result = new List<string>();
        if (root["elements"] is not JsonObject flatElems || flatElems.Count == 0)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        void TryAddId(string? rawId)
        {
            if (result.Count >= maxElements || string.IsNullOrWhiteSpace(rawId))
            {
                return;
            }

            string id = rawId.Trim().TrimStart('#');
            if (flatElems.ContainsKey(id) && seen.Add(id))
            {
                result.Add(id);
            }
        }

        void ScanText(string? text)
        {
            if (result.Count >= maxElements || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            foreach (Match m in DiagnosticElementIdRefRegex().Matches(text))
            {
                TryAddId(m.Groups["id"].Value);
                if (result.Count >= maxElements)
                {
                    break;
                }
            }
        }

        void ScanDiagnosticList(IEnumerable<CustomWidgetValidationDiagnostic> diags)
        {
            foreach (CustomWidgetValidationDiagnostic d in diags.OrderByDescending(static x => x.IsError))
            {
                if (result.Count >= maxElements)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(d.Path))
                {
                    if (d.Path.StartsWith('#'))
                    {
                        int end = d.Path.IndexOfAny(['.', '[']);
                        TryAddId(end > 0 ? d.Path[1..end] : d.Path[1..]);
                    }
                    else
                    {
                        ScanText(d.Path);
                    }
                }

                ScanText(d.Message);
            }
        }

        if (activeDiagnostics is { Count: > 0 })
        {
            ScanDiagnosticList(activeDiagnostics);
        }

        if (result.Count < maxElements && healthReport?.Issues is { Count: > 0 })
        {
            foreach (CustomWidgetHealthIssue issue in healthReport.Issues)
            {
                if (result.Count >= maxElements)
                {
                    break;
                }

                ScanText(issue.Path);
                ScanText(issue.Message);
                ScanText(issue.SuggestedPrompt);
            }
        }

        if (result.Count < maxElements && !string.IsNullOrWhiteSpace(userInstruction))
        {
            ScanText(userInstruction);
        }

        if (result.Count < maxElements && !string.IsNullOrWhiteSpace(rawManifestJson))
        {
            CustomWidgetParseResult autoParsed = CustomWidgetManifestParser.Parse(rawManifestJson);
            if (autoParsed.Diagnostics.Count > 0)
            {
                ScanDiagnosticList(autoParsed.Diagnostics);
            }
        }

        return result;
    }

    // Read only a complete, top-level companion string. The reader is in streaming mode so
    // an unterminated string, an embedded example or an incomplete escape cannot become code.
    internal static string? ReadCompletedScript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.Contains("\"logicJs\"", StringComparison.Ordinal)) return null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(raw), isFinalBlock: false, state: default);
            string? complete = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1 ||
                    !reader.ValueTextEquals("logicJs"u8)) continue;
                if (complete is not null || !reader.Read() || reader.TokenType != JsonTokenType.String) return null;
                complete = reader.GetString();
            }
            return !string.IsNullOrWhiteSpace(complete) &&
                Encoding.UTF8.GetByteCount(complete) <= CustomWidgetScriptEngine.MaxSourceUtf8Bytes ? complete : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    public static bool TrySalvageWriteBundleDetails(
        string? rawArgsJson,
        out StudioSalvagedWriteBundleResult result,
        bool isChinese = false)
    {
        if (!TrySalvageManifestFromTruncatedWriteBundle(rawArgsJson, out string salvagedManifest, out List<string> prunedMissingIds))
        {
            string fallbackPrompt = BuildTruncatedWriteBundleContinuationPrompt(
                salvagedManifestJson: null,
                hasLogicJs: false,
                isChinese: isChinese,
                prunedDanglingElementIds: []);
            result = new StudioSalvagedWriteBundleResult(false, string.Empty, [], [], fallbackPrompt);
            return false;
        }

        var salvagedIds = new List<string>();
        if (ParseManifestObject(salvagedManifest)?["elements"] is JsonObject elems)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in elems)
            {
                salvagedIds.Add(kv.Key);
            }
        }

        string prompt = BuildTruncatedWriteBundleContinuationPrompt(
            salvagedManifest,
            hasLogicJs: false,
            isChinese: isChinese,
            prunedDanglingElementIds: prunedMissingIds);
        result = new StudioSalvagedWriteBundleResult(
            true,
            salvagedManifest,
            salvagedIds,
            prunedMissingIds,
            prompt);
        return true;
    }

    public static string BuildTruncatedWriteBundleContinuationPrompt(
        string? salvagedManifestJson,
        bool hasLogicJs,
        bool isChinese = false,
        IReadOnlyList<string>? prunedDanglingElementIds = null)
    {
        if (string.IsNullOrWhiteSpace(salvagedManifestJson))
        {
            return isChinese
                ? "上一轮 `write_bundle` 参数在输出长度上限处截断。切勿再次一次性发送超长 `write_bundle`：请先用精简 `write_bundle(manifest)` 提交顶层骨架（`root` + 容器布局），随后用 `edit_manifest(upsertElements)` 分区填充子元素，最后用 `patch_script` 写入 `logic.js` 并调用 `finish_turn`。"
                : "Previous `write_bundle` arguments were truncated at the output token limit. Do NOT re-emit a giant `write_bundle`: first send a compact structural skeleton in `write_bundle(manifest)`, then populate remaining elements incrementally via `edit_manifest(upsertElements)`, add `logic.js` via `patch_script`, and call `finish_turn`.";
        }

        string missingHint = prunedDanglingElementIds is { Count: > 0 }
            ? (isChinese
                ? $"截断前声明但尚未写入的元素 ID：[{string.Join(", ", prunedDanglingElementIds.Select(static id => $"#{id}"))}]（请用 `edit_manifest` 补齐这些元素并挂回对应父容器的 `children`）。"
                : $"Declared element IDs cut off before definition: [{string.Join(", ", prunedDanglingElementIds.Select(static id => $"#{id}"))}] (create them via `edit_manifest(upsertElements)` and attach their IDs to their parent container's `children`).")
            : string.Empty;

        if (isChinese)
        {
            return $"已从截断的 `write_bundle` 中抢救完整字段与元素并写入工作区。{missingHint}请**不要重新调用 `write_bundle` 重发整份 `manifest.json`**——直接调用 `edit_manifest(upsertElements, patchRoot)` 增量补齐缺失元素{(hasLogicJs ? string.Empty : "，用 `patch_script(content=...)` 写入 `logic.js`")}，完成后调用 `finish_turn`。";
        }

        return $"Salvaged complete manifest fields and elements from the truncated `write_bundle` into the workspace.{(missingHint.Length > 0 ? " " + missingHint : string.Empty)} Do NOT re-emit a full `write_bundle` — complete only the missing elements via `edit_manifest(upsertElements, patchRoot)`{(hasLogicJs ? string.Empty : ", add `logic.js` via `patch_script(content=...)`")}, and call `finish_turn`.";
    }
}
