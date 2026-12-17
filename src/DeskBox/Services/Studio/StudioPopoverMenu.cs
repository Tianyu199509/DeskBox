using DeskBox.Models;
using DeskBox.Services.Studio;

namespace DeskBox.Services;

/// <summary>Popover IDs route commands. Only user-facing labels belong in preview chrome.</summary>
internal static class StudioPopoverMenu
{
    internal sealed record Entry(string Id, string Title, string MenuText, string ButtonText);

    internal static IReadOnlyList<Entry> Build(CustomWidgetManifest manifest, CustomWidgetEvaluationContext context,
        Func<int, string> numbered, Func<string, string> active)
    {
        context = context.WithAllowSecrets(false);
        Dictionary<string, string>? triggers = null;
        var entries = new List<Entry>(manifest.Popovers.Count);
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pop in manifest.Popovers)
        {
            string id = (string.IsNullOrWhiteSpace(pop.PopoverId) ? pop.Id : pop.PopoverId)?.Trim() ?? "";
            if (id.Length == 0) continue;
            string? title = Read(pop.Title, id, context) ?? Heading(pop, id, context);
            if (title is null)
            {
                triggers ??= FindTriggers(manifest, context);
                title = triggers.GetValueOrDefault(id);
            }

            string full = title ?? numbered(entries.Count + 1);
            string shortText = StudioManifestInspector.TruncateTextElements(full, 24);
            string suffix = "";
            for (int n = 2; !labels.Add(shortText + suffix); n++)
                suffix = $" · {n}";
            entries.Add(new Entry(id, full + suffix, shortText + suffix,
                title is null ? full + suffix : active(full + suffix)));
        }
        return entries;
    }

    // Follow only the leading layout, never field contents, rows or item templates.
    private static string? Heading(CustomWidgetNodeSpec pop, string id, CustomWidgetEvaluationContext context)
    {
        var container = pop;
        while (true)
        {
            var node = container.Children.FirstOrDefault(child =>
                child.Type is not ("Icon" or "Image" or "Spacer" or "Divider") &&
                CustomWidgetExpressionEvaluator.EvaluateCondition(child.When, context));
            if (node is null) return null;
            if (node.Type == "Text") return Read(node.Text, id, context, inferred: true);
            if (node.Children.Count == 0) return null;
            if (Read(node.Title, id, context, inferred: true) is { } title) return title;
            container = node;
        }
    }

    private static Dictionary<string, string> FindTriggers(CustomWidgetManifest manifest, CustomWidgetEvaluationContext context)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in manifest.EnumerateAllNodes())
        {
            if (node.Type is not ("Button" or "IconButton" or "ToggleButton" or "MenuItem" or "HyperlinkButton")) continue;
            void Remember(string? target)
            {
                if (string.IsNullOrWhiteSpace(target) || names.ContainsKey(target)) return;
                string? label = Read(node.Text, target, context, inferred: true) ??
                    Read(node.Title, target, context, inferred: true) ?? Read(node.Tooltip, target, context, inferred: true);
                if (label is not null) names.TryAdd(target.Trim(), label);
            }
            Remember(node.Popover);
            foreach (var action in CustomWidgetNodeSpec.ExpandActionList(node.OnClick))
                if (action.Type is "popover.open" or "popover.toggle")
                    Remember(action.PopoverId ?? action.TargetId ?? action.Key ?? action.Value);
        }
        return names;
    }

    private static string? Read(string? template, string id, CustomWidgetEvaluationContext context, bool inferred = false)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        // An inferred label is stable even when the edited record or selection changes.
        // Keep translated strings, but do not echo record/state values in navigation.
        if (inferred)
        {
            int start = 0;
            while ((start = template.IndexOf("${", start, StringComparison.Ordinal)) >= 0)
            {
                var expr = template.AsSpan(start + 2).TrimStart();
                if (!expr.StartsWith("$i18n.") && !expr.StartsWith("i18n."))
                {
                    template = template[..start].TrimEnd(' ', '·', '|', ':', '：', '-', '–', '—', '(', '（', '/');
                    break;
                }
                start += 2;
            }
            if (template.StartsWith('$') && !template.StartsWith("$i18n.", StringComparison.Ordinal) &&
                !template.StartsWith("${", StringComparison.Ordinal)) return null;
        }
        string value = CustomWidgetExpressionEvaluator.Interpolate(template, context);
        if (string.IsNullOrWhiteSpace(value) || value.Contains("${", StringComparison.Ordinal)) return null;
        string label = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return label.Equals(id, StringComparison.OrdinalIgnoreCase) || label.StartsWith('$') ? null : label;
    }
}
