using System.Globalization;
using System.Text.Json;

namespace DeskBox.Models;

public static partial class CustomWidgetManifestParser
{
    internal static string? NativeShape(string? type) => type?.ToLowerInvariant() switch
    {
        "rect" or "rectangle" => "rect",
        "circle" => "circle", "ellipse" => "ellipse", "line" => "line", "arc" => "arc",
        "path" => "path", "polygon" => "polygon", "polyline" => "polyline",
        _ => null
    };

    // Shape nodes lower to one native vector, retaining common bindings, accessibility,
    // hit testing and item context. Only the inner shape uses drawing coordinates.
    private static CustomWidgetNodeSpec AsVectorNode(JsonElement source, CustomWidgetNodeSpec node, string shape)
    {
        static string Format(double n) => n.ToString(CultureInfo.InvariantCulture);
        static double Dimension(double? value, double fallback) =>
            value is > 0 and <= 4096 ? value.Value : fallback;
        string? Field(string name) => TryGetScalarAsString(source, name);
        double size = Dimension(TryGetDouble(source, "size"), 24);
        double width = Dimension(node.Width, size), height = Dimension(node.Height, shape == "line" ? 2 : size);
        double strokeWidth = Math.Clamp(TryGetDouble(source, "strokeWidth") ?? 1.5, 0, Math.Min(width, height));
        string? stroke = Field("stroke");
        string? fill = Field("fill") ?? Field("color");
        if (shape is "line" or "polyline" or "arc")
        {
            stroke ??= fill ?? "accent";
            fill = Field("fill");
        }
        else if (stroke is null) fill ??= "accent";
        double inset = stroke is null ? 0 : strokeWidth / 2;
        double rx = width / 2 - inset, ry = height / 2 - inset;
        bool centered = shape is "circle" or "ellipse" or "arc";
        var element = new CustomWidgetCanvasElementSpec(
            Type: shape, Id: node.Id,
            X: centered ? Field("cx") ?? Format(width / 2) : Field("x1") ?? Format(inset),
            Y: centered ? Field("cy") ?? Format(height / 2) : Field("y1") ?? Format(shape == "line" ? height / 2 : inset),
            X2: Field("x2") ?? Format(width - inset), Y2: Field("y2") ?? Format(height / 2),
            Width: Format(rx * 2), Height: Format(ry * 2),
            Radius: Field("r") ?? Field("radius") ?? Format(Math.Min(rx, ry)),
            Rx: Field("rx") ?? (shape == "ellipse" ? Format(rx) : Field("cornerRadius")),
            Ry: Field("ry") ?? (shape == "ellipse" ? Format(ry) : null),
            Fill: fill, Stroke: stroke, StrokeWidth: strokeWidth,
            Data: Field("d") ?? Field("data") ?? Field("path"), Points: Field("points"),
            StartAngle: Field("startAngle"), EndAngle: Field("endAngle"), SweepAngle: Field("sweepAngle"),
            StrokeCap: Field("strokeCap"), RotationExpression: Field("rotation"),
            LinearGradient: node.LinearGradient, RadialGradient: node.RadialGradient);
        return node with
        {
            Type = "Canvas", ViewBox = node.ViewBox ?? $"0 0 {Format(width)} {Format(height)}",
            Width = width, Height = height, Elements = [element], ElementsSource = null,
            LinearGradient = null, RadialGradient = null, Background = null
        };
    }

    private static CustomWidgetNodeSpec AsAdaptiveRow(CustomWidgetNodeSpec row)
    {
        var children = row.Children.Select(child => child.Width is null && child.Flex is null &&
            child.Type is "Input" or "TextArea" or "NumberBox" or "Slider" or "RangeSlider" or "XYPad" or "AutoSuggestInput" or
                "Select" or "DatePicker" or "TimePicker" or "Canvas" or "Card" or "Stack" or "Grid"
                    ? child with { Flex = 1 } : child).ToArray();
        double threshold = children.Sum(child => child.Width ?? child.MinWidth ?? child.Type switch
        {
            "NumberBox" => 68, "Slider" or "RangeSlider" or "XYPad" or "TimePicker" => 136, "DatePicker" => 154,
            "Input" or "TextArea" or "AutoSuggestInput" => 100, "IconButton" => 36,
            "Text" => child.Text?.Length <= 2 ? 18 : 54, "Button" => 76, _ => 88
        }) + Math.Max(0, children.Length - 1) * Math.Max(0, row.Spacing);
        return row with
        {
            Type = "Stack", Orientation = "horizontal", Children = children,
            MeasureIntrinsicRow = true,
            CollapseBelow = Math.Max(row.CollapseBelow, Math.Clamp(threshold, 1, 4096))
        };
    }
}
