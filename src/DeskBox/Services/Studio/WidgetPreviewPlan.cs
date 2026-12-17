using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Bounded, replayable inputs. A trial never holds a reference to a desktop widget.</summary>
internal sealed record WidgetPreviewPlan(int Width, int Height, string Theme, string? Sample,
    IReadOnlyList<PreviewStep> Steps, bool Repair, string? Focus, string? Revision, bool ReviewMatrix = false, bool Refine = false)
{
    internal bool Capsule {get;init;}
    internal string? LayoutSample {get;init;}
    internal string? TrialScript {get;init;}
    internal StudioRenderEvidence? Evidence {get;init;}
    internal WidgetCreationIntent? Goal {get;init;}
    internal JsonObject? Editor { get; init; }
    internal bool VisitPages { get; init; }
    internal bool Designs { get; init; }
    internal bool AutoTest { get; init; }
    internal bool Proposed { get; init; }
    internal bool ModelTrial { get; init; }
    internal bool ModelSequence => Steps.Count>0 && (Proposed || ModelTrial);
    internal Action<IReadOnlyList<PreviewStep>>? CaptureInferred { get; init; }
    internal string? Brief { get; init; }
    internal WidgetReferenceProfile? Reference { get; init; }
    internal const int StepLimit = 24;
    internal const string Description = """
        editor={id,properties,order,design,preset,operations} tests a presentation edit on a copy. order is the complete child ID list, preset is reading, focus or data. operations: add/move/copy/remove/state/collection/formula/bind/action. Review editorEdit before applying.
        designs=true returns independent cards, responsive columns and tabbed drafts checked in four views. Keep original sidecars and review before restaging.
        Pass the original request in request to check user goals separately from control behavior. autoTest=true infers safe local assertions. MCP referenceId or referenceBase64 compares the first frame.
        Inspect a detached native WinUI preview. componentSource maps generated IDs to the source instance, definition and part. No steps = inspect actual controls, bounds, clipping and text truncation.
        refine=true compares adaptive layouts, visual hierarchy and safe fixes in four additional views plus relevant height checks. Read refinement.edit before restaging.
        visualReview separates measured evidence from estimates. reviewMatrix=true also inspects initial 280/480 DIP layouts in light/dark, without replaying actions on secondary views.
        Use stable element id. Example steps: [{"op":"click","id":"add"},{"op":"assert","state":"count","value":1},
        {"op":"resize","width":280},{"op":"assert","id":"main","visible":true}].
        input/select set a declared state binding with value. toggle accepts a boolean. submit uses onSubmit.
        table_add(id,field,value) appends one test row, table_edit also takes a zero-based collection index. drag uses List id plus from/to row indices. scroll uses id and offset in DIP.
        advance_time runs scheduled ticks (ms, 60 ticks max). reload rebuilds with in-memory data.
        Assert state or computed with value, collection with count or index/field/value, or id with text, visible, enabled, trimmed. assert(id,changed:true) compares visible text, enabled state or appearance of a hidden control against the initial frame. Use exact expected values when known.
        Clicking a trigger renders its declared popover inside the detached frame. Test the fields there. Use dismiss without id to close it.
        Use adjust(id,x,y) for RangeSlider or XYPad with both positions in [0,1].
        Canvas event: {"op":"canvas","id":"drawing","event":"down","x":0.3,"y":0.5}. Use normalized coordinates in [0,1] for down/move/up/click. For item instead specify an existing shapeId and optional coordinates. This tests the handler, not physical hit testing.
        For a click inside a local list row include collection (exact items binding, including computed arrays) and zero-based index. Check the specific field and reloaded record. For structured arrays assert computed or state with a field path like rows[0].label.
        Tests exercise local widget actions, not OS pointer events. Host operations are blocked. Repair returns a verified local
        edit proposal only. Apply with edit_manifest or restage and replay. Do not claim a test passed if blocked or unmeasured.
        """;

    internal static readonly string[] Operations =
        ["click", "dismiss", "canvas", "adjust", "input", "toggle", "select", "submit", "drag", "table_add", "table_edit", "scroll", "resize", "advance_time", "reload", "assert"];

    internal static void WriteProperties(Utf8JsonWriter w, bool mcp)
    {
        void Field(string key, string type)
        {
            w.WriteStartObject(key);
            w.WriteString("type", type);
            w.WriteEndObject();
        }
        if (mcp)
        {
            Field("stageId", "string");
            Field("referenceId","string");
            Field("referenceBase64","string");
        }
        if (mcp) Field("revision", "string");
        Field("width", "integer");
        Field("height", "integer");
        Field("theme", "string");
        Field("sampleData", "object");
        Field("focusId", "string");
        Field("repair", "boolean");
        Field("reviewMatrix", "boolean");
        Field("refine", "boolean");
        Field("autoTest", "boolean");
        if (mcp) Field("request","string");
        Field("editor","object");
        Field("designs","boolean");
        WriteSequence(w,"steps",StepLimit,"Run one workflow on an isolated copy. "+AssertionGuide);
    }

    internal const string AssertionGuide = """
        Each operation is a JSON object. Examples: {"op":"assert","state":"key","value":2}, {"op":"assert","computed":"rows[0].title","value":"X"}, {"op":"assert","id":"label","text":"X"}, {"op":"assert","collection":"items","count":1}. Only one target per assertion. For a displayed amount use {"op":"assert","id":"price","visibleNumber":17} for one visible number with units. For stored numbers use JSON numbers. Never guess formatting, starting collection counts or record IDs. No path property.
        """;

    internal static void WriteSequence(Utf8JsonWriter w, string name, int limit, string description)
    {
        void Field(string key, string type)
        {
            w.WriteStartObject(key);
            w.WriteString("type", type);
            w.WriteEndObject();
        }
        w.WriteStartObject(name);
        w.WriteString("type","array");
        w.WriteString("description",description);
        w.WriteNumber("maxItems",limit);
        w.WriteStartObject("items");
        w.WriteString("type","object");
        w.WriteBoolean("additionalProperties", false);
        w.WriteStartArray("required");
        w.WriteStringValue("op");
        w.WriteEndArray();
        w.WriteStartObject("properties");
        w.WriteStartObject("op");
        w.WriteString("type", "string");
        w.WriteStartArray("enum");
        foreach (string op in Operations) w.WriteStringValue(op);
        w.WriteEndArray();
        w.WriteEndObject();
        foreach (string k in new[] { "id","state","computed","collection","field","text","containsText" }) Field(k, "string");
        Field("visibleNumber","number");
        Field("shapeId","string");
        Field("event","string");
        Field("x","number");
        Field("y","number");
        foreach (string k in new[] { "width","height","from","to","offset","ms","count","index" }) Field(k, "integer");
        foreach (string k in new[] { "visible","enabled","trimmed","changed" }) Field(k, "boolean");
        w.WriteStartObject("value");
        w.WriteStartArray("type");
        foreach (string type in new[] { "boolean", "string", "number" }) w.WriteStringValue(type);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    // No fixture was supplied for an empty envelope. An explicit empty collection
    // still matters, since it replaces seeded records with the requested empty list.
    internal static string? EffectiveSample(string? raw, DeskBox.Models.CustomWidgetManifest? manifest=null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Length > 512 * 1024) throw new ArgumentException("Preview sample too large.");
        using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowTrailingCommas=true, CommentHandling=JsonCommentHandling.Skip });
        var root = doc.RootElement;
        if (root.ValueKind==JsonValueKind.Object && root.EnumerateObject().All(part =>
            part.Value.ValueKind==JsonValueKind.Object && (part.Name switch
            {
                "state" => !part.Value.EnumerateObject().Any(),
                "collections" => part.Value.EnumerateObject().All(collection =>
                    manifest is not null && !manifest.Collections.ContainsKey(collection.Name) &&
                    collection.Value.ValueKind==JsonValueKind.Array && collection.Value.GetArrayLength()==0),
                _ => false
            }))) return null;
        return raw;
    }

    internal static WidgetPreviewPlan Parse(JsonElement root, string? sample = null)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected preview options.");
        string theme = String(root, "theme") ?? "light";
        if (theme is not ("light" or "dark")) throw new ArgumentException("theme must be light or dark.");
        if (root.TryGetProperty("sampleData", out var data))
        {
            if (data.ValueKind != JsonValueKind.Object) throw new ArgumentException("sampleData must be an object.");
            sample = data.GetRawText();
        }
        if (sample?.Length > 512 * 1024) throw new ArgumentException("Preview sample too large.");
        var steps = new List<PreviewStep>();
        if (root.TryGetProperty("steps", out var raw))
        {
            if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() > StepLimit)
                throw new ArgumentException("Expected an array of at most 24 steps.");
            foreach (var step in raw.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object || step.GetRawText().Length > 8192)
                    throw new ArgumentException("Malformed or oversized step.");
                string op = String(step, "op") ?? "";
                if (!Operations.Contains(op)) throw new ArgumentException("Unknown preview operation.");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in step.EnumerateObject())
                {
                    if (!keys.Add(prop.Name) || !PreviewStep.Accepts(op, prop.Name))
                        throw new ArgumentException($"Unexpected field '{prop.Name}' on {op}.");
                }
                string? id = String(step, "id")?.TrimStart('#');
                if (op is not ("assert" or "resize" or "advance_time" or "reload" or "dismiss") && string.IsNullOrWhiteSpace(id))
                    throw new ArgumentException($"Missing target id for {op}.");
                if (op == "assert")
                {
                    if (keys.Contains("changed") && (!keys.SetEquals(["op","id","changed"]) || !Bool(step,"changed")))
                        throw new ArgumentException("Use changed:true with only the target ID.");
                    int targets = new[] { "id", "state", "collection", "computed" }.Count(keys.Contains);
                    bool nodeAssertion = !string.IsNullOrWhiteSpace(id) && keys.Overlaps(["text","visible","enabled","trimmed","changed","visibleNumber","containsText"]) &&
                        !keys.Overlaps(["index","field","count","value"]);
                    bool countAssertion = keys.SetEquals(["op","collection","count"]);
                    bool rowAssertion = keys.SetEquals(["op","collection","index","field","value"]);
                    bool valueAssertion = keys.SetEquals(["op","state","value"]) || keys.SetEquals(["op","computed","value"]);
                    if (targets != 1 || !(nodeAssertion || countAssertion || rowAssertion || valueAssertion))
                        throw new ArgumentException("An assertion needs exactly one target and its expected value.");
                }
                if (op == "adjust" && (!keys.Contains("x") || !keys.Contains("y")))
                    throw new ArgumentException("A paired control needs normalized x and y.");
                if (op == "canvas")
                {
                    bool item = String(step, "event") switch
                    {
                        "item" => true,
                        "down" or "move" or "up" or "click" => false,
                        _ => throw new ArgumentException("Canvas event must be down, move, up, click or item.")
                    };
                    if (item != keys.Contains("shapeId") || item && string.IsNullOrWhiteSpace(String(step, "shapeId")) ||
                        keys.Contains("x") != keys.Contains("y") || !item && !keys.Contains("x"))
                        throw new ArgumentException("Use a shapeId for item or normalized x and y for pointer events.");
                }
                if (op == "click" && keys.Contains("index") != keys.Contains("collection"))
                    throw new ArgumentException("A row click needs both collection and index.");
                if (op is "table_edit" or "table_add" && (!keys.Contains("field") || !keys.Contains("value") ||
                    (op == "table_edit" && !keys.Contains("index"))))
                    throw new ArgumentException("Table actions need field and value. Editing also needs index.");
                if (op is "input" or "select" && !keys.Contains("value"))
                    throw new ArgumentException("A value is required.");
                if (op == "resize" && !keys.Overlaps(["width","height"]))
                    throw new ArgumentException("Resize requires width or height.");
                foreach (string k in keys)
                {
                    switch (k)
                    {
                        case "x" or "y":
                            if (step.GetProperty(k).ValueKind != JsonValueKind.Number ||
                                !step.GetProperty(k).TryGetDouble(out double coord) || !double.IsFinite(coord) || coord is < 0 or > 1)
                                throw new ArgumentException("Normalized coordinates must be in [0,1].");
                            break;
                        case "width": Int(step,k,200,1200); break;
                        case "height": Int(step,k,80,1200); break;
                        case "text": String(step,k,true); break;
                        case "containsText": String(step,k); break;
                        case "visibleNumber":
                            if (step.GetProperty(k).ValueKind!=JsonValueKind.Number || !step.GetProperty(k).TryGetDecimal(out _))
                                throw new ArgumentException("visibleNumber must be a decimal.");
                            break;
                        case "computed" or "state" or "collection" or "field": String(step,k); break;
                        case "count" or "index" or "to" or "from" or "offset" or "ms": Int(step,k,0,86400000); break;
                        case "enabled" or "visible" or "trimmed" or "changed": Bool(step,k); break;
                        case "value":
                            if (op == "toggle") Bool(step,k);
                            else if (step.GetProperty(k).ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number or JsonValueKind.String))
                                throw new ArgumentException("Step value must be scalar.");
                            break;
                    }
                }
                if ((op == "advance_time" && !keys.Contains("ms")) || (op == "scroll" && !keys.Contains("offset")) ||
                    (op == "drag" && (!keys.Contains("from") || !keys.Contains("to"))))
                    throw new ArgumentException($"Missing parameter for {op}.");
                steps.Add(new(op, id, step.Clone()));
            }
        }
        string? request=String(root,"request");
        if (request?.Length>6000) throw new ArgumentException("Request too long.");
        JsonObject? edit=null;
        if (root.TryGetProperty("editor",out var editor))
        {
            if (editor.ValueKind!=JsonValueKind.Object || editor.GetRawText().Length>16000 || Bool(root,"designs"))
                throw new ArgumentException("Use a single editor object without designs.");
            edit=JsonNode.Parse(editor.GetRawText())!.AsObject();
        }
        return new(Int(root,"width",200,1200), Int(root,"height",80,1200), theme, sample, steps,
            Bool(root,"repair"), String(root,"focusId")?.TrimStart('#'), String(root,"revision"), Bool(root,"reviewMatrix"), Bool(root,"refine")) { Editor=edit, Goal=request is null?null:WidgetCreationIntent.Read(request), AutoTest=request is not null || Bool(root,"autoTest"), Designs=Bool(root,"designs") };
    }

    internal static string? String(JsonElement obj, string name, bool empty = false)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String || !empty && string.IsNullOrWhiteSpace(value.GetString()))
            throw new ArgumentException($"Invalid {name}.");
        return value.GetString();
    }

    internal static int Int(JsonElement obj, string name, int min, int max)
    {
        if (!obj.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number < min || number > max)
            throw new ArgumentException($"{name} must be {min}..{max}.");
        return number;
    }

    internal static bool Bool(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"Invalid boolean {name}.");
        return value.GetBoolean();
    }
}

internal sealed record PreviewStep(string Op, string? Id, JsonElement Args)
{
    internal bool BindingOnly { get; init; }
    internal bool NumericEcho { get; init; }
    internal static bool Accepts(string op, string key) => key == "op" || (op switch
    {
        "resize" => key is "width" or "height",
        "advance_time" => key == "ms",
        "reload" or "dismiss" => false,
        "adjust" => key is "id" or "x" or "y",
        "canvas" => key is "id" or "event" or "shapeId" or "x" or "y",
        "click" => key is "id" or "collection" or "index",
        "drag" => key is "id" or "from" or "to",
        "table_add" => key is "id" or "field" or "value",
        "table_edit" => key is "id" or "field" or "value" or "index",
        "scroll" => key is "id" or "offset",
        "assert" => key is "id" or "state" or "collection" or "computed" or "text" or "containsText" or "visibleNumber" or "value" or "visible" or "enabled" or "trimmed" or "changed" or "count" or "index" or "field",
        "input" or "select" or "toggle" => key is "id" or "value",
        _ => key == "id"
    });

    internal string Value => Scalar(Args.GetProperty("value"));
    internal static string Scalar(JsonElement el) => el.ValueKind == JsonValueKind.String ? el.GetString()! : el.GetRawText();
}
