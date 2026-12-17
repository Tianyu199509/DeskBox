using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Measure the initial local illustration. Only fresh Studio drafts may adopt a correction.</summary>
internal static class StudioCanvasLayout
{
    private static bool Viewport(string? viewBox, out double width, out double height)
    {
        width = height = 0;
        var parts = viewBox?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        return parts is ["0", "0", var w, var h] &&
            double.TryParse(w, CultureInfo.InvariantCulture, out width) && width is > 0 and <= 10000 &&
            double.TryParse(h, CultureInfo.InvariantCulture, out height) && height is > 0 and <= 10000;
    }

    internal static Dictionary<string, string>? Measure(CustomWidgetManifest manifest, IReadOnlyDictionary<string, JsonElement> computed)
    {
        Dictionary<string, string>? corrections = null;
        foreach (var node in manifest.EnumerateAllNodes())
        {
            if (node.Type != "Canvas" || string.IsNullOrEmpty(node.Id) || node.Stretch is not (null or "fill" or "uniform") ||
                !Viewport(node.ViewBox, out double w, out double h) || node.ElementsSource is not { } source ||
                !source.StartsWith("${$computed.", StringComparison.Ordinal) || !source.EndsWith('}') ||
                !computed.TryGetValue(source["${$computed.".Length..^1], out var shapes) ||
                shapes.ValueKind != JsonValueKind.Array || shapes.GetArrayLength() is < 12 or > 512) continue;

            // An isolated offscreen detail may be intentional. Look for many repeated complete
            // cells outside both the existing area and its ordinary rounding tolerance.
            int outside = 0;
            var clippedCells = new Dictionary<(double W, double H), HashSet<(double X, double Y)>>();
            double right = w, bottom = h;
            foreach (var rect in shapes.EnumerateArray())
            {
                if (rect.ValueKind != JsonValueKind.Object ||
                    (!rect.TryGetProperty("type", out var kind) && !rect.TryGetProperty("kind",out kind)) || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("rect"u8) ||
                    !Number(rect, "x", out double x) || !Number(rect, "y", out double y) ||
                    !Number(rect, "width", out double rw) || !Number(rect, "height", out double rh) ||
                    rw <= 0 || rh <= 0 || x < 0 || y < 0 || x + rw > w * 8 || y + rh > h * 8) continue;
                if (x > w + 1 || y > h + 1) outside++;
                else if (rw<=w/3 && rh<=h/3 && (x+rw>w+2 || y+rh>h+2))
                {
                    // Check repeated edge cells even when all origins are inside the viewport.
                    var key=(rw,rh);
                    if (!clippedCells.TryGetValue(key,out var cells)) clippedCells[key]=cells=[];
                    cells.Add((x,y));
                }
                right = Math.Max(right, x + rw);
                bottom = Math.Max(bottom, y + rh);
            }
            if (outside < Math.Max(4, shapes.GetArrayLength() / 10) &&
                !clippedCells.Values.Any(cells=>cells.Count>=4)) continue;
            (corrections ??= new(StringComparer.Ordinal))[node.Id] =
                FormattableString.Invariant($"0 0 {Math.Ceiling(right + 2)} {Math.Ceiling(bottom + 2)}");
        }
        return corrections;

        static bool Number(JsonElement data, string key, out double value)
        {
            value = 0;
            return data.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number &&
                   item.TryGetDouble(out value) && double.IsFinite(value);
        }
    }

    internal static string? Fit(string raw, IReadOnlyDictionary<string, string>? bounds)
    {
        if ((!raw.Contains("Canvas", StringComparison.Ordinal) &&
             !raw.Contains("ZStack", StringComparison.Ordinal) &&
             !raw.Contains("horizontal", StringComparison.Ordinal)) ||
            StudioWorkspaceEngine.ParsePermissiveJsonNode(raw) is not JsonObject root ||
            root["elements"] is not JsonObject nodes) return null;
        bool changed = false;
        if (bounds is not null)
        {
            foreach (var (id, viewBox) in bounds)
            {
                if (nodes[id] is not JsonObject canvas || canvas["type"]?.ToString() != "Canvas") continue;
                canvas["viewBox"] = viewBox;
                changed = true;
            }
        }

        // A horizontal Stack measures its children with unlimited width. Constrain sibling
        // illustrations to equal tracks only when their intrinsic widths exceed the whole widget.
        if (root["defaultSize"] is not JsonObject size ||
            !double.TryParse(size["width"]?.ToString(), CultureInfo.InvariantCulture, out double width) ||
            !double.IsFinite(width) || width <= 0) width = double.PositiveInfinity;
        // A viewBox already describes the drawing coordinates. Near the full window width,
        // allow uniform downscaling within the actual content area (including host insets).
        foreach (var canvas in nodes.Select(p => p.Value).OfType<JsonObject>())
        {
            if (canvas["type"]?.ToString() != "Canvas" || canvas["stretch"] is not null ||
                canvas["maxWidth"] is not null || canvas["minWidth"] is not null ||
                !Viewport(canvas["viewBox"]?.ToString(), out _, out _) ||
                !double.TryParse(canvas["width"]?.ToString(), CultureInfo.InvariantCulture, out double fixedWidth) ||
                !double.IsFinite(fixedWidth) || fixedWidth < width - 40 || fixedWidth > width) continue;
            canvas.Remove("width");
            canvas["maxWidth"] = fixedWidth;
            changed = true;
        }
        var owners = new HashSet<string>(StringComparer.Ordinal);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parent in nodes.Select(pair => pair.Value).OfType<JsonObject>())
            foreach (var (_, _, child) in StudioElementGraph.EnumerateDirectRefs(parent))
                if (!owners.Add(child)) shared.Add(child);
        // Dynamic artwork, photos and videos may have completely different colors from the
        // system theme. A caption needs its own local contrast surface in both themes.
        static bool NeedsSurface(JsonObject text) => text["textColor"] is null &&
            text["color"]?.ToString() is null or "" or "primary" or "secondary" or "muted" or "default";
        foreach (var layer in nodes.Select(p => p.Value).OfType<JsonObject>())
        {
            if (layer["type"]?.ToString() != "ZStack" || layer["children"] is not JsonArray stack) continue;
            bool hasMedia = false;
            foreach (var child in stack)
            {
                if (child?.ToString() is not { } id || nodes[id] is not JsonObject overlay) continue;
                string? type = overlay["type"]?.ToString();
                if (type is "Canvas" or "Image" or "MediaPlayer") { hasMedia = true; continue; }
                if (!hasMedia || shared.Contains(id) || overlay["background"] is not null ||
                    overlay["onClick"] is not null || overlay["height"] is not null || !NeedsSurface(overlay))
                    continue;
                bool labels = type == "Stack" && (overlay["orientation"] ?? overlay["direction"])?.ToString() != "horizontal" &&
                    overlay["children"] is JsonArray { Count: > 0 } children &&
                    children.All(c => c?.ToString() is { } label && nodes[label] is JsonObject n &&
                        n["type"]?.ToString() is "Text" or "Icon" && n["background"] is null && n["onClick"] is null) &&
                    children.Any(c => nodes[c!.ToString()] is JsonObject text && text["type"]?.ToString()=="Text" && NeedsSurface(text));
                if (type != "Text" && !labels) continue;
                overlay["type"] = "Caption";
                if (overlay["verticalAlignment"] is null && overlay["verticalAlign"]?.ToString() is { } v)
                    overlay["verticalAlignment"] = v switch { "end" => "bottom", "start" => "top", _ => v };
                changed = true;
            }
        }
        foreach (var row in nodes.Select(p => p.Value).OfType<JsonObject>())
        {
            if (row["type"]?.ToString() != "Stack" || (row["orientation"] ?? row["direction"])?.ToString() != "horizontal" ||
                row["children"] is not JsonArray { Count: >= 2 and <= 6 } ids ||
                row["collapseBelow"] is not null || row["width"] is not null) continue;
            if (ids.Any(id => shared.Contains(id?.ToString() ?? ""))) continue;
            var panels = ids.Select(id => nodes[id?.ToString() ?? ""] as JsonObject).ToArray();
            if (panels.Any(panel => panel is null || panel["width"] is not null || panel["column"] is not null ||
                panel["row"] is not null || panel["minWidth"] is not null || panel["columnSpan"] is not null)) continue;
            static bool Field(JsonObject node) => node["type"]?.ToString() is "Input" or "TextArea" or "NumberBox" or
                "Slider" or "DatePicker" or "TimePicker" or "Select" or "AutoSuggestInput";
            bool FieldGroup(JsonObject group) =>
                group["type"]?.ToString() == "Stack" &&
                (group["orientation"] ?? group["direction"])?.ToString() != "horizontal" &&
                group["children"] is JsonArray { Count: >= 1 and <= 3 } parts &&
                parts.All(key => key?.ToString() is { } id && !shared.Contains(id) && nodes[id] is JsonObject n &&
                    n["width"] is null && n["minWidth"] is null && (Field(n) || n["type"]?.ToString() == "Text")) &&
                parts.Count(key => Field(nodes[key!.ToString()]!.AsObject())) == 1;
            if (panels.All(p => p!["flex"] is null) &&
                (panels.Any(p => Field(p!)) || panels.All(p => FieldGroup(p!))))
            {
                row["type"] = "AdaptiveRow";
                changed = true;
                continue;
            }
            double sum = 0;
            foreach (var panel in panels)
            {
                var graphic = panel;
                if (panel!["type"]?.ToString() is ("Stack" or "Card") && panel["children"] is JsonArray children)
                    graphic = children.Select(id => nodes[id?.ToString() ?? ""] as JsonObject)
                        .FirstOrDefault(n => n?["type"]?.ToString() == "Canvas");
                if (graphic?["type"]?.ToString() != "Canvas" || graphic["width"] is not null ||
                    !Viewport(graphic["viewBox"]?.ToString(), out var w, out var h) ||
                    !double.TryParse(graphic["height"]?.ToString(), CultureInfo.InvariantCulture, out var height) || !double.IsFinite(height) || height <= 0)
                { sum = 0; break; }
                sum += height * w / h;
            }
            if (sum <= width) continue;
            row["type"] = "Grid";
            row["columns"] = string.Join(",", Enumerable.Repeat("*", panels.Length));
            row["rows"] = "Auto";
            row["columnSpacing"] = (row["spacing"] ?? row["gap"])?.DeepClone() ?? JsonValue.Create(0);
            foreach (var key in new[] { "orientation", "direction", "spacing", "gap" }) row.Remove(key);
            for (int i = 0; i < panels.Length; i++) panels[i]!["column"] = i;
            changed = true;
        }
        return changed ? root.ToJsonString() : null;
    }
}
