using DeskBox.Models;
using System.Runtime.CompilerServices;

namespace DeskBox.Services;

// The settings page runs in a separate process. Only the persistent home and
// restriction belong in widget-layout.json. Temporary exceptions are copied
// from the main process over IPC and never restored from disk.
internal static class ScreenPresence
{
    private sealed class Session
    {
        internal HashSet<string> Screens = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string> Temporary = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<AppSettings, Session> Sessions = new();
    private static Session Get(AppSettings settings) => Sessions.GetValue(settings, _ => new());

    internal static bool Reliable(string? id) => !string.IsNullOrWhiteSpace(id) &&
        !DisplayPlacementResolver.IsDegenerateIdentity(id);

    internal static void Observe(AppSettings settings, IEnumerable<string> screens, string[]? temporary = null)
    {
        var online = screens.Where(Reliable).Select(id => id.Trim())
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var state = Get(settings);
        lock (state)
        {
            state.Screens = online;
            if (temporary is not null)
            {
                state.Temporary.Clear();
                foreach (var id in temporary)
                {
                    var config = settings.WidgetLayout.Widgets.FirstOrDefault(w => w.Id == id);
                    if (config is not null && RestrictedHome(settings, config) is { } home && !online.Contains(home))
                        state.Temporary[id] = home;
                }
            }
            foreach (var pair in state.Temporary.ToArray())
            {
                var widget = settings.WidgetLayout.Widgets.FirstOrDefault(w => w.Id == pair.Key);
                if (online.Contains(pair.Value) || widget is null ||
                    !string.Equals(RestrictedHome(settings, widget), pair.Value, StringComparison.OrdinalIgnoreCase) ||
                    LayoutParticipation.InactiveReason(settings, widget) is not null)
                    state.Temporary.Remove(pair.Key);
            }
        }
    }

    internal static string? RestrictedHome(AppSettings settings, WidgetConfig config)
    {
        var group = settings.WidgetLayout.WidgetGroups.Count == 0 ? null :
            WidgetGroupSettings.FindByMember(settings, config.Id);
        if (!(group?.OnlyOnBoundScreen ?? config.OnlyOnBoundScreen)) return null;
        // A missing/ambiguous home must never leak the window onto another screen.
        return (group is null ? config.BoundScreenId : group.BoundScreenId)?.Trim() ?? "";
    }

    internal static bool Hidden(AppSettings settings, WidgetConfig config)
    {
        if (RestrictedHome(settings, config) is not { } home) return false;
        var state = Get(settings);
        lock (state)
        {
            if (state.Screens.Contains(home)) return false;
            return !state.Temporary.TryGetValue(config.Id, out var allowed) ||
                   !string.Equals(home, allowed, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static string[] TemporaryIds(AppSettings settings)
    {
        var state = Get(settings);
        lock (state) return state.Temporary.Keys.ToArray();
    }

    internal static void Set(AppSettings settings, WidgetConfig widget, bool only, bool temporary = false)
    {
        var group = WidgetGroupSettings.FindByMember(settings, widget.Id);
        string? home = group is null ? widget.BoundScreenId : group.BoundScreenId;
        if (only && ((group?.ScreenBindingMode ?? widget.ScreenBindingMode) != WidgetScreenBindingMode.Pinned ||
                     !Reliable(home))) throw new InvalidOperationException("A named display is required");
        var state = Get(settings);
        lock (state)
        {
            if (temporary && (!only || state.Screens.Contains(home!.Trim())))
                throw new InvalidOperationException("The original display is connected");
            if (group is not null) group.OnlyOnBoundScreen = only;
            foreach (var member in settings.WidgetLayout.Widgets)
            {
                if (member.Id != widget.Id && group?.MemberIds.Contains(member.Id) != true) continue;
                member.OnlyOnBoundScreen = only;
                if (temporary) state.Temporary[member.Id] = home!.Trim();
                else state.Temporary.Remove(member.Id);
            }
        }
    }

    internal static IEnumerable<WidgetConfig> ManagedHosts(AppSettings settings)
    {
        var layout = settings.WidgetLayout;
        var grouped = layout.WidgetGroups.SelectMany(g => g.MemberIds).ToHashSet(StringComparer.Ordinal);
        foreach (var w in layout.Widgets)
            if (!grouped.Contains(w.Id) && LayoutParticipation.InactiveReason(settings,w) is null)
                yield return w;
        foreach (var g in layout.WidgetGroups)
        {
            var w = layout.Widgets.Where(w => g.MemberIds.Contains(w.Id) &&
                LayoutParticipation.InactiveReason(settings,w) is null)
                .OrderByDescending(w => w.Id == g.ActiveMemberId).FirstOrDefault();
            if (w is not null) yield return w;
        }
    }

    internal static bool ShouldReturn(AppSettings settings, WidgetConfig widget) =>
        WidgetGroupSettings.FindByMember(settings,widget.Id)?.IsVisible ?? widget.IsVisible;

    internal static int Count(AppSettings settings) =>
        ManagedHosts(settings).Count(w => Hidden(settings,w) && ShouldReturn(settings,w));

    internal static bool CanMerge(AppSettings settings, WidgetConfig a, WidgetConfig b) =>
        string.Equals(RestrictedHome(settings,a),RestrictedHome(settings,b),StringComparison.OrdinalIgnoreCase);
}

internal static class DisplayHintPolicy
{
    internal static bool FirstDisconnect(string reasons, int count, bool pending, bool silent) =>
        count > 0 && pending && !silent && reasons.Contains("display-area-watcher",StringComparison.OrdinalIgnoreCase) &&
        !reasons.Contains("lifecycle-",StringComparison.OrdinalIgnoreCase) &&
        !reasons.Contains("startup",StringComparison.OrdinalIgnoreCase) &&
        !reasons.Contains("unlock",StringComparison.OrdinalIgnoreCase) &&
        !reasons.Contains("resume",StringComparison.OrdinalIgnoreCase);

    internal static bool ExplicitReveal(int count, bool allMissing, bool explained) =>
        count > 0 && (allMissing || !explained);

    internal static bool CanShow(bool fullscreen, long last, long now) =>
        !fullscreen && (last == 0 || now - last >= 5000);
}
