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

    // The planner runs before the HWNDs change state. Predict exactly the
    // same transition the manager will commit, including the return home.
    internal static (bool Collapsed, string? Marker)? DisconnectChange(AppSettings settings,
        WidgetConfig config, WidgetGroupConfig? group, IEnumerable<string> screens, bool crowded = false)
    {
        if (ScreenPresence.RestrictedHome(settings, config) is not null) return null;
        bool Online(string id) => ScreenPresence.Reliable(id) &&
            screens.Any(current => string.Equals(current.Trim(), id.Trim(), StringComparison.OrdinalIgnoreCase));
        string? marker = group?.DisconnectCollapsedForScreenId ?? config.DisconnectCollapsedForScreenId;
        if (marker is not null) return Online(marker) ? (false, null) : null;

        string? home = group?.BoundScreenId ?? config.BoundScreenId;
        if ((group?.IsCollapsed ?? config.IsCollapsed) || !(group?.IsVisible ?? config.IsVisible) ||
            !ScreenPresence.Reliable(home) || Online(home!)) return null;
        return crowded || SettingsService.NormalizeWidgetDisplayDisconnectBehavior(settings.WidgetLayout.WidgetDisplayDisconnectBehavior)
            == SettingsService.WidgetDisplayDisconnectCollapseToCapsule ? (true, home) : null;
    }

    internal static bool CompactAfterActivation(AppSettings settings, WidgetConfig config,
        WidgetGroupConfig? group, IReadOnlyList<WidgetTopologyMonitorProfile> monitors)
    {
        var change = DisconnectChange(settings, config, group, monitors.Select(m => m.StableId));
        return Compact(settings.WidgetShell, config, group, change?.Collapsed);
    }

    internal static bool Compact(WidgetShellSettingsSlice shell, WidgetConfig config, WidgetGroupConfig? group,
        bool? collapsed = null)
    {
        var behavior = group is null ? WidgetCollapseBehaviorNames.Resolve(config, shell.WidgetCollapseBehavior)
            : WidgetCollapseBehaviorNames.Normalize(group.CollapseBehavior, WidgetCollapseBehavior.System, allowSystem: true);
        if (behavior == WidgetCollapseBehavior.System)
            behavior = WidgetCollapseBehaviorNames.Normalize(shell.WidgetCollapseBehavior);
        return behavior == WidgetCollapseBehavior.Smart ||
            (behavior == WidgetCollapseBehavior.Click && (collapsed ?? group?.IsCollapsed ?? config.IsCollapsed));
    }
}
