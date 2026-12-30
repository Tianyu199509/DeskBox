// Copyright (c) DeskBox. All rights reserved.

using System.Diagnostics;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

public partial class App
{
    private Task ToggleSearchPopupAsync()
    {
        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(() => _ = ToggleSearchPopupAsync());
            return Task.CompletedTask;
        }

        if (_searchPopupWindow?.IsPopupVisible == true)
        {
            _searchPopupWindow.TogglePopup();
            return Task.CompletedTask;
        }

        PrefetchHotModulesOnCommittedWake();
        OpenSearchPopupCore(initialQuery: null);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Public entry point used by the search widget (and other direct UI callers).
    /// Unlike the global hotkey, this is intentionally idempotent: queued repeat clicks
    /// can only focus the popup and can never hide the window that the first click opened.
    /// </summary>
    public void OpenSearchPopup()
    {
        PrefetchHotModulesOnCommittedWake();
        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(OpenSearchPopup);
            return;
        }

        OpenSearchPopupCore(initialQuery: null);
    }

    /// <summary>
    /// Opens the search popup with a pre-filled query and immediately executes the search.
    /// Used by search history items in the widget.
    /// </summary>
    public void OpenSearchPopupWithQuery(string query)
    {
        PrefetchHotModulesOnCommittedWake();
        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(() => OpenSearchPopupWithQuery(query));
            return;
        }

        OpenSearchPopupCore(query);
    }

    private void OpenSearchPopupCore(string? initialQuery)
    {
        EnsureSearchServices();
        if (_searchEngineService is null)
        {
            return;
        }

        CancelBackgroundMemoryCleanup();

        // Overlap discovery with window creation on a cold open. Both the grid and
        // the first keystroke await the same scan. This never queries Everything.
        if (SettingsService.Settings.Search.SearchShowRecommendations)
        {
            var catalog = _searchEngineService.ApplicationCatalog;
            SafeFireAndForget(() => catalog.GetAsync(CancellationToken.None));
        }

        if (_searchPopupWindow is null)
        {
            CreateSearchPopupWindow();
        }

        if (_searchPopupWindow is not { } popup)
        {
            return;
        }

        PerformanceLogger.Mark(
            "SearchPopupOpenRequested",
            $"shellReady=true visible={popup.IsPopupVisible} " +
            $"everythingState={_everythingSearchService?.CurrentSnapshot.State}");

        if (string.IsNullOrWhiteSpace(initialQuery))
        {
            popup.ShowPopup();
        }
        else
        {
            popup.ShowPopupWithQuery(initialQuery);
        }

        // Everything is queried only after the user types and has explicitly enabled it.
    }

    private IReadOnlyList<IntPtr> GetRaisedBandAuxiliaryWindowHandles()
    {
        List<IntPtr> handles = new(3);
        if (GetVisibleSettingsWindowHandle() is var settings && settings != IntPtr.Zero)
        {
            handles.Add(settings);
        }

        if (_clipboardQuickPasteWindow is { IsPopupVisible: true } clipPopup)
        {
            handles.Add(clipPopup.WindowHandle);
        }
        if (_searchPopupWindow is { IsPopupVisible: true } popup)
        {
            handles.Add(popup.WindowHandle);
        }

        if (_desktopOrganizationWindow is { } organize)
        {
            handles.Add(organize.WindowHandle);
        }

        if (_onboardingWindow is { } onboarding)
        {
            IntPtr onboardingHwnd = WinRT.Interop.WindowNative.GetWindowHandle(onboarding);
            if (onboardingHwnd != IntPtr.Zero)
            {
                handles.Add(onboardingHwnd);
            }
        }

        if (GetStudioHostWindowHandle() is var studioHostHwnd && studioHostHwnd != IntPtr.Zero)
        {
            handles.Add(studioHostHwnd);
        }

        AppendQuickCapturePopoutWindowHandles(handles);

        return handles;
    }

    private void CreateSearchPopupWindow()
    {
        if (_searchEngineService is null || _searchHistoryService is null)
        {
            return;
        }

        EnsureXamlLoopLifelineIfNoOtherWindows();
        var stopwatch = Stopwatch.StartNew();
        _fileMetaService ??= new FileMetaService();
        var viewModel = new ViewModels.SearchPopupViewModel(
            _searchEngineService,
            SettingsService,
            LocalizationService,
            _searchHistoryService,
            _fileMetaService) { SaveScheduledTodo = SaveSearchTodoAsync };
        var popup = new SearchPopupWindow(viewModel, SettingsService, LocalizationService);
        _searchPopupWindow = popup;
        EventHandler popupShownHandler = (_, _) => CancelBackgroundMemoryCleanup();
        EventHandler popupHiddenHandler = (_, _) =>
        {
            CancelGlobalSearchClipboardOcr();
            NotifyMemoryCleanupActivity();
            ScheduleBackgroundMemoryCleanup("search-popup-hidden");
        };
        EventHandler popupDeactivatedHandler = (_, _) =>
        {
            NotifyMemoryCleanupActivity();
            ScheduleBackgroundMemoryCleanup("search-popup-deactivated");
        };
        popup.ActionRequested += OnSearchActionRequested;
        popup.ContentRequested += OnSearchContentRequested;
        popup.PopupShown += popupShownHandler;
        popup.PopupHidden += popupHiddenHandler;
        popup.PopupDeactivated += popupDeactivatedHandler;
        SubscribeWindowClosedOnce(popup, () =>
        {
            popup.ActionRequested -= OnSearchActionRequested;
            popup.ContentRequested -= OnSearchContentRequested;
            popup.PopupShown -= popupShownHandler;
            popup.PopupHidden -= popupHiddenHandler;
            popup.PopupDeactivated -= popupDeactivatedHandler;
            if (ReferenceEquals(_searchPopupWindow, popup))
            {
                _searchPopupWindow = null;
                _popupReleasePending = true;
                ReleaseClosedPopupServicesIfIdle();
            }

            PerformanceLogger.SampleMemory("search-popup-closed");
            // Closing a transient popup already detaches its visual tree. Do not
            // promote that normal release into a compacting GC while visible
            // widgets are still warm.
            ScheduleLightMemoryCleanup();
            NotifyMemoryCleanupActivity();
            ScheduleBackgroundMemoryCleanup("search-popup-closed");
        });
        viewModel.HidePopupCallback = popup.AutoHidePopup;
        stopwatch.Stop();
        Log($"[Search] Popup shell created in {stopwatch.ElapsedMilliseconds} ms");
        PerformanceLogger.SampleMemory("search-popup-created");
    }

    private void OnSearchActionRequested(object? sender, string actionId)
    {
        _ = HandleSearchActionAsync(actionId);
    }

    private void OnSearchContentRequested(object? sender, Models.SearchResultItem item)
    {
        _ = HandleSearchContentAsync(item);
    }

    private async Task HandleSearchContentAsync(Models.SearchResultItem item)
    {
        if (WidgetManager is null)
        {
            return;
        }

        switch (item.Kind)
        {
            case Models.SearchResultKind.Todo:
                await WidgetManager.ShowTodoReminderTargetAsync(
                    item.TodoWidgetId,
                    item.TodoItemId,
                    preferTodayFilter: false);
                break;

            case Models.SearchResultKind.QuickCapture:
                var window = await WidgetManager.CreateOrShowQuickCaptureWidgetAsync();
                await window.RevealItemAsync(item.QuickCaptureItemId);
                break;

            case Models.SearchResultKind.CustomWidget:
                await WidgetManager.ShowCustomWidgetTargetAsync(item.CustomWidgetId);
                break;
        }
    }

    private async Task HandleSearchActionAsync(string actionId)
    {
        switch (actionId)
        {
            case "new-todo":
                if (WidgetManager is not null)
                {
                    await WidgetManager.CreateTodoWidgetAsync(focusNewInput: true);
                }
                break;

            case "new-note":
                if (WidgetManager is not null)
                {
                    await WidgetManager.CreateOrShowQuickCaptureWidgetAsync(focusNewInput: true);
                }
                break;

            case "open-settings":
                ShowSettings("SearchSettings");
                break;

            case "toggle-widgets":
                await ToggleTrayWidgetsAsync("action-command");
                break;

            case "toggle-theme":
                ToggleTheme();
                break;

            case "open-todo":
                if (WidgetManager is not null)
                {
                    await WidgetManager.CreateTodoWidgetAsync();
                }
                break;

            case "open-quickcapture":
                if (WidgetManager is not null)
                {
                    await WidgetManager.CreateOrShowQuickCaptureWidgetAsync();
                }
                break;

            default:
                await HandleQuickCaptureSearchActionAsync(actionId);
                break;
        }
    }

    internal async Task ExecuteSearchActionFromWidgetAsync(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return;
        }

        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(() => _ = ExecuteSearchActionFromWidgetAsync(actionId));
            return;
        }

        await HandleSearchActionAsync(actionId);
    }

    internal async Task OpenSearchRecommendationFromWidgetAsync(Models.SearchRecommendationItem recommendation)
    {
        if (recommendation is null)
        {
            return;
        }

        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(() => _ = OpenSearchRecommendationFromWidgetAsync(recommendation));
            return;
        }

        var item = new Models.SearchResultItem
        {
            Kind = recommendation.Kind,
            Title = recommendation.Title,
            Subtitle = recommendation.Subtitle,
            Glyph = recommendation.Glyph,
            DetailPath = recommendation.DetailPath,
            AppUserModelId = recommendation.AppUserModelId,
            ActionId = recommendation.ActionId,
            TodoWidgetId = recommendation.TodoWidgetId,
            TodoItemId = recommendation.TodoItemId,
            QuickCaptureItemId = recommendation.QuickCaptureItemId,
            CustomWidgetId = recommendation.CustomWidgetId,
            CustomWidgetItemId = recommendation.CustomWidgetItemId
        };

        if (recommendation.Kind is Models.SearchResultKind.History or Models.SearchResultKind.Favorite)
        {
            var query = string.IsNullOrWhiteSpace(recommendation.HistoryQuery)
                ? recommendation.Title : recommendation.HistoryQuery;
            OpenSearchPopupCore(query);
            return;
        }
        try
        {
            var history = SettingsService.Settings.Search.SearchSaveHistory ? EnsureSearchHistoryService() : null;
            var generation = history?.ResultGeneration;
            if (await OpenWidgetSearchResultAsync(item) && SettingsService.Settings.Search.SearchSaveHistory)
                history?.RecordResult(item, generation);
        }
        catch (Exception ex) { Log($"[Search] Recent item open failed ({ex.GetType().Name})."); }
    }

    private async Task<bool> OpenWidgetSearchResultAsync(Models.SearchResultItem item)
    {
        // Leave the input callback before launching a file or changing windows.
        await Task.Yield();
        switch (item.Kind)
        {
            case Models.SearchResultKind.Todo:
            case Models.SearchResultKind.QuickCapture:
            case Models.SearchResultKind.CustomWidget:
                await HandleSearchContentAsync(item);
                return true;

            case Models.SearchResultKind.Action when !string.IsNullOrWhiteSpace(item.ActionId):
                await HandleSearchActionAsync(item.ActionId);
                return true;

            case Models.SearchResultKind.PackagedApp:
            case Models.SearchResultKind.File:
            case Models.SearchResultKind.Folder:
                if (item.LaunchTarget is { Length: > 0 } target)
                {
                    var opened = await ShellLaunchService.OpenPathAsync(target);
                    if (opened == DeskBox.Services.FileService.OpenItemResult.Unconfirmed)
                    {
                        DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                            "search-open-unconfirmed", LocalizationService.T("Widget.OpenItemUnconfirmed"),
                            DesktopToastSeverity.Warning, DesktopToastPriority.ContextualGuide), SettingsService);
                        return false;
                    }
                    if (opened != DeskBox.Services.FileService.OpenItemResult.OpenedOrHandled)
                        throw new InvalidOperationException($"Search result open failed ({opened}).");
                    return true;
                }
                else if (!string.IsNullOrWhiteSpace(item.Title))
                {
                    OpenSearchPopupWithQuery(item.Title);
                }
                break;

            case Models.SearchResultKind.Clipboard when !string.IsNullOrWhiteSpace(item.ClipboardItemId):
                await HandleSearchActionAsync("clipboard-copy:" + item.ClipboardItemId);
                return true;
        }
        return false;
    }

    // Both widget callbacks and popup teardown run on the UI thread. Idle popup
    // disposal must not invalidate a widget's in-flight query or icon extraction.
    private int _inlineSearchOperations;
    private bool _popupReleasePending;

    private void ReleaseClosedPopupServicesIfIdle()
    {
        if (!_popupReleasePending || _inlineSearchOperations != 0) return;
        _popupReleasePending = false;
        if (_searchPopupWindow is not null) return;

        _fileMetaService?.Dispose();
        _fileMetaService = null;
        _searchEngineService?.Dispose();
        _searchEngineService = null;
        _everythingSearchService = null;
        _searchActionService = null;
        _searchSettings?.OnRuntimeChanged();
        Log("[Search] Popup shell and search engine discarded; next open will recreate them");
    }

    private async Task<Models.SearchResponse> SearchInsideWidgetAsync(string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = EnsureSearchServicesForUserAction()
            ?? throw new InvalidOperationException("Search is unavailable.");
        _inlineSearchOperations++;
        try
        {
            return await engine.SearchPageAsync(query, 0, ViewModels.SearchWidgetViewModel.MaxInlineResults, token);
        }
        finally
        {
            _inlineSearchOperations--;
            ReleaseClosedPopupServicesIfIdle();
        }
    }

    private async Task LoadWidgetSearchIconsAsync(IReadOnlyList<Models.SearchResultItem> items, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _fileMetaService ??= new FileMetaService();
        _inlineSearchOperations++;
        try
        {
            await _fileMetaService.EnrichRecommendationIconsAsync(items, null, token);
        }
        finally
        {
            _inlineSearchOperations--;
            ReleaseClosedPopupServicesIfIdle();
        }
    }

    internal SearchWidgetHostCallbacks CreateSearchWidgetHostCallbacks(SettingsService settingsService)
    {
        SearchHistoryService? historyService = EnsureSearchHistoryService();

        return new SearchWidgetHostCallbacks(
            HistoryService: historyService,
            IsEverythingConnected: () =>
                TryGetActiveEverythingSearchService()?.CurrentSnapshot.State == Models.EverythingConnectionState.Connected,
            SubscribeEverythingConnectionChanged: handler =>
            {
                EverythingSearchService? service = TryGetActiveEverythingSearchService();
                if (service is null)
                {
                    return null;
                }

                void OnConnectionChanged(DeskBox.Contracts.EverythingConnectionSnapshot snapshot)
                {
                    if (UiDispatcherQueue is { HasThreadAccess: false } dq)
                    {
                        dq.TryEnqueue(() => handler());
                        return;
                    }

                    handler();
                }

                service.ConnectionChanged += OnConnectionChanged;
                return new SearchWidgetSubscriptionHandle(() => service.ConnectionChanged -= OnConnectionChanged);
            },
            ProbeEverythingConnectionAsync: async ct =>
            {
                if (!settingsService.Settings.Search.SearchEverythingEnabled)
                {
                    return;
                }

                EverythingSearchService? service = TryGetActiveEverythingSearchService();
                if (service is null)
                {
                    var dq = UiDispatcherQueue;
                    if (dq is null || dq.HasThreadAccess)
                    {
                        service = EnsureEverythingSearchServiceForIpc();
                    }
                    else
                    {
                        var tcs = new TaskCompletionSource<EverythingSearchService?>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        if (dq.TryEnqueue(() =>
                        {
                            try
                            {
                                tcs.TrySetResult(EnsureEverythingSearchServiceForIpc());
                            }
                            catch (Exception ex)
                            {
                                tcs.TrySetException(ex);
                            }
                        }))
                        {
                            service = await tcs.Task.ConfigureAwait(false);
                        }
                    }
                }

                if (service is not null &&
                    service.CurrentSnapshot.State == Models.EverythingConnectionState.Unknown)
                {
                    await service.RefreshConnectionAsync(allowIpcProbe: true, ct).ConfigureAwait(false);
                }
            },
            SubscribePreferencesChanged: handler =>
            {
                SearchSettingsCoordinator? coordinator = SearchSettingsCoordinator;
                if (coordinator is null)
                {
                    return null;
                }

                coordinator.PreferencesChanged += handler;
                return new SearchWidgetSubscriptionHandle(() => coordinator.PreferencesChanged -= handler);
            },
            SearchInline: SearchInsideWidgetAsync,
            OpenResult: OpenWidgetSearchResultAsync,
            LoadResultIcons: LoadWidgetSearchIconsAsync,
            OpenSearchPopup: OpenSearchPopup,
            OpenSearchPopupWithQuery: OpenSearchPopupWithQuery,
            ExecuteSearchAction: ExecuteSearchActionFromWidgetAsync,
            OpenRecommendation: OpenSearchRecommendationFromWidgetAsync,
            OpenSettings: sectionTag => ShowSettings(sectionTag),
            CopyText: static text =>
            {
                try
                {
                    var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    pkg.SetText(text);
                    if (!Platform.ClipboardAccess.TryWrite(pkg)) return false;
                    DeskBoxClipboardWriteScope.MarkText(text);
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            SetPrivacyMaskPreference: masked =>
            {
                if (SearchSettingsCoordinator is { } coordinator)
                {
                    coordinator.UpdatePreferences(
                        new DeskBox.Contracts.SearchPreferenceChange(DesktopPrivacyMask: masked));
                }
                else
                {
                    settingsService.EditSearchSettings(search => search.SearchDesktopPrivacyMask = masked);
                    settingsService.SaveDebounced();
                }
            },
            UiDispatch: action =>
            {
                var dq = UiDispatcherQueue;
                if (dq is null || dq.HasThreadAccess)
                {
                    action();
                }
                else
                {
                    dq.TryEnqueue(() => action());
                }
            }) { SaveScheduledTodo = SaveSearchTodoAsync };
    }

    private void DisposeSearchServices()
    {
        _popupReleasePending = false;
        CancelGlobalSearchClipboardOcr();
        _searchSettings?.OnRuntimeStopping();
        var popup = _searchPopupWindow;
        _searchPopupWindow = null;
        if (popup is not null)
        {
            EnsureXamlLoopLifelineIfNoOtherWindows();
            try
            {
                popup.Close();
            }
            catch (Exception ex)
            {
                Log($"[Search] Popup close failed during cleanup: {ex.Message}");
            }
        }

        _fileMetaService?.Dispose();
        _fileMetaService = null;
        if (_searchHotkeyService is { } hotkeyService)
        {
            hotkeyService.RegistrationChanged -= OnSettingsIpcHotkeyRegistrationChanged;
            hotkeyService.Dispose();
        }
        _searchHotkeyService = null;
        _searchEngineService?.Dispose();
        _searchEngineService = null;
        _everythingSearchService = null;
        _searchHistoryService?.Session.Clear();
        _searchHistoryService = null;
        _searchActionService = null;
        _searchSettings?.OnRuntimeChanged();
        Log("[Search] Services disposed");
        ScheduleLightMemoryCleanup(completedHeavyOperation: true);
    }

    private sealed class SearchWidgetSubscriptionHandle(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;

        public void Dispose()
        {
            System.Threading.Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
        }
    }
}
