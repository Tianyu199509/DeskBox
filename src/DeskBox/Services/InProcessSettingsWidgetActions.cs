namespace DeskBox.Services;

using System.Threading;
using DeskBox.Contracts;
using DeskBox.Models;

/// <summary>
/// In-process default of <see cref="ISettingsWidgetActions"/>: a thin wrapper
/// over the App-owned widget manager, used while the settings UI still runs
/// inside the main process. The manager may be null in headless hosts; every
/// member degrades exactly like the previous inline null checks.
/// </summary>
public sealed class InProcessSettingsWidgetActions : ISettingsWidgetActions
{
    private readonly WidgetManager? _widgetManager;
    private readonly SettingsService _settingsService;
    private readonly FileService? _fileService;
    private readonly OrganizerService? _organizerService;
    private readonly LocalizationService _localizationService;

    private readonly Func<bool, Task>? _applyQuickCaptureEnabled;
    private readonly Func<bool, Task>? _applyTodoEnabled;
    private readonly Action<string?, string?>? _openCustomWidgetStudio;

    public InProcessSettingsWidgetActions(
        WidgetManager? widgetManager,
        SettingsService settingsService,
        FileService? fileService,
        OrganizerService? organizerService,
        LocalizationService localizationService,
        Func<bool, Task>? applyQuickCaptureEnabled = null,
        Func<bool, Task>? applyTodoEnabled = null,
        Action<string?, string?>? openCustomWidgetStudio = null)
    {
        _applyQuickCaptureEnabled = applyQuickCaptureEnabled;
        _applyTodoEnabled = applyTodoEnabled;
        _openCustomWidgetStudio = openCustomWidgetStudio;
        _widgetManager = widgetManager;
        _settingsService = settingsService;
        _fileService = fileService;
        _organizerService = organizerService;
        _localizationService = localizationService;
    }

    public bool IsHostAvailable => _widgetManager is not null;

    public async Task ApplyGroupPresentation(Contracts.GroupPresentationChange change)
    {
        // Settings-side layout writes must serialize on the UI thread: the
        // dispatch server runs requests concurrently on pool threads, and
        // these bodies enumerate/assign the live layout graph (batch R5).
        await DeskBox.Platform.UiDispatch.RunAsync(() =>
            ApplyGroupPresentationOnUi(change));
    }

    private Task ApplyGroupPresentationOnUi(Contracts.GroupPresentationChange change)
    {
        // Deep review R13 (R12 debt ②, 病 A): the find-then-assign below
        // straddles pool-thread graph swaps without the graph lock — the
        // assignment could land in the outgoing graph and vanish. Only the
        // graph mutation runs under the gate; SaveDebounced schedules and
        // the presentation notify walks live windows, both too slow to hold
        // the lock for.
        bool groupFound = false;
        _settingsService.MutateGraphUnderLock(() =>
        {
            WidgetGroupConfig? group = _settingsService.Settings.WidgetGroups.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, change.GroupId, StringComparison.Ordinal));
            if (group is not null)
            {
                groupFound = true;
                if (!string.IsNullOrWhiteSpace(change.Name))
                {
                    group.Name = change.Name.Trim();
                }

                if (change.NavigationStyle is not null)
                {
                    group.NavigationStyle = change.NavigationStyle;
                }

                if (change.StackOptions is { } options)
                {
                    group.StackOptions = options;
                }

                if (change.TitleDisplayMode is not null)
                {
                    group.TitleDisplayMode = change.TitleDisplayMode;
                }

                if (change.WheelSwitch != Contracts.GroupPresentationTriState.Unset)
                {
                    group.WheelSwitchEnabled = FromTriState(change.WheelSwitch);
                }

                if (change.HoverSwitch != Contracts.GroupPresentationTriState.Unset)
                {
                    group.HoverSwitchEnabled = FromTriState(change.HoverSwitch);
                }

                if (change.CollapseBehavior is not null)
                {
                    group.CollapseBehavior = change.CollapseBehavior;
                }

                if (change.ChromeMode is not null)
                {
                    group.ChromeMode = change.ChromeMode;
                }
            }
        });

        if (groupFound)
        {
            _settingsService.SaveDebounced(notifySubscribers: false);
            NotifyPresentationChanged();
        }

        return Task.CompletedTask;
    }

    public async Task ApplyGroupNavigationDefaults(Contracts.GroupNavigationDefaultsChange change)
    {
        await DeskBox.Platform.UiDispatch.RunAsync(() =>
            ApplyGroupNavigationDefaultsOnUi(change));
    }

    private Task ApplyGroupNavigationDefaultsOnUi(Contracts.GroupNavigationDefaultsChange change)
    {
        // Same graph-lock gate as ApplyGroupPresentationOnUi (病 A).
        _settingsService.MutateGraphUnderLock(() =>
        {
            if (change.NavigationStyle is not null)
            {
                _settingsService.Settings.WidgetGroupDefaultNavigationStyle = change.NavigationStyle;
            }

            if (change.TitleDisplayMode is not null)
            {
                _settingsService.Settings.WidgetGroupDefaultTitleDisplayMode = change.TitleDisplayMode;
            }

            if (change.WheelSwitchEnabled is not null)
            {
                _settingsService.Settings.WidgetGroupWheelSwitchEnabled = change.WheelSwitchEnabled.Value;
            }

            if (change.HoverSwitchEnabled is not null)
            {
                _settingsService.Settings.WidgetGroupHoverSwitchEnabled = change.HoverSwitchEnabled.Value;
            }

            if (change.SwitchAnimationStyle is not null)
            {
                _settingsService.Settings.WidgetGroupSwitchAnimationStyle = change.SwitchAnimationStyle;
            }

            if (change.StackOptions is { } options)
            {
                _settingsService.Settings.WidgetLayout.WidgetGroupStackOptions = options;
            }

            if (change.GroupsEnabled is not null)
            {
                _settingsService.Settings.WidgetGroupsEnabled = change.GroupsEnabled.Value;
            }
        });

        _settingsService.SaveDebounced(notifySubscribers: false);
        NotifyPresentationChanged();
        return Task.CompletedTask;
    }

    public async Task ApplyLayoutPreferences(Contracts.LayoutPreferencesChange change)
    {
        await DeskBox.Platform.UiDispatch.RunAsync(() =>
            ApplyLayoutPreferencesOnUi(change));
    }

    private Task ApplyLayoutPreferencesOnUi(Contracts.LayoutPreferencesChange change)
    {
        if (change.DisplayLayoutAction is { } action)
        {
            return _widgetManager is { } manager && change.DisplayId is { } display && change.ExpectedFrame is { } frame
                ? manager.ChangeAdaptiveLayoutAsync(action, display, frame)
                : Task.FromException(new InvalidOperationException("Missing active display"));
        }
        // Same graph-lock gate as ApplyGroupPresentationOnUi (病 A).
        _settingsService.MutateGraphUnderLock(() =>
        {
            if (change.NewPlacementTarget is not null)
            {
                _settingsService.Settings.WidgetNewPlacementTarget = change.NewPlacementTarget;
            }

            if (change.DefaultBoundScreenId is not null)
            {
                _settingsService.Settings.WidgetDefaultBoundScreenId = change.DefaultBoundScreenId;
            }

            if (change.DisconnectBehavior is not null)
            {
                _settingsService.Settings.WidgetDisplayDisconnectBehavior = change.DisconnectBehavior;
            }

            if (change.AdaptiveDisplayLayout is bool enabled)
            {
                if (_widgetManager is null) _settingsService.Settings.WidgetLayout.AdaptiveDisplayLayout = enabled;
                else _widgetManager.SetAdaptiveLayout(enabled);
            }

            if (change.DisplayScalingMode is not null)
            {
                _settingsService.Settings.WidgetLayout.WidgetDisplayScalingMode =
                    SettingsService.NormalizeWidgetDisplayScalingMode(change.DisplayScalingMode);
            }
        });

        _settingsService.SaveDebounced(notifySubscribers: false);
        return Task.CompletedTask;
    }

    public async Task ResetCapsuleOverrides(Contracts.CapsuleOverrideReset reset)
    {
        await DeskBox.Platform.UiDispatch.RunAsync(() =>
            ResetCapsuleOverridesOnUi(reset));
    }

    private Task ResetCapsuleOverridesOnUi(Contracts.CapsuleOverrideReset reset)
    {
        // Same graph-lock gate as the other layout writers (病 A).
        bool resetApplied = false;
        _settingsService.MutateGraphUnderLock(() =>
        {
            resetApplied = CapsuleOverrideResetter.Run(_settingsService.Settings, reset);
        });

        if (resetApplied)
        {
            _settingsService.SaveDebounced();
        }

        return Task.CompletedTask;
    }

    private static bool? FromTriState(Contracts.GroupPresentationTriState state) =>
        state switch
        {
            Contracts.GroupPresentationTriState.False => false,
            Contracts.GroupPresentationTriState.True => true,
            _ => null,
        };

    private void NotifyPresentationChanged() =>
        DeskBox.Platform.UiDispatch.RunOrDefer(
            () => _widgetManager?.NotifyWidgetGroupPresentationSettingsChanged());

    public bool IsFeatureWidgetEnabled(WidgetKind kind) =>
        _widgetManager?.IsFeatureWidgetEnabled(kind) ??
        FeatureWidgetSettings.IsEnabled(_settingsService.Settings, kind);

    public async Task ClearPerWidgetBackgrounds()
    {
        await DeskBox.Platform.UiDispatch.RunAsync(ClearPerWidgetBackgroundsOnUi);
    }

    public Task ResetWidgetBorderOverrides(Dictionary<string, string> expectedModes) =>
        DeskBox.Platform.UiDispatch.RunAsync(() =>
        {
            int changed = 0;
            _settingsService.MutateGraphUnderLock(() =>
                changed = WidgetBorderCustomization.ResetSelected(
                    _settingsService.Settings.WidgetLayout.Widgets, expectedModes));
            if (changed > 0)
            {
                _settingsService.RequestAppearancePreview();
                _settingsService.SaveDebounced(notifySubscribers: true);
            }
            return Task.CompletedTask;
        });

    public async Task ResetWidgetChromeOverrides(bool interactive)
    {
        await DeskBox.Platform.UiDispatch.RunAsync(() => ResetWidgetChromeOverridesOnUi(interactive));
    }

    private Task ResetWidgetChromeOverridesOnUi(bool interactive)
    {
        WidgetChromeCategory targetCategory = interactive
            ? WidgetChromeCategory.Interactive
            : WidgetChromeCategory.Display;
        var factory = new WidgetContentFactory(_localizationService);
        int changed = 0;
        _settingsService.MutateGraphUnderLock(() =>
        {
            foreach (WidgetConfig widget in _settingsService.Settings.WidgetLayout.Widgets)
            {
                WidgetContentDescriptor descriptor;
                try
                {
                    descriptor = factory.GetDescriptor(widget.WidgetKind);
                }
                catch (NotSupportedException)
                {
                    continue;
                }

                if (descriptor.ChromeCategory != targetCategory ||
                    widget.Metadata is null ||
                    !widget.Metadata.ContainsKey(WidgetChromeModeNames.MetadataKey))
                {
                    continue;
                }

                WidgetChromeModeNames.SetOverrideMode(widget, WidgetChromeMode.System);
                changed++;
            }
        });

        if (changed > 0)
        {
            _settingsService.RequestAppearancePreview();
            _settingsService.SaveDebounced(notifySubscribers: true);
        }

        return Task.CompletedTask;
    }

    private Task<int> ClearPerWidgetBackgroundsOnUi()
    {
        // Mirrors AppearanceSettingsCoordinator.ClearPerWidgetBackgrounds,
        // but against the MAIN process's authoritative layout: the host's
        // button would otherwise delete the asset files host-side while the
        // overrides themselves survive (snapshots never carry the layout
        // domain) — a half-applied state that could not self-heal.
        // Deep review R13 (病 A): the clear runs under the graph lock, but
        // asset file deletion is IO — collect the names inside the gate and
        // delete after it.
        int cleared = 0;
        var deletedAssets = new List<(string WidgetId, string FileName)>();
        _settingsService.MutateGraphUnderLock(() =>
        {
            foreach (WidgetConfig widget in _settingsService.Settings.WidgetLayout.Widgets)
            {
                string? fileName = WidgetBackgroundCustomization.GetImageFileNameOverride(widget);
                if (fileName is null &&
                    WidgetBackgroundCustomization.GetColorOverride(widget) is null)
                {
                    continue;
                }

                WidgetBackgroundCustomization.Clear(widget);
                if (fileName is not null)
                {
                    deletedAssets.Add((widget.Id, fileName));
                }

                cleared++;
            }
        });

        foreach ((string widgetId, string fileName) in deletedAssets)
        {
            WidgetTitleIconAssetStore.Current.DeleteImage(widgetId, fileName);
        }

        if (cleared > 0)
        {
            _settingsService.RequestAppearancePreview();
            _settingsService.SaveDebounced(notifySubscribers: true);
        }

        return Task.FromResult(cleared);
    }

    public async Task<bool> SetFeatureWidgetEnabled(WidgetKind kind, bool enabled)
    {
        // Every feature switch rides this one command. QuickCapture/Todo/
        // Search have their own explicit coordinator chains whose side
        // effects (widget apply, runtime release, reminder refresh) only
        // happen on the explicit call — an external snapshot alone never
        // triggers them. The dictionary kinds write the main-process-owned
        // dictionary and apply through the manager in the same command.
        // The coordinator/manager chains touch windows and depend on the UI
        // dispatcher; on an IPC pool thread they either deadlock on the
        // UI-thread marshal or throw cross-thread. Run the whole switch on
        // the UI thread.
        await DeskBox.Platform.UiDispatch.RunAsync(() => ApplyFeatureSwitchOnUi(kind, enabled));
        // Deep review R13-2 (D12/D16 audit): report the AUTHORIZED
        // dictionary state, not the request echo. Reading back after the
        // chain's UI-thread await is safe — the chain's own
        // SettingsChanged re-entries queue on that same UI thread behind
        // us, and every chain writes the dictionary before returning, so
        // the dictionary wins over any transient legacy fallback. A
        // request echo here turned silent half-failures inside the apply
        // chains into fabricated successes on the host's switches.
        bool applied = false;
        _settingsService.MutateGraphUnderLock(() =>
        {
            applied = FeatureWidgetSettings.IsEnabled(_settingsService.Settings, kind);
        });
        return applied;
    }

    private async Task ApplyFeatureSwitchOnUi(WidgetKind kind, bool enabled)
    {
        switch (kind)
        {
            case WidgetKind.QuickCapture:
                if (_applyQuickCaptureEnabled is { } applyQuickCapture)
                {
                    await applyQuickCapture(enabled);
                    return;
                }

                break;
            case WidgetKind.Todo:
                if (_applyTodoEnabled is { } applyTodo)
                {
                    await applyTodo(enabled);
                    return;
                }

                break;
        }

        // Deep review R13 (病 A): the dictionary write is a graph mutation —
        // gate it against pool-thread graph swaps.
        _settingsService.MutateGraphUnderLock(() =>
        {
            FeatureWidgetSettings.SetEnabled(_settingsService.Settings, kind, enabled);
        });
        if (_widgetManager is not { } manager)
        {
            await _settingsService.SaveAsync();
            return;
        }

        await manager.SetFeatureWidgetEnabledAsync(kind, enabled, reveal: enabled);
    }

    public async Task ResetFeatureWidgetAsync(WidgetKind kind)
    {
        if (_widgetManager is not { } manager)
        {
            await _settingsService.SaveAsync();
            return;
        }

        await DeskBox.Platform.UiDispatch.RunAsync(() => manager.ResetFeatureWidgetAsync(kind));
    }

    public void RefreshVisibleWidgetDesktopLayers(string reason) =>
        DeskBox.Platform.UiDispatch.RunOrDefer(
            () => _widgetManager?.RefreshVisibleWidgetDesktopLayers(reason));

    public void NotifyWidgetGroupPresentationSettingsChanged() =>
        // Batch R11: this arrives on a pool dispatch thread, and the
        // manager's raise chain touches the loaded-surface registry that
        // the UI thread mutates — the sibling notification above already
        // marshals for exactly this reason.
        DeskBox.Platform.UiDispatch.RunOrDefer(
            () => _widgetManager?.NotifyWidgetGroupPresentationSettingsChanged());


    public Task<bool> ReorderWidgetGroupMemberAsync(string sourceWidgetId, string targetWidgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.ReorderWidgetGroupMemberAsync(sourceWidgetId, targetWidgetId))
            : Task.FromResult(false);

    public Task<bool> RemoveWidgetFromGroupAsync(string widgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.RemoveWidgetFromGroupAsync(widgetId, revealStandalone: true))
            : Task.FromResult(false);

    public Task<bool> DissolveWidgetGroupContainingAsync(string widgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.DissolveWidgetGroupContainingAsync(widgetId))
            : Task.FromResult(false);

    public IReadOnlyList<ManagedStorageFolderCleanupCandidate>? GetOrphanManagedStorageFolders() =>
        _widgetManager?.GetOrphanManagedStorageFolders();

    public Task<int> RestoreOrphanManagedStorageFoldersAsync(IReadOnlyList<string> folderPaths) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.RestoreOrphanManagedStorageFoldersAsync(folderPaths))
            : Task.FromResult(0);

    public Task MoveOrphanManagedStorageFolderContentsToDesktopAsync(string folderPath) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.MoveOrphanManagedStorageFolderContentsToDesktopAsync(folderPath))
            : Task.CompletedTask;

    public Task DeleteOrphanManagedStorageFolderAsync(string folderPath, nint ownerWindowHandle) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.DeleteOrphanManagedStorageFolderAsync(folderPath, ownerWindowHandle))
            : Task.CompletedTask;

    public int GetDefaultManagedStorageWidgetCount() =>
        _widgetManager?.GetDefaultManagedStorageWidgetCount() ?? 0;

    public Task<ManagedStorageMigrationPreview> PreviewManagedStorageMigrationAsync(
        string newRootPath,
        CancellationToken token) =>
        _widgetManager is { } manager
            ? manager.PreviewManagedStorageMigrationAsync(newRootPath, token)
            : Task.FromResult(new ManagedStorageMigrationPreview(0, 0, 0, false, null));

    public Task<ManagedStorageMigrationResult> UpdateDefaultManagedStorageRootAsync(
        string newRootPath,
        ManagedStorageMigrationOptions? options) =>
        _widgetManager is { } manager
            ? manager.UpdateDefaultManagedStorageRootAsync(newRootPath, options)
            : Task.FromResult(new ManagedStorageMigrationResult(0, string.Empty, newRootPath, 0, 0, false));

    public Task<ManagedStorageMigrationResult?> TrySwitchEmptyManagedStorageRootAsync(
        string newRootPath,
        CancellationToken token) =>
        _widgetManager is { } manager
            ? manager.TrySwitchEmptyManagedStorageRootAsync(newRootPath, token)
            : Task.FromResult<ManagedStorageMigrationResult?>(null);

    public Task<ManagedStorageMigrationCleanupResult> RetryManagedStorageSourceCleanupAsync(
        string newRootPath,
        CancellationToken token) =>
        _widgetManager is { } manager
            ? manager.RetryManagedStorageSourceCleanupAsync(newRootPath, token)
            : Task.FromResult(new ManagedStorageMigrationCleanupResult(0, 0, 0, false));

    public Task<ManagedStorageMigrationCleanupResult> CleanupInterruptedMigrationCopiesAsync(
        string newRootPath,
        CancellationToken token) =>
        _widgetManager is { } manager
            ? manager.CleanupInterruptedMigrationCopiesAsync(newRootPath, token)
            : Task.FromResult(new ManagedStorageMigrationCleanupResult(0, 0, 0, false));

    public IReadOnlyList<GlanceWidgetInstanceInfo> GetGlanceWidgetInstances() =>
        _widgetManager?.GetGlanceWidgetInstances() ?? [];

    public bool IsGlanceFeatureEnabled => _widgetManager?.IsGlanceFeatureEnabled ?? false;

    public Task<GlanceWidgetInstanceInfo> CreateGlanceWidgetAsync(string? sourceWidgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.CreateGlanceWidgetAsync(sourceWidgetId))
            : Task.FromException<GlanceWidgetInstanceInfo>(
                new InvalidOperationException("WidgetManager is not initialized."));

    public Task SetGlanceWidgetInstanceEnabledAsync(string widgetId, bool enabled) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.SetGlanceWidgetInstanceEnabledAsync(widgetId, enabled))
            : Task.CompletedTask;

    public Task<bool> LocateGlanceWidgetAsync(string widgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.LocateGlanceWidgetAsync(widgetId))
            : Task.FromResult(false);

    public Task RemoveGlanceWidgetAsync(string widgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.RemoveGlanceWidgetAsync(widgetId))
            : Task.CompletedTask;

    public Task RenameWidgetAsync(string widgetId, string newName) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.RenameWidgetAsync(widgetId, newName))
            : Task.CompletedTask;

    public Task<IReadOnlyList<GlanceWidgetInstanceInfo>> GetCustomWidgetInstancesAsync() =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => Task.FromResult(manager.GetCustomWidgetInstances()))
            : Task.FromResult<IReadOnlyList<GlanceWidgetInstanceInfo>>([]);

    public Task<GlanceWidgetInstanceInfo> CreateCustomWidgetAsync(string? templateOrPackageSpec) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.CreateCustomWidgetAsync(templateOrPackageSpec))
            : Task.FromException<GlanceWidgetInstanceInfo>(
                new InvalidOperationException("WidgetManager is not initialized."));

    public Task<GlanceWidgetInstanceInfo> CreateCustomWidgetWithSetupAsync(Contracts.CustomWidgetCreateOptions options) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.CreateCustomWidgetAsync(
                options.Spec,
                initialSettings: options.InitialSettings,
                initialSecrets: options.InitialSecrets))
            : Task.FromException<GlanceWidgetInstanceInfo>(
                new InvalidOperationException("WidgetManager is not initialized."));

    public Task ApplyCustomWidgetMutationAsync(Contracts.CustomWidgetSettingsMutation mutation) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.ApplyCustomWidgetMutationAsync(mutation))
            : Task.CompletedTask;

    public Task SetCustomWidgetInstanceEnabledAsync(string widgetId, bool enabled) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.SetCustomWidgetInstanceEnabledAsync(widgetId, enabled))
            : Task.CompletedTask;

    public Task<bool> LocateCustomWidgetAsync(string widgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.LocateCustomWidgetAsync(widgetId))
            : Task.FromResult(false);

    public async Task OpenCustomWidgetStudioAsync(string? widgetId, string? initialIdea)
    {
        if (_openCustomWidgetStudio is not { } openStudio)
        {
            return;
        }

        await DeskBox.Platform.UiDispatch.RunAsync(() =>
        {
            try
            {
                openStudio(widgetId, initialIdea);
            }
            catch (Exception ex)
            {
                App.Log($"[SettingsWidgetActions] Open widget studio failed: {ex.Message}");
            }

            return Task.CompletedTask;
        });
    }

    public Task RemoveCustomWidgetAsync(string widgetId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.RemoveCustomWidgetAsync(widgetId))
            : Task.CompletedTask;

    public Task<(int MovedCount, WidgetMoveAllUndoToken Token)> MoveAllWidgetSurfacesToDisplayAsync(
        string displayStableId) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() =>
            {
                if (WidgetScreenCatalog.TryFindScreen(WidgetScreenCatalog.Capture(),displayStableId) is null)
                    throw new InvalidOperationException("Target display disconnected");
                return manager.MoveAllWidgetSurfacesToDisplayAsync(displayStableId);
            })
            : Task.FromResult((0, new WidgetMoveAllUndoToken()));

    public Task<bool> UndoMoveAllWidgetSurfacesAsync(WidgetMoveAllUndoToken token) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.UndoMoveAllWidgetSurfacesAsync(token))
            : Task.FromResult(false);

    public Task<int> RecalibrateDisplayLayoutAsync() =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(manager.RecalibrateDisplayLayoutAsync)
            : Task.FromResult(0);

    public Task<DisplayRuleState> DisplayRuleAsync(DisplayRuleChange change) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.DisplayRuleAsync(change))
            : Task.FromException<DisplayRuleState>(new InvalidOperationException("Display host unavailable"));

    public Task ApplyScreenBindingAsync(
        string widgetId,
        WidgetScreenBindingMode mode,
        string? boundScreenId,
        bool persistImmediately = true) =>
        _widgetManager is { } manager
            ? DeskBox.Platform.UiDispatch.RunAsync(() => manager.ApplyScreenBindingAsync(widgetId, mode, boundScreenId, persistImmediately))
            : Task.CompletedTask;


    public OrganizationHistoryEntry? GetLatestUndoableDesktopOrganizationEntry() =>
        _organizerService?.GetLatestUndoableEntry();

    public OrganizationHistoryEntry? GetDesktopOrganizationHistoryEntry(string historyId) =>
        _settingsService.OrganizationHistory.Entries.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, historyId, StringComparison.Ordinal));

    public async Task<DesktopOrganizationUndoResult> UndoDesktopOrganizationAsync(
        string historyId,
        nint ownerWindowHandle)
    {
        if (_widgetManager is not { } manager ||
            _fileService is not { } fileService ||
            _organizerService is not { } organizerService)
        {
            return new DesktopOrganizationUndoResult(
                DesktopOrganizationUndoOutcome.Failed,
                Error: "host-unavailable");
        }

        var coordinator = new DesktopOrganizationCoordinator(
            _settingsService,
            fileService,
            manager,
            organizerService,
            _localizationService);
        try
        {
            await coordinator.UndoAsync(historyId, (IntPtr)ownerWindowHandle);
            return new DesktopOrganizationUndoResult(DesktopOrganizationUndoOutcome.Completed);
        }
        catch (DesktopOrganizationIncompleteUndoException ex)
        {
            return new DesktopOrganizationUndoResult(
                DesktopOrganizationUndoOutcome.Incomplete,
                ex.RestoredCount,
                ex.RemainingCount);
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopOrganization] Undo from settings failed: {ex}");
            return new DesktopOrganizationUndoResult(
                DesktopOrganizationUndoOutcome.Failed,
                Error: ex.Message);
        }
    }

    public async Task<DesktopOrganizationUndoResult> AbandonDesktopOrganizationUndoAsync(string historyId)
    {
        if (_widgetManager is not { } manager ||
            _fileService is not { } fileService ||
            _organizerService is not { } organizerService)
        {
            return new DesktopOrganizationUndoResult(
                DesktopOrganizationUndoOutcome.Failed,
                Error: "host-unavailable");
        }

        var coordinator = new DesktopOrganizationCoordinator(
            _settingsService,
            fileService,
            manager,
            organizerService,
            _localizationService);
        try
        {
            await coordinator.AbandonUndoAsync(historyId);
            return new DesktopOrganizationUndoResult(DesktopOrganizationUndoOutcome.Completed);
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopOrganization] Abandon undo from settings failed: {ex}");
            return new DesktopOrganizationUndoResult(
                DesktopOrganizationUndoOutcome.Failed,
                Error: ex.Message);
        }
    }
}
