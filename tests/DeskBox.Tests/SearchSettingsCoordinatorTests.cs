using DeskBox.Contracts;
using DeskBox.Features.Search;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Views.SettingsSections;
using Microsoft.UI.Xaml;

namespace DeskBox.Tests;

public sealed class SearchSettingsCoordinatorTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
    private readonly SettingsService _settings;
    private readonly List<SearchSettingsCoordinator> _coordinators = [];

    public SearchSettingsCoordinatorTests() => _settings = new SettingsService(_root);
    public Task InitializeAsync() => Task.CompletedTask;

    [Fact]
    public async Task StoppedCoordinator_DoesNotInitializeOrProbeRuntime()
    {
        int starts = 0;
        var connection = new FakeConnection();
        var coordinator = Create(() => null, () => { starts++; return connection; });
        await coordinator.StopAsync();
        Assert.False(coordinator.Read().FeatureEnabled);
        Assert.Equal(EverythingConnectionState.Unknown, (await coordinator.RefreshConnectionAsync(default)).State);
        Assert.Equal(0, starts);
        Assert.Equal(0, connection.Probes);
    }

    [Fact]
    public async Task RepeatedVisits_BorrowOneRuntime_WithoutDisposingIt()
    {
        int starts = 0;
        FakeConnection? current = null;
        var coordinator = Create(() => current, () => { starts++; return current = new FakeConnection(); });
        using var editor = new SearchSettingsViewModel(coordinator, action => { action(); return true; }, _ => { });
        for (int i = 0; i < 3; i++)
        {
            editor.Activate();
            await editor.PendingOperation;
            editor.Deactivate();
        }
        Assert.Equal(1, starts);
        Assert.Equal(3, current!.Probes);
        Assert.Equal(1, current.Subscribers);
        Assert.Equal(0, current.Disposals);
        coordinator.Dispose();
        Assert.Equal(0, current.Subscribers);
        Assert.Equal(0, current.Disposals);
    }

    [Fact]
    public async Task RuntimeReplacement_CancelsOldRequestsAndUnsubscribesOldProvider()
    {
        var completion = new TaskCompletionSource<EverythingConnectionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new FakeConnection { Probe = _ => completion.Task };
        var replacement = new FakeConnection();
        FakeConnection? current = old;
        var coordinator = Create(() => current, () => current);
        coordinator.OnRuntimeChanged();
        Task<EverythingConnectionSnapshot> request = coordinator.RefreshConnectionAsync(default);
        Action<EverythingConnectionSnapshot>? oldHandler = old.CaptureNotification();
        int notifications = 0;
        coordinator.StateChanged += () => notifications++;

        coordinator.OnRuntimeStopping();
        Assert.True(old.LastToken.IsCancellationRequested);
        Assert.Equal(0, old.Subscribers);
        current = replacement;
        coordinator.OnRuntimeChanged();
        int afterReplacement = notifications;
        oldHandler?.Invoke(EverythingConnectionSnapshot.Unknown);
        Assert.Equal(afterReplacement, notifications);
        completion.SetResult(EverythingConnectionSnapshot.Unknown);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await coordinator.RefreshConnectionAsync(default);
        Assert.Equal(1, replacement.Probes);
        Assert.Equal(1, replacement.Subscribers);
    }

    [Fact]
    public async Task StopCancelsAndDrainsProbeBeforeDisposal()
    {
        var pending = new TaskCompletionSource<EverythingConnectionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new FakeConnection { Probe = _ => pending.Task };
        var coordinator = Create(() => connection, () => connection);
        Task<EverythingConnectionSnapshot> probe = coordinator.RefreshConnectionAsync(default);
        Task stop = coordinator.StopAsync();
        Assert.True(connection.LastToken.IsCancellationRequested);
        Assert.False(stop.IsCompleted);
        pending.SetResult(EverythingConnectionSnapshot.Unknown);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        await stop;
        Assert.False(coordinator.Read().FeatureEnabled);
        Assert.Equal(EverythingConnectionState.Unknown, (await coordinator.RefreshConnectionAsync(default)).State);
    }

    [Fact]
    public async Task HungProbe_SkipsBorrowedRuntimeDisposalDuringShutdown()
    {
        var pending = new TaskCompletionSource<EverythingConnectionSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new FakeConnection { Probe = _ => pending.Task };
        var coordinator = Create(() => connection, () => connection);
        Task<EverythingConnectionSnapshot> probe = coordinator.RefreshConnectionAsync(default);
        var shutdown = new ShutdownSequence(_ => { });

        bool completed = await shutdown.RunAsync(
            ShutdownStep.Bounded("search-settings", coordinator.StopAsync,
                TimeSpan.FromMilliseconds(30), abortFollowingStepsOnTimeout: true),
            ShutdownStep.Sync("search-runtime", connection.Dispose));

        Assert.False(completed);
        Assert.True(connection.LastToken.IsCancellationRequested);
        Assert.Equal(0, connection.Disposals);
        pending.SetResult(EverythingConnectionSnapshot.Unknown);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        await coordinator.StopAsync();
        Assert.Equal(0, connection.Disposals);
    }

    [Fact]
    public async Task Preferences_OnlyUpdateSearchSliceAndApplyLiveContentScopeOnce()
    {
        _settings.Settings.Language = "zh-TW";
        _settings.Settings.Todo.TodoDefaultReminderOffsetMinutes = 30;
        var scopes = new List<bool>();
        var coordinator = Create(() => null, () => null, scopes: scopes.Add);
        coordinator.UpdatePreferences(new(IncludeDeskBoxContent: false, DefaultTab: "APP", IconAnimation: 2));
        coordinator.UpdatePreferences(new(IncludeDeskBoxContent: false));
        Assert.Equal(new[] { false }, scopes);
        Assert.Equal("app", coordinator.Read().Preferences.DefaultTab);
        Assert.Equal("zh-TW", _settings.Settings.Language);
        Assert.Equal(30, _settings.Settings.Todo.TodoDefaultReminderOffsetMinutes);
        await _settings.FlushPendingSaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.False(reloaded.Settings.Search.SearchIncludeDeskBoxContent);
        Assert.Equal(2, reloaded.Settings.Search.SearchAppIconAnimation);
    }

    [Fact]
    public async Task ResultPresentation_UpdatesOnlyChangedPreferencesAndRestoresTraditionalDefaults()
    {
        var coordinator = Create(() => null, () => null);
        var defaults = coordinator.Read().Preferences;
        Assert.False(defaults.OpenOnSingleClick);
        Assert.False(defaults.PopupFollowPointer);
        Assert.False(defaults.SolidFollowOpacity);
        Assert.Equal("standard", defaults.ResultDensity);

        coordinator.UpdatePreferences(new(OpenOnSingleClick: true, PopupFollowPointer: true));
        coordinator.UpdatePreferences(new(ResultDensity: " COMPACT ", SolidFollowOpacity: true));
        coordinator.UpdatePreferences(new(ShowResumeBubble: false));
        await _settings.FlushPendingSaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        var settings = reloaded.Settings.Search;
        Assert.True(settings.SearchOpenOnSingleClick);
        Assert.True(settings.SearchPopupFollowPointer);
        Assert.True(settings.SearchSolidFollowOpacity);
        Assert.Equal("compact", settings.SearchResultDensity);
        Assert.True(settings.SearchPopupAutoHide);
        Assert.False(settings.SearchShowResumeBubble);
        SettingsService.ApplyDefaultPreferences(reloaded.Settings);
        Assert.False(settings.SearchOpenOnSingleClick);
        Assert.False(settings.SearchPopupFollowPointer);
        Assert.False(settings.SearchSolidFollowOpacity);
        Assert.Equal("standard", settings.SearchResultDensity);
    }

    [Fact]
    public async Task PopupAutoHide_DefaultsOnPersistsAndResets()
    {
        var coordinator = Create(() => null, () => null);
        Assert.True(coordinator.Read().Preferences.PopupAutoHide);
        coordinator.UpdatePreferences(new(PopupAutoHide: false));
        coordinator.UpdatePreferences(new(ShowRecommendations: false));
        Assert.False(coordinator.Read().Preferences.PopupAutoHide);
        await _settings.FlushPendingSaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.False(reloaded.Settings.Search.SearchPopupAutoHide);
        SettingsService.ApplyDefaultPreferences(reloaded.Settings);
        Assert.True(reloaded.Settings.Search.SearchPopupAutoHide);
        coordinator.UpdatePreferences(new(PopupAutoHide: true));
        Assert.True(coordinator.Read().Preferences.PopupAutoHide);
        Assert.False(coordinator.Read().Preferences.ShowRecommendations);
    }

    [Fact]
    public async Task ResumeBubble_DefaultsOnAndPersistsIndependentlyOfRecommendations()
    {
        var coordinator = Create(() => null, () => null);
        Assert.True(coordinator.Read().Preferences.ShowResumeBubble);
        coordinator.UpdatePreferences(new(ShowResumeBubble: false));
        Assert.False(coordinator.Read().Preferences.ShowResumeBubble);
        Assert.True(coordinator.Read().Preferences.ShowRecommendations);
        await _settings.FlushPendingSaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.False(reloaded.Settings.Search.SearchShowResumeBubble);
        coordinator.UpdatePreferences(new(ShowResumeBubble: true, ShowRecommendations: false));
        Assert.True(coordinator.Read().Preferences.ShowResumeBubble);
        Assert.False(coordinator.Read().Preferences.ShowRecommendations);
    }

    [Fact]
    public void HotkeyFailure_IsReportedWithoutOverwritingThePreviousGesture()
    {
        var hotkey = new FakeHotkey(_settings) { RejectGesture = true };
        var coordinator = Create(() => null, () => null, () => hotkey);
        GlobalHotkeyGesture before = coordinator.Read().Hotkey.Gesture;
        SearchHotkeyUpdateResult result = coordinator.ApplyHotkey(SearchSettingsViewModel.AltSpaceGesture);
        Assert.False(result.Succeeded);
        Assert.Equal("already-owned", result.Error);
        Assert.Equal(before, coordinator.Read().Hotkey.Gesture);

        SearchHotkeyUpdateResult enabled = coordinator.SetHotkeyEnabled(true);
        Assert.True(enabled.Succeeded);
        Assert.True(coordinator.Read().Hotkey.Enabled);
        Assert.False(coordinator.Read().Hotkey.Registered);
    }

    [Fact]
    public async Task CancelledNativeSettingsCommands_DoNotMutatePathOrPublishCheckingState()
    {
        _settings.Settings.Search.SearchEverythingExecutablePath = "keep.exe";
        using var connection = new EverythingSearchService(_settings);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        int events = 0;
        connection.ConnectionChanged += _ => events++;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.RefreshConnectionAsync(false, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.UseAutomaticDetectionAsync(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.SetExecutablePathAsync("new.exe", cancellation.Token));
        Assert.Equal("keep.exe", _settings.Settings.Search.SearchEverythingExecutablePath);
        Assert.Equal(0, events);
    }

    [Fact]
    public async Task DefaultTabSelection_PreservesComboOptionsAndPersistsAcrossReload()
    {
        string layoutWithAppTab = SearchSettingsSlice.SetCategoryTabShown(
            SearchSettingsSlice.DefaultCategoryLayout,
            SearchSettingsSlice.CategoryApp,
            tabShown: true);
        _settings.Settings.Search.SearchCategoryLayout = layoutWithAppTab;

        LocalizationService localization = TestServices.CreateLocalizationService();
        var coordinator = Create(() => null, () => null);
        using var editor = new SearchSettingsViewModel(coordinator, action => { action(); return true; }, _ => { });
        editor.Activate();
        await editor.PendingOperation;

        IReadOnlyList<(string Id, string Label)> beforeOptions =
            SearchSettingsSection.BuildDefaultTabOptions(editor.State, localization.T);
        Assert.Equal(
            [
                SearchSettingsSlice.CategoryAll,
                SearchSettingsSlice.CategoryFile,
                SearchSettingsSlice.CategoryImage,
                SearchSettingsSlice.CategoryApp
            ],
            beforeOptions.Select(static item => item.Id).ToArray());

        editor.UpdatePreferences(new(DefaultTab: SearchSettingsSlice.CategoryApp));

        IReadOnlyList<(string Id, string Label)> afterOptions =
            SearchSettingsSection.BuildDefaultTabOptions(editor.State, localization.T);
        Assert.True(SearchSettingsSection.AreDefaultTabOptionsEqual(beforeOptions, afterOptions));
        Assert.Equal(SearchSettingsSlice.CategoryApp, editor.State.Preferences.DefaultTab);

        await _settings.FlushPendingSaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.Equal(SearchSettingsSlice.CategoryApp, reloaded.Settings.Search.SearchDefaultTab);
    }

    [Fact]
    public void DefaultTabOptions_ReflectTabVisibilityFeatureLinkageAndLocaleChanges()
    {
        string layoutWithTodoTab = SearchSettingsSlice.SetCategoryTabShown(
            SearchSettingsSlice.DefaultCategoryLayout,
            SearchSettingsSlice.CategoryTodo,
            tabShown: true);
        _settings.Settings.Search.SearchCategoryLayout = layoutWithTodoTab;
        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.Todo, true);

        var coordinator = Create(() => null, () => null);
        SearchSettingsSnapshot todoEnabledState = coordinator.Read();
        IReadOnlyList<(string Id, string Label)> zhOptions =
            SearchSettingsSection.BuildDefaultTabOptions(todoEnabledState, static key => $"zh:{key}");
        Assert.Contains(zhOptions, static item => item.Id == SearchSettingsSlice.CategoryTodo);

        IReadOnlyList<(string Id, string Label)> enOptions =
            SearchSettingsSection.BuildDefaultTabOptions(todoEnabledState, static key => $"en:{key}");
        Assert.False(SearchSettingsSection.AreDefaultTabOptionsEqual(zhOptions, enOptions));

        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.Todo, false);
        SearchSettingsSnapshot todoDisabledState = coordinator.Read();
        IReadOnlyList<(string Id, string Label)> disabledOptions =
            SearchSettingsSection.BuildDefaultTabOptions(todoDisabledState, static key => $"zh:{key}");
        Assert.DoesNotContain(disabledOptions, static item => item.Id == SearchSettingsSlice.CategoryTodo);
        Assert.False(SearchSettingsSection.AreDefaultTabOptionsEqual(zhOptions, disabledOptions));
    }

    [Fact]
    public void CategoryLayoutRenderSignature_RemainsStableOnDefaultTabEditAndChangesOnThemeLocaleOrLayoutChange()
    {
        var coordinator = Create(() => null, () => null);
        SearchSettingsSnapshot baseline = coordinator.Read();
        string baseSignature = SearchSettingsSection.BuildCategoryLayoutRenderSignature(
            baseline,
            "zh-CN",
            ElementTheme.Dark,
            allowDragReorder: true);

        coordinator.UpdatePreferences(new(DefaultTab: SearchSettingsSlice.CategoryFile, DefaultSortColumn: "date"));
        SearchSettingsSnapshot afterDefaultTabChange = coordinator.Read();
        string afterDefaultTabSignature = SearchSettingsSection.BuildCategoryLayoutRenderSignature(
            afterDefaultTabChange,
            "zh-CN",
            ElementTheme.Dark,
            allowDragReorder: true);
        Assert.Equal(baseSignature, afterDefaultTabSignature);

        Assert.NotEqual(
            baseSignature,
            SearchSettingsSection.BuildCategoryLayoutRenderSignature(
                afterDefaultTabChange, "zh-CN", ElementTheme.Light, allowDragReorder: true));
        Assert.NotEqual(
            baseSignature,
            SearchSettingsSection.BuildCategoryLayoutRenderSignature(
                afterDefaultTabChange, "en-US", ElementTheme.Dark, allowDragReorder: true));
        Assert.NotEqual(
            baseSignature,
            SearchSettingsSection.BuildCategoryLayoutRenderSignature(
                afterDefaultTabChange, "zh-CN", ElementTheme.Dark, allowDragReorder: false));

        coordinator.UpdatePreferences(new(CategoryLayout: SearchSettingsSlice.SetCategoryTabShown(
            SearchSettingsSlice.DefaultCategoryLayout,
            SearchSettingsSlice.CategoryApp,
            tabShown: true)));
        Assert.NotEqual(
            baseSignature,
            SearchSettingsSection.BuildCategoryLayoutRenderSignature(
                coordinator.Read(), "zh-CN", ElementTheme.Dark, allowDragReorder: true));
    }

    [Fact]
    public void SearchSelectorReentrancyContracts_DeferModelRendersAndGuardOpenComboBoxAndFlyoutLists()
    {
        string sectionXaml = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/SearchSettingsSection.xaml"));
        string sectionCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/SearchSettingsSection.xaml.cs"));
        string popupTabsCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SearchPopupWindow.CategoryTabs.cs"));

        var xamlDoc = System.Xml.Linq.XDocument.Parse(sectionXaml);
        System.Xml.Linq.XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        System.Xml.Linq.XElement defaultTabCombo = xamlDoc.Descendants()
            .Single(el => (string?)el.Attribute(xNs + "Name") == "SearchDefaultTabComboBox");
        Assert.Equal(
            "SearchDefaultTabComboBox_DropDownClosed",
            (string?)defaultTabCombo.Attribute("DropDownClosed"));
        Assert.Empty(defaultTabCombo.Elements());

        Assert.Contains("ActualThemeChanged += OnActualThemeChanged;", sectionCode, StringComparison.Ordinal);
        Assert.Contains("SearchDefaultTabComboBox.IsDropDownOpen", sectionCode, StringComparison.Ordinal);
        Assert.Contains("AreDefaultTabOptionsEqual(existingOptions, desiredOptions)", sectionCode, StringComparison.Ordinal);

        int onEditorChangedStart = sectionCode.IndexOf(
            "private void OnEditorChanged(",
            StringComparison.Ordinal);
        Assert.True(onEditorChangedStart >= 0);
        int onEditorChangedEnd = sectionCode.IndexOf("\n    }", onEditorChangedStart, StringComparison.Ordinal);
        string onEditorChangedBody = sectionCode[onEditorChangedStart..onEditorChangedEnd];
        Assert.Contains("ScheduleRenderEditor();", onEditorChangedBody, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\bRenderEditor\s*\(", onEditorChangedBody);

        int dragCompletedStart = popupTabsCode.IndexOf(
            "private void ManageTabsListView_DragItemsCompleted(",
            StringComparison.Ordinal);
        Assert.True(dragCompletedStart >= 0);
        int dragCompletedEnd = popupTabsCode.IndexOf("\n    }", dragCompletedStart, StringComparison.Ordinal);
        string dragCompletedBody = popupTabsCode[dragCompletedStart..dragCompletedEnd];
        Assert.Contains("ScheduleRebuildManageTabsFlyoutList();", dragCompletedBody, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\bRebuildManageTabsFlyoutList\s*\(", dragCompletedBody);

        var xamlDocAll = System.Xml.Linq.XDocument.Parse(sectionXaml);
        System.Xml.Linq.XElement providerCombo = xamlDocAll.Descendants()
            .Single(el => (string?)el.Attribute(xNs + "Name") == "EverythingProviderComboBox");
        string[] providerTags = providerCombo.Elements()
            .Select(el => (string?)el.Attribute("Tag") ?? string.Empty)
            .ToArray();
        Assert.Equal(["auto", "everything", "lertaro"], providerTags);
    }

    [Fact]
    public async Task FileIndexProvider_NormalizesPersistsAndRefreshesConnectionWithOverride()
    {
        Assert.Equal("auto", SearchSettingsSlice.NormalizeFileIndexProvider(null));
        Assert.Equal("auto", SearchSettingsSlice.NormalizeFileIndexProvider(""));
        Assert.Equal("auto", SearchSettingsSlice.NormalizeFileIndexProvider("unknown"));
        Assert.Equal("everything", SearchSettingsSlice.NormalizeFileIndexProvider(" EVERYTHING "));
        Assert.Equal("lertaro", SearchSettingsSlice.NormalizeFileIndexProvider("Lertaro"));

        var observedOverrides = new List<string?>();
        var connection = new FakeConnection
        {
            OnRefreshOverride = providerOverride => observedOverrides.Add(providerOverride)
        };
        var coordinator = Create(() => connection, () => connection);
        using var editor = new SearchSettingsViewModel(coordinator, action => { action(); return true; }, _ => { });
        editor.Activate();
        await editor.PendingOperation;

        editor.UpdatePreferences(new(FileIndexProvider: "LERTARO"));
        await editor.PendingOperation;

        Assert.Equal(SearchSettingsSlice.FileIndexProviderLertaro, editor.State.Preferences.FileIndexProvider);
        Assert.Contains(SearchSettingsSlice.FileIndexProviderLertaro, observedOverrides);

        await _settings.FlushPendingSaveAsync();
        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        Assert.Equal(SearchSettingsSlice.FileIndexProviderLertaro, reloaded.Settings.Search.SearchFileIndexProvider);
    }

    [Fact]
    public void LertaroDetectionAndProbedState_HandlesAutoExplicitAndChannelOwnershipConflicts()
    {
        Assert.Equal("everything", EverythingInstallationDetector.TryClassifyExecutableProvider(@"C:\Program Files\Everything\Everything.exe"));
        Assert.Equal("everything", EverythingInstallationDetector.TryClassifyExecutableProvider(@"D:\Tools\Everything64.exe"));
        Assert.Equal("lertaro", EverythingInstallationDetector.TryClassifyExecutableProvider(@"C:\Program Files\Lertaro\Lertaro.App.exe"));
        Assert.Equal("lertaro", EverythingInstallationDetector.TryClassifyExecutableProvider(@"D:\Portable\Lertaro.exe"));
        Assert.Null(EverythingInstallationDetector.TryClassifyExecutableProvider(@"C:\Windows\notepad.exe"));

        Assert.Equal("lertaro", EverythingInstallationDetector.ClassifyIpcServerProvider(@"C:\Program Files\Lertaro\Lertaro.App.exe", "1.4.1.1300"));
        Assert.Equal("lertaro", EverythingInstallationDetector.ClassifyIpcServerProvider(null, "1.4.1.1300"));
        Assert.Equal("everything", EverythingInstallationDetector.ClassifyIpcServerProvider(@"C:\Program Files\Everything\Everything.exe", "1.5.0.1424"));

        var everythingInstalled = new EverythingInstallationSnapshot(
            @"C:\Program Files\Everything\Everything.exe", "1.5.0.1424", IsRunning: false,
            false, false, false, false, true, UsesManualPath: false, "everything");
        var lertaroRunning = new EverythingInstallationSnapshot(
            @"C:\Program Files\Lertaro\Lertaro.App.exe", "5.13.7.0", IsRunning: true,
            false, true, false, false, false, UsesManualPath: false, "lertaro");

        EverythingInstallationSnapshot autoPicked = EverythingInstallationDetector.SelectAutoSnapshot(
            everythingInstalled, lertaroRunning, liveIpcOwnerPath: null);
        Assert.Equal("lertaro", autoPicked.DetectedProvider);

        var lertaroProbe = new EverythingIpcProbeResult(
            WindowFound: true,
            Connected: true,
            Version: "1.4.1.1300",
            Error: EverythingNativeMethods.ErrorOk,
            OwnerProcessId: 4242,
            OwnerExecutablePath: @"C:\Program Files\Lertaro\Lertaro.App.exe");

        EverythingConnectionSnapshot autoConnected = EverythingSearchService.ResolveProbedConnectionSnapshot(
            "auto", lertaroRunning, lertaroProbe);
        Assert.Equal(EverythingConnectionState.Connected, autoConnected.State);
        Assert.Equal("lertaro", autoConnected.ActiveProvider);
        Assert.Equal("5.13.7.0", autoConnected.Version);
        Assert.Equal("lertaro", SearchSettingsSection.ResolveEffectiveProviderForDisplay("auto", autoConnected));

        EverythingConnectionSnapshot explicitEverythingConflict = EverythingSearchService.ResolveProbedConnectionSnapshot(
            "everything",
            everythingInstalled with { IsRunning = true },
            lertaroProbe);
        Assert.Equal(EverythingConnectionState.IpcUnavailable, explicitEverythingConflict.State);
        Assert.Equal("ipc-owned-by-lertaro", explicitEverythingConflict.DiagnosticCode);

        var everythingProbe = new EverythingIpcProbeResult(
            WindowFound: true,
            Connected: true,
            Version: "1.5.0.1424",
            Error: EverythingNativeMethods.ErrorOk,
            OwnerProcessId: 5151,
            OwnerExecutablePath: @"C:\Program Files\Everything\Everything.exe");
        EverythingConnectionSnapshot explicitLertaroConflict = EverythingSearchService.ResolveProbedConnectionSnapshot(
            "lertaro", lertaroRunning, everythingProbe);
        Assert.Equal(EverythingConnectionState.IpcUnavailable, explicitLertaroConflict.State);
        Assert.Equal("ipc-owned-by-everything", explicitLertaroConflict.DiagnosticCode);

        var noWindowProbe = new EverythingIpcProbeResult(
            WindowFound: false,
            Connected: false,
            Version: null,
            Error: EverythingNativeMethods.ErrorIpc,
            OwnerProcessId: 0,
            OwnerExecutablePath: null);
        EverythingConnectionSnapshot lertaroIpcOff = EverythingSearchService.ResolveProbedConnectionSnapshot(
            "lertaro", lertaroRunning, noWindowProbe);
        Assert.Equal(EverythingConnectionState.IpcUnavailable, lertaroIpcOff.State);
        Assert.Equal("lertaro-ipc-disabled", lertaroIpcOff.DiagnosticCode);
    }

    [Fact]
    public void BuildProviderQuery_AdaptsQuotingForLertaroWhilePreservingEverythingQuoting()
    {
        Assert.Equal("\"report\"", EverythingSearchService.BuildProviderQuery("report", advancedSyntax: false, "everything"));
        Assert.Equal("\"annual\" \"report\"", EverythingSearchService.BuildProviderQuery("annual report", advancedSyntax: false, "everything"));

        Assert.Equal("report", EverythingSearchService.BuildProviderQuery("report", advancedSyntax: false, "lertaro"));
        Assert.Equal("annual report", EverythingSearchService.BuildProviderQuery("annual report", advancedSyntax: false, "lertaro"));
        Assert.Equal("annual report", EverythingSearchService.BuildProviderQuery("\"annual\" \"report\"", advancedSyntax: false, "lertaro"));
        Assert.Equal("\"C:\\Program Files\\DeskBox\" readme",
            EverythingSearchService.BuildProviderQuery("\"C:\\Program Files\\DeskBox\" readme", advancedSyntax: false, "lertaro"));
        Assert.Equal("ext:pdf 'budget",
            EverythingSearchService.BuildProviderQuery("ext:pdf 'budget", advancedSyntax: true, "lertaro"));
    }

    [Fact]
    public void ResolveProbedConnectionSnapshot_ReportsLoadingDatabaseWhenIpcWindowOpenAndDbUnloaded()
    {
        var everythingRunning = new EverythingInstallationSnapshot(
            @"C:\Program Files\Everything 1.5a\Everything64.exe",
            "1.5.0.1424",
            IsRunning: true,
            HasElevatedProcess: false,
            HasUnelevatedProcess: true,
            IsCurrentProcessElevated: false,
            ConfiguredToRunAsAdministrator: false,
            ServiceInstalled: true,
            UsesManualPath: false,
            DetectedProvider: "everything");
        var loadingProbe = new EverythingIpcProbeResult(
            WindowFound: true,
            Connected: false,
            Version: null,
            Error: EverythingNativeMethods.ErrorOk,
            OwnerProcessId: 5151,
            OwnerExecutablePath: @"C:\Program Files\Everything 1.5a\Everything64.exe");

        EverythingConnectionSnapshot autoLoading = EverythingSearchService.ResolveProbedConnectionSnapshot(
            "auto", everythingRunning, loadingProbe);
        Assert.Equal(EverythingConnectionState.LoadingDatabase, autoLoading.State);
        Assert.Equal("database-loading", autoLoading.DiagnosticCode);

        EverythingConnectionSnapshot explicitLoading = EverythingSearchService.ResolveProbedConnectionSnapshot(
            "everything", everythingRunning, loadingProbe);
        Assert.Equal(EverythingConnectionState.LoadingDatabase, explicitLoading.State);
        Assert.Equal("database-loading", explicitLoading.DiagnosticCode);
    }

    private SearchSettingsCoordinator Create(
        Func<ISearchConnectionClient?> get, Func<ISearchConnectionClient?> ensure,
        Func<ISearchHotkeyController?>? hotkey = null, Action<bool>? scopes = null)
    {
        var coordinator = new SearchSettingsCoordinator(_settings, TestServices.CreateLocalizationService(),
            get, ensure, hotkey ?? (() => null), scopes ?? (_ => { }));
        _coordinators.Add(coordinator);
        return coordinator;
    }

    public async Task DisposeAsync()
    {
        foreach (var coordinator in _coordinators) coordinator.Dispose();
        await _settings.FlushPendingSaveAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeConnection : ISearchConnectionClient, IDisposable
    {
        private Action<EverythingConnectionSnapshot>? _changed;
        public Action<string?>? OnRefreshOverride { get; init; }
        public int Probes { get; private set; }
        public int Subscribers { get; private set; }
        public int Disposals { get; private set; }
        public CancellationToken LastToken { get; private set; }
        public EverythingConnectionSnapshot CurrentSnapshot { get; private set; } = EverythingConnectionSnapshot.Unknown;
        public Func<CancellationToken, Task<EverythingConnectionSnapshot>> Probe { get; init; } = _ => Task.FromResult(EverythingConnectionSnapshot.Unknown);
        public event Action<EverythingConnectionSnapshot>? ConnectionChanged
        {
            add { _changed += value; Subscribers++; }
            remove { _changed -= value; Subscribers--; }
        }
        public Action<EverythingConnectionSnapshot>? CaptureNotification() => _changed;
        public async Task<EverythingConnectionSnapshot> RefreshConnectionAsync(bool allowIpcProbe, CancellationToken cancellationToken)
        {
            Probes++;
            LastToken = cancellationToken;
            return CurrentSnapshot = await Probe(cancellationToken);
        }
        public Task<EverythingConnectionSnapshot> RefreshConnectionAsync(bool allowIpcProbe, string? providerOverride, CancellationToken cancellationToken)
        {
            OnRefreshOverride?.Invoke(providerOverride);
            return RefreshConnectionAsync(allowIpcProbe, cancellationToken);
        }
        public async Task UseAutomaticDetectionAsync(CancellationToken cancellationToken) => await RefreshConnectionAsync(false, cancellationToken);
        public Task<bool> SetExecutablePathAsync(string path, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> LaunchEverythingAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public void Dispose() => Disposals++;
    }

    private sealed class FakeHotkey(SettingsService settings) : ISearchHotkeyController
    {
        public bool RejectGesture { get; init; }
        public bool IsRegistered => false;
        public GlobalHotkeyGesture CurrentGesture => new(
            (HotkeyModifierKeys)settings.Settings.Search.SearchHotkeyModifiers, settings.Settings.Search.SearchHotkeyKey);
        public void SetEnabled(bool enabled) => settings.Settings.Search.SearchHotkeyEnabled = enabled;
        public bool IsGestureOwnedByMainHotkey(GlobalHotkeyGesture gesture) => false;
        public bool TryApplyGesture(GlobalHotkeyGesture gesture, out string? error)
        {
            error = RejectGesture ? "already-owned" : null;
            if (RejectGesture) return false;
            settings.Settings.Search.SearchHotkeyModifiers = (int)gesture.Modifiers;
            settings.Settings.Search.SearchHotkeyKey = gesture.VirtualKey;
            return true;
        }
    }
}
