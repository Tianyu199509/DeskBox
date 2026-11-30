using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Pure policy helpers governing how widget groups inherit and clean up
/// collapse behaviors and compact capsule placements across merge, detach,
/// and dissolve transitions (#1374).
/// </summary>
internal static class WidgetGroupCompactStatePolicy
{
    /// <summary>
    /// Preserves the target widget's explicit collapse behavior override when
    /// forming a new group instead of resetting an Always-Expanded ("Expanded")
    /// standalone widget back to "System" (which silently opted the new group
    /// into global Click/Smart compact-expansion geometry).
    /// </summary>
    public static string ResolveInitialGroupCollapseBehavior(WidgetConfig target)
    {
        ArgumentNullException.ThrowIfNull(target);
        WidgetCollapseBehavior targetOverride = WidgetCollapseBehaviorNames.GetOverride(target);
        return WidgetCollapseBehaviorNames.ToSettingValue(targetOverride);
    }

    /// <summary>
    /// Clears dormant capsule coordinates copied from <paramref name="target"/>
    /// when the newly formed group's effective behavior is Always-Expanded.
    /// </summary>
    public static void ScrubCompactGeometryIfAlwaysExpanded(
        WidgetGroupConfig group,
        WidgetConfig target,
        string? globalCollapseBehavior)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(target);

        WidgetCollapseBehavior effective = WidgetCollapseBehaviorNames.Resolve(
            target,
            globalCollapseBehavior);
        if (effective == WidgetCollapseBehavior.Expanded)
        {
            group.IsCollapsed = false;
            group.CompactPlacement = null;
            group.CompactWidth = null;
        }
    }

    /// <summary>
    /// Overload that resolves the group's own <see cref="WidgetGroupConfig.CollapseBehavior"/>
    /// against <paramref name="globalCollapseBehavior"/> and clears dormant
    /// compact capsule geometry when Always-Expanded.
    /// </summary>
    public static bool ScrubCompactGeometryIfAlwaysExpanded(
        WidgetGroupConfig group,
        string? globalCollapseBehavior)
    {
        ArgumentNullException.ThrowIfNull(group);

        WidgetCollapseBehavior groupOverride = WidgetCollapseBehaviorNames.Normalize(
            group.CollapseBehavior,
            WidgetCollapseBehavior.System,
            allowSystem: true);
        WidgetCollapseBehavior effective = groupOverride == WidgetCollapseBehavior.System
            ? WidgetCollapseBehaviorNames.Normalize(globalCollapseBehavior)
            : groupOverride;
        if (effective == WidgetCollapseBehavior.Expanded)
        {
            bool changed = group.IsCollapsed ||
                group.CompactPlacement is not null ||
                group.CompactWidth is not null;
            group.IsCollapsed = false;
            group.CompactPlacement = null;
            group.CompactWidth = null;
            return changed;
        }

        return false;
    }

    public static void ApplyGroupCollapseBehaviorChange(
        WidgetGroupConfig group,
        IEnumerable<WidgetConfig> members,
        WidgetCollapseBehavior behavior,
        string? globalCollapseBehavior)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(members);

        group.CollapseBehavior = WidgetCollapseBehaviorNames.ToSettingValue(behavior);
        bool scrubbedExpanded = ScrubCompactGeometryIfAlwaysExpanded(group, globalCollapseBehavior);
        foreach (WidgetConfig config in members)
        {
            WidgetCollapseBehaviorNames.SetOverride(config, behavior);
            if (scrubbedExpanded)
            {
                config.IsCollapsed = false;
                config.CompactPlacement = null;
                config.CompactWidth = null;
            }
        }
    }

    /// <summary>
    /// Cleans up inherited group capsule placements on surviving in-place
    /// standalone members when a non-collapsed group is dissolved or reduced
    /// to a single widget, matching <c>PlaceDetachedMember</c> so stale group
    /// capsule anchors cannot pull or resize the standalone panel later.
    /// </summary>
    public static void ClearStaleCompactPlacementOnUngroup(
        WidgetGroupConfig group,
        WidgetConfig member,
        string? globalCollapseBehavior)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(member);

        if (group.IsCollapsed)
        {
            return;
        }

        WidgetCollapseBehavior effective = WidgetCollapseBehaviorNames.Resolve(
            member,
            globalCollapseBehavior);
        if (effective != WidgetCollapseBehavior.Smart)
        {
            member.CompactPlacement = null;
        }
    }
}
