using DeskBox.Models;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal Task RevealCreatedBatchAsync(IReadOnlyList<WidgetConfig> configs) =>
        configs.Count == 0 ? Task.CompletedTask : RevealCreatedOrEnabledAsync(configs[0], batch: configs);

    private Task<ContentWidgetWindow> PresentNewWidgetAsync(WidgetConfig config, bool revealPeers) =>
        revealPeers ? RevealCreatedOrEnabledAsync(config)
            : CreateContentWidgetFromConfigAsync(config, revealAfterCreate: true);

    private async Task PresentEnabledInstancesAsync(List<WidgetConfig> configs, bool revealPeers)
    {
        if (revealPeers && configs.FirstOrDefault(IsSessionCandidate) is { } first)
        {
            await RevealCreatedOrEnabledAsync(first, reenable: true, batch: configs);
            return;
        }
        foreach (var config in configs)
            await ShowWidgetAsync(config.Id, reveal: true, autoRestoreOnReveal: false);
    }

    internal sealed record CreationReveal(
        HashSet<string> Participants, HashSet<string> Requested, bool RaiseOnlyRequested, bool CoversAllDisplays)
    {
        public bool Raise(string id) => !RaiseOnlyRequested || Requested.Contains(id);
    }

    // Deliberately separate from ShowWidgetAsync: locate, reminders, startup,
    // background reconciliation and manifest edits are not create/enable commands.
    private async Task<ContentWidgetWindow> RevealCreatedOrEnabledAsync(
        WidgetConfig config, bool reenable = false, IReadOnlyList<WidgetConfig>? batch = null)
    {
        if (!HasUiThreadAccess())
            return await RunOnUiThreadAsync(() => RevealCreatedOrEnabledAsync(config, reenable, batch));

        ContentWidgetWindow? result = null;
        await ExecuteTrayVisibilityOperationAsync("create-or-enable", async () =>
        {
            if (App.IsShuttingDown) return;
            EndRemovalGraceByUserAction?.Invoke();
            var settings = _settingsService.Settings;
            if (batch is null && WidgetGroupSettings.FindByMember(settings, config.Id) is { } group &&
                group.ActiveMemberId != config.Id && !await SwitchWidgetGroupMemberAsync(config.Id))
                return;

            if (reenable)
                foreach (var w in batch ?? [config]) LayoutParticipation.Retry(w);
            var requested = (batch ?? [config]).Where(IsSessionCandidate).ToList();
            if (requested.Count == 0) return;
            var screens = WidgetScreenCatalog.Capture();
            if (reenable && screens.Count > 0)
                PlaceReenabledWidgets(requested, screens);

            // Create the requested host hidden, with its content ready. This
            // preserves creation failure semantics and avoids presenting the
            // new window one frame before the rest of the batch.
            foreach (var target in requested)
            {
                if (!IsSessionCandidate(target)) continue;
                var window = await CreateContentWidgetFromConfigAsync(target, keepPreparedForAnimation: true);
                if (window.IsClosing || App.IsShuttingDown) continue;
                result ??= window;
            }
            if (result is null || App.IsShuttingDown) return;
            var plan = PlanCreationReveal(requested, WidgetScreenCatalog.Capture());
            if (plan.Requested.Count == 0) return;
            await RaiseWidgetsFromTrayCoreAsync("create-or-enable", plan);
            EmphasizeCrowdedPlacements(plan);
        });
        return result ?? throw new InvalidOperationException("Widget is no longer available for presentation.");
    }

    private void EmphasizeCrowdedPlacements(CreationReveal plan)
    {
        var visible = GetLoadedDesktopWindows().Where(w => w.Visible).ToList();
        foreach (var target in visible.OfType<ContentWidgetWindow>().Where(w => plan.Requested.Contains(w.Config.Id)))
        {
            var bounds = target.RestingAnimationBounds;
            var covered = visible.Where(w => w.WindowHandle != target.WindowHandle &&
                w.RestingAnimationBounds.Left < bounds.Right && w.RestingAnimationBounds.Right > bounds.Left &&
                w.RestingAnimationBounds.Top < bounds.Bottom && w.RestingAnimationBounds.Bottom > bounds.Top).ToList();
            if (covered.Count == 0) continue;
            // Maintain the existing band and the order of all earlier widgets.
            // Never use TOPMOST to work around a full desktop.
            if (!WidgetLayerService.UsesDesktopPinnedMode() && !plan.RaiseOnlyRequested)
            {
                var handles = GetWindowsInIdleHighestFirstOrder(covered)
                    .Select(w => w.WindowHandle).Prepend(target.WindowHandle).ToList();
                WidgetLayerService.ApplyPeerOrderHighestToLowest(handles);
            }
            if (WidgetAnimationSettings.NormalizeEffect(_settingsService.Settings.WidgetShell.WidgetAnimationEffect)
                != SettingsService.WidgetAnimationEffectNone)
                target.EmphasizeNewPlacement();
        }
    }

    internal void PlaceReenabledWidgets(IReadOnlyList<WidgetConfig> targets, IReadOnlyList<WidgetScreenInfo> screens)
    {
        // Only an actual re-enable can move a saved placement. A visible
        // singleton, a locked surface or an existing group keeps its geometry.
        var movable = targets.Where(w => !w.IsPositionLocked && !w.NeedsInitialPlacement &&
            GetLoadedWindow(w.Id) is null && WidgetGroupSettings.FindByMember(_settingsService.Settings, w.Id) is null)
            .ToList();
        var pending = movable.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var target in movable)
        {
            pending.Remove(target.Id);
            var display = ResolvePlacementDisplay(target, screens);
            var surface = GetPlacementSurface(target, screens);
            PlaceOnDisplay(target, display, screens, surface.Expanded ?? surface.Bounds, pending);
        }
    }

    internal CreationReveal PlanCreationReveal(
        IReadOnlyList<WidgetConfig> targets, IReadOnlyList<WidgetScreenInfo> screens)
    {
        var settings = _settingsService.Settings;
        var shell = settings.WidgetShell;
        var scope = SettingsService.NormalizeWidgetLayerModeSetting(shell.WidgetLayerMode)
            == SettingsService.WidgetLayerModeDynamic
            ? SettingsService.NormalizeDynamicClickRaiseScopeSetting(shell.DynamicClickRaiseScope)
            : SettingsService.DynamicClickRaiseScopeAllDisplays;
        var requested = targets.Where(IsSessionCandidate).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        var participants = new HashSet<string>(requested, StringComparer.Ordinal);
        WidgetScreenInfo ScreenOf(WidgetConfig w) =>
            FindDisplayByMaxIntersection(screens, GetPlacementSurface(w, screens).Bounds);
        bool all = scope == SettingsService.DynamicClickRaiseScopeAllDisplays || screens.Count == 1;
        var targetScreens = new HashSet<WidgetScreenInfo>();
        if (!all && screens.Count > 0)
        {
            foreach (var w in targets.Where(w => requested.Contains(w.Id))) targetScreens.Add(ScreenOf(w));
            all = targetScreens.Count == screens.Count;
        }
        if (requested.Count > 0)
        {
            foreach (var peer in settings.WidgetLayout.Widgets)
            {
                if (!IsSessionCandidate(peer) || requested.Contains(peer.Id) ||
                    GetLoadedWindow(peer.Id)?.Visible == true) continue;
                if (all || screens.Count > 0 && targetScreens.Contains(ScreenOf(peer)))
                    participants.Add(peer.Id);
            }
        }
        return new(participants, requested, scope == SettingsService.DynamicClickRaiseScopeSingle, all);
    }
}
