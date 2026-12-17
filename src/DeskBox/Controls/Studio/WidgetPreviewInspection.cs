using System.Text.Json.Nodes;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DeskBox.Controls.Studio;

internal sealed record PreviewFinding(string Code, string? Id, string? Parent, string Hint, bool Blocking = false)
{
    internal JsonObject ToJson() => new()
    {
        ["code"] = Code, ["id"] = Id, ["parentId"] = Parent, ["hint"] = Hint, ["blocking"] = Blocking
    };
}

internal sealed record PreviewNode(string Id, string Type, string? ParentId, Rect Bounds, Rect VisibleBounds,
    bool Visible, bool Enabled, bool HitTest, bool Trimmed, string Text, bool InScroll, bool Clipped, double ScrollRange)
{
    internal string? CoveredBy { get; init; }
    internal int? Drawing { get; init; }
    internal WidgetComponentOrigin? Source { get; init; }
    internal JsonObject ToJson() => new()
    {
        ["componentSource"] = Source is null ? null : new JsonObject
        {
            ["instanceId"] = Source.InstanceId, ["definition"] = Source.Definition, ["part"] = Source.Part
        },
        ["coveredBy"] = CoveredBy, ["id"] = Id, ["type"] = Type, ["parentId"] = ParentId,
        ["x"] = Math.Round(Bounds.X, 1), ["y"] = Math.Round(Bounds.Y, 1),
        ["width"] = Math.Round(Bounds.Width, 1), ["height"] = Math.Round(Bounds.Height, 1),
        ["visibleWidth"] = Math.Round(VisibleBounds.Width, 1), ["visibleHeight"] = Math.Round(VisibleBounds.Height, 1),
        ["visible"] = Visible, ["enabled"] = Enabled, ["hitTestVisible"] = HitTest,
        ["clipped"] = Clipped, ["trimmed"] = Trimmed, ["inScroll"] = InScroll, ["scrollRange"] = Math.Round(ScrollRange, 1)
    };
}

/// <summary>Value-only snapshots. No reference to a XAML tree or widget data survives a measurement.</summary>
internal sealed class WidgetPreviewInspection
{
    internal Dictionary<string, PreviewNode> Nodes { get; } = new(StringComparer.Ordinal);
    internal List<PreviewFinding> Issues { get; } = [];
    internal WidgetVisualReview Visual { get; } = new();
    internal bool Incomplete { get; private set; }
    internal bool Measured { get; private set; }
    internal double Width { get; private set; }
    internal double Height { get; private set; }

    internal JsonArray Findings(int limit = 24)
    {
        var result = new JsonArray();
        foreach (var f in Issues.OrderByDescending(x => x.Blocking).Take(limit)) result.Add((JsonNode)f.ToJson());
        return result;
    }

    internal JsonArray Tree(string? focus)
    {
        var result = new JsonArray();
        Nodes.TryGetValue(focus ?? "", out var target);
        foreach (var node in Nodes.Values.Where(n => focus is null || n.Id == focus ||
            n.ParentId == focus || n.Id == target?.ParentId).OrderByDescending(n => n.Id == focus).Take(96))
            result.Add((JsonNode)node.ToJson());
        return result;
    }

    internal static WidgetPreviewInspection Read(FrameworkElement root, CustomWidgetNativeRenderer renderer,
        CustomWidgetManifest manifest, string culture, bool visualOnly = false)
    {
        var report = new WidgetPreviewInspection { Width = root.ActualWidth, Height = root.ActualHeight };
        if (!root.IsLoaded || root.XamlRoot is null || report.Width < 1 || report.Height < 1) return report;
        var byElement = renderer.SnapshotElementIdsByElement();
        var nodes = manifest.EnumerateAllNodes().Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .DistinctBy(n => n.Id).ToDictionary(n => n.Id!, StringComparer.Ordinal);
        int visited = 0;
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var labels = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var trimmed = new HashSet<string>(StringComparer.Ordinal);
        var elements = new List<(FrameworkElement Element, string Id, string? Parent)>();
        void Walk(DependencyObject current, string? owner, int depth)
        {
            if (depth > 96 || ++visited > 6000) { report.Incomplete = true; return; }
            if (current is FrameworkElement fe && byElement.TryGetValue(fe, out string? key))
            {
                elements.Add((fe, key, owner));
                owner = key;
            }
            if (current is UIElement { Visibility: Visibility.Collapsed }) return;
            if (current is TextBlock tb && owner is not null && tb.ActualHeight > 0)
            {
                if (tb.IsTextTrimmed) trimmed.Add(owner);
                string text = tb.Text ?? "";
                if (text.Length > 0 && texts.TryAdd(owner, text)) labels[owner] = tb;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(current) && visited <= 6000; i++)
                Walk(VisualTreeHelper.GetChild(current, i), owner, depth + 1);
        }
        Walk(root, null, 0);
        report.Measured = elements.Count > 0;
        if (elements.Count > 256) report.Incomplete = true;
        foreach (var (element, id, parent) in elements.Take(256))
        {
            if (!nodes.TryGetValue(id, out var spec)) continue;
            try
            {
                Rect box = Relative(element, root);
                Rect viewport = new(0, 0, root.ActualWidth, root.ActualHeight);
                bool drawn = true, hit = true, enabled = true, inScroll = false;
                for (DependencyObject? cur = element; cur is UIElement ui; cur = VisualTreeHelper.GetParent(cur))
                {
                    drawn &= ui.Visibility == Visibility.Visible && ui.Opacity > 0.01;
                    hit &= ui.IsHitTestVisible;
                    if (ui is Control control) enabled &= control.IsEnabled;
                    if (cur == root) break;
                    if (cur != element && cur is ScrollViewer scroll)
                    {
                        inScroll |= scroll.ScrollableHeight > 0 || scroll.ScrollableWidth > 0;
                        viewport = Intersection(viewport, Relative(scroll, root));
                    }
                    if (cur is FrameworkElement clipOwner && ui.Clip is RectangleGeometry clip)
                        viewport = Intersection(viewport, clipOwner.TransformToVisual(root).TransformBounds(clip.Rect));
                }
                Rect visible = drawn ? Intersection(viewport, box) : default;
                bool shown = visible.Width > 0.5 && visible.Height > 0.5;
                bool clipped = drawn && (visible.Width + 2 < box.Width || visible.Height + 2 < box.Height);
                var node = new PreviewNode(id, spec.Type, parent, box, visible, shown, enabled, hit,
                    trimmed.Contains(id), texts.GetValueOrDefault(id, ""), inScroll, clipped,
                    element is ScrollViewer sv ? sv.ScrollableHeight : 0);
                bool action = spec.OnClick.Count > 0 || spec.OnSubmit.Count > 0 || spec.OnPointerDown.Count>0 ||
                    spec.OnPointerUp.Count>0 || spec.OnPointerMove.Count>0 || spec.OnItemClick.Count>0 ||
                    spec.Type is "XYPad" or "RangeSlider" or "NumberBox" or "Slider" or "TextArea" or "DatePicker" or "TimePicker" ||
                    spec.Type is "Button" or "IconButton" or "CheckBox" or "Toggle" or "Input" or "Select";
                if (!visualOnly && action && shown && enabled && hit && !clipped &&
                    FindCoveringElement(element, root, byElement) is { } cover)
                {
                    node = node with { CoveredBy = cover };
                    report.Issues.Add(new("layout.center_covered", id, parent,
                        $"Center hit belongs to #{cover}. Keep both actions reachable. Put overlapping controls in separate rows or move the overlay."));
                }
                if (manifest.ComponentOrigins?.GetValueOrDefault(id) is { } origin) node = node with { Source = origin };
                report.Nodes[id] = node;
                report.Visual.Observe(node, spec, labels.GetValueOrDefault(id), root);
                if (clipped && !inScroll)
                    report.Issues.Add(new("layout.clipped", id, parent, "Check fixed sizes and the parent's available width. Reflow horizontal content.", action));
                if (node.Trimmed && shown)
                    report.Issues.Add(new("layout.trimmed", id, parent, "Check maxLines and wrapText. Prefer more room over smaller type."));
                if (drawn && action && !inScroll && (box.Width < 1 || box.Height < 1))
                    report.Issues.Add(new("layout.zero_size", id, parent, "Check parent tracks and available space.", true));
                if (shown && action && !hit)
                    report.Issues.Add(new("layout.hit_test_disabled", id, parent, "Inspect ancestors and interaction state."));
            }
            catch (Exception) { report.Incomplete = true; }
        }

        WidgetKeypadLayout.Measure(manifest,report);
        report.Visual.Evaluate(nodes, report.Height);
        if (visualOnly) return report;

        // The Studio geometry probe already distinguishes text ancestors and scrollable viewports.
        var boxes = StudioPreviewGeometryProbe.CollectTextBoxes(root, byElement);
        foreach (var finding in StudioPreviewGeometryProbe.AnalyzeTextGeometry(boxes, report.Width, report.Height, culture))
        {
            string? id = finding.Path?.StartsWith("$.elements.", StringComparison.Ordinal) == true ? finding.Path[11..] : null;
            report.Issues.Add(new(finding.Code, id, report.Nodes.GetValueOrDefault(id ?? "")?.ParentId,
                finding.Code == StudioPreviewGeometryProbe.RenderOverlapCode
                    ? "Text overlaps. Inspect grid tracks, spans and wrapping." : "Check text bounds and container padding."));
        }
        return report;
    }

    private static string? FindCoveringElement(FrameworkElement target, FrameworkElement root,
        IReadOnlyDictionary<FrameworkElement, string> map)
    {
        // Only attribute occlusion when the hit stack contains both the target and an unrelated foreground node.
        var center = target.TransformToVisual(null).TransformPoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
        string? other = null;
        foreach (UIElement hit in VisualTreeHelper.FindElementsInHostCoordinates(center, root))
        {
            string? owner = null;
            for (DependencyObject? cursor = hit; cursor is not null && cursor != root; cursor = VisualTreeHelper.GetParent(cursor))
            {
                if (cursor == target) return other;
                if (owner is null && cursor is FrameworkElement fe && map.TryGetValue(fe, out var id))
                    owner = id;
            }
            if (other is null && owner is not null)
            {
                bool ancestor = false;
                for (var parent = VisualTreeHelper.GetParent(target); parent != null && parent != root; parent = VisualTreeHelper.GetParent(parent))
                    if (parent is FrameworkElement f && map.GetValueOrDefault(f) == owner) { ancestor = true; break; }
                if (!ancestor) other = owner;
            }
        }
        return null;
    }

    private static Rect Relative(FrameworkElement element, FrameworkElement root) =>
        element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    internal static Rect Intersection(Rect a, Rect b)
    {
        double x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        return new Rect(x, y, Math.Max(0, Math.Min(a.Right, b.Right) - x), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - y));
    }

    internal static ScrollViewer? FindScroll(DependencyObject? root, int depth = 0)
    {
        if (root is null or ScrollViewer || depth > 10) return root as ScrollViewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i), depth + 1) is { } found) return found;
        return null;
    }
}
