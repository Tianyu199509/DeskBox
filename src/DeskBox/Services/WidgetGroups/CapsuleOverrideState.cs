using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

// A group reset clears the group and its members. Include group-only settings
// even before the next normalization propagates them to member metadata.
internal readonly record struct CapsuleOverrideState(
    WidgetConfig Widget, WidgetCollapseBehavior Behavior, string? DirectionLabelKey, double? Width, bool HasPlacement)
{
    internal static IEnumerable<CapsuleOverrideState> Enumerate(AppSettings settings)
    {
        var layout = settings.WidgetLayout;
        Dictionary<string, WidgetGroupConfig>? groups = null;
        if (layout.WidgetGroups.Count != 0)
        {
            groups = new(StringComparer.Ordinal);
            foreach (var group in layout.WidgetGroups)
                foreach (var id in group.MemberIds)
                    groups.TryAdd(id, group);
        }

        foreach (var widget in layout.Widgets)
        {
            var group = groups?.GetValueOrDefault(widget.Id);
            var behavior = WidgetCollapseBehaviorNames.GetOverride(widget);
            if (group is not null && behavior == WidgetCollapseBehavior.System)
                behavior = WidgetCollapseBehaviorNames.Normalize(
                    group.CollapseBehavior, WidgetCollapseBehavior.System, allowSystem: true);

            string? direction = WidgetCompactExpansionDirectionPolicy.GetOverride(widget)
                ?? WidgetCompactExpansionDirectionPolicy.NormalizeOverride(group?.CompactExpansionDirection);
            double? width = widget.CompactWidth ?? group?.CompactWidth;
            bool positioned = widget.CompactPlacement is not null || group?.CompactPlacement is not null;
            if (behavior == WidgetCollapseBehavior.System && direction is null && width is null && !positioned)
                continue;

            string? label = direction switch
            {
                CapsuleOptionKinds.ExpansionDirectionUp => "Settings.Capsule.ExpansionDirection.Up",
                CapsuleOptionKinds.ExpansionDirectionDown => "Settings.Capsule.ExpansionDirection.Down",
                CapsuleOptionKinds.ExpansionDirectionAuto => "Settings.Capsule.ExpansionDirection.Auto",
                _ => null
            };
            yield return new(widget, behavior, label, width, positioned);
        }
    }
}
