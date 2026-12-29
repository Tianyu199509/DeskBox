using DeskBox.Models;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal async Task RevealCreatedBatchAsync(IReadOnlyList<WidgetConfig> configs)
    {
        if (configs.Count == 0) return;
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => RevealCreatedBatchAsync(configs));
            return;
        }
        // The organizer has committed the files and receipt. Earlier capture
        // would leave phantom entries if the transaction were rolled back.
        RecordCreatedBatch(configs);
        _settingsService.SaveDebounced(notifySubscribers: false);
        await RevealCreatedOrEnabledAsync(configs[0], batch: configs);
    }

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

        internal bool KeepAfterInterruption(string id, bool quickReveal, bool sessionActive) =>
            Requested.Contains(id) && (!quickReveal || sessionActive);
    }

    internal List<WidgetConfig> PrepareCreationParticipants(IReadOnlyList<WidgetConfig> targets, bool reenable)
    {
        // Retry failed hosts without re-planning their saved panels or capsules.
        if (reenable)
            foreach (var w in targets) LayoutParticipation.Retry(w);
        return targets.Where(IsSessionCandidate).ToList();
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
            var foreground = CaptureTrayForeground();
            EndRemovalGraceByUserAction?.Invoke();
            var settings = _settingsService.Settings;
            if (batch is null && WidgetGroupSettings.FindByMember(settings, config.Id) is { } group &&
                group.ActiveMemberId != config.Id && !await SwitchWidgetGroupMemberAsync(config.Id))
                return;

            var requested = PrepareCreationParticipants(batch ?? [config], reenable);
            if (requested.Count == 0) return;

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
            if (await RaiseWidgetsFromTrayCoreAsync("create-or-enable", plan, foreground) is null)
            {
                CompleteUnraisedCreation(plan);
                return;
            }
            if (!DialogOwnsForeground && !ForegroundHandedOff(foreground))
                EmphasizeCrowdedPlacements(plan);
        });
        return result ?? throw new InvalidOperationException("Widget is no longer available for presentation.");
    }

    // A creation or enable was already saved before the dialog acquired
    // focus. Only its requested hosts may be shown here. Resolve them again
    // after initialization, without replaying an action when a prompt closes.
    internal bool CanPresentUnraisedCreation(CreationReveal plan, WidgetConfig config,
        TrayWindowState state, bool quickReveal, bool sessionActive) =>
        state == TrayWindowState.NeedsShow && plan.KeepAfterInterruption(config.Id, quickReveal, sessionActive) &&
        ReferenceEquals(config, FindConfig(config.Id)) &&
        IsSessionCandidate(config);

    // The active member can already have been enabled while its group is
    // still hidden. The group owns the surface's saved visibility.
    internal readonly record struct CreationVisibility(WidgetConfig Config, WidgetGroupConfig? Group)
    {
        private readonly bool _memberVisible = Config.IsVisible;
        internal bool IsVisible { get; } = Group?.IsVisible ?? Config.IsVisible;
        internal bool Changed => Config.IsVisible != _memberVisible || Group is not null && Group.IsVisible != IsVisible;
    }

    internal CreationVisibility CaptureCreationVisibility(WidgetConfig config) =>
        new(config, WidgetGroupSettings.FindByMember(_settingsService.Settings, config.Id));

    private void CompleteUnraisedCreation(CreationReveal plan)
    {
        if (App.IsShuttingDown || _hideAfterOperation) return;
        bool quick = WidgetLayerService.UsesQuickRevealMode();
        bool changed = false;
        foreach (var window in GetLoadedDesktopWindows())
        {
            if (!plan.Requested.Contains(window.Config.Id) || window.IsHideAnimationRunning ||
                window.IsTrayHideInputSuppressed || !CanPresentUnraisedCreation(plan, window.Config,
                    ObserveTrayWindow(window), quick, _widgetsRaisedFromTray && _presentation.HasMembers))
                continue;
            var prior = CaptureCreationVisibility(window.Config);
            try
            {
                window.ShowPreparedAtDesktopLayer(persistVisibility: false, deferRevealUntilAnimationReady: true);
                if (quick && window.Visible) _presentation.Join(window.WindowHandle);
            }
            finally
            {
                changed |= prior.Changed;
                CompleteInterruptedTrayShow(window);
            }
        }
        if (changed) SaveBatchVisibilityState();
    }

    // ShowWithoutActivation updates the logical visibility before the
    // compositor commit. Undo only hosts this creation actually unhid,
    // preserving the intent of a startup-hidden or grouped surface.
    private void FinishInterruptedCreation(CreationReveal plan,
        List<IDesktopWidgetWindow> shown, List<IDesktopWidgetWindow> pending,
        Dictionary<IDesktopWidgetWindow, CreationVisibility> hidden)
    {
        bool quick = WidgetLayerService.UsesQuickRevealMode();
        bool session = _widgetsRaisedFromTray && _presentation.HasMembers;
        // A settings save can observe the temporary show during the await.
        // Check before rolling it back, then persist the final batch once.
        bool changed = hidden.Values.Any(prior => prior.Changed);
        foreach (var window in pending)
        {
            if (!window.Visible || window.IsHideAnimationRunning ||
                window is not ContentWidgetWindow { IsClosing: false } content ||
                !Platform.Win32Helper.IsWindowInCurrentProcess(window.WindowHandle)) continue;
            if (hidden.TryGetValue(window, out var prior) && ReferenceEquals(prior.Config, window.Config) &&
                !plan.KeepAfterInterruption(prior.Config.Id, quick, session))
            {
                try { content.CancelPreparedCreationShow(prior.IsVisible); }
                catch (Exception ex)
                {
                    App.Log($"[TrayBatch] Creation cleanup failed: {ex.Message}");
                    CompleteInterruptedTrayShow(window);
                }
                continue;
            }
            CompleteInterruptedTrayShow(window);
        }
        if (changed) SaveBatchVisibilityState();
        var returning = shown.Where(w => plan.Requested.Contains(w.Config.Id) &&
            IsSessionCandidate(w.Config) && IsLivePeer(w) && !_presentation.Contains(w.WindowHandle)).ToList();
        ReturnToDesktop(returning, "creation-interrupted");
        if (quick && session)
            foreach (var window in returning) _presentation.Join(window.WindowHandle);
    }

    private void EmphasizeCrowdedPlacements(CreationReveal plan)
    {
        var visible = GetLoadedDesktopWindows().Where(w => w.Visible).ToList();
        foreach (var target in visible.OfType<ContentWidgetWindow>().Where(w => plan.Requested.Contains(w.Config.Id)))
        {
            var bounds = target.RestingAnimationBounds;
            bool overlaps = visible.Any(w => w.WindowHandle != target.WindowHandle &&
                w.RestingAnimationBounds.Left < bounds.Right && w.RestingAnimationBounds.Right > bounds.Left &&
                w.RestingAnimationBounds.Top < bounds.Bottom && w.RestingAnimationBounds.Bottom > bounds.Top);
            if (!overlaps) continue;
            // Maintain the existing band and the order of all earlier widgets.
            // Never use TOPMOST to work around a full desktop.
            if (!WidgetLayerService.UsesDesktopPinnedMode() && !plan.RaiseOnlyRequested &&
                _presentation.Contains(target.WindowHandle) && !_presentation.Yielded && !DialogOwnsForeground)
            {
                var handles = GetRaisedPeerOrder(target.WindowHandle);
                WidgetLayerService.ApplyPeerOrderHighestToLowest(handles);
            }
            if (WidgetAnimationSettings.NormalizeEffect(_settingsService.Settings.WidgetShell.WidgetAnimationEffect)
                != SettingsService.WidgetAnimationEffectNone)
                target.EmphasizeNewPlacement();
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
