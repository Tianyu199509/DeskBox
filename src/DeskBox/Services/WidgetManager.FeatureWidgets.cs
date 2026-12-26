// Copyright (c) DeskBox. All rights reserved.

using DeskBox.Models;
using DeskBox.Services.ShellIntegration;
using DeskBox.Helpers;
using DeskBox.Controls.WidgetContents;
using DeskBox.Platform;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Services;

public sealed record GlanceWidgetInstanceInfo(
    string Id,
    string Name,
    bool IsEnabled);

internal sealed record TodoReminderTargetPresentationResult(
    string WidgetId,
    string? ItemId,
    long WindowHandle,
    bool Visible,
    bool HasXamlRoot,
    bool ItemPresented,
    bool TargetPresented);

/// <summary>
/// Partial class containing FeatureWidgets logic for WidgetManager.
/// </summary>
public sealed partial class WidgetManager
{

    private readonly Dictionary<WidgetKind, bool> _lastFeatureWidgetEnabledStates = new();
    private readonly Dictionary<WidgetKind, SemaphoreSlim> _featureWidgetUpdateLocks =
        FeatureWidgetSettings.FeatureKinds.ToDictionary(
            kind => kind,
            _ => new SemaphoreSlim(1, 1));
    private readonly Dictionary<WidgetKind, FeatureWidgetHandler> _featureWidgetHandlers;
    private readonly Dictionary<WidgetKind, WidgetWindowProvider> _windowProviders;
    private bool _isApplyingAppearancePreview;

    private Dictionary<WidgetKind, FeatureWidgetHandler> CreateFeatureWidgetHandlers()
    {
        FeatureWidgetHandler[] handlers =
        [
            new(
                WidgetKind.QuickCapture,
                async reveal => await CreateOrShowQuickCaptureWidgetAsync(reveal, revealPeers: false),
                SetQuickCaptureEnabledAsync,
                CloseLoadedQuickCaptureWidgets),
            new(
                WidgetKind.Todo,
                async _ => await CreateTodoWidgetAsync(revealPeers: false),
                SetTodoEnabledAsync,
                () => HideAndCloseFeatureWidgetAsync(WidgetKind.Todo)),
            new(
                WidgetKind.Music,
                async _ => await CreateSingletonContentFeatureWidgetAsync(WidgetKind.Music, revealPeers: false),
                SetContentFeatureWidgetEnabledAsync,
                () => HideAndCloseFeatureWidgetAsync(WidgetKind.Music)),
            new(
                WidgetKind.Weather,
                async _ => await CreateSingletonContentFeatureWidgetAsync(WidgetKind.Weather, revealPeers: false),
                SetWeatherFeatureWidgetEnabledAsync,
                () => HideAndCloseFeatureWidgetAsync(WidgetKind.Weather)),
            new(
                WidgetKind.Clipboard,
                async _ => await CreateSingletonContentFeatureWidgetAsync(WidgetKind.Clipboard, revealPeers: false),
                SetClipboardFeatureWidgetEnabledAsync,
                () => HideAndCloseFeatureWidgetAsync(WidgetKind.Clipboard)),
            new(
                WidgetKind.Search,
                async _ => await CreateSingletonContentFeatureWidgetAsync(WidgetKind.Search, revealPeers: false),
                SetSearchFeatureWidgetEnabledAsync,
                () => HideAndCloseFeatureWidgetAsync(WidgetKind.Search)),
            new(
                WidgetKind.Glance,
                reveal => CreateOrShowGlanceWidgetsAsync(reveal, revealPeers: false),
                SetGlanceFeatureWidgetEnabledAsync,
                () => CloseLoadedFeatureWidgetWindows(WidgetKind.Glance)),
            new(
                WidgetKind.Custom,
                reveal => CreateOrShowCustomWidgetsAsync(reveal, revealPeers: false),
                SetCustomFeatureWidgetEnabledAsync,
                () => CloseLoadedFeatureWidgetWindows(WidgetKind.Custom))
        ];

        return handlers.ToDictionary(handler => handler.WidgetKind);
    }

    private (double Width, double Height) GetDefaultFeatureWidgetSize(WidgetKind kind)
    {
        return kind switch
        {
            WidgetKind.Todo => (
                Math.Max(_settingsService.Settings.WidgetShell.DefaultWidgetWidth, 320),
                Math.Max(_settingsService.Settings.WidgetShell.DefaultWidgetHeight, 420)),
            WidgetKind.Music => (380, 190),
            WidgetKind.Weather => (200, 200),
            WidgetKind.Glance => (360, 260),
            WidgetKind.Custom => (360, 460),
            WidgetKind.Clipboard => (320, 420),
            WidgetKind.Search => (420, 290),
            _ => (
                _settingsService.Settings.WidgetShell.DefaultWidgetWidth,
                _settingsService.Settings.WidgetShell.DefaultWidgetHeight)
        };
    }

    private void ApplyFeatureWidgetEnabledState(WidgetKind kind, bool enabled)
    {
        if (!UiDispatch.HasAccess)
        {
            UiDispatch.RunOrDefer(() => ApplyFeatureWidgetEnabledState(kind, enabled));
            return;
        }

        if (!enabled)
        {
            if (_featureWidgetHandlers.TryGetValue(kind, out var handler))
            {
                handler.HideLoaded();
            }
            else
            {
                HideAndCloseFeatureWidgetAsync(kind);
            }

            return;
        }

        CreateOrShowFeatureWidgetAsync(kind).ContinueWith(
            task =>
            {
                if (task.Exception is not null)
                {
                    App.Log($"[WidgetManager] Failed to show feature widget after enabling kind={kind}: {task.Exception}");
                }
            },
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public async Task<ContentWidgetWindow> CreateOrShowQuickCaptureWidgetAsync(
        bool reveal = true, bool focusNewInput = false, bool? revealPeers = null)
    {
        var cells = !_settingsService.Settings.Widgets.Any(w => w.WidgetKind == WidgetKind.QuickCapture)
            ? await ReadCreationHintsAsync() : [];
        SetFeatureWidgetEnabledState(WidgetKind.QuickCapture, true);
        RestoreDeletedQuickCaptureConfigs();

        var config = _settingsService.Settings.Widgets.FirstOrDefault(widget =>
            widget.WidgetKind == WidgetKind.QuickCapture);
        bool isNewConfig = config is null;

        if (config is null)
        {
            config = new WidgetConfig
            {
                Name = _localizationService.T("QuickCapture.Name"),
                WidgetKind = WidgetKind.QuickCapture,
                BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
                Width = _settingsService.Settings.DefaultWidgetWidth,
                Height = _settingsService.Settings.DefaultWidgetHeight
            };
            ApplyNewWidgetPlacement(config, new() { IconCells = cells });
            _settingsService.Settings.Widgets.Add(config);
        }

        // Deep review R18 (item C): batch "open all" over N quick-capture
        // results re-enters here N times against the same single widget —
        // an unconditional full-graph save per item was pure write
        // amplification. Save only when this call actually changed
        // durable state (creation or visibility/disabled flip).
        bool durableStateChanged = isNewConfig || config.IsDisabled || !config.IsVisible;
        config.IsDisabled = false;
        config.IsVisible = true;
        if (durableStateChanged)
        {
            await _settingsService.SaveAsync();
        }

        if (isNewConfig)
        {
            await SeedQuickCaptureGuideAsync();
        }
        if (reveal && (revealPeers ?? isNewConfig))
        {
            var batchWindow = await RevealCreatedOrEnabledAsync(config, reenable: !isNewConfig);
            if (focusNewInput) batchWindow.TriggerAddAction();
            return batchWindow;
        }
        if (WidgetGroupSettings.FindByMember(_settingsService.Settings, config.Id) is { } qcGroup)
        {
            if (reveal)
            {
                await ShowWidgetAsync(config.Id, reveal: true, autoRestoreOnReveal: false);
            }
            else if (qcGroup.IsVisible && GetLoadedWindow(qcGroup.ActiveMemberId) is null)
            {
                _ = await ShowGroupActiveWindowAsync(qcGroup);
            }

            if (GetLoadedWindow(qcGroup.ActiveMemberId) is ContentWidgetWindow groupWindow)
            {
                if (focusNewInput &&
                    string.Equals(qcGroup.ActiveMemberId, config.Id, StringComparison.Ordinal))
                {
                    groupWindow.TriggerAddAction();
                }

                return groupWindow;
            }
        }

        var window = await CreateContentWidgetFromConfigAsync(config);
        if (reveal)
        {
            window.RevealFromTray(autoRestore: false);
        }

        if (focusNewInput)
        {
            window.TriggerAddAction();
        }

        return window;
    }

    public async Task<ContentWidgetWindow> CreateTodoWidgetAsync(
        string? name = null, bool focusNewInput = false, bool? revealPeers = null)
    {
        var cells = !_settingsService.Settings.Widgets.Any(w => w.WidgetKind == WidgetKind.Todo && !IsDeleted(w.Id))
            ? await ReadCreationHintsAsync() : [];
        SetFeatureWidgetEnabledState(WidgetKind.Todo, true);
        CustomWidgetHostSnapshotService.RegisterTodoWidgetRefresher(RefreshTodoWidgetAsync);
        CustomWidgetHostSnapshotService.RegisterTodoLiveMutationBridge(CreateTodoLiveMutationBridge());

        // Single-instance: show existing Todo if one exists
        var existingConfig = _settingsService.Settings.WidgetLayout.Widgets
            .FirstOrDefault(w => w.WidgetKind == WidgetKind.Todo && !IsDeleted(w.Id));
        if (existingConfig is not null)
        {
            await TryAdoptOrphanedTodoStoreAsync(existingConfig);
            if (revealPeers == true)
            {
                var batchWindow = await RevealCreatedOrEnabledAsync(existingConfig, reenable: true);
                if (focusNewInput) batchWindow.TriggerAddAction();
                return batchWindow;
            }
            await ShowWidgetAsync(existingConfig.Id, reveal: true, autoRestoreOnReveal: false);
            if (_contentWidgets.TryGetValue(existingConfig.Id, out var existing))
            {
                if (focusNewInput)
                {
                    existing.TriggerAddAction();
                }

                return existing;
            }

            if (WidgetGroupSettings.FindByMember(_settingsService.Settings, existingConfig.Id) is { } todoGroup &&
                GetLoadedWindow(todoGroup.ActiveMemberId) is ContentWidgetWindow groupedTodoWindow)
            {
                return groupedTodoWindow;
            }
        }

        name = string.IsNullOrWhiteSpace(name)
            ? _localizationService.T("Todo.Title")
            : name;

        var config = new WidgetConfig
        {
            Name = name,
            WidgetKind = WidgetKind.Todo,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            Width = Math.Max(_settingsService.Settings.DefaultWidgetWidth, 320),
            Height = Math.Max(_settingsService.Settings.DefaultWidgetHeight, 420)
        };

        ApplyNewWidgetPlacement(config, new() { IconCells = cells });
        _settingsService.Settings.Widgets.Add(config);
        await _settingsService.SaveAsync();
        await TryAdoptOrphanedTodoStoreAsync(config);
        await SeedTodoGuideAsync(config);

        var window = await PresentNewWidgetAsync(config, revealPeers ?? true);
        if (focusNewInput)
        {
            window.TriggerAddAction();
        }

        return window;
    }

    private async Task SeedQuickCaptureGuideAsync()
    {
        try
        {
            await WidgetFirstRunGuideFactory.EnsureQuickCaptureGuideAsync(
                _quickCaptureService,
                _localizationService);
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetManager] Failed to seed Quick Capture guide: {ex}");
        }
    }

    /// <summary>
    /// A brand-new Todo widget gets a brand-new id — but a cloud restore
    /// may already have parked todo stores under foreign source ids
    /// (unmapped orphans). Adopt the newest one so the restored data shows
    /// up instead of the widget appearing empty. Runs before the guide
    /// seed: a store with items suppresses the guide automatically.
    /// </summary>
    private async Task TryAdoptOrphanedTodoStoreAsync(WidgetConfig config)
    {
        try
        {
            string widgetsRoot = CustomWidgetHostSnapshotService.ResolveWidgetsRootForSettings(_settingsService);
            var claimedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (WidgetConfig widget in _settingsService.Settings.Widgets)
            {
                claimedIds.Add(widget.Id);
            }

            foreach (string deletedId in _settingsService.Settings.DeletedWidgetIds ?? [])
            {
                claimedIds.Add(deletedId);
            }

            await TodoWidgetStore.TryAdoptOrphanedStoreAsync(
                widgetsRoot,
                config.Id,
                claimedIds);

            if (!string.Equals(config.Id, CustomWidgetHostSnapshotService.FallbackTodoWidgetId, StringComparison.OrdinalIgnoreCase) &&
                CustomWidgetHostSnapshotService.HasHeadlessDefaultTodoStore(widgetsRoot))
            {
                await MergeAndRemoveHeadlessDefaultTodoStoreAsync(widgetsRoot, config.Id);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetManager] Orphaned todo store adoption failed: {ex.Message}");
        }
    }

    private async Task MergeAndRemoveHeadlessDefaultTodoStoreAsync(string widgetsRoot, string targetWidgetId)
    {
        string orphanId = CustomWidgetHostSnapshotService.FallbackTodoWidgetId;
        var orphanStore = new TodoWidgetStore(widgetsRoot, orphanId);
        TodoWidgetData orphanData = await orphanStore.LoadAsync();
        List<TodoItem> orphanLiveItems = (orphanData.Items ?? [])
            .Where(static i => i is not null && !i.IsDeleted && !string.IsNullOrWhiteSpace(i.Text))
            .ToList();

        if (orphanLiveItems.Count > 0)
        {
            var targetStore = new TodoWidgetStore(widgetsRoot, targetWidgetId);
            TodoWidgetData targetData = await targetStore.LoadAsync();
            targetData.Items ??= [];

            var existingIds = targetData.Items
                .Where(static i => i is not null && !string.IsNullOrWhiteSpace(i.Id))
                .Select(static i => i.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            int nextSortOrder = targetData.Items
                .Where(static i => i is not null && !i.IsDeleted)
                .Select(static i => i.SortOrder)
                .DefaultIfEmpty(-1)
                .Max() + 1;
            int mergedCount = 0;

            foreach (TodoItem orphanItem in orphanLiveItems)
            {
                if (!existingIds.Add(orphanItem.Id))
                {
                    continue;
                }

                TodoItem cloned = TodoWidgetStore.CloneItem(orphanItem);
                cloned.SortOrder = nextSortOrder++;
                if (cloned.Attachments is { Count: > 0 })
                {
                    var migratedAttachments = new List<TodoAttachment>(cloned.Attachments.Count);
                    foreach (TodoAttachment att in cloned.Attachments)
                    {
                        if (att is null || string.IsNullOrWhiteSpace(att.FilePath))
                        {
                            continue;
                        }

                        if (att.IsManagedCopy && File.Exists(att.FilePath))
                        {
                            TodoAttachment? imported = await AttachmentStorageService.ImportPathAsync(
                                att.FilePath,
                                Path.Combine(targetStore.AttachmentDirectory, cloned.Id),
                                copyToManagedStorage: true);
                            if (imported is not null)
                            {
                                migratedAttachments.Add(imported);
                                continue;
                            }
                        }

                        migratedAttachments.Add(att.Clone());
                    }

                    cloned.Attachments = migratedAttachments;
                }

                targetData.Items.Add(cloned);
                mergedCount++;
            }

            if (mergedCount > 0)
            {
                await targetStore.SaveAsync(targetData);
                if (FindLiveTodoAdapterWithHost(targetWidgetId).Adapter is not null)
                {
                    await RefreshTodoWidgetAsync(targetWidgetId);
                }

                App.Log($"[WidgetManager] Merged {mergedCount} headless '{orphanId}' item(s) into native Todo '{targetWidgetId}'.");
            }
        }

        await TodoWidgetStore.DeleteForWidgetAsync(widgetsRoot, orphanId);
    }

    private async Task SeedTodoGuideAsync(WidgetConfig config)
    {
        try
        {
            await WidgetFirstRunGuideFactory.EnsureTodoGuideAsync(
                new TodoWidgetStore(config.Id),
                _localizationService);
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetManager] Failed to seed Todo guide: {ex}");
        }
    }

    internal async Task<TodoReminderTargetPresentationResult> ShowTodoReminderTargetAsync(
        string? widgetId,
        string? itemId,
        bool preferTodayFilter)
    {
        ContentWidgetWindow? window = null;
        if (!string.IsNullOrWhiteSpace(widgetId))
        {
            var config = _settingsService.Settings.Widgets.FirstOrDefault(widget =>
                widget.WidgetKind == WidgetKind.Todo &&
                string.Equals(widget.Id, widgetId, StringComparison.Ordinal) &&
                !IsDeleted(widget.Id));

            if (config is not null)
            {
                SetFeatureWidgetEnabledState(WidgetKind.Todo, true);
                await ShowWidgetAsync(
                    config.Id,
                    reveal: true,
                    autoRestoreOnReveal: false);
                _contentWidgets.TryGetValue(config.Id, out window);
            }
        }

        window ??= await CreateTodoWidgetAsync();
        await window.ContentReadyTask;
        window.PrepareSurfaceForExternalInteraction();
        if (window.CurrentContent?.View is TodoWidgetContent todoContent)
        {
            bool surfaceLoaded = await WaitForTodoReminderSurfaceLoadedAsync(
                todoContent);
            bool itemPresented = todoContent.RevealReminderItem(
                itemId,
                preferTodayFilter);
            bool surfaceReady = surfaceLoaded &&
                await WaitForTodoReminderSurfaceCommitAsync(todoContent);
            bool requiresItem = !string.IsNullOrWhiteSpace(itemId);
            bool targetPresented = window.Visible &&
                surfaceReady &&
                (!requiresItem || itemPresented);
            return new TodoReminderTargetPresentationResult(
                window.Identity.WidgetId,
                itemId,
                window.WindowHandle.ToInt64(),
                window.Visible,
                HasXamlRoot: surfaceReady,
                ItemPresented: itemPresented,
                TargetPresented: targetPresented);
        }

        return new TodoReminderTargetPresentationResult(
            window.Identity.WidgetId,
            itemId,
            window.WindowHandle.ToInt64(),
            window.Visible,
            HasXamlRoot: false,
            ItemPresented: false,
            TargetPresented: false);
    }

    internal async Task<bool> ShowCustomWidgetTargetAsync(string? widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return false;
        }

        WidgetConfig? config = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(widget =>
            widget.WidgetKind == WidgetKind.Custom &&
            string.Equals(widget.Id, widgetId, StringComparison.Ordinal) &&
            !IsDeleted(widget.Id));
        if (config is null)
        {
            return false;
        }

        if (config.IsDisabled)
        {
            config.IsDisabled = false;
            await _settingsService.SaveAsync();
        }

        await ShowWidgetAsync(
            config.Id,
            reveal: true,
            autoRestoreOnReveal: true);
        if (_contentWidgets.TryGetValue(config.Id, out ContentWidgetWindow? window) && window is not null)
        {
            await window.ContentReadyTask;
            window.PrepareSurfaceForExternalInteraction();
            return true;
        }

        return false;
    }

    private static async Task<bool> WaitForTodoReminderSurfaceLoadedAsync(
        TodoWidgetContent content)
    {
        if (content.IsLoaded && content.XamlRoot is not null)
        {
            return true;
        }

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler loaded = (_, _) => completion.TrySetResult();
        content.Loaded += loaded;
        try
        {
            if (content.IsLoaded && content.XamlRoot is not null)
            {
                return true;
            }

            Task completed = await Task.WhenAny(
                completion.Task,
                Task.Delay(TimeSpan.FromSeconds(3)));
            return ReferenceEquals(completed, completion.Task) &&
                content.IsLoaded &&
                content.XamlRoot is not null;
        }
        finally
        {
            content.Loaded -= loaded;
        }
    }

    internal static async Task<bool> WaitForTodoReminderSurfaceCommitAsync(
        TodoWidgetContent content)
    {
        if (!content.IsLoaded || content.XamlRoot is null)
        {
            return false;
        }

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int committedFrameCount = 0;
        EventHandler<object>? rendering = null;
        rendering = (_, _) =>
        {
            if (!content.IsLoaded || content.XamlRoot is null)
            {
                committedFrameCount = 0;
                return;
            }

            if (++committedFrameCount >= 2)
            {
                completion.TrySetResult();
            }
        };

        CompositionTarget.Rendering += rendering;
        try
        {
            Task completed = await Task.WhenAny(
                completion.Task,
                Task.Delay(TimeSpan.FromSeconds(3)));
            return ReferenceEquals(completed, completion.Task) &&
                content.IsLoaded &&
                content.XamlRoot is not null;
        }
        finally
        {
            CompositionTarget.Rendering -= rendering;
        }
    }

    private string GetDefaultFeatureWidgetTitle(WidgetKind kind, WidgetContentDescriptor descriptor)
    {
        string key = kind switch
        {
            WidgetKind.Todo => "Todo.Title",
            WidgetKind.Music => "Music.Title",
            WidgetKind.Weather => "Weather.Title",
            WidgetKind.Glance => "Glance.Title",
            WidgetKind.Custom => "CustomWidget.Title",
            WidgetKind.Clipboard => "Clipboard.Title",
            WidgetKind.Search => "Search.Title",
            WidgetKind.Tags => "Tags.Title",
            WidgetKind.SystemMonitor => "SystemMonitor.Title",
            _ => string.Empty
        };

        if (!string.IsNullOrWhiteSpace(key))
        {
            string localized = _localizationService.T(key);
            if (!string.IsNullOrWhiteSpace(localized))
            {
                return localized;
            }
        }

        return descriptor.DefaultTitle;
    }

    private async Task<ContentWidgetWindow> CreateSingletonContentFeatureWidgetAsync(
        WidgetKind kind, bool revealPeers = true)
    {
        if (!IsContentFeatureWidgetKind(kind))
        {
            throw new NotSupportedException($"Widget kind '{kind}' is not a content feature widget.");
        }

        var cells = !_settingsService.Settings.Widgets.Any(w => w.WidgetKind == kind && !IsDeleted(w.Id))
            ? await ReadCreationHintsAsync() : [];
        await CommitFeatureWidgetStateAsync(kind, true);

        var existingConfig = _settingsService.Settings.WidgetLayout.Widgets
            .FirstOrDefault(w => w.WidgetKind == kind && !IsDeleted(w.Id));
        if (existingConfig is not null)
        {
            if (revealPeers)
                return await RevealCreatedOrEnabledAsync(existingConfig, reenable: true);
            await ShowWidgetAsync(existingConfig.Id, reveal: true, autoRestoreOnReveal: false);
            if (_contentWidgets.TryGetValue(existingConfig.Id, out var existing))
            {
                return existing;
            }

            if (WidgetGroupSettings.FindByMember(_settingsService.Settings, existingConfig.Id) is { } singletonGroup &&
                GetLoadedWindow(singletonGroup.ActiveMemberId) is ContentWidgetWindow groupedSingletonWindow)
            {
                return groupedSingletonWindow;
            }
        }

        var descriptor = new WidgetContentFactory(_localizationService).GetDescriptor(kind);
        var config = new WidgetConfig
        {
            Name = GetDefaultFeatureWidgetTitle(kind, descriptor),
            WidgetKind = kind,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            Width = kind switch
            {
                WidgetKind.Music => 380,
                WidgetKind.Weather => 200,
                WidgetKind.Glance => 360,
                WidgetKind.Custom => 360,
                WidgetKind.Clipboard => 320,
                WidgetKind.Search => 420,
                _ => Math.Max(_settingsService.Settings.DefaultWidgetWidth, 320)
            },
            Height = kind switch
            {
                WidgetKind.Music => 190,
                WidgetKind.Weather => 200,
                WidgetKind.Glance => 260,
                WidgetKind.Custom => 460,
                WidgetKind.Clipboard => 420,
                WidgetKind.Search => 290,
                _ => Math.Max(_settingsService.Settings.DefaultWidgetHeight, 360)
            }
        };
        ApplyDefaultFeatureWidgetChromeMode(config, kind);

        ApplyNewWidgetPlacement(config, new() { IconCells = cells });
        _settingsService.Settings.Widgets.Add(config);
        await _settingsService.SaveAsync();

        return await PresentNewWidgetAsync(config, revealPeers);
    }

    public IReadOnlyList<GlanceWidgetInstanceInfo> GetGlanceWidgetInstances()
    {
        List<GlanceWidgetInstanceInfo> instances = [];
        _settingsService.MutateGraphUnderLock(() =>
        {
            bool featureEnabled = GetFeatureWidgetEnabledState(WidgetKind.Glance);
            instances = _settingsService.Settings.Widgets
                .Where(widget => widget.WidgetKind == WidgetKind.Glance && !IsDeleted(widget.Id))
                .Select(widget => new GlanceWidgetInstanceInfo(
                    widget.Id,
                    widget.Name,
                    featureEnabled && !widget.IsDisabled))
                .ToList();
        });
        return instances;
    }

    public bool IsGlanceFeatureEnabled
    {
        get
        {
            bool enabled = false;
            _settingsService.MutateGraphUnderLock(() => enabled = GetFeatureWidgetEnabledState(WidgetKind.Glance));
            return enabled;
        }
    }

    public async Task<GlanceWidgetInstanceInfo> CreateGlanceWidgetAsync(
        string? sourceWidgetId = null, bool revealPeers = true)
    {
        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => CreateGlanceWidgetAsync(sourceWidgetId, revealPeers));
        }

        WidgetConfig? sourceConfig = string.IsNullOrWhiteSpace(sourceWidgetId)
            ? null
            : _settingsService.Settings.Widgets.FirstOrDefault(widget =>
                widget.WidgetKind == WidgetKind.Glance &&
                string.Equals(widget.Id, sourceWidgetId, StringComparison.Ordinal) &&
                !IsDeleted(widget.Id));
        if (!string.IsNullOrWhiteSpace(sourceWidgetId) && sourceConfig is null)
        {
            throw new InvalidOperationException($"Glance widget '{sourceWidgetId}' was not found.");
        }

        bool featureEnabled = GetFeatureWidgetEnabledState(WidgetKind.Glance);
        WidgetConfig? placementSource = sourceConfig ?? _settingsService.Settings.Widgets
            .LastOrDefault(widget => widget.WidgetKind == WidgetKind.Glance && !IsDeleted(widget.Id));
        var config = new WidgetConfig
        {
            Name = GetUniqueGlanceWidgetName(),
            IsDefaultTitle = placementSource is null,
            WidgetKind = WidgetKind.Glance,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            X = (placementSource?.X ?? 100) + (placementSource is null ? 0 : 24),
            Y = (placementSource?.Y ?? 100) + (placementSource is null ? 0 : 24),
            Width = sourceConfig?.Width ?? 360,
            Height = sourceConfig?.Height ?? 260,
            ViewMode = sourceConfig?.ViewMode ?? ViewMode.Icon,
            IsVisible = featureEnabled,
            IsDisabled = !featureEnabled,
            Metadata = sourceConfig?.Metadata.ToDictionary(
                entry => entry.Key,
                entry => entry.Value,
                StringComparer.Ordinal) ?? []
        };
        ApplyDefaultFeatureWidgetChromeMode(config, WidgetKind.Glance);

        GlanceWidgetData data = sourceConfig is null
            ? new GlanceWidgetData()
            : await GlanceWidgetStore.ForWidget(sourceConfig.Id).LoadAsync();
        await GlanceWidgetStore.ForWidget(config.Id).SaveAsync(data);

        ApplyNewWidgetPlacement(config, new(SourceSurfaceId: sourceWidgetId) { IconCells = await ReadCreationHintsAsync() });
        _settingsService.Settings.Widgets.Add(config);
        await _settingsService.SaveAsync();

        if (featureEnabled)
        {
            await PresentNewWidgetAsync(config, revealPeers);
        }

        App.Log(
            $"[WidgetManager] Glance instance created id={config.Id} " +
            $"source={sourceConfig?.Id ?? "default"} enabled={featureEnabled}");
        return new GlanceWidgetInstanceInfo(config.Id, config.Name, featureEnabled);
    }

    public async Task SetGlanceWidgetInstanceEnabledAsync(string widgetId, bool enabled)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => SetGlanceWidgetInstanceEnabledAsync(widgetId, enabled));
            return;
        }

        WidgetConfig? config = _settingsService.Settings.Widgets.FirstOrDefault(widget =>
            widget.WidgetKind == WidgetKind.Glance &&
            string.Equals(widget.Id, widgetId, StringComparison.Ordinal) &&
            !IsDeleted(widget.Id));
        if (config is null)
        {
            return;
        }

        if (enabled && !GetFeatureWidgetEnabledState(WidgetKind.Glance))
        {
            App.Log($"[WidgetManager] Ignored Glance instance toggle while master is off id={widgetId}");
            return;
        }

        if (enabled)
        {
            config.IsDisabled = false;
            config.IsVisible = true;
            await _settingsService.SaveAsync();
            await RevealCreatedOrEnabledAsync(config, reenable: true);
        }
        else
        {
            await RemoveWidgetFromGroupAsync(config.Id, revealStandalone: false);
            config.IsDisabled = true;
            config.IsVisible = false;
            if (_contentWidgets.TryGetValue(config.Id, out ContentWidgetWindow? window))
            {
                CloseFeatureWidgetInstance(window);
            }

            await _settingsService.SaveAsync();
        }

        App.Log($"[WidgetManager] Glance instance enabled={enabled} id={widgetId}");
    }

    public async Task<bool> LocateGlanceWidgetAsync(string widgetId)
    {
        if (!GetFeatureWidgetEnabledState(WidgetKind.Glance))
        {
            return false;
        }

        return await ShowWidgetAsync(widgetId, reveal: true, autoRestoreOnReveal: false);
    }

    public Task RemoveGlanceWidgetAsync(string widgetId) => RemoveWidgetAsync(widgetId);

    private string GetUniqueGlanceWidgetName()
    {
        string baseName = GetDefaultFeatureWidgetTitle(
            WidgetKind.Glance,
            new WidgetContentFactory(_localizationService).GetDescriptor(WidgetKind.Glance));
        HashSet<string> existingNames = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.Glance && !IsDeleted(widget.Id))
            .Select(widget => widget.Name)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!existingNames.Contains(baseName))
        {
            return baseName;
        }

        for (int index = 2; ; index++)
        {
            string candidate = $"{baseName} {index}";
            if (!existingNames.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private async Task<IDesktopWidgetWindow?> CreateOrShowGlanceWidgetsAsync(bool reveal, bool revealPeers = true)
    {
        SetFeatureWidgetEnabledState(WidgetKind.Glance, true);
        List<WidgetConfig> configs = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.Glance && !IsDeleted(widget.Id))
            .ToList();
        if (configs.Count == 0)
        {
            GlanceWidgetInstanceInfo created = await CreateGlanceWidgetAsync(revealPeers: reveal && revealPeers);
            return _contentWidgets.GetValueOrDefault(created.Id);
        }

        List<WidgetConfig> activeConfigs = configs
            .Where(config => !IsCustomWidgetParkedByUser(config))
            .ToList();
        // A master switch never overrides a deliberate per-instance opt-out.

        foreach (WidgetConfig parkedConfig in configs.Except(activeConfigs))
        {
            parkedConfig.IsDisabled = true;
            parkedConfig.IsVisible = false;
        }

        ApplyGlanceMasterState(activeConfigs, enabled: true);

        await _settingsService.SaveAsync();
        if (reveal) await PresentEnabledInstancesAsync(activeConfigs, revealPeers);

        return activeConfigs
            .Select(config => _contentWidgets.GetValueOrDefault(config.Id))
            .FirstOrDefault(window => window is not null);
    }

    private const string CustomParkedByUserMetadataKey = "custom.parkedByUser";

    private static bool IsCustomWidgetParkedByUser(WidgetConfig config) =>
        config.Metadata.TryGetValue(CustomParkedByUserMetadataKey, out string? parked) &&
        string.Equals(parked, "true", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<GlanceWidgetInstanceInfo> GetCustomWidgetInstances()
    {
        bool featureEnabled = GetFeatureWidgetEnabledState(WidgetKind.Custom);
        return _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.Custom && !IsDeleted(widget.Id))
            .Select(widget => new GlanceWidgetInstanceInfo(
                widget.Id,
                widget.Name,
                featureEnabled && !widget.IsDisabled))
            .ToList();
    }

    public async Task<GlanceWidgetInstanceInfo> CreateCustomWidgetAsync(
        string? templateOrPackageSpec = null,
        string? logicJsOverride = null,
        bool hasLogicJsOverride = false,
        CustomWidgetLocaleCatalog? localesOverride = null,
        bool hasLocalesOverride = false,
        IReadOnlyDictionary<string, string>? initialSettings = null,
        IReadOnlyDictionary<string, string>? initialSecrets = null,
        bool allowTrustedJsonAuthoring = false,
        bool revealPeers = true)
    {
        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => CreateCustomWidgetAsync(
                templateOrPackageSpec,
                logicJsOverride,
                hasLogicJsOverride,
                localesOverride,
                hasLocalesOverride,
                initialSettings,
                initialSecrets,
                allowTrustedJsonAuthoring,
                revealPeers));
        }

        if (!GetFeatureWidgetEnabledState(WidgetKind.Custom))
        {
            SetFeatureWidgetEnabledState(WidgetKind.Custom, true);
        }

        string templateId = CustomWidgetTemplates.SystemPulseTemplateId;
        string? importedManifestJson = null;
        string? importedLogicJs = null;
        CustomWidgetLocaleCatalog? importedLocales = null;
        CustomWidgetManifest? importedManifest = null;

        if (!string.IsNullOrWhiteSpace(templateOrPackageSpec))
        {
            if (templateOrPackageSpec.StartsWith("update:", StringComparison.OrdinalIgnoreCase))
            {
                string rest = templateOrPackageSpec["update:".Length..];
                int sep = rest.IndexOf(':');
                if (sep > 0 && sep < rest.Length - 1)
                {
                    string targetWidgetId = rest[..sep].Trim();
                    string updatedJson = rest[(sep + 1)..];
                    GlanceWidgetInstanceInfo updatedInfo = await UpdateCustomWidgetManifestAsync(
                        targetWidgetId,
                        updatedJson,
                        resizeToDefault: false,
                        reveal: true);
                    if (initialSettings is { Count: > 0 } || initialSecrets is { Count: > 0 })
                    {
                        await ApplyCustomWidgetMutationAsync(new Contracts.CustomWidgetSettingsMutation(
                            updatedInfo.Id,
                            initialSettings?.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal),
                            initialSecrets?.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal)));
                    }

                    return updatedInfo;
                }
            }
            else if (templateOrPackageSpec.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                string filePath = templateOrPackageSpec["file:".Length..];
                CustomWidgetImportedBundle bundle = await CustomWidgetPackageService.ReadPackageBundleAsync(filePath);
                importedManifest = bundle.Manifest;
                importedManifestJson = bundle.RawJson;
                importedLogicJs = bundle.LogicJs;
                importedLocales = bundle.Locales;
                templateId = importedManifest.Id;
            }
            else if (templateOrPackageSpec.StartsWith("json:", StringComparison.OrdinalIgnoreCase))
            {
                string rawJson = templateOrPackageSpec["json:".Length..];
                CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(rawJson);
                if (parsed.Manifest is null || parsed.Diagnostics.Any(d => d.IsError))
                {
                    string msg = parsed.Diagnostics.FirstOrDefault(d => d.IsError)?.Message ?? "Invalid manifest.json";
                    throw new InvalidDataException(msg);
                }

                importedManifest = parsed.Manifest;
                importedManifestJson = rawJson;
                templateId = importedManifest.Id;
            }
            else
            {
                var (resolved, _) = await CustomWidgetRemoteCatalogService.Shared.ResolveInstallationAsync(
                    templateOrPackageSpec, _localizationService.CurrentCultureName);
                CustomWidgetTemplateBundle tplBundle = resolved ?? throw new InvalidDataException(
                    _localizationService.Format("CustomWidget.Protocol.TemplateNotFoundFormat", templateOrPackageSpec));
                templateId = tplBundle.Id;
                CustomWidgetParseResult tplParsed = CustomWidgetManifestParser.Parse(tplBundle.ManifestJson);
                if (tplParsed.Manifest is null || tplParsed.Diagnostics.Any(d => d.IsError))
                    throw new InvalidDataException(tplParsed.Diagnostics.FirstOrDefault(d => d.IsError)?.Message ?? "Invalid template.");
                importedManifest = tplParsed.Manifest;
                importedManifestJson = CustomWidgetManifestMetadataStamper.StampProvenance(
                    tplBundle.ManifestJson,
                    origin: CustomWidgetOriginKinds.Official,
                    isCustomized: false);
                importedLocales = tplBundle.Locales;
                importedLogicJs = tplBundle.LogicJs;
            }
        }

        if (hasLogicJsOverride)
        {
            importedLogicJs = logicJsOverride;
        }
        if (hasLocalesOverride)
        {
            importedLocales = localesOverride;
        }
        if (importedManifest is not null && importedLocales is { HasAnyLocale: true })
        {
            importedManifest = importedManifest.WithLocales(importedLocales);
        }

        CustomWidgetCatalogEntry? catalogEntry = CustomWidgetRemoteCatalogService.Shared
            .GetMergedOfficialTemplates()
            .FirstOrDefault(e =>
                string.Equals(e.Id, templateId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.ManifestId, templateId, StringComparison.OrdinalIgnoreCase));
        if (catalogEntry is { IsRemoteOnly: true, RequiresClientUpgrade: true })
        {
            throw new InvalidOperationException(
                $"Template '{templateId}' requires DeskBox {catalogEntry.UpgradeRequirementLabel}.");
        }
        CustomWidgetPresetInfo? preset = CustomWidgetTemplates.MatchPresetOrNull(templateId);
        string baseTitle = importedManifest?.ResolveLocalizedName(_localizationService.CurrentCultureName) ??
                           catalogEntry?.ResolveDisplayName(_localizationService) ??
                           (preset is not null ? _localizationService.T(preset.NameKey) : null) ??
                           _localizationService.T("CustomWidget.Title");
        if (string.IsNullOrWhiteSpace(baseTitle) ||
            (preset is not null && string.Equals(baseTitle, preset.NameKey, StringComparison.Ordinal)))
        {
            baseTitle = catalogEntry?.DefaultTitle ?? preset?.DefaultTitle ?? _localizationService.T("CustomWidget.Title");
        }

        WidgetConfig? placementSource = _settingsService.Settings.WidgetLayout.Widgets
            .LastOrDefault(widget => widget.WidgetKind == WidgetKind.Custom && !IsDeleted(widget.Id));

        var config = new WidgetConfig
        {
            Name = GetUniqueCustomWidgetName(baseTitle),
            IsDefaultTitle = false,
            WidgetKind = WidgetKind.Custom,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            X = (placementSource?.X ?? 120) + (placementSource is null ? 0 : 28),
            Y = (placementSource?.Y ?? 120) + (placementSource is null ? 0 : 28),
            Width = importedManifest?.DefaultSize.Width ?? catalogEntry?.DefaultWidth ?? preset?.DefaultWidth ?? 324,
            Height = importedManifest?.DefaultSize.Height ?? catalogEntry?.DefaultHeight ?? preset?.DefaultHeight ?? 360,
            ViewMode = ViewMode.Icon,
            IsVisible = true,
            IsDisabled = false,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ViewModels.CustomWidgetViewModel.TemplateMetadataKey] = templateId
            }
        };
        ApplyDefaultFeatureWidgetChromeMode(config, WidgetKind.Custom);

        bool hasDedicatedVectorIcon = WidgetTitleIconKindNames.FromCustomTemplateId(templateId) is not null;
        string? initialEmoji = hasDedicatedVectorIcon
            ? null
            : CustomWidgetTemplates.IsEmojiIcon(importedManifest?.Icon)
                ? importedManifest!.Icon.Trim()
                : CustomWidgetTemplates.IsEmojiIcon(catalogEntry?.IconGlyph)
                    ? catalogEntry!.IconGlyph
                    : preset is not null && CustomWidgetTemplates.IsEmojiIcon(preset.IconGlyph)
                        ? preset.IconGlyph
                        : null;
        if (initialEmoji is not null)
        {
            WidgetTitleIconCustomization.SetEmojiOverride(config, initialEmoji);
        }

        bool isExternalImport =
            (templateOrPackageSpec?.StartsWith("file:", StringComparison.OrdinalIgnoreCase) == true) ||
            (templateOrPackageSpec?.StartsWith("json:", StringComparison.OrdinalIgnoreCase) == true && !allowTrustedJsonAuthoring) ||
            string.Equals(importedManifest?.Origin, CustomWidgetOriginKinds.Community, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(importedManifest?.Origin, CustomWidgetOriginKinds.Agent, StringComparison.OrdinalIgnoreCase);
        CustomWidgetTrustStore.Shared.RegisterWidgetProvenance(
            config.Id,
            trustedLocalAuthoring: !isExternalImport);

        CustomWidgetDataStore store = CustomWidgetDataStore.ForWidget(config.Id);
        if (!string.IsNullOrWhiteSpace(importedManifestJson))
        {
            await store.WriteWorkspaceBundleAsync(
                importedManifestJson,
                importedLogicJs,
                updateLogicJs: true,
                importedLocales,
                updateLocales: true);
            CustomWidgetTrustStore.Shared.RecordExecutableSurfaceAfterWrite(
                config.Id,
                importedManifestJson,
                importedLogicJs,
                trustedLocalAuthoring: !isExternalImport);
        }
        else
        {
            await store.ReadOrCreateManifestJsonAsync(templateId);
        }

        if (initialSecrets is { Count: > 0 })
        {
            foreach ((string secKey, string secVal) in initialSecrets)
            {
                if (!string.IsNullOrWhiteSpace(secKey))
                {
                    CustomWidgetSecretStore.Shared.SetSecret(config.Id, secKey.Trim(), secVal);
                }
            }
        }

        if (initialSettings is { Count: > 0 })
        {
            var secretKeys = importedManifest is not null
                ? new HashSet<string>(
                    importedManifest.Settings
                        .Where(static d => string.Equals(d.Type, "secret", StringComparison.OrdinalIgnoreCase))
                        .Select(static d => d.Key),
                    StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            CustomWidgetStorePayload initialPayload = await store.LoadAsync();
            foreach ((string setKey, string setVal) in initialSettings)
            {
                if (!string.IsNullOrWhiteSpace(setKey) && !secretKeys.Contains(setKey))
                {
                    initialPayload.Settings[setKey] = setVal ?? string.Empty;
                }
            }

            await store.SaveAsync(initialPayload);
        }

        ApplyNewWidgetPlacement(config, new() { IconCells = await ReadCreationHintsAsync() });
        _settingsService.Settings.WidgetLayout.Widgets.Add(config);
        await _settingsService.SaveAsync();

        await PresentNewWidgetAsync(config, revealPeers);

        App.Log(
            $"[WidgetManager] Custom widget instance created id={config.Id} " +
            $"template={templateId}");
        return new GlanceWidgetInstanceInfo(config.Id, config.Name, true);
    }

    public async Task SetCustomWidgetInstanceEnabledAsync(string widgetId, bool enabled)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => SetCustomWidgetInstanceEnabledAsync(widgetId, enabled));
            return;
        }

        WidgetConfig? config = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(widget =>
            widget.WidgetKind == WidgetKind.Custom &&
            string.Equals(widget.Id, widgetId, StringComparison.Ordinal) &&
            !IsDeleted(widget.Id));
        if (config is null)
        {
            return;
        }

        if (enabled)
        {
            if (!GetFeatureWidgetEnabledState(WidgetKind.Custom))
            {
                SetFeatureWidgetEnabledState(WidgetKind.Custom, true);
            }

            config.Metadata.Remove(CustomParkedByUserMetadataKey);
            config.IsDisabled = false;
            config.IsVisible = true;
            await _settingsService.SaveAsync();
            await RevealCreatedOrEnabledAsync(config, reenable: true);
        }
        else
        {
            await RemoveWidgetFromGroupAsync(config.Id, revealStandalone: false);
            config.Metadata[CustomParkedByUserMetadataKey] = "true";
            config.IsDisabled = true;
            config.IsVisible = false;
            if (_contentWidgets.TryGetValue(config.Id, out ContentWidgetWindow? window))
            {
                CloseFeatureWidgetInstance(window);
            }

            await _settingsService.SaveAsync();
        }
    }

    public async Task<bool> LocateCustomWidgetAsync(string widgetId)
    {
        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => LocateCustomWidgetAsync(widgetId));
        }

        if (!GetFeatureWidgetEnabledState(WidgetKind.Custom))
        {
            return false;
        }

        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(_settingsService.Settings, widgetId);
        bool isActiveInGroupOrStandalone =
            group is null ||
            string.Equals(group.ActiveMemberId, widgetId, StringComparison.Ordinal);

        if (isActiveInGroupOrStandalone &&
            _contentWidgets.TryGetValue(widgetId, out ContentWidgetWindow? existingWindow) &&
            existingWindow.Visible &&
            !existingWindow.IsClosing &&
            !existingWindow.IsHideAnimationRunning)
        {
            if (existingWindow.IsTrayShowAnimationInFlight || existingWindow.IsTrayShowWindowCloaked)
            {
                return true;
            }

            existingWindow.RestoreBoundsForCurrentTopology();
            existingWindow.RaiseTemporarilyFromManager();
            if (existingWindow.CurrentContent is DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter
                {
                    ActiveContentElement: Microsoft.UI.Xaml.UIElement contentRoot
                })
            {
                DeskBox.Helpers.FluentMotionHelper.PlayDesktopArrivalPulse(contentRoot);
            }

            return true;
        }

        return await ShowWidgetAsync(widgetId, reveal: true, autoRestoreOnReveal: false);
    }

    public Task RemoveCustomWidgetAsync(string widgetId) => RemoveWidgetAsync(widgetId);

    private bool _isCustomWidgetsSessionLocked;
    private bool _isCustomWidgetsDisplayPowerOff;
    private bool _pendingCustomWidgetsResumeRefresh;

    public bool IsCustomWidgetsPowerSuspended => _isCustomWidgetsSessionLocked || _isCustomWidgetsDisplayPowerOff;

    public void SetCustomWidgetsSessionLocked(bool locked)
    {
        _isCustomWidgetsSessionLocked = locked;
        ApplyCustomWidgetsPowerSuspension();
    }

    public void SetCustomWidgetsDisplayPowerOff(bool displayOff)
    {
        _isCustomWidgetsDisplayPowerOff = displayOff;
        ApplyCustomWidgetsPowerSuspension();
    }

    private void ApplyCustomWidgetsPowerSuspension()
    {
        if (!HasUiThreadAccess())
        {
            _ = RunOnUiThreadAsync(() =>
            {
                ApplyCustomWidgetsPowerSuspension();
                return Task.CompletedTask;
            });
            return;
        }

        bool suspended = IsCustomWidgetsPowerSuspended;
        foreach (DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter adapter in EnumerateAllLiveCustomWidgetAdapters())
        {
            adapter.SetPowerSuspended(suspended);
        }

        if (!suspended && _pendingCustomWidgetsResumeRefresh)
        {
            _pendingCustomWidgetsResumeRefresh = false;
            _ = RefreshCustomWidgetsAfterResumeAsync();
        }
    }

    public async Task RefreshCustomWidgetsAfterResumeAsync()
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(RefreshCustomWidgetsAfterResumeAsync);
            return;
        }

        if (IsCustomWidgetsPowerSuspended)
        {
            _pendingCustomWidgetsResumeRefresh = true;
            return;
        }

        _pendingCustomWidgetsResumeRefresh = false;
        foreach (DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter adapter in EnumerateAllLiveCustomWidgetAdapters())
        {
            await adapter.ViewModel.RefreshAfterSystemResumeAsync();
        }
    }

    private IReadOnlyList<DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter> EnumerateAllLiveCustomWidgetAdapters()
    {
        var matches = new List<DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter>(8);
        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (window.CurrentContent is DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter activeAdapter &&
                !matches.Contains(activeAdapter))
            {
                matches.Add(activeAdapter);
            }

            foreach (Contracts.IWidgetContent cached in window.CachedGroupContents)
            {
                if (cached is DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter cachedAdapter &&
                    !matches.Contains(cachedAdapter))
                {
                    matches.Add(cachedAdapter);
                }
            }
        }

        return matches;
    }

    internal IReadOnlyList<DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter> FindLiveCustomWidgetAdapters(string widgetId)
    {
        var matches = new List<DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter>(2);
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return matches;
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (window.CurrentContent is DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter activeAdapter &&
                string.Equals(activeAdapter.WidgetId, widgetId, StringComparison.Ordinal) &&
                !matches.Contains(activeAdapter))
            {
                matches.Add(activeAdapter);
            }

            foreach (Contracts.IWidgetContent cached in window.CachedGroupContents)
            {
                if (cached is DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter cachedAdapter &&
                    string.Equals(cachedAdapter.WidgetId, widgetId, StringComparison.Ordinal) &&
                    !matches.Contains(cachedAdapter))
                {
                    matches.Add(cachedAdapter);
                }
            }
        }

        return matches;
    }

    public async Task ApplyCustomWidgetMutationAsync(Contracts.CustomWidgetSettingsMutation mutation)
    {
        if (mutation is null || string.IsNullOrWhiteSpace(mutation.WidgetId))
        {
            return;
        }

        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => ApplyCustomWidgetMutationAsync(mutation));
            return;
        }

        string widgetId = mutation.WidgetId.Trim();
        if (mutation.UpdateChromeMode)
        {
            WidgetConfig? targetConfig = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(w =>
                w.WidgetKind == WidgetKind.Custom &&
                string.Equals(w.Id, widgetId, StringComparison.Ordinal) &&
                !IsDeleted(w.Id));
            if (targetConfig is not null)
            {
                WidgetChromeMode desiredChrome = WidgetChromeModeNames.NormalizeMode(
                    mutation.ChromeModeOverride,
                    WidgetChromeMode.System,
                    allowSystem: true);
                if (IsWidgetGrouped(targetConfig.Id))
                {
                    if (desiredChrome != WidgetChromeMode.System &&
                        WidgetGroupChromePolicy.IsSupportedGroupMode(desiredChrome))
                    {
                        SetWidgetGroupChromeMode(targetConfig, desiredChrome);
                    }
                }
                else
                {
                    WidgetChromeModeNames.SetOverrideMode(targetConfig, desiredChrome);
                    _settingsService.UpdateWidget(targetConfig);
                }

                if (_contentWidgets.TryGetValue(targetConfig.Id, out ContentWidgetWindow? hostWin) && hostWin is not null)
                {
                    hostWin.ApplyAppearancePreview();
                }
            }

            if (!mutation.ClearAllData &&
                mutation.Settings is not { Count: > 0 } &&
                mutation.Secrets is not { Count: > 0 } &&
                mutation.Permissions is not { Count: > 0 })
            {
                return;
            }
        }

        if (mutation.Permissions is { Count: > 0 })
        {
            CustomWidgetTrustStore.Shared.InvalidateCache();
            string? diskManifestJson = await CustomWidgetDataStore.ForWidget(widgetId).TryReadExistingManifestJsonAsync();
            string? diskOrigin = !string.IsNullOrWhiteSpace(diskManifestJson)
                ? CustomWidgetManifestParser.Parse(diskManifestJson).Manifest?.Origin
                : null;
            bool defaultTrusted =
                !string.Equals(diskOrigin, CustomWidgetOriginKinds.Community, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(diskOrigin, CustomWidgetOriginKinds.Agent, StringComparison.OrdinalIgnoreCase);
            CustomWidgetTrustStore.Shared.ApplyPermissionMutations(
                widgetId,
                mutation.Permissions,
                defaultTrustedIfNew: defaultTrusted);
        }

        IReadOnlyList<DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter> liveAdapters =
            FindLiveCustomWidgetAdapters(widgetId);
        if (liveAdapters.Count > 0)
        {
            foreach (DeskBox.Controls.WidgetContents.CustomWidgetContentAdapter adapter in liveAdapters)
            {
                await adapter.ViewModel.ApplyAuthoritativeMutationAsync(mutation);
            }
            return;
        }

        CustomWidgetDataStore store = CustomWidgetDataStore.ForWidget(widgetId);
        if (mutation.ClearAllData)
        {
            await store.ClearAllDataAsync();
        }

        if (mutation.Secrets is { Count: > 0 })
        {
            foreach ((string secKey, string secVal) in mutation.Secrets)
            {
                if (!string.IsNullOrWhiteSpace(secKey))
                {
                    CustomWidgetSecretStore.Shared.SetSecret(widgetId, secKey.Trim(), secVal);
                }
            }
        }

        if (mutation.Settings is { Count: > 0 } || mutation.Secrets is { Count: > 0 })
        {
            CustomWidgetStorePayload payload = await store.ReloadFromDiskAsync();
            if (mutation.Secrets is { Count: > 0 })
            {
                foreach (string secKey in mutation.Secrets.Keys)
                {
                    payload.Settings.Remove(secKey);
                }
            }

            if (mutation.Settings is { Count: > 0 })
            {
                foreach ((string key, string val) in mutation.Settings)
                {
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        payload.Settings[key] = val ?? string.Empty;
                        if (payload.State.ContainsKey(CustomWidgetPomodoroEngine.KeyRemainingSec) ||
                            payload.State.ContainsKey(CustomWidgetPomodoroEngine.KeyPhase))
                        {
                            CustomWidgetPomodoroEngine.SyncIdleDurationWithSettings(payload.State, payload.Settings, key);
                        }
                    }
                }
            }

            await store.SaveAsync(payload);
        }
    }

    private string GetUniqueCustomWidgetName(string baseName)
    {
        HashSet<string> existingNames = _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.Custom && !IsDeleted(widget.Id))
            .Select(widget => widget.Name)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!existingNames.Contains(baseName))
        {
            return baseName;
        }

        for (int index = 2; ; index++)
        {
            string candidate = $"{baseName} {index}";
            if (!existingNames.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private async Task<IDesktopWidgetWindow?> CreateOrShowCustomWidgetsAsync(bool reveal, bool revealPeers = true)
    {
        SetFeatureWidgetEnabledState(WidgetKind.Custom, true);
        List<WidgetConfig> configs = _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.Custom && !IsDeleted(widget.Id))
            .ToList();
        if (configs.Count == 0)
        {
            GlanceWidgetInstanceInfo created = await CreateCustomWidgetAsync(
                CustomWidgetTemplates.SystemPulseTemplateId, revealPeers: reveal && revealPeers);
            return _contentWidgets.GetValueOrDefault(created.Id);
        }

        List<WidgetConfig> activeConfigs = configs
            .Where(config => !IsCustomWidgetParkedByUser(config))
            .ToList();
        // An empty enabled list is valid: users may park every AI widget.

        foreach (WidgetConfig parkedConfig in configs.Except(activeConfigs))
        {
            parkedConfig.IsDisabled = true;
            parkedConfig.IsVisible = false;
        }

        ApplyGlanceMasterState(activeConfigs, enabled: true);

        await _settingsService.SaveAsync();
        if (reveal) await PresentEnabledInstancesAsync(activeConfigs, revealPeers);

        return activeConfigs
            .Select(config => _contentWidgets.GetValueOrDefault(config.Id))
            .FirstOrDefault(window => window is not null);
    }

    private void RestoreDeletedQuickCaptureConfigs()
    {
        var quickCaptureIds = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.QuickCapture)
            .Select(widget => widget.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (quickCaptureIds.Count == 0)
        {
            return;
        }

        _deletedWidgetIds.RemoveWhere(quickCaptureIds.Contains);
        _settingsService.Settings.DeletedWidgetIds.RemoveAll(quickCaptureIds.Contains);
    }

    public async Task SetQuickCaptureEnabledAsync(bool enabled, bool reveal = true)
    {
        if (enabled)
        {
            SetFeatureWidgetEnabledState(WidgetKind.QuickCapture, true);
            await CreateOrShowQuickCaptureWidgetAsync(reveal, revealPeers: true);
            return;
        }

        await DetachFeatureWidgetsFromGroupsAsync(WidgetKind.QuickCapture);
        SetFeatureWidgetEnabledState(WidgetKind.QuickCapture, false);
        foreach (var config in _settingsService.Settings.Widgets.Where(widget =>
                     widget.WidgetKind == WidgetKind.QuickCapture &&
                     !IsDeleted(widget.Id)))
        {
            config.IsVisible = false;
            config.IsDisabled = false;
        }

        await CloseLoadedQuickCaptureWidgetsAsync();
        await _settingsService.SaveAsync();
    }

    private void CloseLoadedQuickCaptureWidgets()
    {
        foreach (ContentWidgetWindow window in _contentWidgets.Values
                     .Where(window => window.Config.WidgetKind == WidgetKind.QuickCapture)
                     .DistinctBy(window => window.WindowHandle)
                     .ToList())
        {
            CloseFeatureWidgetInstance(window);
        }
    }

    private async Task CloseLoadedQuickCaptureWidgetsAsync()
    {
        foreach (ContentWidgetWindow window in _contentWidgets.Values
                     .Where(window => window.Config.WidgetKind == WidgetKind.QuickCapture)
                     .DistinctBy(window => window.WindowHandle)
                     .ToList())
        {
            await CloseFeatureWidgetInstanceAsync(window);
        }
    }

    public IReadOnlyList<QuickCaptureFileWidgetTarget> GetQuickCaptureFileWidgetTargets()
    {
        return _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.File &&
                             !widget.IsDisabled &&
                             !IsDeleted(widget.Id) &&
                             !ScreenPresence.Hidden(_settingsService.Settings,widget) &&
                             TryGetFileWidgetFolderPath(widget, out _))
            .Select(widget =>
            {
                TryGetFileWidgetFolderPath(widget, out string folderPath);
                return new QuickCaptureFileWidgetTarget(widget.Id, widget.Name, folderPath);
            })
            .ToList();
    }

    public QuickCaptureFileWidgetTarget? GetLastQuickCaptureFileWidgetTarget()
    {
        string lastTargetId = _settingsService.Settings.LastQuickCaptureFileWidgetId;
        if (string.IsNullOrWhiteSpace(lastTargetId))
        {
            return null;
        }

        return GetQuickCaptureFileWidgetTargets()
            .FirstOrDefault(target => string.Equals(target.WidgetId, lastTargetId, StringComparison.Ordinal));
    }

    public async Task<string?> SaveQuickCaptureItemToFileWidgetAsync(
        QuickCaptureItem item,
        string targetWidgetId,
        string? imageFileNamePrefix = null)
    {
        if (item.IsDeleted ||
            string.IsNullOrWhiteSpace(targetWidgetId) ||
            FindConfig(targetWidgetId) is not { } targetConfig ||
            targetConfig.WidgetKind != WidgetKind.File ||
            targetConfig.IsDisabled ||
            IsDeleted(targetWidgetId) ||
            !TryGetFileWidgetFolderPath(targetConfig, out string targetFolderPath))
        {
            return null;
        }

        Directory.CreateDirectory(targetFolderPath);
        string? destinationPath = item.Type switch
        {
            QuickCaptureItemType.Image => await SaveQuickCaptureImageToFolderAsync(item, targetFolderPath, imageFileNamePrefix),
            QuickCaptureItemType.Link => await SaveQuickCaptureLinkToFolderAsync(item, targetFolderPath),
            _ => await SaveQuickCaptureTextToFolderAsync(item, targetFolderPath)
        };

        if (!string.IsNullOrWhiteSpace(destinationPath))
        {
            RememberLastQuickCaptureFileWidgetTarget(targetWidgetId);
            if (_fileWidgets.TryGetValue(targetWidgetId, out var targetEntry))
            {
                await targetEntry.ViewModel.RefreshFromConfigAsync(clearIconCacheBeforeHydration: false);
                targetEntry.RevealSavedItem(destinationPath);
            }
            else
            {
                ContentWidgetWindow? contentWindow = _contentWidgets.Values
                    .Distinct()
                    .FirstOrDefault(window =>
                        window.CurrentContent is FileWidgetContentAdapter surface &&
                        string.Equals(
                            surface.WidgetId,
                            targetWidgetId,
                            StringComparison.Ordinal));
                if (contentWindow?.CurrentContent is FileWidgetContentAdapter fileSurface)
                {
                    await fileSurface.ViewModel.RefreshFromConfigAsync(clearIconCacheBeforeHydration: false);
                    fileSurface.RevealSavedItem(destinationPath);
                }
            }
        }

        return destinationPath;
    }

    internal event Action? QuickCaptureFileWidgetTargetChanged;

    private void RememberLastQuickCaptureFileWidgetTarget(string widgetId)
    {
        if (string.Equals(_settingsService.Settings.QuickCapture.LastQuickCaptureFileWidgetId, widgetId, StringComparison.Ordinal))
        {
            return;
        }

        _settingsService.Settings.QuickCapture.LastQuickCaptureFileWidgetId = widgetId;
        _settingsService.SaveDebounced(notifySubscribers: false);
        QuickCaptureFileWidgetTargetChanged?.Invoke();
    }

    public async Task<bool> ImportPathsToFileWidgetFromShellAsync(
        string targetWidgetId,
        IReadOnlyList<string> sourcePaths) =>
        (await ImportShellSelectionAsync(targetWidgetId, sourcePaths)) is ShellCommandResult.Completed or ShellCommandResult.Partial;

    internal async Task<ShellCommandResult> ImportShellSelectionAsync(string targetWidgetId, IReadOnlyList<string> sourcePaths)
    {
        if (string.IsNullOrWhiteSpace(targetWidgetId) ||
            sourcePaths is null ||
            sourcePaths.Count == 0 ||
            FindConfig(targetWidgetId) is not { } targetConfig ||
            targetConfig.WidgetKind != WidgetKind.File ||
            targetConfig.IsDisabled ||
            IsDeleted(targetWidgetId) ||
            !TryGetFileWidgetFolderPath(targetConfig, out string targetFolderPath))
        {
            return ShellCommandResult.Rejected;
        }

        string[] normalized = sourcePaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalized.Length == 0)
        {
            return ShellCommandResult.Rejected;
        }

        // Do not recreate a disconnected or renamed external mapping at
        // its old location. Only a managed target may be provisioned here.
        if (!targetConfig.FollowsDefaultStoragePath)
        {
            if (!await Task.Run(() => Directory.Exists(targetFolderPath)) ||
                FindConfig(targetWidgetId) is not { IsDisabled: false } current ||
                !TryGetFileWidgetFolderPath(current, out string currentPath) ||
                !string.Equals(currentPath, targetFolderPath, StringComparison.OrdinalIgnoreCase))
                return ShellCommandResult.Rejected;
        }
        else
        {
            Directory.CreateDirectory(targetFolderPath);
        }

        if (_fileWidgets.TryGetValue(targetWidgetId, out FileWidgetSession? targetSession))
        {
            IReadOnlyList<string> importedSources = await targetSession.ViewModel.ImportPathsAsync(
                normalized,
                moveWhenMapped: true,
                useShellProgress: true,
                ownerWindowHandle: targetSession.Host.WindowHandle);
            IReadOnlyList<string> destinations = targetSession.ViewModel.LastImportDestinationPaths;
            if (destinations.Count > 0)
            {
                RememberLastQuickCaptureFileWidgetTarget(targetWidgetId);
                targetSession.RevealSavedItem(destinations[^1]);
            }

            return ClassifyShellImport(normalized, importedSources);
        }

        ContentWidgetWindow? contentWindow = _contentWidgets.Values
            .Distinct()
            .FirstOrDefault(window =>
                window.CurrentContent is FileWidgetContentAdapter surface &&
                string.Equals(surface.WidgetId, targetWidgetId, StringComparison.Ordinal));
        if (contentWindow?.CurrentContent is FileWidgetContentAdapter fileSurface)
        {
            IReadOnlyList<string> importedSources = await fileSurface.ViewModel.ImportPathsAsync(
                normalized,
                moveWhenMapped: true,
                useShellProgress: true,
                ownerWindowHandle: contentWindow.WindowHandle);
            IReadOnlyList<string> destinations = fileSurface.ViewModel.LastImportDestinationPaths;
            if (destinations.Count > 0)
            {
                RememberLastQuickCaptureFileWidgetTarget(targetWidgetId);
                fileSurface.RevealSavedItem(destinations[^1]);
            }

            return ClassifyShellImport(normalized, importedSources);
        }

        OrganizerOperationResult operation = await _organizerService.OrganizeDropAsync(
            targetConfig,
            targetConfig.Name,
            normalized,
            move: true,
            useShellProgress: true,
            destinationFolderPath: targetFolderPath);
        if (operation.CompletedItems.Count > 0)
        {
            RememberLastQuickCaptureFileWidgetTarget(targetWidgetId);
        }

        return ClassifyShellImport(normalized, operation.CompletedItems.Select(item => item.SourcePath));
    }

    internal static ShellCommandResult ClassifyShellImport(IReadOnlyList<string> requested, IEnumerable<string> completed)
    {
        var actual = completed.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (actual.Count == 0) return ShellCommandResult.Rejected;
        return actual.SetEquals(requested.Select(Path.GetFullPath)) ? ShellCommandResult.Completed : ShellCommandResult.Partial;
    }

    public async Task<string?> CreateManagedWidgetAndImportFromShellAsync(IReadOnlyList<string> sourcePaths)
    {
        return (await CreateAndImportShellSelectionAsync(sourcePaths)).WidgetId;
    }

    internal async Task<(string? WidgetId, ShellCommandResult Result)> CreateAndImportShellSelectionAsync(IReadOnlyList<string> sourcePaths)
    {
        HashSet<string> beforeIds = _settingsService.Settings.WidgetLayout.Widgets
            .Select(static w => w.Id)
            .ToHashSet(StringComparer.Ordinal);
        await CreateManagedWidgetAsync();

        WidgetConfig? created = _settingsService.Settings.WidgetLayout.Widgets
            .LastOrDefault(w => w.WidgetKind == WidgetKind.File && !beforeIds.Contains(w.Id));
        if (created is null)
        {
            return (null, ShellCommandResult.Unknown);
        }

        if (sourcePaths is { Count: > 0 })
        {
            var result = await ImportShellSelectionAsync(created.Id, sourcePaths);
            return (created.Id, result == ShellCommandResult.Completed ? result : ShellCommandResult.Partial);
        }

        return (created.Id, ShellCommandResult.Completed);
    }

    private async Task<string?> SaveQuickCaptureImageToFolderAsync(
        QuickCaptureItem item,
        string targetFolderPath,
        string? imageFileNamePrefix)
    {
        if (string.IsNullOrWhiteSpace(item.ImagePath) || !File.Exists(item.ImagePath))
        {
            return null;
        }

        string fileName = QuickCaptureService.BuildImageExportFileName(
            imageFileNamePrefix,
            item.UpdatedAt == default ? item.CreatedAt : item.UpdatedAt,
            item.ImagePath);
        string destinationPath = FileService.GetAvailablePath(Path.Combine(targetFolderPath, fileName));
        await Task.Run(() => File.Copy(item.ImagePath, destinationPath));
        return destinationPath;
    }

    private async Task<string?> SaveQuickCaptureTextToFolderAsync(QuickCaptureItem item, string targetFolderPath)
    {
        string body = item.Body?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        string fileName = BuildQuickCaptureContentFileName(
            body,
            _localizationService.T("QuickCapture.TextFileNamePrefix"),
            item.ContentFormat == TextContentFormat.Markdown ? ".md" : ".txt");
        string destinationPath = FileService.GetAvailablePath(Path.Combine(targetFolderPath, fileName));
        string serializedContent = item.ContentFormat == TextContentFormat.Markdown &&
                                   !string.IsNullOrWhiteSpace(item.Title)
            ? $"# {item.Title.Trim()}{Environment.NewLine}{Environment.NewLine}{body}"
            : body;
        await File.WriteAllTextAsync(destinationPath, serializedContent);
        return destinationPath;
    }

    public async Task RefreshTodoWidgetAsync(string widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return;
        }

        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => RefreshTodoWidgetAsync(widgetId));
            return;
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (window.CurrentContent is TodoWidgetContentAdapter activeTodo &&
                string.Equals(activeTodo.WidgetId, widgetId, StringComparison.Ordinal))
            {
                await activeTodo.RefreshAsync();
            }

            foreach (Contracts.IWidgetContent cached in window.CachedGroupContents)
            {
                if (cached is TodoWidgetContentAdapter cachedTodo &&
                    string.Equals(cachedTodo.WidgetId, widgetId, StringComparison.Ordinal))
                {
                    await cachedTodo.RefreshAsync();
                }
            }
        }
    }

    private Services.CustomWidgetCapabilities.TodoLiveWidgetMutationBridge CreateTodoLiveMutationBridge() =>
        new(
            TryAddExternalTodoItemAsync,
            TryToggleExternalTodoItemAsync,
            TryRemoveExternalTodoItemAsync,
            TryCycleExternalTodoPriorityAsync,
            TryClearCompletedExternalTodosAsync,
            TryUpdateExternalTodoItemAsync,
            TryRolloverOverdueExternalTodosAsync);

    internal TodoWidgetViewModel? TryGetLiveTodoViewModel(string widgetId) =>
        FindLiveTodoAdapterWithHost(widgetId).Adapter?.ViewModel;

    private (TodoWidgetContentAdapter? Adapter, ContentWidgetWindow? HostWindow) FindLiveTodoAdapterWithHost(string widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return (null, null);
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (window.CurrentContent is TodoWidgetContentAdapter activeTodo &&
                !activeTodo.IsDisposed &&
                activeTodo.ViewModel is { IsInitialized: true, IsDisposed: false } &&
                string.Equals(activeTodo.WidgetId, widgetId, StringComparison.OrdinalIgnoreCase))
            {
                return (activeTodo, window);
            }

            foreach (Contracts.IWidgetContent cached in window.CachedGroupContents)
            {
                if (cached is TodoWidgetContentAdapter cachedTodo &&
                    !cachedTodo.IsDisposed &&
                    cachedTodo.ViewModel is { IsInitialized: true, IsDisposed: false } &&
                    string.Equals(cachedTodo.WidgetId, widgetId, StringComparison.OrdinalIgnoreCase))
                {
                    return (cachedTodo, window);
                }
            }
        }

        return (null, null);
    }

    internal Task<bool?> TryAddScheduledTodoItemAsync(
        string widgetId, Helpers.TodoSchedule schedule, string itemId) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.ViewModel.AddScheduledItemAsync(schedule, itemId),
            result => result);

    internal Task<bool?> TryAddExternalTodoItemAsync(
        string widgetId,
        string title,
        DateTimeOffset? dueDate,
        TodoPriority priority) =>
        TryAddExternalTodoItemAsync(widgetId, title, dueDate, priority, explicitItemId: null);

    internal Task<bool?> TryAddExternalTodoItemAsync(
        string widgetId,
        string title,
        DateTimeOffset? dueDate,
        TodoPriority priority,
        string? explicitItemId) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.AddExternalItemAsync(title, dueDate, priority, explicitItemId),
            result => result);

    internal async Task<string?> TryAttachLinkedFileToLiveTodoAsync(string widgetId, string filePath)
    {
        (bool Ok, string? ItemId)? outcome = await RunLiveTodoMutationOnUiAsync<(bool Ok, string? ItemId)>(
            widgetId,
            async adapter =>
            {
                string? id = await adapter.ViewModel.AddExternalLinkedFileItemAsync(filePath);
                return (!string.IsNullOrEmpty(id), id);
            },
            result => result.Ok);
        return outcome?.ItemId;
    }

    internal Task<bool?> TryToggleExternalTodoItemAsync(string widgetId, string itemId) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.ToggleExternalItemAsync(itemId),
            result => result);

    internal Task<bool?> TryRemoveExternalTodoItemAsync(string widgetId, string itemId) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.RemoveExternalItemAsync(itemId),
            result => result);

    internal Task<bool?> TryCycleExternalTodoPriorityAsync(string widgetId, string itemId) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.CycleExternalItemPriorityAsync(itemId),
            result => result);

    internal Task<int?> TryClearCompletedExternalTodosAsync(string widgetId, DateOnly? filterDueDate) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.ClearCompletedExternalAsync(filterDueDate),
            result => result > 0);

    internal Task<bool?> TryUpdateExternalTodoItemAsync(
        string widgetId,
        string itemId,
        string? title,
        DateTimeOffset? dueDate,
        bool updateDueDate,
        TodoPriority? priority) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.UpdateExternalItemAsync(itemId, title, dueDate, updateDueDate, priority),
            result => result);

    internal Task<int?> TryRolloverOverdueExternalTodosAsync(string widgetId, DateOnly targetDate) =>
        RunLiveTodoMutationOnUiAsync(
            widgetId,
            adapter => adapter.RolloverOverdueExternalAsync(targetDate),
            result => result > 0);

    private async Task<T?> RunLiveTodoMutationOnUiAsync<T>(
        string widgetId,
        Func<TodoWidgetContentAdapter, Task<T>> mutation,
        Func<T, bool> didMutate)
        where T : struct
    {
        if (string.IsNullOrWhiteSpace(widgetId) || !UiDispatch.HasXamlApp)
        {
            return null;
        }

        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => RunLiveTodoMutationOnUiAsync(widgetId, mutation, didMutate));
        }

        (TodoWidgetContentAdapter? adapter, ContentWidgetWindow? hostWindow) = FindLiveTodoAdapterWithHost(widgetId);
        if (adapter is null)
        {
            return null;
        }

        T result = await mutation(adapter);
        if (didMutate(result) && hostWindow is not null && ReferenceEquals(hostWindow.CurrentContent, adapter))
        {
            hostWindow.RefreshCompactPresentationFromHost();
        }

        return result;
    }

    public async Task<int> ConvertQuickCaptureItemsToTodoAsync(IReadOnlyList<QuickCaptureItem> items)
    {
        if (items is null || items.Count == 0)
        {
            return 0;
        }

        var validItems = items
            .Where(item => item is not null && !item.IsDeleted)
            .ToList();
        if (validItems.Count == 0)
        {
            return 0;
        }

        WidgetConfig? todoConfig = _settingsService.Settings.WidgetLayout.Widgets
            .FirstOrDefault(w => w.WidgetKind == WidgetKind.Todo && !w.IsDisabled && !IsDeleted(w.Id));
        if (todoConfig is null)
        {
            ContentWidgetWindow createdWindow = await CreateTodoWidgetAsync();
            todoConfig = _settingsService.Settings.WidgetLayout.Widgets
                .FirstOrDefault(w => string.Equals(w.Id, createdWindow.Identity.WidgetId, StringComparison.Ordinal));
            if (todoConfig is null)
            {
                return 0;
            }
        }

        int? liveCreatedCount = await RunLiveTodoMutationOnUiAsync(
            todoConfig.Id,
            adapter => adapter.ViewModel.ImportQuickCaptureItemsAsync(
                validItems,
                applyActiveFilterContext: false),
            count => count > 0);
        if (liveCreatedCount.HasValue)
        {
            return liveCreatedCount.Value;
        }

        var store = new TodoWidgetStore(todoConfig.Id);
        TodoWidgetData data = await store.LoadAsync();
        string fallbackTitle = _localizationService.T("QuickCapture.Untitled");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool insertAtTop = string.Equals(
            Contracts.TodoOptionKinds.NormalizeNewTaskPosition(_settingsService.Settings.Todo.TodoNewTaskPosition),
            Contracts.TodoOptionKinds.NewTaskPositionTop,
            StringComparison.Ordinal);

        var createdTodos = new List<TodoItem>();
        foreach (QuickCaptureItem source in validItems)
        {
            IReadOnlyList<(string Title, bool IsCompleted, List<TodoStep> Steps, string? Notes)> blueprints =
                QuickCaptureTagParser.SplitItemsForTodoConversion(source, fallbackTitle);

            for (int index = 0; index < blueprints.Count; index++)
            {
                (string title, bool isCompleted, List<TodoStep> steps, string? notes) = blueprints[index];
                var todoItem = new TodoItem
                {
                    Text = title,
                    IsCompleted = isCompleted,
                    CompletedAt = isCompleted ? now : null,
                    IsImportant = source.IsPinned,
                    Steps = steps,
                    Notes = notes,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                if (index == 0)
                {
                    foreach (TodoAttachment attachment in source.Attachments ?? [])
                    {
                        if (string.IsNullOrWhiteSpace(attachment.FilePath))
                        {
                            continue;
                        }

                        TodoAttachment cloned = attachment.Clone();
                        if (cloned.IsManagedCopy && File.Exists(cloned.FilePath))
                        {
                            TodoAttachment? imported = await AttachmentStorageService.ImportPathAsync(
                                cloned.FilePath,
                                Path.Combine(store.AttachmentDirectory, todoItem.Id),
                                copyToManagedStorage: true);
                            if (imported is not null)
                            {
                                todoItem.Attachments.Add(imported);
                                continue;
                            }
                        }

                        todoItem.Attachments.Add(cloned);
                    }
                }

                createdTodos.Add(todoItem);
            }
        }

        if (createdTodos.Count == 0)
        {
            return 0;
        }

        if (insertAtTop)
        {
            foreach (TodoItem existing in data.Items)
            {
                existing.SortOrder += createdTodos.Count;
            }

            for (int i = 0; i < createdTodos.Count; i++)
            {
                createdTodos[i].SortOrder = i;
                data.Items.Insert(i, createdTodos[i]);
            }
        }
        else
        {
            foreach (TodoItem created in createdTodos)
            {
                created.SortOrder = data.Items.Count;
                data.Items.Add(created);
            }
        }

        await store.SaveAsync(data);
        await RefreshTodoWidgetAsync(todoConfig.Id);
        return createdTodos.Count;
    }

    public async Task<int> ConvertTodoItemsToQuickCaptureAsync(
        IReadOnlyList<TodoItem> items,
        bool forcePin = false)
    {
        if (items is null || items.Count == 0)
        {
            return 0;
        }

        var validItems = items
            .Where(item => item is not null && !item.IsDeleted)
            .ToList();
        if (validItems.Count == 0)
        {
            return 0;
        }

        WidgetConfig? qcConfig = _settingsService.Settings.WidgetLayout.Widgets
            .FirstOrDefault(w => w.WidgetKind == WidgetKind.QuickCapture && !w.IsDisabled && !IsDeleted(w.Id));
        if (qcConfig is null)
        {
            await CreateOrShowQuickCaptureWidgetAsync(reveal: true);
        }

        string fallbackTitle = _localizationService.T("Todo.Reminder.Untitled");
        bool copyAttachments = string.Equals(
            Contracts.AttachmentStorageModes.Normalize(_settingsService.Settings.QuickCapture.AttachmentStorageMode),
            Contracts.AttachmentStorageModes.Copy,
            StringComparison.Ordinal);
        int createdCount = 0;

        for (int index = validItems.Count - 1; index >= 0; index--)
        {
            TodoItem source = validItems[index];
            (string? title, string body, bool pin) =
                QuickCaptureTagParser.FormatTodoForQuickCapture(source, fallbackTitle);

            QuickCaptureWriteResult result = await _quickCaptureService.AddDetailedItemWithResultAsync(
                title,
                body,
                QuickCaptureAppearancePreset.Default,
                TextContentFormat.Markdown,
                pin: forcePin || pin);

            if (!result.Saved || result.Item is null)
            {
                continue;
            }

            createdCount++;
            string[] existingAttachmentPaths = (source.Attachments ?? [])
                .Select(att => att.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .ToArray()!;
            if (existingAttachmentPaths.Length > 0)
            {
                await _quickCaptureService.AddAttachmentsAsync(
                    result.Item.Id,
                    existingAttachmentPaths,
                    copyToManagedStorage: copyAttachments);
            }
        }

        return createdCount;
    }

    private async Task<string?> SaveQuickCaptureLinkToFolderAsync(QuickCaptureItem item, string targetFolderPath)
    {
        string url = string.IsNullOrWhiteSpace(item.Url) ? item.Body?.Trim() ?? string.Empty : item.Url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return await SaveQuickCaptureTextToFolderAsync(item, targetFolderPath);
        }

        string baseText = string.IsNullOrWhiteSpace(uri.Host) ? uri.AbsoluteUri : uri.Host;
        string fileName = BuildQuickCaptureContentFileName(
            baseText,
            _localizationService.T("QuickCapture.LinkFileNamePrefix"),
            ".url");
        string destinationPath = FileService.GetAvailablePath(Path.Combine(targetFolderPath, fileName));
        await File.WriteAllTextAsync(destinationPath, $"[InternetShortcut]{Environment.NewLine}URL={uri.AbsoluteUri}{Environment.NewLine}");
        return destinationPath;
    }

    private static string BuildQuickCaptureContentFileName(string? body, string fallbackName, string extension)
    {
        string firstLine = body?
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;
        string baseName = FileService.SanitizeFileSystemName(firstLine);
        if (baseName.Length > 36)
        {
            baseName = baseName[..36].Trim().TrimEnd('.');
        }

        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = FileService.SanitizeFileSystemName(fallbackName);
        }

        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "Quick Capture";
        }

        return baseName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? baseName
            : baseName + extension;
    }

    private bool TryGetFileWidgetFolderPath(WidgetConfig widget, out string folderPath)
    {
        folderPath = string.Empty;
        if (widget.WidgetKind != WidgetKind.File)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(widget.MappedFolderPath))
        {
            folderPath = Path.GetFullPath(widget.MappedFolderPath);
            return true;
        }

        if (!widget.FollowsDefaultStoragePath || string.IsNullOrWhiteSpace(widget.ManagedFolderName))
        {
            return false;
        }

        folderPath = Path.Combine(GetManagedStorageRootPath(), widget.ManagedFolderName);
        return true;
    }

    internal int RepairLegacyContentFeatureFileShells()
    {
        if (!FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Music))
        {
            return 0;
        }

        bool hasMusicConfig = _settingsService.Settings.Widgets.Any(widget =>
            widget.WidgetKind == WidgetKind.Music &&
            !IsDeleted(widget.Id));
        if (!hasMusicConfig)
        {
            return 0;
        }

        var fileShells = _settingsService.Settings.Widgets
            .Where(IsLegacyEmptyContentFeatureFileShell)
            .ToList();
        if (fileShells.Count == 0)
        {
            return 0;
        }

        foreach (var shell in fileShells)
        {
            _settingsService.Settings.Widgets.Remove(shell);
            if (!_settingsService.Settings.DeletedWidgetIds.Contains(shell.Id))
            {
                _settingsService.Settings.DeletedWidgetIds.Add(shell.Id);
            }

            App.Log($"[WidgetManager] Repaired legacy empty Music file shell: {FormatWidget(shell)}");
        }

        _settingsService.SaveDebounced();
        return fileShells.Count;
    }

    private bool IsLegacyEmptyContentFeatureFileShell(WidgetConfig widget)
    {
        return widget.WidgetKind == WidgetKind.File &&
               string.IsNullOrWhiteSpace(widget.MappedFolderPath) &&
               !widget.FollowsDefaultStoragePath &&
               string.IsNullOrWhiteSpace(widget.ManagedFolderName) &&
               widget.Items.Count == 0 &&
               IsDefaultMusicTitle(widget.Name);
    }

    private bool IsDefaultMusicTitle(string title)
    {
        string normalized = title.Trim();
        return string.Equals(normalized, "Music", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "\u97F3\u4E50", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, _localizationService.T("Music.Title"), StringComparison.OrdinalIgnoreCase);
    }

    private void DeduplicateFeatureWidgets()
    {
        var seen = new HashSet<WidgetKind>();
        var toRemove = new List<string>();

        foreach (var config in _settingsService.Settings.Widgets.ToList())
        {
            if (!RequiresSingletonFeatureWidgetConfig(config.WidgetKind)) continue;
            if (IsDeleted(config.Id)) continue;

            if (!seen.Add(config.WidgetKind))
            {
                toRemove.Add(config.Id);
                App.Log($"[WidgetManager] Dedup: removing duplicate {config.WidgetKind} widget {config.Id}");
            }
        }

        if (toRemove.Count > 0)
        {
            foreach (var id in toRemove)
            {
                _settingsService.Settings.Widgets.RemoveAll(w => w.Id == id);
                _settingsService.Settings.DeletedWidgetIds.Add(id);
            }
            _settingsService.SaveDebounced();
        }
    }

    internal static bool RequiresSingletonFeatureWidgetConfig(WidgetKind kind)
    {
        return FeatureWidgetSettings.IsFeatureWidget(kind) &&
               kind is not (WidgetKind.Glance or WidgetKind.Custom);
    }

    internal IDesktopWidgetWindow? GetFeatureWidget(WidgetKind kind)
    {
        return _contentWidgets.Values
            .FirstOrDefault(w => w.Config.WidgetKind == kind);
    }

    internal bool IsFeatureWidgetEnabled(WidgetKind kind)
    {
        return FeatureWidgetSettings.IsFeatureWidget(kind)
            ? GetFeatureWidgetEnabledState(kind)
            : GetFeatureWidget(kind)?.Visible == true;
    }

    internal async Task<IDesktopWidgetWindow?> CreateOrShowFeatureWidgetAsync(WidgetKind kind)
    {
        if (!UiDispatch.HasXamlApp)
        {
            // Test hosts: no XAML Application exists, so window creation
            // cannot succeed. Skip instead of attempting it on the inline
            // fiction thread (which produced swallowed RPC_E_WRONG_THREAD
            // noise in the user log).
            App.LogVerbose($"[WidgetManager] CreateOrShowFeatureWidget skipped (no XAML app): kind={kind}");
            return null;
        }

        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => CreateOrShowFeatureWidgetAsync(kind));
        }

        if (_featureWidgetHandlers.TryGetValue(kind, out var handler))
        {
            return await handler.CreateOrShowAsync(true);
        }

        App.Log($"[WidgetManager] CreateOrShowFeatureWidget: unsupported kind={kind}");
        return null;
    }

    public async Task SetFeatureWidgetEnabledAsync(WidgetKind kind, bool enabled, bool reveal = true)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => SetFeatureWidgetEnabledAsync(kind, enabled, reveal));
            return;
        }

        if (kind == WidgetKind.QuickCapture && _quickCaptureSettings is not null)
        {
            await _quickCaptureSettings.SetEnabledAsync(enabled, reveal);
            return;
        }
        if (kind == WidgetKind.Todo && _todoSettings is not null)
        {
            await _todoSettings.SetEnabledAsync(enabled);
            return;
        }

        if (_featureWidgetHandlers.TryGetValue(kind, out var handler) &&
            _featureWidgetUpdateLocks.TryGetValue(kind, out var updateLock))
        {
            await updateLock.WaitAsync();
            try
            {
                var changing = _settingsService.Settings.WidgetLayout.Widgets.Where(w => w.WidgetKind == kind).ToArray();
                foreach (var widget in changing)
                {
                    if (enabled) LayoutParticipation.Retry(widget);
                    else LayoutParticipation.Closing(widget, true);
                }
                try
                {
                    await handler.SetEnabledAsync(enabled, reveal);
                }
                finally
                {
                    if (!enabled)
                        foreach (var widget in changing) LayoutParticipation.Closing(widget, false);
                }
            }
            finally
            {
                updateLock.Release();
            }

            return;
        }

        App.Log($"[WidgetManager] SetFeatureWidgetEnabled: unsupported kind={kind}");
    }

    internal async Task ApplyQuickCaptureWindowStateAsync(bool enabled, bool reveal)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => ApplyQuickCaptureWindowStateAsync(enabled, reveal));
            return;
        }

        SemaphoreSlim gate = _featureWidgetUpdateLocks[WidgetKind.QuickCapture];
        await gate.WaitAsync();
        try
        {
            if (_quickCaptureSettings is not null && _quickCaptureSettings.Read().Enabled != enabled)
                return;
            await SetQuickCaptureEnabledAsync(enabled, reveal);
        }
        finally { gate.Release(); }
    }

    public async Task ResetFeatureWidgetAsync(WidgetKind kind)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => ResetFeatureWidgetAsync(kind));
            return;
        }

        if (!FeatureWidgetSettings.IsFeatureWidget(kind))
        {
            App.Log($"[WidgetManager] ResetFeatureWidget: unsupported kind={kind}");
            return;
        }

        await DetachFeatureWidgetsFromGroupsAsync(kind);
        var suppressedClosedIds = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == kind)
            .Select(widget => widget.Id)
            .ToList();
        foreach (string id in suppressedClosedIds)
        {
            _suppressClosedVisibilityPersistence.Add(id);
        }

        try
        {
            await CloseLoadedFeatureWidgetWindowsAsync(kind);

            var configs = _settingsService.Settings.Widgets
                .Where(widget => widget.WidgetKind == kind)
                .ToList();
            foreach (WidgetConfig existingConfig in configs)
            {
                ClearWidgetGroupTransientState(existingConfig.Id);
            }

            if (kind == WidgetKind.QuickCapture)
            {
                await _quickCaptureService.ClearAsync();
            }
            else if (kind == WidgetKind.Todo)
            {
                foreach (var todoConfig in configs)
                {
                    await new TodoWidgetStore(todoConfig.Id).ClearAsync();
                }
            }
            else if (kind == WidgetKind.Glance)
            {
                foreach (WidgetConfig glanceConfig in configs)
                {
                    await GlanceWidgetStore.ForWidget(glanceConfig.Id).ResetAsync();
                }
                await new GlanceImageService().ClearCacheAsync();
            }
            else if (kind == WidgetKind.Custom)
            {
                foreach (WidgetConfig customConfig in configs)
                {
                    await CustomWidgetDataStore.ForWidget(customConfig.Id).ClearAllDataAsync();
                    DeleteCustomWidgetSecretsAndStages(customConfig.Id);
                }
            }
            else if (kind == WidgetKind.Clipboard)
            {
                ClipboardHistoryService? clipboardService = ClipboardHistoryServiceProvider?.Invoke();
                if (clipboardService is not null)
                {
                    await clipboardService.ClearAllAsync();
                }
                else
                {
                    string settingsDir = _settingsService.DataDirectoryPath;
                    await ClipboardStore.ClearDiskAllAsync(
                        !string.IsNullOrWhiteSpace(settingsDir) ? Path.Combine(settingsDir, "clipboard") : null);
                }
            }

            await CommitFeatureWidgetStateAsync(kind, false);
            var config = configs.FirstOrDefault(widget => !IsDeleted(widget.Id)) ??
                         configs.FirstOrDefault();

            foreach (var duplicate in configs.Where(widget => !ReferenceEquals(widget, config)).ToList())
            {
                _settingsService.Settings.Widgets.Remove(duplicate);
                if (kind == WidgetKind.Glance)
                {
                    await GlanceWidgetStore.DeleteForWidgetAsync(duplicate.Id);
                }
                else if (kind == WidgetKind.Todo)
                {
                    // Duplicate todo instances keep their own stores and
                    // attachments; dropping the config alone used to orphan
                    // them under data/widgets/{id}/.
                    await TodoWidgetStore.DeleteForWidgetAsync(duplicate.Id);
                }
                else if (kind == WidgetKind.Custom)
                {
                    DeleteCustomWidgetStorageSecretsAndStages(duplicate.Id);
                }
                if (!_settingsService.Settings.DeletedWidgetIds.Contains(duplicate.Id))
                {
                    _settingsService.Settings.DeletedWidgetIds.Add(duplicate.Id);
                }

                _deletedWidgetIds.Remove(duplicate.Id);
                App.Log($"[WidgetManager] ResetFeatureWidget removed duplicate kind={kind} id={duplicate.Id}");
            }

            if (config is null)
            {
                config = CreateDefaultFeatureWidgetConfig(kind, isEnabled: false);
                ApplyNewWidgetPlacement(config);
                _settingsService.Settings.Widgets.Add(config);
            }
            else
            {
                ResetFeatureWidgetConfig(config, kind, isEnabled: false);
            }

            _settingsService.Settings.DeletedWidgetIds.RemoveAll(id =>
                string.Equals(id, config.Id, StringComparison.Ordinal));
            _deletedWidgetIds.Remove(config.Id);

            if (kind == WidgetKind.QuickCapture)
            {
                await SeedQuickCaptureGuideAsync();
            }
            else if (kind == WidgetKind.Todo)
            {
                await SeedTodoGuideAsync(config);
            }
            else if (kind == WidgetKind.Glance)
            {
                await GlanceWidgetStore.ForWidget(config.Id).ResetAsync();
            }
            else if (kind == WidgetKind.Custom)
            {
                config.Metadata.Remove(CustomParkedByUserMetadataKey);
                config.Metadata[CustomWidgetViewModel.TemplateMetadataKey] =
                    CustomWidgetTemplates.SystemPulseTemplateId;
                CustomWidgetTemplateBundle sysBundle =
                    CustomWidgetTemplates.ResolveEffectiveTemplateBundle(
                        CustomWidgetTemplates.SystemPulseTemplateId,
                        _localizationService.CurrentCultureName);
                await CustomWidgetDataStore.ForWidget(config.Id).WriteWorkspaceBundleAsync(
                    sysBundle.ManifestJson,
                    sysBundle.LogicJs,
                    updateLogicJs: true,
                    sysBundle.Locales,
                    updateLocales: true);
            }

            await _settingsService.SaveAsync();
            App.Log($"[WidgetManager] ResetFeatureWidget kind={kind} enabled=false id={config.Id}");
        }
        finally
        {
            foreach (string id in suppressedClosedIds)
            {
                _suppressClosedVisibilityPersistence.Remove(id);
            }
        }
    }

    private WidgetConfig CreateDefaultFeatureWidgetConfig(WidgetKind kind, bool isEnabled)
    {
        var config = new WidgetConfig();
        ResetFeatureWidgetConfig(config, kind, isEnabled);
        return config;
    }

    private void ResetFeatureWidgetConfig(WidgetConfig config, WidgetKind kind, bool isEnabled)
    {
        var descriptor = new WidgetContentFactory(_localizationService).GetDescriptor(kind);
        config.WidgetKind = kind;
        config.Name = kind == WidgetKind.QuickCapture
            ? _localizationService.T("QuickCapture.Name")
            : GetDefaultFeatureWidgetTitle(kind, descriptor);
        config.IsDefaultTitle = true;
        config.X = 100;
        config.Y = 100;
        config.PositionAnchor = null;
        config.PositionMarginX = 0;
        config.PositionMarginY = 0;
        config.PositionMonitorKey = null;
        config.PositionMonitorDeviceName = null;
        config.PositionMonitorStableId = null;
        config.PositionMonitorWasPrimary = null;
        config.LastUserPlacementUtc = null;
        config.LastUserPlacementTopologyKey = null;
        config.ScreenBindingMode = WidgetScreenBindingMode.Unbound;
        config.BoundScreenId = null;
        config.BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion;
        (config.Width, config.Height) = GetDefaultFeatureWidgetSize(kind);
        config.ViewMode = ViewMode.Icon;
        config.IsVisible = isEnabled;
        config.IsDisabled = kind is (WidgetKind.Glance or WidgetKind.Custom) && !isEnabled;
        config.IsPositionLocked = false;
        config.IsSizeLocked = false;
        config.Metadata ??= [];
        config.Metadata.Clear();
        ApplyDefaultFeatureWidgetChromeMode(config, kind);
        config.MappedFolderPath = null;
        config.FollowsDefaultStoragePath = false;
        config.ManagedFolderName = null;
        config.SortMode = WidgetSortMode.Name;
        config.SortDescending = false;
        config.Items ??= [];
        config.Items.Clear();
    }

    internal static void ApplyDefaultFeatureWidgetChromeMode(WidgetConfig config, WidgetKind kind)
    {
        _ = config;
        _ = kind;
    }

    private void DeleteCustomWidgetStorageSecretsAndStages(string widgetId)
    {
        CustomWidgetDataStore.DeleteWidgetStorage(widgetId);
        DeleteCustomWidgetSecretsAndStages(widgetId);
    }

    private void DeleteCustomWidgetSecretsAndStages(string widgetId)
    {
        CustomWidgetSecretStore.Shared.DeleteWidgetSecrets(widgetId);
        CustomWidgetTrustStore.Shared.RemoveWidget(widgetId);
        string settingsDir = _settingsService.DataDirectoryPath;
        if (!string.IsNullOrWhiteSpace(settingsDir) &&
            !string.Equals(settingsDir, DeskBoxDataPathService.Current.DataDirectory, StringComparison.OrdinalIgnoreCase))
        {
            new CustomWidgetSecretStore(settingsDir).DeleteWidgetSecrets(widgetId);
            new CustomWidgetTrustStore(settingsDir).RemoveWidget(widgetId);
        }

        DeskBox.FileSafety.CustomWidgetAgentStageStore.DeleteStagesForWidget(widgetId);
    }

    private void CloseLoadedFeatureWidgetWindows(WidgetKind kind)
    {
        if (kind == WidgetKind.QuickCapture)
        {
            CloseLoadedQuickCaptureWidgets();
            return;
        }

        foreach (var window in _contentWidgets.Values
                     .Where(window => window.Config.WidgetKind == kind)
                     .ToList())
        {
            CloseFeatureWidgetInstance(window);
        }
    }

    private async Task CloseLoadedFeatureWidgetWindowsAsync(WidgetKind kind)
    {
        if (kind == WidgetKind.QuickCapture)
        {
            await CloseLoadedQuickCaptureWidgetsAsync();
            return;
        }

        foreach (var window in _contentWidgets.Values
                     .Where(window => window.Config.WidgetKind == kind)
                     .ToList())
        {
            await CloseFeatureWidgetInstanceAsync(window);
        }
    }

    public async Task SetTodoEnabledAsync(bool enabled, bool reveal = true)
    {
        if (enabled)
        {
            SetFeatureWidgetEnabledState(WidgetKind.Todo, true);
            if (reveal)
            {
                await CreateTodoWidgetAsync(revealPeers: true);
            }
            else
            {
                var config = _settingsService.Settings.Widgets
                    .FirstOrDefault(w => w.WidgetKind == WidgetKind.Todo && !IsDeleted(w.Id));
                if (config is not null)
                {
                    config.IsDisabled = false;
                    config.IsVisible = true;
                    await TryAdoptOrphanedTodoStoreAsync(config);
                }

                await _settingsService.SaveAsync();
            }

            return;
        }

        await DetachFeatureWidgetsFromGroupsAsync(WidgetKind.Todo);
        SetFeatureWidgetEnabledState(WidgetKind.Todo, false);
        foreach (var config in _settingsService.Settings.Widgets.Where(widget =>
                     widget.WidgetKind == WidgetKind.Todo &&
                     !IsDeleted(widget.Id)))
        {
            config.IsVisible = false;
            config.IsDisabled = false;
        }

        await HideAndCloseFeatureWidgetCoreAsync(WidgetKind.Todo);
        await _settingsService.SaveAsync();
    }

    private async Task SetContentFeatureWidgetEnabledAsync(WidgetKind kind, bool enabled, bool reveal = true)
    {
        if (enabled)
        {
            await CommitFeatureWidgetStateAsync(kind, true);
            if (reveal)
            {
                await CreateSingletonContentFeatureWidgetAsync(kind);
            }
            else
            {
                var config = _settingsService.Settings.Widgets
                    .FirstOrDefault(w => w.WidgetKind == kind && !IsDeleted(w.Id));
                if (config is not null)
                {
                    config.IsDisabled = false;
                    config.IsVisible = true;
                }

                await _settingsService.SaveAsync();
            }

            return;
        }

        await DetachFeatureWidgetsFromGroupsAsync(kind);
        foreach (var config in _settingsService.Settings.Widgets.Where(widget =>
                     widget.WidgetKind == kind &&
                     !IsDeleted(widget.Id)))
        {
            config.IsVisible = false;
            config.IsDisabled = false;
        }

        // Close the content window (including its exit animation) while
        // feature-owned services are still available. Search content, for
        // example, must unsubscribe from the exact SearchHistoryService
        // instance before that service is released.
        await HideAndCloseFeatureWidgetCoreAsync(kind);
        await CommitFeatureWidgetStateAsync(kind, false);
        await _settingsService.SaveAsync();
    }

    private async Task DetachFeatureWidgetsFromGroupsAsync(WidgetKind kind)
    {
        List<string> groupedIds = _settingsService.Settings.Widgets
            .Where(widget =>
                widget.WidgetKind == kind &&
                WidgetGroupSettings.FindByMember(_settingsService.Settings, widget.Id) is not null)
            .Select(widget => widget.Id)
            .ToList();

        foreach (string widgetId in groupedIds)
        {
            await RemoveWidgetFromGroupAsync(widgetId, revealStandalone: false);
        }
    }

    private Task SetWeatherFeatureWidgetEnabledAsync(bool enabled, bool reveal)
    {
        return SetContentFeatureWidgetEnabledAsync(WidgetKind.Weather, enabled, reveal);
    }

    private Task SetClipboardFeatureWidgetEnabledAsync(bool enabled, bool reveal)
    {
        return SetContentFeatureWidgetEnabledAsync(WidgetKind.Clipboard, enabled, reveal);
    }

    private Task SetSearchFeatureWidgetEnabledAsync(bool enabled, bool reveal)
    {
        return SetContentFeatureWidgetEnabledAsync(WidgetKind.Search, enabled, reveal);
    }

    private Task SetGlanceFeatureWidgetEnabledAsync(bool enabled, bool reveal)
    {
        return SetGlanceFeatureWidgetEnabledCoreAsync(enabled, reveal);
    }

    private Task SetCustomFeatureWidgetEnabledAsync(bool enabled, bool reveal)
    {
        return SetCustomFeatureWidgetEnabledCoreAsync(enabled, reveal);
    }

    private async Task SetGlanceFeatureWidgetEnabledCoreAsync(bool enabled, bool reveal)
    {
        if (enabled)
        {
            await CreateOrShowGlanceWidgetsAsync(reveal);
            return;
        }

        await DetachFeatureWidgetsFromGroupsAsync(WidgetKind.Glance);
        List<WidgetConfig> configs = _settingsService.Settings.Widgets
            .Where(widget =>
                widget.WidgetKind == WidgetKind.Glance &&
                !IsDeleted(widget.Id))
            .ToList();
        ApplyGlanceMasterState(configs, enabled: false);

        await CloseLoadedFeatureWidgetWindowsAsync(WidgetKind.Glance);
        SetFeatureWidgetEnabledState(WidgetKind.Glance, false);
        await _settingsService.SaveAsync();
    }

    private async Task SetCustomFeatureWidgetEnabledCoreAsync(bool enabled, bool reveal)
    {
        if (enabled)
        {
            await CreateOrShowCustomWidgetsAsync(reveal);
            return;
        }

        await DetachFeatureWidgetsFromGroupsAsync(WidgetKind.Custom);
        List<WidgetConfig> configs = _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget =>
                widget.WidgetKind == WidgetKind.Custom &&
                !IsDeleted(widget.Id))
            .ToList();
        ApplyGlanceMasterState(configs, enabled: false);

        await CloseLoadedFeatureWidgetWindowsAsync(WidgetKind.Custom);
        SetFeatureWidgetEnabledState(WidgetKind.Custom, false);
        await _settingsService.SaveAsync();
    }

    internal static void ApplyGlanceMasterState(
        IEnumerable<WidgetConfig> configs,
        bool enabled)
    {
        foreach (WidgetConfig config in configs)
        {
            config.IsVisible = enabled;
            config.IsDisabled = !enabled;
        }
    }

    private bool GetFeatureWidgetEnabledState(WidgetKind? kind)
    {
        return kind is { } featureKind &&
               FeatureWidgetSettings.IsFeatureWidget(featureKind) &&
               FeatureWidgetSettings.IsEnabled(_settingsService.Settings, featureKind);
    }

    private static bool IsContentFeatureWidgetKind(WidgetKind kind)
    {
        return FeatureWidgetSettings.IsFeatureWidget(kind);
    }

    private Task CommitFeatureWidgetStateAsync(WidgetKind kind, bool enabled)
    {
        SetFeatureWidgetEnabledState(kind, enabled);
        return Task.CompletedTask;
    }

    private void SetFeatureWidgetEnabledState(WidgetKind kind, bool enabled)
    {
        _lastFeatureWidgetEnabledStates[kind] = enabled;
        if (kind == WidgetKind.Todo && _todoSettings is not null)
        {
            _todoSettings.CommitEnabledState(enabled);
            return;
        }
        if (kind == WidgetKind.QuickCapture && _quickCaptureSettings is not null)
        {
            _quickCaptureSettings.CommitEnabledState(enabled);
            return;
        }
        FeatureWidgetSettings.SetEnabled(_settingsService.Settings, kind, enabled);
    }

    public void HideAndCloseFeatureWidgetAsync(WidgetKind kind)
    {
        var existing = GetFeatureWidget(kind);
        if (existing is not null)
        {
            CloseFeatureWidgetInstance(existing);
        }
    }

    private async Task HideAndCloseFeatureWidgetCoreAsync(WidgetKind kind)
    {
        var existing = GetFeatureWidget(kind);
        if (existing is not null)
        {
            await CloseFeatureWidgetInstanceAsync(existing);
        }
    }

    private void CloseFeatureWidgetInstance(IDesktopWidgetWindow window)
    {
        _ = CloseFeatureWidgetInstanceAsync(window);
    }

    private async Task CloseFeatureWidgetInstanceAsync(IDesktopWidgetWindow window)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => CloseFeatureWidgetInstanceAsync(window));
            return;
        }

        window.Config.IsVisible = false;

        RemoveFileWidgetSessionsForHost(window);

        if (window is ContentWidgetWindow contentWindow)
        {
            _contentWindowRegistration.Unregister(contentWindow);
            if (contentWindow.Visible)
            {
                await RetireFeatureWidgetWindowAnimatedAsync(contentWindow);
                _settingsService.SaveDebounced();
                if (FeatureWidgetSettings.IsFeatureWidget(window.Config.WidgetKind))
                {
                    App.ScheduleLightMemoryCleanup(completedHeavyOperation: true);
                }

                return;
            }
        }

        EnsureXamlLoopLifelineAction?.Invoke();
        try
        {
            window.CloseWindow();
        }
        catch
        {
        }

        _settingsService.SaveDebounced();
        if (FeatureWidgetSettings.IsFeatureWidget(window.Config.WidgetKind))
        {
            App.ScheduleLightMemoryCleanup(completedHeavyOperation: true);
        }
    }

    private async Task RetireFeatureWidgetWindowAnimatedAsync(ContentWidgetWindow window)
    {
        try
        {
            await window.PlayDeleteExitAnimationAsync();
        }
        catch
        {
        }

        EnsureXamlLoopLifelineAction?.Invoke();
        try
        {
            window.CloseWindow();
        }
        catch
        {
        }
    }

    internal void RefreshTodoWidgetsForDateRollover()
    {
        foreach (ContentWidgetWindow window in _contentWidgets.Values.ToArray())
        {
            if (window.CurrentContent is TodoWidgetContentAdapter todo)
            {
                todo.RefreshForDateRollover();
                window.RefreshCompactPresentationFromHost();
            }
        }
    }

    internal void FlushDirtyFeatureWidgetsForEndSession()
    {
        foreach (ContentWidgetWindow window in _contentWidgets.Values.ToArray())
        {
            try
            {
                if (window.CurrentContent is TodoWidgetContentAdapter todo)
                {
                    todo.FlushPendingEditsForShutdown();
                }
                else if (window.CurrentContent is QuickCaptureWidgetContentAdapter quickCapture)
                {
                    quickCapture.FlushPendingEditsForShutdown();
                }
            }
            catch (Exception ex)
            {
                App.Log($"[Lifecycle] Feature widget flush failed id={window.Identity.WidgetId}: {ex.Message}");
            }
        }
    }

}
