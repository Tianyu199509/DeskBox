using System.Text.Json.Nodes;

namespace DeskBox.Services;

internal static class StudioManualEditPolicy
{
    // Structure is still editable from the preview or the layout tree.
    internal static bool IsContent(string type) => type is not
        ("Stack" or "Grid" or "Wrap" or "Card" or "Canvas" or "Spacer" or "Divider" or "Border" or "Scroll");

    internal static readonly string[] CommonComponents = ["Text", "Button", "Card", "Table", "List", "Input"];

    internal static bool IsCommonField(string type, string key) => type switch
    {
        "Text" => key is "text" or "fontSize" or "color",
        "Button" => key is "text" or "variant",
        "IconButton" => key == "icon",
        "Stack" => key is "orientation" or "spacing",
        "Card" => key is "tone" or "padding",
        "Grid" or "Wrap" => key == "padding",
        "Badge" => key is "text" or "tone",
        "Input" or "TextArea" => key == "placeholder",
        "Toggle" or "CheckBox" => key == "text",
        _ => false
    };

    internal static bool HasBindingEditor(string type) => type is
        "Table" or "List" or "ItemsGrid" or "Input" or "TextArea" or "NumberBox" or "Slider" or
        "Toggle" or "CheckBox" or "Select" or "Segmented" or "Text" or "Badge" or "Button" or
        "IconButton" or "ProgressBar" or "ProgressRing" or "ProgressRow";

    internal static bool CanTry(JsonObject elements) => elements.Any(pair => pair.Value is JsonObject node &&
        (node["type"]?.ToString() is "Input" or "TextArea" or "NumberBox" or "Slider" or "Toggle" or "CheckBox" or
            "Select" or "Segmented" or "Tabs" or "Expander" or "DatePicker" or "TimePicker" or "ComboBox" or
            "Table" or "List" or "Calendar" ||
         node.Any(field => field.Key.StartsWith("on", StringComparison.Ordinal) && field.Key.Length > 2 &&
             char.IsUpper(field.Key[2]) && field.Value is not null)));

    internal static bool IsDynamic(JsonObject node, string key) =>
        WidgetVisualEdit.Bound(node, key) ||
        node[WidgetVisualEdit.ActualKey(node, key)]?.ToString().StartsWith("@i18n:", StringComparison.OrdinalIgnoreCase) == true ||
        (key == "text" && node["text"] is null && node["type"]?.ToString() is "Text" or "Badge" &&
            (node["bind"] is not null || node["spans"] is not null));
}
