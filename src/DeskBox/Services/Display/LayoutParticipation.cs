using System.Runtime.CompilerServices;
using DeskBox.Models;

namespace DeskBox.Services;

// Storage owns every config. Geometry only owns surfaces that can participate in
// this session. Visibility is deliberately absent: tray/Win+D hides are transient.
internal static class LayoutParticipation
{
    private sealed class RuntimeState
    {
        public bool Closing;
        public bool Failed;
    }

    private static readonly ConditionalWeakTable<WidgetConfig, RuntimeState> States = new();

    internal static void CreationFailed(WidgetConfig widget) => States.GetOrCreateValue(widget).Failed = true;
    internal static void Retry(WidgetConfig widget) => States.Remove(widget);

    internal static void Closing(WidgetConfig widget, bool value) =>
        States.GetOrCreateValue(widget).Closing = value;

    internal static bool Parked(WidgetConfig w) =>
        w.WidgetKind is WidgetKind.Custom or WidgetKind.Glance &&
        w.Metadata?.TryGetValue("custom.parkedByUser", out var parked) == true &&
        string.Equals(parked, "true", StringComparison.OrdinalIgnoreCase);

    internal static string? Excluded(AppSettings settings, WidgetConfig w, WidgetRegistry? registry = null) =>
        InactiveReason(settings, w, registry) ?? (ScreenPresence.Hidden(settings, w) ? "display-offline" : null);

    internal static string? InactiveReason(AppSettings settings, WidgetConfig w, WidgetRegistry? registry = null)
    {
        if (settings.WidgetLayout.DeletedWidgetIds.Contains(w.Id)) return "deleted";
        if (Parked(w)) return "parked";
        if (w.IsDisabled) return "disabled";
        if (States.TryGetValue(w, out var state))
        {
            if (state.Closing) return "closing";
            if (state.Failed) return "failed";
        }
        registry ??= WidgetRegistry.Default;
        if (!registry.CanCreateWindow(w.WidgetKind)) return "unsupported";
        return registry.IsAvailableForSession(w, settings) ? null : "feature-off";
    }

    internal static bool Available(AppSettings settings, WidgetConfig w, WidgetRegistry? registry = null) =>
        Excluded(settings, w, registry) is null;

    internal static bool Occupies(AppSettings settings, WidgetConfig w) =>
        !w.NeedsInitialPlacement && Available(settings, w);

    internal static WidgetConfig? Member(AppSettings settings, WidgetGroupConfig group)
    {
        WidgetConfig? first = null;
        foreach (var id in group.MemberIds)
        {
            var member = settings.WidgetLayout.Widgets.FirstOrDefault(w => w.Id == id);
            if (member is null || !Available(settings, member)) continue;
            if (id == group.ActiveMemberId) return member;
            first ??= member;
        }
        return first;
    }

    internal static bool Compact(WidgetShellSettingsSlice shell, WidgetConfig config, WidgetGroupConfig? group)
    {
        var behavior = group is null ? WidgetCollapseBehaviorNames.Resolve(config, shell.WidgetCollapseBehavior)
            : WidgetCollapseBehaviorNames.Normalize(group.CollapseBehavior, WidgetCollapseBehavior.System, allowSystem: true);
        if (behavior == WidgetCollapseBehavior.System)
            behavior = WidgetCollapseBehaviorNames.Normalize(shell.WidgetCollapseBehavior);
        return behavior == WidgetCollapseBehavior.Smart ||
            (behavior == WidgetCollapseBehavior.Click && (group?.IsCollapsed ?? config.IsCollapsed));
    }
}
