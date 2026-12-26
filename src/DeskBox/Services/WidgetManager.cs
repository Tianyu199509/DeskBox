using DeskBox.Models;
using DeskBox.Helpers;
using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Platform;
using DeskBox.Services.Storage;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace DeskBox.Services;

public enum FileWidgetPathConflictKind
{
    ManagedStorageRoot,
    ExistingWidget
}

/// <summary>
/// How a candidate widget folder overlaps a path that must stay exclusive,
/// so the error can name the actual relationship instead of a generic
/// "same or mutually containing" blur (feedback #114).
/// </summary>
internal enum FileWidgetPathRelation
{
    SameDirectory,
    CandidateInsideOther,
    CandidateContainsOther,
    UnresolvableOverlap
}

/// <summary>
/// Why a folder cannot be mapped, and which existing surface owns it, so the
/// UI can resolve the conflict instead of only announcing it.
/// </summary>
public sealed record FileWidgetPathConflict(
    FileWidgetPathConflictKind Kind,
    WidgetConfig? ConflictingWidget);

public sealed record QuickCaptureFileWidgetTarget(
    string WidgetId,
    string Name,
    string FolderPath);

public enum WidgetRemovalAction
{
    RemoveWidgetOnly,
    MoveManagedFolderContentsToDesktop,
    DeleteManagedFolder,
    DeleteEmptyManagedFolder
}

public sealed record ManagedStorageFolderCleanupCandidate(
    string Name,
    string Path,
    int ItemCount);

internal sealed record FeatureWidgetHandler(
    WidgetKind WidgetKind,
    Func<bool, Task<IDesktopWidgetWindow?>> CreateOrShowAsync,
    Func<bool, bool, Task> SetEnabledAsync,
    Action HideLoaded);

internal sealed record WidgetWindowCreationRequest(
    WidgetConfig Config,
    bool KeepPreparedForAnimation,
    bool RevealAfterCreate,
    bool ShowRaisedWhileInitializing,
    CancellationToken CancellationToken);

internal sealed record WidgetWindowProvider(
    WidgetKind WidgetKind,
    Func<WidgetWindowCreationRequest, Task<IDesktopWidgetWindow>> CreateWindowAsync);

internal interface IDesktopWidgetWindow
{
    WidgetWindowIdentity Identity { get; }
    WidgetConfig Config { get; }
    IntPtr WindowHandle { get; }
    FrameworkElement? WindowContentRoot { get; }
    bool Visible { get; }
    bool IsHideAnimationRunning => false;
    bool IsTrayHideInputSuppressed => false;
    bool IsRaisedAboveDesktopLayer { get; }
    bool IsCompactArrangementActive { get; }
    bool CanParticipateInCoordinatedMove { get; }
    Windows.Graphics.RectInt32 CoordinatedMoveBounds { get; }
    Windows.Foundation.Rect AnimationBounds { get; }
    Windows.Foundation.Rect RestingAnimationBounds { get; }
    bool IsBoundsTransitionActive { get; }
    bool IsTitleBarDragTransitionActive { get; }
    void ApplyAppearancePreview();
    void ApplyPerformanceSettings();
    void BeginDisplayTopologyTransition(long generation);
    void EndDisplayTopologyTransition(long generation);
    void RestoreBoundsForCurrentTopology();
    bool TryRestoreBoundsForDisplayTopology();
    void RequestCompactState(bool collapsed, bool animate);
    void ApplyCompactArrangement(Windows.Graphics.RectInt32 bounds, bool constrainSize);
    void ClearCompactArrangementConstraint();
    void PreviewCompactArrangement(Windows.Graphics.RectInt32 bounds);
    void SetTrayAnimationOffsetOverride(double? offsetX, double? offsetY);
    void SetTrayAnimationOptionsOverride(WidgetAnimationOptions? optionsOverride);
    void CancelTrayAnimationAndRestorePosition();
    void PrepareTrayShowAnimation();
    void PrepareSingleWidgetShowAnimation();
    bool IsTrayShowWindowCloaked { get; }
    void ShowPreparedAtDesktopLayer(bool persistVisibility = true, bool deferRevealUntilAnimationReady = false);
    void ShowPreparedRaisedFromTray(bool persistVisibility = true, bool deferRevealUntilAnimationReady = false);
    Task WaitForPreparedTrayShowCommitAsync();
    void RevealPreparedTrayShow();
    void PlayTrayShowAnimation();
    void CompleteTrayShowWithoutAnimation();
    void RevealFromTray(bool autoRestore = true);
    bool PrepareTrayHideAnimation(bool persistVisibility = true);
    void PlayPreparedTrayHideAnimation();
    WidgetTrayAnimationProfile GetPlannedTrayAnimationProfile(bool isShowing);
    WidgetTrayBatchAnimationEntry? BeginSharedTrayShowAnimation(int delayMs = 0);
    WidgetTrayBatchAnimationEntry? BeginSharedTrayHideAnimation(int delayMs = 0);
    void SimplifyBackdropForInteraction();
    void RestoreBackdropAfterInteraction();
    void ActivateRaisedFromTrayBatch();
    void EnsureRaisedFromTrayTopMost();
    void RaiseTemporarilyFromManager();
    void BeginCoordinatedMoveParticipation(bool isSource);
    void PrepareCoordinatedMoveBounds(Windows.Graphics.RectInt32 bounds);
    void CompleteCoordinatedMoveBoundsPreview();
    void ApplyCoordinatedMoveBoundsFallback(Windows.Graphics.RectInt32 bounds);
    void CompleteCoordinatedMoveParticipation(bool hasMoved, bool isSource);
    void ForceRestoreDesktopLayerFromManager();
    void RestoreDesktopLayerFromManager();
    void PrepareForGroupDesktopRestoreFromManager();
    void CompleteGroupDesktopRestoreFromManager(bool placedAtDesktopLayer);
    void MarkRaisedAboveDesktopLayerFromManager();
    Task WaitForFirstPresentedFrameAsync(CancellationToken cancellationToken, int requiredFrames = 2);
    void PrewarmGroupDropPreview();
    void SetGroupDropPreview(WidgetGroupDropPreviewState state);
    void SetGroupDragSourcePreview(bool active, double anchorNormalizedX = 0.5, double anchorNormalizedY = 0.06);
    void SetGroupDragSourceCommitting(bool committing);
    Windows.Graphics.RectInt32? GetGroupMergeTitleScreenBounds();
    Windows.Graphics.RectInt32? GetGroupMergeSurfaceScreenBounds();
    void HideWindow();
    void CloseWindow();
}

/// <summary>
/// Manages the lifecycle of all desktop organizer widgets.
/// </summary>
public sealed partial class WidgetManager
{
    private readonly TodoSettingsCoordinator? _todoSettings;
    private readonly IQuickCaptureSettings? _quickCaptureSettings;
    private const string ManagedShortcutDescriptionPrefix = "DeskBox mapped widget shortcut:";

    /// <summary>
    /// Retry cadence for a layer refresh deferred behind an animating tray
    /// toggle (longest animation tier runs ~700ms, so a few retries settle).
    /// </summary>
    private const int LayerRefreshDuringToggleRetryDelayMs = 250;

    private readonly SettingsService _settingsService;
    private readonly FileService _fileService;
    private readonly OrganizerService _organizerService;
    private readonly ThemeService _themeService;
    private readonly QuickCaptureService _quickCaptureService;
    private readonly LocalizationService _localizationService;
    private readonly Func<string> _desktopPathProvider;
    private readonly bool _recycleManagedFolderDeletes;
    private readonly WidgetRegistry _widgetRegistry;
    private readonly WidgetSessionManager _sessionManager;

    /// <summary>Session manager exposure for lifecycle wiring (topology gate).</summary>
    internal WidgetSessionManager SessionManager => _sessionManager;

    /// <summary>
    /// Injected by the app shell: ends an open display removal grace (user
    /// reveal / drag / explicit move). Kept as a delegate so the manager
    /// never grows new business global-access dependencies.
    /// </summary>
    internal Action? EndRemovalGraceByUserAction { get; set; }

    /// <summary>
    /// Injected by the app shell: notifies UI surfaces (the settings display
    /// preview) that a widget's screen home changed, so they refresh promptly
    /// even when the change happened outside their own controls (drag
    /// commits, context-menu moves, move-all / undo).
    /// </summary>
    internal Action? NotifyScreenHomeChangedAction { get; set; }
    internal Action<string>? RequestDisplayTopologyRestoreAction { get; set; }
    internal Action? EnsureXamlLoopLifelineAction { get; set; }
    internal Func<ClipboardHistoryService?>? ClipboardHistoryServiceProvider { get; set; }
    private readonly FileWidgetHostDiagnostics _fileWidgetHostDiagnostics;
    private readonly WidgetTopologyLayoutService _topologyLayoutService = new();
    private readonly Dictionary<string, FileWidgetSession> _fileWidgets = new();
    private readonly FileSessionRegistration<FileWidgetSession, ContentWidgetWindow> _fileSessionRegistration;
    private readonly Dictionary<string, ContentWidgetWindow> _contentWidgets = new();
    private readonly HashSet<IntPtr> _widgetWindowHandles = new();
    private readonly ContentWindowRegistration<ContentWidgetWindow> _contentWindowRegistration;
    private readonly HashSet<string> _deletedWidgetIds = [];
    private readonly HashSet<string> _suppressClosedVisibilityPersistence = [];
    private readonly SemaphoreSlim _widgetRenameGate = new(1, 1);
    private readonly SemaphoreSlim _trayVisibilityOperationGate = new(1, 1);
    private readonly TrayToggleRequestQueue _trayToggleRequestQueue;
    private EffectivePerformanceSettings _lastPerformanceSettings;
    private bool _lastIdleWorkingSetTrimEnabled =
        PerformanceSettingsPolicy.DefaultIdleWorkingSetTrimEnabled;
    private int _lastIdleWorkingSetTrimDelaySeconds =
        PerformanceSettingsPolicy.DefaultIdleWorkingSetTrimDelaySeconds;
    private bool _lastKeepCapsuleContentWarm =
        PerformanceSettingsPolicy.DefaultKeepCapsuleContentWarm;
    private bool? _lastNativeWidgetVisibilityForMemoryCleanup;

    /// <summary>
    /// Monotonic version bumped by every committed user placement or explicit
    /// screen-binding change (H3): move-all undo tokens capture the value at
    /// creation and refuse to restore once any placement moved on.
    /// </summary>
    private long _placementGeneration;

    /// <summary>Current placement generation for undo-token versioning (H3).</summary>
    internal long PlacementGeneration => _placementGeneration;

    /// <summary>
    /// Process-local state for a hidden startup (silent-startup preference or
    /// the quick-reveal layer). Armed while widgets are created hidden and
    /// cleared by the first explicit user reveal (tray/hotkey, re-activation,
    /// Quick Reveal). Never persisted: a killed session leaves the user's
    /// real visibility flags untouched on disk.
    /// </summary>
    private bool _startupHiddenSessionActive;

    internal IReadOnlyDictionary<string, ContentWidgetWindow> ContentWidgets => _contentWidgets;

    public bool WidgetsRaisedFromTray => _widgetsRaisedFromTray;
    public WidgetSessionState SessionState => _sessionManager.State;
    public bool IsWidgetInteractionActive => _sessionManager.IsInteractionActive;

    internal bool HasActiveVisualWork =>
        _trayBatchAnimationDriver.IsRunning ||
        WidgetCompactAnimationCoordinator.HasActiveAnimations ||
        GetLoadedDesktopWindows()
            .OfType<WidgetWindowBase>()
            .Any(window => window.HasActiveVisualWork);

    internal bool HasAmbientVisualWork =>
        GetLoadedDesktopWindows()
            .OfType<WidgetWindowBase>()
            .Any(window => window.HasAmbientVisualWork);

    public bool HasVisibleWidgets =>
        GetLoadedDesktopWindows().Any(window => window.Visible);

    public bool HasVisibleFileWidgets =>
        _fileWidgets.Values.Any(session => session.Host.Visible) ||
        _contentWidgets.Values
            .Distinct()
            .Any(window =>
                window.Visible &&
                window.CurrentContent is FileWidgetContentAdapter);

    internal bool HasVisibleExpandedFileWidgets =>
        _fileWidgets.Values.Any(session =>
            session.Host is { Visible: true, IsTargetCollapsed: false }) ||
        _contentWidgets.Values
            .Distinct()
            .Any(window =>
                window is { Visible: true, IsTargetCollapsed: false } &&
                window.CurrentContent is FileWidgetContentAdapter);

    internal int LoadedWidgetCount => _widgetSurfaces.Count;

    internal int VisibleWidgetCount => GetLoadedDesktopWindows().Count(window => window.Visible);

    internal WidgetMemoryVisibilitySnapshot
        CaptureMemoryCleanupVisibilitySnapshot(
        bool? observedNativeVisibility = null)
    {
        IReadOnlyList<IDesktopWidgetWindow> windows =
            GetLoadedDesktopWindows();
        int logicalVisibleCount = windows.Count(window => window.Visible);
        int nativeVisibleCount = windows.Count(window =>
            window.WindowHandle != IntPtr.Zero &&
            Win32Helper.IsWindowVisible(window.WindowHandle));
        if (observedNativeVisibility == true && nativeVisibleCount == 0)
        {
            // AppWindow.Show can report its visibility change before the paired
            // ShowWindow call becomes observable through IsWindowVisible.
            nativeVisibleCount = 1;
        }

        return new WidgetMemoryVisibilitySnapshot(
            windows.Count,
            logicalVisibleCount,
            nativeVisibleCount);
    }

    private int _batchHideReconcileSuppressionDepth;

    internal void ReconcileBackgroundMemoryCleanupForWidgetVisibility(
        string reason,
        bool forceScheduleWhenHidden = false,
        bool? observedNativeVisibility = null)
    {
        if (App.IsShuttingDown)
        {
            return;
        }

        if (_batchHideReconcileSuppressionDepth > 0 &&
            !forceScheduleWhenHidden &&
            observedNativeVisibility == false)
        {
            return;
        }

        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(() =>
                ReconcileBackgroundMemoryCleanupForWidgetVisibility(
                    reason,
                    forceScheduleWhenHidden,
                    observedNativeVisibility));
            return;
        }

        WidgetMemoryVisibilitySnapshot visibility =
            CaptureMemoryCleanupVisibilitySnapshot(
                observedNativeVisibility);
        bool hasNativeVisibleWidgets = visibility.HasNativeVisibleWidgets;
        bool stateChanged =
            _lastNativeWidgetVisibilityForMemoryCleanup is null ||
            _lastNativeWidgetVisibilityForMemoryCleanup.Value !=
                hasNativeVisibleWidgets;
        _lastNativeWidgetVisibilityForMemoryCleanup = hasNativeVisibleWidgets;

        App.Current.ObserveWidgetVisibilityForImmediateWorkingSetTrim(visibility, reason);
        _setMonitorOcclusionPausedAction?.Invoke(!hasNativeVisibleWidgets);
        RefreshCompositorPressureSnapshot();

        if (!stateChanged &&
            !(forceScheduleWhenHidden &&
              !hasNativeVisibleWidgets &&
              !App.IsBackgroundMemoryCleanupArmed))
        {
            return;
        }

        if (stateChanged)
        {
            NativeWidgetVisibilityChanged?.Invoke(hasNativeVisibleWidgets);
        }

        App.Log(
            $"[Memory] Widget visibility state changed " +
            $"hasNativeVisibleWidgets={hasNativeVisibleWidgets} " +
            $"loadedCount={visibility.LoadedWindowCount} " +
            $"logicalVisibleCount={visibility.LogicalVisibleCount} " +
            $"nativeVisibleCount={visibility.NativeVisibleCount} " +
            $"reason={reason} forced={forceScheduleWhenHidden}");
        if (hasNativeVisibleWidgets)
        {
            App.CancelBackgroundMemoryCleanup($"widgets-visible:{reason}");
            return;
        }

        App.ScheduleBackgroundMemoryCleanup($"widgets-hidden:{reason}");
    }

    public bool IsWidgetWindow(IntPtr hwnd)
    {
        return _widgetWindowHandles.Contains(hwnd);
    }

    /// <summary>
    /// Returns the HWND of every currently-loaded widget window.
    /// Used by the resize guide service to detect alignment targets.
    /// </summary>
    public IReadOnlyList<IntPtr> GetAllWidgetWindowHandles()
    {
        return _widgetWindowHandles.ToList();
    }

    /// <summary>
    /// Finds the root FrameworkElement of a widget window by its HWND.
    /// Used by the resize guide service to show edge highlights on target widgets.
    /// </summary>
    public FrameworkElement? GetWidgetRootElementByHandle(IntPtr hwnd)
    {
        return GetLoadedDesktopWindows()
            .FirstOrDefault(window => window.WindowHandle == hwnd)
            ?.WindowContentRoot;
    }

    internal WidgetWindowBase? FindWidgetWindowByHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        return GetLoadedDesktopWindows()
            .FirstOrDefault(window => window.WindowHandle == hwnd) as WidgetWindowBase;
    }

    private IReadOnlyList<IDesktopWidgetWindow> GetLoadedDesktopWindows()
    {
        return _widgetSurfaces.GetSessions()
            .Select(session => session.Host)
            .GroupBy(host => host.WindowHandle)
            .Select(group => group.First())
            .ToList();
    }

    public WidgetInteraction BeginWidgetInteraction(string reason) =>
        BeginWidgetInteraction(reason, WidgetInteractionKind.Control, IntPtr.Zero);

    internal WidgetInteraction BeginWidgetInteraction(string reason, WidgetInteractionKind kind, IntPtr origin)
    {
        App.NotifyMemoryCleanupActivity();
        _idlePeerOrderGeneration++;
        // A user interaction ends any open removal grace immediately (spec
        // 5.6): the user is actively working with the widgets right now.
        EndRemovalGraceByUserAction?.Invoke();
        WidgetInteraction operation = _sessionManager.BeginInteraction(reason, kind, origin);
        OperationStarted(operation);
        return operation;
    }

    private void OnWidgetInteractionCompleted(WidgetInteraction operation)
    {
        if (operation.Kind != WidgetInteractionKind.Control) ResetOutsideInput();
        if (_sessionManager.HasExternalOperation) return;
        long latest = _sessionManager.LastOperationId;
        UiDispatch.PostAfterCallback(() =>
        {
            if (latest == _sessionManager.LastOperationId) FinishOperation(operation);
        });
    }

    public event Action<string>? WidgetRemoved;
    public event Action<bool>? TrayLayerStateChanged;
    internal event Action<bool>? NativeWidgetVisibilityChanged;

    // Stage-2 forwarders onto the unified dispatch portal. Deleted together
    // with the last direct caller (WidgetManager.Groups.cs) once that
    // in-flight batch lands. Behavior differs from the pre-stage helpers
    // only while headless: an App-constructor call on the origin thread
    // still runs inline, foreign threads defer or skip instead of
    // pretending to be the UI thread.
    private static bool HasUiThreadAccess() => UiDispatch.HasAccess;

    private static Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action) =>
        UiDispatch.RunAsync(action);

    private static Task RunOnUiThreadAsync(Func<Task> action) =>
        UiDispatch.RunAsync(action);

    public bool ShouldHideWidgetsForTrayToggle()
    {
        IntPtr foregroundWindow = Win32Helper.GetForegroundWindow();
        bool foregroundLocal = IsDeskBoxForegroundWindow(foregroundWindow) ||
                               IsDesktopShellWindow(foregroundWindow) ||
                               IsTaskbarWindow(foregroundWindow);
        var context = new TrayToggleDecisionContext(
            WidgetLayerService.UsesDesktopPinnedMode(),
            WidgetLayerService.UsesQuickRevealMode(),
            _widgetsRaisedFromTray,
            HasVisibleWidgets,
            foregroundLocal);
        bool shouldHide = TrayToggleDecisionPolicy.ShouldHide(context);
        string reason = context.IsQuickRevealMode
            ? context.HasVisibleWidgets
                ? "quick-reveal-visible"
                : "quick-reveal-hidden"
            : context.IsDesktopPinnedMode
            ? context.HasVisibleWidgets
                ? "desktop-pinned-visible"
                : "desktop-pinned-hidden"
            : context.IsRaisedSession
                ? "raised-session"
                : !context.HasVisibleWidgets
                    ? "no-visible-windows"
                    : context.IsForegroundLocal
                        ? "foreground-local"
                        : "visible-widgets-behind";
        App.LogVerbose(
            $"[TrayBatch] ToggleDecision={(shouldHide ? "hide" : "raise")} " +
            $"reason={reason} hwnd=0x{foregroundWindow.ToInt64():X}");
        return shouldHide;
    }

    /// <summary>
    /// Enqueues one tray-toggle intent. Hotkeys and tray clicks must use this
    /// entry point so they share one serialized state machine.
    /// </summary>
    public Task ToggleWidgetsFromTrayAsync(string source = "tray-toggle")
    {
        return _trayToggleRequestQueue.EnqueueAsync(source);
    }

    private Task ExecuteQueuedTrayToggleAsync(string source)
    {
        return RunOnUiThreadAsync(() => ExecuteTrayVisibilityOperationAsync(
            source,
            async () =>
            {
                if (ShouldHideWidgetsForTrayToggle())
                {
                    await SetAllWidgetsVisibleCoreAsync(false);
                    return;
                }

                // The down-press of this very tray-icon click can dismiss an
                // active session milliseconds before its up event toggles;
                // raising again would make one click flash hide-then-show.
                if (ShouldSuppressQuickRevealTrayRaise(source))
                {
                    App.LogVerbose(
                        $"[TrayToggle] Raise suppressed source={source} " +
                        "reason=taskbar-press-dismiss-cooldown");
                    return;
                }

                await RaiseWidgetsFromTrayCoreAsync(source);
            }));
    }

    private bool ShouldSuppressQuickRevealTrayRaise(string source)
    {
        return QuickRevealTrayRaisePolicy.ShouldSuppressTrayRaise(
            WidgetLayerService.UsesQuickRevealMode(),
            string.Equals(source, "tray-icon", StringComparison.Ordinal),
            _lastQuickRevealDismissTaskbarOrigin,
            (DateTime.UtcNow - _lastQuickRevealDismissUtc).TotalMilliseconds);
    }

    private async Task ExecuteTrayVisibilityOperationAsync(
        string source,
        Func<Task> operation)
    {
        await _trayVisibilityOperationGate.WaitAsync();
        App.LogVerbose($"[TrayToggle] operation-start source={source}");
        try
        {
            await operation();
        }
        finally
        {
            App.LogVerbose($"[TrayToggle] operation-end source={source}");
            _trayVisibilityOperationGate.Release();
        }
    }

    public WidgetManager(
        SettingsService settingsService,
        FileService fileService,
        OrganizerService organizerService,
        ThemeService themeService,
        QuickCaptureService quickCaptureService,
        LocalizationService? localizationService = null,
        TodoSettingsCoordinator? todoSettings = null,
        IQuickCaptureSettings? quickCaptureSettings = null)
        : this(
            settingsService,
            fileService,
            organizerService,
            themeService,
            quickCaptureService,
            localizationService ?? new LocalizationService(settingsService),
            () => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            recycleManagedFolderDeletes: true,
            todoSettings,
            quickCaptureSettings)
    {
    }

    internal WidgetManager(
        SettingsService settingsService,
        FileService fileService,
        OrganizerService organizerService,
        ThemeService themeService,
        QuickCaptureService quickCaptureService,
        Func<string> desktopPathProvider,
        bool recycleManagedFolderDeletes)
        : this(
            settingsService,
            fileService,
            organizerService,
            themeService,
            quickCaptureService,
            null,
            desktopPathProvider,
            recycleManagedFolderDeletes)
    {
    }

    internal WidgetManager(
        SettingsService settingsService,
        FileService fileService,
        OrganizerService organizerService,
        ThemeService themeService,
        QuickCaptureService quickCaptureService,
        LocalizationService? localizationService,
        Func<string> desktopPathProvider,
        bool recycleManagedFolderDeletes,
        TodoSettingsCoordinator? todoSettings = null,
        IQuickCaptureSettings? quickCaptureSettings = null)
    {
        _settingsService = settingsService;
        _fileSessionRegistration = new(_fileWidgets,
            session => session.Host, session => session.Content);
        _contentWindowRegistration = new(_contentWidgets, _widgetWindowHandles,
            window => window.WindowHandle);
        _todoSettings = todoSettings;
        _quickCaptureSettings = quickCaptureSettings;
        _fileService = fileService;
        _fileService.BeginShellInteraction = BeginShellTransfer;
        _organizerService = organizerService;
        _themeService = themeService;
        _quickCaptureService = quickCaptureService;
        _localizationService = localizationService ?? new LocalizationService(settingsService);
        _desktopPathProvider = desktopPathProvider;
        _recycleManagedFolderDeletes = recycleManagedFolderDeletes;
        _widgetRegistry = WidgetRegistry.Default;
        _sessionManager = new WidgetSessionManager(App.LogVerbose, App.Log);
        _sessionManager.InteractionActiveChanged += OnSessionInteractionActiveChanged;
        _sessionManager.InteractionCompleted += OnWidgetInteractionCompleted;
        _fileWidgetHostDiagnostics = new FileWidgetHostDiagnostics();
        _trayToggleRequestQueue = new(ExecuteQueuedTrayToggleAsync, onAcceptedWhileBusy: CancelStalledHideBatchForQueuedToggle);
        InitializeCapsuleArrangementState();
        _featureWidgetHandlers = CreateFeatureWidgetHandlers();
        _windowProviders = CreateWindowProviders();
        foreach (var kind in FeatureWidgetSettings.FeatureKinds)
        {
            _lastFeatureWidgetEnabledStates[kind] = FeatureWidgetSettings.IsEnabled(_settingsService.Settings, kind);
        }
        _lastWidgetLayerMode = SettingsService.NormalizeWidgetLayerModeSetting(_settingsService.Settings.WidgetLayerMode);
        _lastKeepWidgetsVisibleOnShowDesktop = _settingsService.Settings.WidgetShell.KeepWidgetsVisibleOnShowDesktop;
        _lastClickScope = SettingsService.NormalizeDynamicClickRaiseScopeSetting(
            _settingsService.Settings.WidgetShell.DynamicClickRaiseScope);
        _lastPerformanceSettings =
            PerformanceSettingsPolicy.Resolve(_settingsService.Settings);
        _lastIdleWorkingSetTrimEnabled =
            _settingsService.Settings.Performance.IdleWorkingSetTrimEnabled;
        _lastIdleWorkingSetTrimDelaySeconds =
            _settingsService.Settings.Performance.IdleWorkingSetTrimDelaySeconds;
        IconHelper.ConfigurePerformanceCacheBudget(
            _lastPerformanceSettings.CacheBudget);
        _lastKeepCapsuleContentWarm =
            PerformanceSettingsPolicy.ResolveEffectiveKeepCapsuleContentWarm(_settingsService.Settings);
        InitializeWidgetGroupPresentationDefaults();
        CustomWidgetHostSnapshotService.RegisterTodoWidgetRefresher(RefreshTodoWidgetAsync);
        CustomWidgetHostSnapshotService.RegisterTodoLiveMutationBridge(CreateTodoLiveMutationBridge());
        _settingsService.SettingsChanged += OnSettingsChanged;
        _settingsService.AppearancePreviewChanged += ApplyAppearancePreview;
        _themeService.AppearanceChanged += ApplyAppearancePreview;
        App.Log(
            $"[WidgetManager] Standalone file host strategy=UnifiedContentOnly " +
            $"legacyFallbackAvailable=false fallbackRequests={_fileWidgetHostDiagnostics.FallbackRequestCount} " +
            $"fallbackReason={_fileWidgetHostDiagnostics.LastFallbackReason ?? "none"}");
    }

    private Dictionary<WidgetKind, WidgetWindowProvider> CreateWindowProviders()
    {
        WidgetWindowProvider[] providers =
        [
            new(
                WidgetKind.Clipboard,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.Search,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.File,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.QuickCapture,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.Todo,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.Music,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.Weather,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.Glance,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken)),
            new(
                WidgetKind.Custom,
                async request => await CreateContentWidgetFromConfigAsync(
                    request.Config,
                    request.KeepPreparedForAnimation,
                    request.RevealAfterCreate,
                    request.ShowRaisedWhileInitializing,
                    request.CancellationToken))
        ];

        return providers.ToDictionary(provider => provider.WidgetKind);
    }

    private void OnSettingsChanged()
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(OnSettingsChanged);
            return;
        }

        if (_settingsService.LastNotifiedChangeKind == SettingsChangeKind.Appearance)
        {
            // The appearance preview channel already pushed visuals to every
            // loaded window; none of the reactions below observe
            // appearance-dimension settings.
            return;
        }

        ApplyWidgetLayerModeIfChanged();
        ApplyCapsuleArrangementIfChanged();
        EnsureManagedStorageRootWatcherStarted();

        foreach (var kind in FeatureWidgetSettings.FeatureKinds)
        {
            bool enabled = FeatureWidgetSettings.IsEnabled(_settingsService.Settings, kind);
            if (_lastFeatureWidgetEnabledStates.TryGetValue(kind, out bool lastEnabled) &&
                lastEnabled == enabled)
            {
                continue;
            }

            _lastFeatureWidgetEnabledStates[kind] = enabled;
            if (kind == WidgetKind.QuickCapture && _quickCaptureSettings is not null)
                continue; // the coordinator handles external enablement and listener state
            ApplyFeatureWidgetEnabledState(kind, enabled);
        }

        RefreshWidgetGroupPresentationDefaultsIfChanged();
        ApplyPerformanceSettingsIfChanged();
        ApplyMappedShortcutSyncSettingIfChanged();
    }

    private bool? _lastSyncMappedWidgetShortcuts;

    private void ApplyMappedShortcutSyncSettingIfChanged()
    {
        bool current = _settingsService.Settings.FileWidget.SyncMappedWidgetShortcuts;
        if (_lastSyncMappedWidgetShortcuts == current)
        {
            return;
        }

        bool isInitialObservation = _lastSyncMappedWidgetShortcuts is null;
        _lastSyncMappedWidgetShortcuts = current;
        if (!isInitialObservation)
        {
            _ = Task.Run(() => SyncStorageFolderEntries());
        }
    }

    private void ApplyPerformanceSettingsIfChanged()
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(ApplyPerformanceSettingsIfChanged);
            return;
        }

        EffectivePerformanceSettings current =
            PerformanceSettingsPolicy.Resolve(_settingsService.Settings);
        bool idleTrimEnabled =
            _settingsService.Settings.Performance.IdleWorkingSetTrimEnabled;
        bool policyChanged = current != _lastPerformanceSettings;
        bool keepCapsuleContentWarm =
            PerformanceSettingsPolicy.ResolveEffectiveKeepCapsuleContentWarm(_settingsService.Settings);
        bool trimChanged = idleTrimEnabled != _lastIdleWorkingSetTrimEnabled;
        int idleTrimDelaySeconds =
            _settingsService.Settings.Performance.IdleWorkingSetTrimDelaySeconds;
        trimChanged |= idleTrimDelaySeconds != _lastIdleWorkingSetTrimDelaySeconds;
        bool keepWarmChanged = keepCapsuleContentWarm != _lastKeepCapsuleContentWarm;
        if (!policyChanged && !trimChanged && !keepWarmChanged)
        {
            return;
        }

        _lastPerformanceSettings = current;
        _lastIdleWorkingSetTrimEnabled = idleTrimEnabled;
        _lastIdleWorkingSetTrimDelaySeconds = idleTrimDelaySeconds;
        _lastKeepCapsuleContentWarm = keepCapsuleContentWarm;
        if (policyChanged)
        {
            IconHelper.ConfigurePerformanceCacheBudget(current.CacheBudget);
        }

        if (policyChanged || keepWarmChanged)
        {
            foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
            {
                window.ApplyPerformanceSettings();
            }
        }

        App.NotifyPerformanceSettingsChanged();
    }

    public void RefreshVisibleWidgetDesktopLayers(string reason)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(() => RefreshVisibleWidgetDesktopLayers(reason));
            return;
        }

        if (_sessionManager.HasExternalOperation)
        {
            _refreshAfterOperation = true;
            return;
        }

        if (_isTogglingWidgetsDesktopLayer)
        {
            // A raise/hide toggle is animating. This refresh force-restores
            // every visible window, and show animations have no
            // CanRestoreDesktopLayer guard — running it mid-animation would
            // dismantle the band being raised (the QR topmost band
            // especially). This path is also the only immediate re-layerer
            // for already-visible windows on QR→dynamic switches, so the
            // refresh is deferred until the toggle settles, never dropped.
            UiDispatch.RunOrDefer(async () =>
            {
                await Task.Delay(LayerRefreshDuringToggleRetryDelayMs);
                if (!App.IsShuttingDown)
                {
                    RefreshVisibleWidgetDesktopLayers(reason);
                }
            });
            return;
        }

        App.Log($"[WidgetManager] Refresh visible widget desktop layers reason={reason}");
        if (WidgetLayerService.UsesQuickRevealMode())
        {
            _ = SetAllWidgetsVisibleAsync(false);
            return;
        }

        ClearTemporaryRaiseLease(reason);
        foreach (var window in GetLoadedDesktopWindows())
        {
            if (!window.Visible)
            {
                continue;
            }

            try
            {
                window.ForceRestoreDesktopLayerFromManager();
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Failed to refresh widget desktop layer {FormatHostWindow(window)}: {ex}");
            }
        }

        QueueIdleWidgetZOrderNormalization(reason);
    }

    private void ApplyAppearancePreview()
    {
        if (_isApplyingAppearancePreview || _settingsService.LastAppearancePreviewWasAnimationOnly)
        {
            return;
        }

        _isApplyingAppearancePreview = true;
        try
        {
            foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
            {
                window.ApplyAppearancePreview();
            }
        }
        finally
        {
            _isApplyingAppearancePreview = false;
        }
    }

    /// <summary>
    /// Restore every enabled widget for the new application session.
    /// </summary>
    public async Task RestoreWidgetsAsync()
    {
        await RecoverManagedStorageCommitAsync();
        RepairLegacyContentFeatureFileShells();
        await ReconcileAllFileWidgetFoldersFromDiskAsync();

        // Dedup singleton feature widgets. Glance intentionally supports
        // multiple independently configured instances.
        DeduplicateFeatureWidgets();
        NormalizeWidgetGroupsForRuntime();
        // Deep review R17 (G3 audit): topology dictionary mutations run under
        // the graph gate — the settings-host snapshot apply swaps the whole
        // graph under the same lock, and an ungated write lands on an
        // orphaned slice (R15-2 gated one of four write sites; these are the
        // remaining three).
        DisplayLayoutTrace.Begin("startup", _settingsService.Settings);
        string startupTopologySignature = DisplayAreaWatcherService.CaptureCurrentSignature();
        bool activated = false;
        _settingsService.MutateGraphUnderLock(() =>
        {
            activated = _topologyLayoutService.ActivateCurrentTopology(_settingsService.Settings);
        });
        if (activated)
        {
            _settingsService.SaveDebounced(notifySubscribers: false);
        }

        // A process shutdown closes every HWND. Closed handlers historically
        // persisted that teardown as IsVisible=false, which made the next
        // launch restore nothing. Startup is a new visible session: restore
        // every enabled surface, independently of the previous visibility
        // flag, and synchronize group-level visibility before creating HWNDs.
        IReadOnlyList<WidgetConfig> enabledConfigs =
            WidgetStartupRestorePolicy.SelectEnabledWidgets(
                _settingsService.Settings,
                IsDeleted);

        foreach (var unsupportedConfig in enabledConfigs.Where(widget => !_widgetRegistry.CanCreateWindow(widget.WidgetKind)))
        {
            string reason = _widgetRegistry.IsKnown(unsupportedConfig.WidgetKind)
                ? "not-implemented-yet"
                : "unknown-kind";
            App.Log($"[WidgetManager] Skipping widget restore reason={reason} widget={FormatWidget(unsupportedConfig)}");
        }

        InitializeDisplayPresence();
        var configs = enabledConfigs.Where(widget =>
                !ScreenPresence.Hidden(_settingsService.Settings, widget) &&
                _widgetRegistry.IsAvailableForSession(widget, _settingsService.Settings))
            .ToList();

        if (WidgetStartupRestorePolicy.MarkVisible(
                _settingsService.Settings,
                configs))
        {
            _settingsService.SaveDebounced(notifySubscribers: false);
        }

        using var perfScope = PerformanceLogger.Measure("WidgetManager.RestoreWidgets", $"count={configs.Count}");

        // Decide the startup hide BEFORE restoring so the windows are created
        // already hidden (prepared state). Hiding only after the whole restore
        // pass — the older shape — left every widget visibly on the desktop
        // for the full restore duration (seconds with many widgets), which
        // made silent startup look like it had no effect at all.
        // The Count gate keeps the empty restore pass off
        // WidgetLayerService.UsesQuickRevealMode(): it reads
        // Microsoft.UI.Xaml.Application.Current, whose activation throws
        // REGDB_E_CLASSNOTREG in non-XAML unit-test hosts (CI runners
        // without the WinAppSDK runtime registration).
        bool hideWidgetsAtStartup = configs.Count > 0 &&
            WidgetStartupRestorePolicy.GetStartupHideReason(
                WidgetLayerService.UsesQuickRevealMode(),
                _settingsService.Settings) is not null;

        // Arm the session flag before the restore loop so every automatic
        // re-show pass (deferred bounds reconciliation, group restore) already
        // respects the hidden session while the windows are being created.
        if (configs.Count == 0 && _waitingForDisplay.Count > 0)
        {
            var settings = _settingsService.Settings;
            hideWidgetsAtStartup = WidgetStartupRestorePolicy.GetStartupHideReason(
                settings.WidgetShell.WidgetLayerMode == SettingsService.WidgetLayerModeQuickReveal, settings) is not null;
        }
        _startupHiddenSessionActive = hideWidgetsAtStartup;

        await StartupWidgetRestoreRunner.RestoreAsync(
            StartupWidgetRestoreRunner.Prioritize(configs, hideWidgetsAtStartup),
            async config =>
            {
                // A folder widget with thousands of items can take a while to
                // restore; each widget proves startup is still progressing.
                App.MarkStartupProgress();
                using var widgetPerfScope = PerformanceLogger.Measure(
                    "WidgetManager.RestoreWidget",
                    $"id={config.Id} name={config.Name}");
                await RestoreOneStartupWidgetAsync(config, keepPreparedForAnimation: hideWidgetsAtStartup);
            },
            (config, ex) =>
            {
                LayoutParticipation.CreationFailed(config);
                App.Log($"[WidgetManager] Failed to restore widget '{config.Name}' ({config.Id}): {ex}");
            });

        // A grouped widget owns one persistent content surface.  Restoring
        // only the active member above is normally sufficient, but the host
        // can still be hidden or positioned by WinUI after its content tree
        // finishes loading.  Re-show each persisted visible group once the
        // complete restore pass has settled so a group cannot silently lose
        // its surface during startup.  Skipped on a hidden startup: re-showing
        // here would surface every group right before the unified hide below.
        if (!hideWidgetsAtStartup)
        {
            await RestoreVisibleWidgetGroupsAsync();
        }

        // Window creation can temporarily apply compact/capsule geometry
        // before the surface host has finished loading. Reconcile every
        // restored host once more from the persisted placement so a grouped
        // surface cannot remain stranded just outside the current work area.
        RestoreLoadedWidgetBoundsAfterStartup();

        QueueDeferredStartupWidgetBoundsReconciliation();
        string postRestoreTopologySignature = DisplayAreaWatcherService.CaptureCurrentSignature();
        if (!string.Equals(startupTopologySignature, postRestoreTopologySignature, StringComparison.Ordinal))
        {
            App.Log(
                $"[WidgetManager] Display topology drifted during startup restore " +
                $"('{startupTopologySignature}' -> '{postRestoreTopologySignature}'); scheduling topology restore.");
            RequestDisplayTopologyRestoreAction?.Invoke("startup-restore-drift");
        }

        PlacePendingInitialWidgets();
        EnsureManagedStorageRootWatcherStarted();
        ApplyDisconnectCollapsePolicy(WidgetScreenCatalog.Capture().Select(d=>d.StableId).ToArray());
        if (!hideWidgetsAtStartup &&
            !VerifyRestingWindows(GetLoadedDesktopWindows(), _settingsService.Settings, 0))
            RequestDisplayTopologyRestoreAction?.Invoke("startup-layout-conflict");

        if (configs.Count > 0 && hideWidgetsAtStartup)
        {
            // Safety net only: windows are already created hidden by the
            // keepPreparedForAnimation pass above, so the tray-batch hide has
            // nothing visible to process. It is kept for restore races where
            // a host still leaked into the visible state.
            await SetAllWidgetsVisibleCoreAsync(false);

            // The hidden state is session-only (_startupHiddenSessionActive).
            // Persisted config/group IsVisible keeps the user's real state:
            // turning the silent-startup preference off (or a kill mid-session)
            // must find visibility untouched so the next launch restores
            // normally, and the deferred reconciliation honors the session
            // flag instead of relying on zeroed persisted flags.
            App.Log(
                "[WidgetManager] Startup widgets hidden reason=" +
                WidgetStartupRestorePolicy.GetStartupHideReason(
                    WidgetLayerService.UsesQuickRevealMode(),
                    _settingsService.Settings));
        }
        else if (configs.Count > 0)
        {
            RaiseVisibleWidgetsTemporarily("startup-restore");
            _sessionManager.MarkDesktopResting("restore-widgets");
            QueueVisibleGroupedFileIconRecoveryAfterStartup();
        }

    }

    internal WidgetConfig CreateManagedWidgetConfig(string? name = null)
    {
        if (_isStorageMigrationRunning)
        {
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.StorageMigrationInProgress"));
        }

        AppSettings settings = _settingsService.Settings;
        DirectoryInfo folder = ManagedWidgetFolder.Create(GetManagedStorageRootPath(), settings.WidgetLayout);
        var config = new WidgetConfig
        {
            Name = string.IsNullOrWhiteSpace(name) ? folder.Name : name,
            IsDefaultTitle = false,
            WidgetKind = WidgetKind.File,
            MappedFolderPath = folder.FullName,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = folder.Name,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            Width = settings.WidgetShell.DefaultWidgetWidth,
            Height = settings.WidgetShell.DefaultWidgetHeight
        };
        _ = WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
        return config;
    }

    /// <summary>
    /// Create a new widget backed by the default managed storage root.
    /// </summary>
    public async Task CreateManagedWidgetAsync(string? name = null)
    {
        WidgetConfig config = CreateManagedWidgetConfig(name);

        // Unified new-widget funnel (spec 5.8): resolves the target display
        // from the "新格子出现在" setting (cursor display by default), places
        // in available space, and homes the widget there. The old
        // first-run default-screen branch is gone — SpecificDisplay covers it
        // without implicitly pinning to a global default.
        ApplyNewWidgetPlacement(config);
        if (!config.NeedsInitialPlacement && !HasUsableWorkArea())
        {
            config.NeedsInitialPlacement = true;
        }

        _settingsService.Settings.Widgets.Add(config);
        await _settingsService.SaveAsync();

        await RevealCreatedOrEnabledAsync(config);
    }

    public async Task CreateWidgetOfKindAsync(WidgetKind widgetKind)
    {
        if (!_widgetRegistry.CanCreateWindow(widgetKind))
        {
            throw new NotSupportedException($"Widget kind '{widgetKind}' is not registered as creatable.");
        }

        switch (widgetKind)
        {
            case WidgetKind.File:
                await CreateManagedWidgetAsync();
                break;
            case WidgetKind.Todo:
                await CreateTodoWidgetAsync(revealPeers: true);
                break;
            case WidgetKind.QuickCapture:
                await CreateOrShowQuickCaptureWidgetAsync(revealPeers: true);
                break;
            case WidgetKind.Music:
                await CreateSingletonContentFeatureWidgetAsync(widgetKind);
                break;
            case WidgetKind.Glance:
                await CreateGlanceWidgetAsync();
                break;
            case WidgetKind.Custom:
                await CreateCustomWidgetAsync();
                break;
            default:
                if (IsContentFeatureWidgetKind(widgetKind))
                {
                    await CreateSingletonContentFeatureWidgetAsync(widgetKind);
                    break;
                }

                var config = new WidgetConfig
                {
                    Name = GetDefaultFeatureWidgetTitle(
                        widgetKind,
                        new WidgetContentFactory(_localizationService).GetDescriptor(widgetKind)),
                    WidgetKind = widgetKind,
                    BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
                    Width = _settingsService.Settings.DefaultWidgetWidth,
                    Height = _settingsService.Settings.DefaultWidgetHeight
                };
                ApplyNewWidgetPlacement(config);
                if (!_settingsService.Settings.WidgetLayout.Widgets.Any(w => string.Equals(w.Id, config.Id, StringComparison.Ordinal)))
                {
                    _settingsService.Settings.WidgetLayout.Widgets.Add(config);
                    await _settingsService.SaveAsync();
                }

                await RevealCreatedOrEnabledAsync(config);
                break;
        }
    }

    /// <summary>
    /// Create a widget mapped to an arbitrary folder.
    /// </summary>
    private static readonly BoundedStaOperationRunner s_mappedShortcutRunner =
        new(
            maxConcurrency: 1,
            maxQueued: 8,
            queueTimeout: TimeSpan.FromSeconds(5),
            threadName: "DeskBox Mapped Shortcut");

    public Task CreateFolderWidgetAsync(string folderPath) =>
        CreateFolderWidgetCoreAsync(folderPath, skipConflictCheck: false);

    internal async Task CreateFolderWidgetCoreAsync(
        string folderPath,
        bool skipConflictCheck)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!skipConflictCheck)
        {
            EnsureFileWidgetPathAvailable(
                normalizedPath,
                candidateFollowsDefaultStoragePath: false);
        }

        string folderName = Path.GetFileName(normalizedPath);
        if (string.IsNullOrWhiteSpace(folderName))
        {
            folderName = normalizedPath;
        }

        var config = new WidgetConfig
        {
            Name = folderName,
            WidgetKind = WidgetKind.File,
            MappedFolderPath = normalizedPath,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            Width = _settingsService.Settings.DefaultWidgetWidth,
            Height = _settingsService.Settings.DefaultWidgetHeight
        };
        _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);

        ApplyNewWidgetPlacement(config);
        _settingsService.Settings.Widgets.Add(config);
        await SyncMappedWidgetShortcutAsync(config);
        await _settingsService.SaveAsync();

        await RevealCreatedOrEnabledAsync(config);
    }

    public void EnsureFileWidgetPathAvailable(
        string folderPath,
        string? excludedWidgetId = null,
        bool candidateFollowsDefaultStoragePath = false)
    {
        if (!TryGetFileWidgetPathConflict(
                folderPath,
                out FileWidgetPathConflict? conflict,
                excludedWidgetId,
                candidateFollowsDefaultStoragePath) ||
            conflict is null)
        {
            return;
        }

        string otherDisplayName;
        string otherFolderPath;
        if (conflict.Kind == FileWidgetPathConflictKind.ManagedStorageRoot)
        {
            otherDisplayName = _localizationService.T("WidgetTitleIcon.Label.ManagedStorage");
            otherFolderPath = SettingsService.NormalizeManagedStorageRootPath(
                _settingsService.Settings.FileWidget.DefaultManagedStorageRootPath);
        }
        else
        {
            otherDisplayName = conflict.ConflictingWidget!.Name;
            otherFolderPath = conflict.ConflictingWidget.MappedFolderPath!;
        }

        throw new InvalidOperationException(
            FormatFileWidgetPathConflictMessage(folderPath, otherDisplayName, otherFolderPath));
    }

    internal static FileWidgetPathRelation DescribeFileWidgetPathRelation(
        string candidatePath,
        string otherPath)
    {
        string candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        string other = Path.TrimEndingDirectorySeparator(Path.GetFullPath(otherPath));
        if (string.Equals(candidate, other, StringComparison.OrdinalIgnoreCase))
        {
            return FileWidgetPathRelation.SameDirectory;
        }

        if (FileService.TryIsPathUnderDirectoryResolved(candidatePath, otherPath, out bool candidateInsideOther) &&
            FileService.TryIsPathUnderDirectoryResolved(otherPath, candidatePath, out bool otherInsideCandidate))
        {
            if (candidateInsideOther && otherInsideCandidate)
            {
                // Two logical aliases for one physical directory.
                return FileWidgetPathRelation.SameDirectory;
            }

            if (candidateInsideOther)
            {
                return FileWidgetPathRelation.CandidateInsideOther;
            }

            if (otherInsideCandidate)
            {
                return FileWidgetPathRelation.CandidateContainsOther;
            }
        }

        return FileWidgetPathRelation.UnresolvableOverlap;
    }

    internal string FormatFileWidgetPathConflictMessage(
        string candidatePath,
        string otherDisplayName,
        string otherFolderPath) =>
        FormatFileWidgetPathConflictMessage(
            DescribeFileWidgetPathRelation(candidatePath, otherFolderPath),
            otherDisplayName,
            otherFolderPath);

    internal string FormatFileWidgetPathConflictMessage(
        FileWidgetPathRelation relation,
        string otherDisplayName,
        string otherFolderPath)
    {
        string key = relation switch
        {
            FileWidgetPathRelation.SameDirectory => "Widget.Error.FileWidgetPathConflictSameFolder",
            FileWidgetPathRelation.CandidateInsideOther => "Widget.Error.FileWidgetPathConflictInsideOther",
            FileWidgetPathRelation.CandidateContainsOther => "Widget.Error.FileWidgetPathConflictContainsOther",
            _ => "Widget.Error.FileWidgetPathConflictUnresolvable",
        };
        return _localizationService.Format(key, otherDisplayName, otherFolderPath);
    }

    public bool TryGetFileWidgetPathConflict(
        string folderPath,
        out FileWidgetPathConflict? conflict,
        string? excludedWidgetId = null,
        bool candidateFollowsDefaultStoragePath = false)
    {
        string managedStorageRoot = SettingsService.NormalizeManagedStorageRootPath(
            _settingsService.Settings.FileWidget.DefaultManagedStorageRootPath);
        IEnumerable<WidgetConfig> candidates = _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget =>
                widget.WidgetKind == WidgetKind.File &&
                !IsDeleted(widget.Id) &&
                !string.Equals(widget.Id, excludedWidgetId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(widget.MappedFolderPath));
        conflict = EvaluateFileWidgetPathConflict(
            folderPath,
            candidateFollowsDefaultStoragePath,
            managedStorageRoot,
            candidates);
        return conflict is not null;
    }

    private static FileWidgetPathConflict? EvaluateFileWidgetPathConflict(
        string folderPath,
        bool candidateFollowsDefaultStoragePath,
        string managedStorageRoot,
        IEnumerable<WidgetConfig> candidates)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!candidateFollowsDefaultStoragePath &&
            FileService.PathsOverlap(normalizedPath, managedStorageRoot))
        {
            return new FileWidgetPathConflict(
                FileWidgetPathConflictKind.ManagedStorageRoot,
                null);
        }

        WidgetConfig? conflictingWidget = candidates.FirstOrDefault(widget =>
            IsFileWidgetPathConflict(
                normalizedPath,
                candidateFollowsDefaultStoragePath,
                widget));
        return conflictingWidget is null
            ? null
            : new FileWidgetPathConflict(FileWidgetPathConflictKind.ExistingWidget, conflictingWidget);
    }

    internal static bool IsFileWidgetPathConflict(
        string candidatePath,
        bool candidateFollowsDefaultStoragePath,
        WidgetConfig existingWidget)
    {
        if (string.IsNullOrWhiteSpace(existingWidget.MappedFolderPath))
        {
            return false;
        }

        if (!FileService.TryIsPathUnderDirectoryResolved(
                candidatePath,
                existingWidget.MappedFolderPath,
                out bool candidateUnderExisting) ||
            !FileService.TryIsPathUnderDirectoryResolved(
                existingWidget.MappedFolderPath,
                candidatePath,
                out bool existingUnderCandidate))
        {
            return IsUnresolvableFileWidgetPathConflict(
                candidatePath,
                candidateFollowsDefaultStoragePath,
                existingWidget);
        }

        if (!candidateUnderExisting && !existingUnderCandidate)
        {
            return false;
        }

        if (candidateUnderExisting && existingUnderCandidate)
        {
            // Two logical aliases for the same physical directory still
            // represent one storage surface and remain forbidden.
            return true;
        }

        // Strict parent/child mappings are supported only when both widgets
        // are external mappings. Managed storage keeps exclusive ownership of
        // its tree so migration and cleanup cannot touch an overlapping widget.
        return candidateFollowsDefaultStoragePath ||
               existingWidget.FollowsDefaultStoragePath;
    }

    private static bool IsUnresolvableFileWidgetPathConflict(
        string candidatePath,
        bool candidateFollowsDefaultStoragePath,
        WidgetConfig existingWidget)
    {
        // When an existing mapped widget points to an unplugged drive,
        // BitLocker-locked volume, or offline SMB/NAS share, TryResolvePathIdentity
        // fails with IOException on that widget's path. Returning true blindly
        // for every existing widget rejected every unrelated local folder
        // mapping and falsely blamed the offline widget. Compare all known
        // lexical and resolved representations on each side instead.
        List<string> candidateForms = CollectComparablePathForms(candidatePath);
        List<string> existingForms = CollectComparablePathForms(existingWidget.MappedFolderPath!);
        if (candidateForms.Count == 0 || existingForms.Count == 0)
        {
            return candidateFollowsDefaultStoragePath ||
                   existingWidget.FollowsDefaultStoragePath;
        }

        bool requiresTreeExclusivity =
            candidateFollowsDefaultStoragePath ||
            existingWidget.FollowsDefaultStoragePath;
        foreach (string candidate in candidateForms)
        {
            foreach (string existing in existingForms)
            {
                if (requiresTreeExclusivity)
                {
                    if (FileService.IsPathUnderDirectory(candidate, existing) ||
                        FileService.IsPathUnderDirectory(existing, candidate))
                    {
                        return true;
                    }
                }
                else if (string.Equals(candidate, existing, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<string> CollectComparablePathForms(string rawPath)
    {
        var forms = new List<string>(capacity: 2);
        try
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                forms.Add(normalized);
            }
        }
        catch
        {
        }

        if (FileService.TryResolvePathIdentity(rawPath, out string resolved) &&
            !string.IsNullOrWhiteSpace(resolved) &&
            !forms.Contains(resolved, StringComparer.OrdinalIgnoreCase))
        {
            forms.Add(resolved);
        }

        return forms;
    }

    /// <summary>
    /// Show a specific widget by id.
    /// </summary>
    public async Task<bool> ShowWidgetAsync(string widgetId, bool reveal = true, bool autoRestoreOnReveal = true)
    {
        if (IsDeleted(widgetId))
        {
            return false;
        }

        var config = FindConfig(widgetId);
        if (config is null || config.IsDisabled)
        {
            return false;
        }

        if (ScreenPresence.Hidden(_settingsService.Settings, config) || !_widgetRegistry.IsAvailableForSession(config, _settingsService.Settings))
        {
            return false;
        }

        config.IsVisible = true;
        _settingsService.SaveDebounced(notifySubscribers: false);

        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(
            _settingsService.Settings,
            widgetId);
        if (group is not null)
        {
            group.IsVisible = true;
            foreach (string memberId in group.MemberIds)
            {
                if (FindConfig(memberId) is { } memberConfig)
                {
                    memberConfig.IsVisible = true;
                }
            }
            _settingsService.SaveDebounced(notifySubscribers: false);

            if (!string.Equals(group.ActiveMemberId, widgetId, StringComparison.Ordinal))
            {
                return await SwitchWidgetGroupMemberAsync(widgetId);
            }

            ApplyGroupLayoutToMember(group, config);
        }

        if (config.WidgetKind == WidgetKind.QuickCapture)
        {
            ContentWidgetWindow quickCaptureWindow;
            if (_contentWidgets.TryGetValue(widgetId, out var existingQuickCapture))
            {
                quickCaptureWindow = existingQuickCapture;
            }
            else
            {
                quickCaptureWindow = await CreateContentWidgetFromConfigAsync(
                    config,
                    keepPreparedForAnimation: !reveal);
            }

            ShowLoadedWidgetWindow(
                quickCaptureWindow,
                reveal,
                autoRestoreOnReveal);
            return true;
        }

        if (IsContentFeatureWidgetKind(config.WidgetKind))
        {
            return await ShowContentWidgetAsync(config, reveal);
        }

        if (config.WidgetKind != WidgetKind.File)
        {
            App.Log($"[WidgetManager] Show skipped reason=unsupported-kind widget={FormatWidget(config)}");
            return false;
        }

        if (_fileWidgets.TryGetValue(widgetId, out var fileSession))
        {
            ShowLoadedWidgetWindow(
                fileSession.Host,
                reveal,
                autoRestoreOnReveal);

            return true;
        }

        var window = await CreateWidgetFromConfigAsync(config, keepPreparedForAnimation: !reveal);
        ShowLoadedWidgetWindow(window, reveal, autoRestoreOnReveal);

        return true;
    }

    private static void ShowLoadedWidgetWindow(
        IDesktopWidgetWindow window,
        bool reveal,
        bool autoRestoreOnReveal)
    {
        window.RestoreBoundsForCurrentTopology();
        if (reveal)
        {
            window.RevealFromTray(autoRestoreOnReveal);
            return;
        }

        window.PrepareTrayShowAnimation();
        window.ShowPreparedAtDesktopLayer();
        window.CompleteTrayShowWithoutAnimation();
    }

    private async Task<bool> ShowContentWidgetAsync(WidgetConfig config, bool reveal)
    {
        if (_contentWidgets.TryGetValue(config.Id, out var contentWindow))
        {
            contentWindow.RestoreBoundsForCurrentTopology();
            if (reveal)
            {
                contentWindow.PrepareSingleWidgetShowAnimation();
                contentWindow.ShowPreparedRaisedFromTray(deferRevealUntilAnimationReady: true);
                contentWindow.PlayTrayShowAnimation();
            }
            else
            {
                contentWindow.PrepareTrayShowAnimation();
                contentWindow.ShowPreparedAtDesktopLayer();
                contentWindow.CompleteTrayShowWithoutAnimation();
            }

            return true;
        }

        var createdWindow = await CreateContentWidgetFromConfigAsync(
            config,
            keepPreparedForAnimation: !reveal,
            revealAfterCreate: reveal);
        createdWindow.RestoreBoundsForCurrentTopology();
        if (!reveal)
        {
            createdWindow.PrepareTrayShowAnimation();
            createdWindow.ShowPreparedAtDesktopLayer();
            createdWindow.CompleteTrayShowWithoutAnimation();
        }

        return true;
    }

    /// <summary>
    /// Show or hide all currently managed widgets.
    /// </summary>
    public Task SetAllWidgetsVisibleAsync(bool visible)
    {
        return RunOnUiThreadAsync(() =>
        {
            if (visible && _trayBatchAnimationDriver.IsHiding)
            {
                _trayBatchAnimationDriver.Cancel();
            }

            return ExecuteTrayVisibilityOperationAsync(
                $"set-all:{visible}",
                () => SetAllWidgetsVisibleCoreAsync(visible));
        });
    }

    private async Task SetAllWidgetsVisibleCoreAsync(bool visible)
    {
        using var perfScope = PerformanceLogger.Measure("WidgetManager.SetAllWidgetsVisible", $"visible={visible}");
        if (!visible && BlocksOutsideDismiss)
        {
            _hideAfterOperation = true;
            return;
        }
        _hideAfterOperation = false;
        _presentation.Advance();
        bool holdQuickRevealTopMostDuringHide =
            !visible && !_presentation.Yielded &&
            _widgetsRaisedFromTray &&
            WidgetLayerService.UsesQuickRevealMode();
        App.LogVerbose(
            $"[TrayBatch] SetAllVisible requested visible={visible} raised={_widgetsRaisedFromTray} " +
            $"loadedFile={_fileWidgets.Count} loadedContent={_contentWidgets.Count}");
        CancelActiveTrayAnimationsAndRestorePositions();
        if (visible)
        {
            OnRequestedDisplayReveal();
            InteractionBreadcrumbRecorder.Record("tray-show-start");
            // An explicit show-all is a user reveal: it ends the hidden
            // startup session so later automatic passes can re-show freely.
            ClearStartupHiddenSession("set-all-visible");
            App.CancelBackgroundMemoryCleanup();
            var candidates = _settingsService.Settings.Widgets
                .Where(IsSessionCandidate)
                .ToList();
            App.LogVerbose($"[TrayBatch] SetAllVisible candidates={candidates.Count} widgets={FormatWidgetList(candidates)}");

            var windowsToShow = new List<IDesktopWidgetWindow>();
            foreach (var widget in candidates)
            {
                try
                {
                    var window = await PrepareWidgetForBatchShowAsync(widget, showRaisedWhileInitializing: true);
                    if (window is null)
                    {
                        continue;
                    }

                    windowsToShow.Add(window);
                }
                catch (Exception ex)
                {
                    App.Log($"[WidgetManager] Failed to prepare widget for visible state '{widget.Name}' ({widget.Id}): {ex}");
                }
            }

            App.LogVerbose($"[TrayBatch] SetAllVisible preparedShow={windowsToShow.Count}/{candidates.Count}");
            var windowsToAnimate = windowsToShow
                .Where(window => !window.Visible)
                .ToList();
            PrepareTrayShowAnimations(windowsToAnimate);

            var shownWindows = new List<IDesktopWidgetWindow>();
            foreach (var window in windowsToShow)
            {
                try
                {
                    if (window.Visible)
                    {
                        shownWindows.Add(window);
                        continue;
                    }

                    window.ShowPreparedAtDesktopLayer(
                        persistVisibility: false,
                        deferRevealUntilAnimationReady: true);
                    shownWindows.Add(window);
                }
                catch (Exception ex)
                {
                    try { window.RevealPreparedTrayShow(); }
                    catch { }
                    App.Log($"[WidgetManager] Failed to show prepared widget at desktop layer {FormatHostWindow(window)}: {ex}");
                }
            }

            await CommitAndRevealPreparedTrayShowWindowsAsync(shownWindows);
            PlayPreparedTrayShowAnimations(windowsToAnimate);
            _sessionManager.MarkDesktopResting("set-all-visible");
            QueueIdleWidgetZOrderNormalization("set-all-visible");
            await _trayBatchAnimationDriver.WaitForIdleAsync();
            SaveBatchVisibilityState();
            // Reveal re-shows each window from its own persisted placement
            // without re-running the bar arrangement; overlapping capsules
            // then only healed on the next drag. Verify the bar once the
            // reveal settles (feedback 327).
            ScheduleCapsuleArrangementConsistencyCheck("tray-reveal-completed");
            InteractionBreadcrumbRecorder.Record("tray-show-end", $"shown={shownWindows.Count}");
            App.LogVerbose($"[TrayBatch] SetAllVisible completed visible=true prepared={windowsToShow.Count} shown={shownWindows.Count}");
            return;
        }

        _allHiddenByUser = true;
        InteractionBreadcrumbRecorder.Record("tray-hide-start");
        CancelAllWidgetSurfaceSwitches();
        var hideCandidates = GetLoadedDesktopWindows()
            .Where(window => window.Visible)
            .ToList();

        ApplyTrayAnimationGroupOffset(hideCandidates);

        var windowsToHide = new List<IDesktopWidgetWindow>();
        foreach (var window in hideCandidates)
        {
            try
            {
                if (window.PrepareTrayHideAnimation(persistVisibility: false))
                {
                    window.SimplifyBackdropForInteraction();
                    windowsToHide.Add(window);
                }
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Failed to prepare widget hide {FormatHostWindow(window)}: {ex}");
            }
        }

        App.LogVerbose($"[TrayBatch] SetAllVisible preparedHide={windowsToHide.Count}");
        if (holdQuickRevealTopMostDuringHide)
        {
            IReadOnlyList<IDesktopWidgetWindow> orderedWindows =
                GetWindowsInIdleHighestFirstOrder(windowsToHide);
            WidgetLayerService.HoldGroupTopMostWithoutActivation(
                orderedWindows.Select(window => window.WindowHandle).ToList());
            App.LogVerbose(
                $"[QuickReveal] Holding topmost through hide animation count={orderedWindows.Count}");
        }

        _batchHideReconcileSuppressionDepth++;
        try
        {
            PlayPreparedTrayHideAnimations(windowsToHide);

            ClearTemporaryRaiseLease("set-all-hidden");
            SetWidgetsRaisedFromTray(false);
            _presentation.Begin([]);
            _sessionManager.MarkHidden("set-all-hidden");
            long endedRaiseGeneration = _trayRaiseBatchGeneration;
            _trayRaiseBatchGeneration++;
            StopTrayLayerRestoreMonitor();
            await _trayBatchAnimationDriver.WaitForIdleAsync();
            SaveBatchVisibilityState();
            // Guests are demoted only after the hide animations settle: doing it
            // at the flag flip would sink them below widgets that are still
            // fading out in the topmost band. The generation guard keeps guests
            // re-held by a fast reraise during the await.
            SweepRaisedBandGuests("set-all-hidden", endedRaiseGeneration);
        }
        finally
        {
            foreach (IDesktopWidgetWindow window in windowsToHide)
            {
                try
                {
                    if (window.IsHideAnimationRunning || window.IsTrayHideInputSuppressed)
                    {
                        window.CancelTrayAnimationAndRestorePosition();
                    }
                }
                catch (Exception ex)
                {
                    App.Log($"[WidgetManager] Failed to cleanup hide state {FormatHostWindow(window)}: {ex}");
                }
            }

            _batchHideReconcileSuppressionDepth--;
        }
        InteractionBreadcrumbRecorder.Record("tray-hide-end", $"n={windowsToHide.Count}");
        App.LogVerbose($"[TrayBatch] SetAllVisible completed visible=false prepared={windowsToHide.Count}");

        ReconcileBackgroundMemoryCleanupForWidgetVisibility(
            "tray-batch-hidden",
            forceScheduleWhenHidden: true);

        return;
    }

    /// <summary>
    /// Restores all loaded widget windows to their correct positions for
    /// the current display topology.  Called when displays are added,
    /// removed, or reconfigured (hot-plug, resolution change, DPI change).
    /// </summary>
    public async Task<bool> RestoreWidgetPositionsAsync(long generation, string reasons)
    {
        using var perfScope = PerformanceLogger.Measure("WidgetManager.RestoreWidgetPositions");
        DisplayLayoutTrace.Begin("restore", _settingsService.Settings, generation);
        App.Log(
            $"[WidgetManager] Restoring widget positions for current display topology " +
            $"generation={generation} reasons={reasons}");

        SuspendDisconnectedWindows();
        if (_sessionManager.IsInteractionActive)
        {
            DisplayLayoutTrace.Write($"stage=deferred gen={generation} interaction=true");
            App.LogVerbose(
                $"[WidgetManager] Deferring topology generation={generation}; widget interaction is active");
            return false;
        }

        bool allRestored = true;
        string signature = DisplayAreaWatcherService.CaptureCurrentSignature();
        if (signature.Length == 0) return false;
        long placement = _placementGeneration;
        IReadOnlyList<IDesktopWidgetWindow> windows = GetLoadedDesktopWindows();
        DisplayLayoutTrace.Windows("before", windows, generation);
        foreach (IDesktopWidgetWindow window in windows)
        {
            window.BeginDisplayTopologyTransition(generation);
        }

        try
        {
            bool activated = false;
            _settingsService.MutateGraphUnderLock(() =>
            {
                activated = _topologyLayoutService.ActivateCurrentTopology(_settingsService.Settings);
            });
            _pendingDisplayLayoutSave |= activated;
            SuspendDisconnectedWindows(refresh: false);

            foreach (IDesktopWidgetWindow window in windows)
            {
                try
                {
                    if (!ScreenPresence.Hidden(_settingsService.Settings, window.Config))
                        allRestored &= window.TryRestoreBoundsForDisplayTopology();
                }
                catch (Exception ex)
                {
                    allRestored = false;
                    App.Log($"[WidgetManager] Failed to restore position for widget '{window.Identity.WidgetId}': {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (IDesktopWidgetWindow window in windows)
            {
                window.EndDisplayTopologyTransition(generation);
            }
        }

        await Task.Yield();
        DisplayLayoutTrace.Windows("after", windows, generation);
        if (placement != _placementGeneration || _sessionManager.IsInteractionActive ||
            signature != DisplayAreaWatcherService.CaptureCurrentSignature())
        {
            DisplayLayoutTrace.Write($"stage=superseded gen={generation} editChanged={placement != _placementGeneration}");
            return false;
        }
        if (allRestored && !VerifyRestingWindows(windows, _settingsService.Settings, generation))
        {
            allRestored = false;
            if (_lastWorkspaceRepair != generation)
            {
                _lastWorkspaceRepair = generation;
                _settingsService.MutateGraphUnderLock(() =>
                    _topologyLayoutService.RecalibrateCurrentTopology(_settingsService.Settings));
            }
        }
        DisplayLayoutTrace.Write($"stage=restoreEnd gen={generation} success={allRestored} pendingSave={_pendingDisplayLayoutSave}");
        if (allRestored && _pendingDisplayLayoutSave)
        {
            _pendingDisplayLayoutSave = false;
            _settingsService.SaveDebounced(notifySubscribers: false);
            ReportAdaptiveLayoutLimit();
        }
        if (allRestored) await FinishDisplayPresenceAsync(reasons);
        QueueIdleWidgetZOrderNormalization("display-topology-restored");
        // 289: topology/DPI churn is a known leak window for the pinned
        // group's owner-band bedding; verify it once the positions settle.
        QueueDesktopPinnedBeddingRecheck(
            "display-topology-restored",
            TimeSpan.FromMilliseconds(400));
        PlacePendingInitialWidgets();
        EnsureManagedStorageRootWatcherStarted();
        ApplyDisconnectCollapsePolicy(
            Win32Helper.GetMonitorWorkAreaInfos()
                .Select(area => string.IsNullOrWhiteSpace(area.StableId) ? Win32Helper.ResolveStableMonitorId(area.DeviceName) : area.StableId)
                .ToList());
        // Per-window restore can strand two bar members on one slot with no
        // later event to heal it (feedback 327). The debounced check
        // re-runs the bar arrangement once the burst of restores settles.
        ScheduleCapsuleArrangementConsistencyCheck("display-topology-restored");
        return allRestored;
    }

    internal void RefreshFileContrasts()
    {
        if (App.IsShuttingDown) return;
        foreach (var window in GetLoadedDesktopWindows().OfType<WidgetWindowBase>())
            window.RefreshFileContrast();
    }

    internal void RecoverWidgetBackdrops(bool verifyOnly = false)
    {
        if (_settingsService.Settings.WidgetMaterialType == SettingsService.WidgetMaterialTypeSolid)
        {
            return;
        }

        if (verifyOnly && !MicaWallpaper.EffectsAllowed(WindowsCompatibilityService.IsHighContrast,
                WindowsCompatibilityService.AreAdvancedEffectsEnabled, MaterialCapabilityAdvisor.ReadEnergySaverActive()))
            return;

        // Release every target before reacquiring the first one. Otherwise the
        // next window using the same tint keeps the old shared controller alive.
        WidgetWindowBase[] windows = GetLoadedDesktopWindows().Where(window => window.Visible)
            .OfType<WidgetWindowBase>()
            .Where(window => !window.IsClosing)
            .ToArray();
        if (verifyOnly)
        {
            windows = windows.Where(window => window.NeedsBackdropRepair()).ToArray();
            if (windows.Length == 0) return;
        }
        App.Log($"[Backdrop] Recovering desktop widget materials count={windows.Length} verification={verifyOnly}");
        foreach (WidgetWindowBase window in windows)
        {
            window.ReleaseBackdropForDisplayRecovery();
        }

        WidgetWindowBase.TrimAllIdleSharedBackdropControllers();
        foreach (WidgetWindowBase window in windows)
        {
            window.RestoreBackdropAfterDisplayRecovery();
        }
    }

    private static bool HasUsableWorkArea()
    {
        try
        {
            Windows.Graphics.RectInt32 workArea = DisplayArea.Primary.WorkArea;
            return workArea.Width > 0 && workArea.Height > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Applies an explicit screen binding to one widget, mirrors it onto the
    /// group surface and every member when grouped (regardless of which
    /// member the change arrives through), repositions the live host window,
    /// and captures the settled geometry into the active topology profile.
    /// Batch callers (move-all) pass <paramref name="persistImmediately"/>:
    /// false to skip the trailing per-surface save and persist the whole
    /// batch once themselves at the end.
    /// </summary>
    public async Task ApplyScreenBindingAsync(
        string widgetId,
        WidgetScreenBindingMode mode,
        string? boundScreenId,
        bool persistImmediately = true)
    {
        if (FindConfig(widgetId) is not { } config)
        {
            return;
        }

        // Idempotent no-op guard (M5): when both the widget and its group
        // already carry exactly this binding, reapplying it would needlessly
        // rewrite snapshots, bump topology entries, and save.
        string? normalizedBound = mode == WidgetScreenBindingMode.Pinned ? boundScreenId : null;
        if (config.ScreenBindingMode == mode &&
            string.Equals(config.BoundScreenId, normalizedBound, StringComparison.OrdinalIgnoreCase))
        {
            var g = WidgetGroupSettings.FindByMember(_settingsService.Settings, widgetId);
            if (g is null || (g.ScreenBindingMode == mode &&
                string.Equals(g.BoundScreenId, normalizedBound, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
        }

        // Explicit screen moves from the settings page end the removal grace
        // (spec 5.6 user action).
        EndRemovalGraceByUserAction?.Invoke();
        _placementGeneration++;
        DateTimeOffset placedAtUtc = DateTimeOffset.UtcNow;
        string? activeTopologyKey = _settingsService.Settings.WidgetLayout.ActiveWidgetTopologyKey;
        config.LastUserPlacementUtc = placedAtUtc;
        config.LastUserPlacementTopologyKey = activeTopologyKey;
        if (mode != WidgetScreenBindingMode.Pinned)
            ScreenPresence.Set(_settingsService.Settings, config, false);
        config.ScreenBindingMode = mode;
        config.BoundScreenId = normalizedBound;
        string? boundLabel = ResolveBoundScreenLabel(mode, normalizedBound);
        config.BoundScreenLabel = boundLabel;

        // SynchronizeGroupLayoutFromMember only runs for the ACTIVE member;
        // binding arrives through any member (settings rows use the first
        // member), so mirror the authoritative group binding directly.
        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(
            _settingsService.Settings,
            widgetId);
        HashSet<string> surfaceMemberIds = [widgetId];
        if (group is not null)
        {
            group.ScreenBindingMode = mode;
            group.BoundScreenId = normalizedBound;
            group.BoundScreenLabel = boundLabel;
            group.LastUserPlacementUtc = placedAtUtc;
            group.LastUserPlacementTopologyKey = activeTopologyKey;
            foreach (string memberId in group.MemberIds)
            {
                surfaceMemberIds.Add(memberId);
                if (FindConfig(memberId) is { } member)
                {
                    member.ScreenBindingMode = mode;
                    member.BoundScreenId = normalizedBound;
                    member.BoundScreenLabel = boundLabel;
                    member.LastUserPlacementUtc = placedAtUtc;
                    member.LastUserPlacementTopologyKey = activeTopologyKey;
                }
            }

            _settingsService.UpdateWidget(config, notifySubscribers: false);
        }
        else
        {
            _settingsService.UpdateWidget(config, notifySubscribers: false);
        }

        // The group surface window's identity tracks whichever member hosts
        // it, so match the host by any member of the surface.
        foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
        {
            if (window.Identity.WidgetId is { } id && surfaceMemberIds.Contains(id))
            {
                try
                {
                    window.RestoreBoundsForCurrentTopology();
                }
                catch (Exception ex)
                {
                    // The binding itself is already persisted above; a failed
                    // reposition must not unwind the settings save below.
                    App.Log(
                        $"[WidgetManager] Screen-binding reposition failed for " +
                        $"'{window.Identity.WidgetId}': {ex.Message}");
                }

                break;
            }
        }

        CaptureCurrentTopologyLayout(config);
        // Setting the binding by hand is a user placement (spec task 1.7):
        // the resulting entry becomes authoritative.
        MarkSurfaceEntryAuthoritative(
            config,
            stableIdOverride: mode == WidgetScreenBindingMode.Pinned ? boundScreenId : null,
            authoredAtUtc: placedAtUtc);
        // persistImmediately=false: a batch caller (move-all) saves the whole
        // batch once at its end; the in-memory binding, window reposition,
        // and topology capture above are already complete at this point.
        if (persistImmediately)
        {
            await _settingsService.SaveAsync();
            await RefreshDisplayRulesAsync();
        }
        NotifyScreenHomeChangedAction?.Invoke();
    }

    /// <summary>
    /// Resolves the user-facing label for a binding at bind time (H1): the CCD
    /// friendly name of the pinned display when it is currently attached, null
    /// when the display is offline or reports an empty name so the snapshot
    /// never persists junk.
    /// </summary>
    private static string? ResolveBoundScreenLabel(
        WidgetScreenBindingMode mode,
        string? boundScreenId)
    {
        if (mode != WidgetScreenBindingMode.Pinned || string.IsNullOrWhiteSpace(boundScreenId))
        {
            return null;
        }

        string? friendlyName = WidgetScreenCatalog.TryFindScreen(
            WidgetScreenCatalog.Capture(),
            boundScreenId)?.FriendlyName;
        return string.IsNullOrEmpty(friendlyName) ? null : friendlyName;
    }

    /// <summary>
    /// Pins every widget surface (widgets and groups) to the monitor named by
    /// <paramref name="stableId"/> and repositions all live windows onto it.
    /// Returns the number of widget configs whose binding changed.
    /// </summary>
    public async Task<int> PinAllWidgetSurfacesToScreenAsync(string stableId)
    {
        if (string.IsNullOrWhiteSpace(stableId))
        {
            return 0;
        }

        EndRemovalGraceByUserAction?.Invoke();

        var settings = _settingsService.Settings;
        int changed = 0;
        foreach (WidgetConfig widget in settings.Widgets)
        {
            if (widget.ScreenBindingMode != WidgetScreenBindingMode.Pinned ||
                !string.Equals(widget.BoundScreenId, stableId, StringComparison.OrdinalIgnoreCase))
            {
                widget.ScreenBindingMode = WidgetScreenBindingMode.Pinned;
                widget.BoundScreenId = stableId;
                changed++;
            }
        }

        foreach (WidgetGroupConfig group in settings.WidgetGroups)
        {
            group.ScreenBindingMode = WidgetScreenBindingMode.Pinned;
            group.BoundScreenId = stableId;
        }

        await _settingsService.SaveAsync();

        long generation = DateTimeOffset.UtcNow.UtcTicks;
        IReadOnlyList<IDesktopWidgetWindow> windows = GetLoadedDesktopWindows();
        foreach (IDesktopWidgetWindow window in windows)
        {
            window.BeginDisplayTopologyTransition(generation);
        }

        try
        {
            foreach (IDesktopWidgetWindow window in windows)
            {
                try
                {
                    window.RestoreBoundsForCurrentTopology();
                }
                catch (Exception ex)
                {
                    App.Log(
                        $"[WidgetManager] Pin-all reposition failed for " +
                        $"'{window.Identity.WidgetId}': {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (IDesktopWidgetWindow window in windows)
            {
                window.EndDisplayTopologyTransition(generation);
            }
        }

        foreach (IDesktopWidgetWindow window in windows)
        {
            CaptureCurrentTopologyLayout(window.Config);
            // Batch move = one-shot user placement (spec task 1.7): each
            // moved surface's entry becomes authoritative.
            MarkSurfaceEntryAuthoritative(window.Config, stableIdOverride: stableId);
        }

        return changed;
    }

    /// <summary>
    /// Re-places widgets that were created while no usable display work area
    /// existed. Consumes the <see cref="WidgetConfig.NeedsInitialPlacement"/>
    /// flag exactly once per widget; safe to call on every topology change
    /// because it no-ops when the display is still unusable or nothing is
    /// pending.
    /// </summary>
    public void PlacePendingInitialWidgets()
    {
        if (!HasUsableWorkArea())
        {
            return;
        }

        List<WidgetConfig> pending = _settingsService.Settings.Widgets
            .Where(widget => widget.NeedsInitialPlacement && !IsDeleted(widget.Id) &&
                !ScreenPresence.Hidden(_settingsService.Settings,widget))
            .ToList();
        if (pending.Count == 0)
        {
            return;
        }

        try
        {
            // A pinned surface (group first, then the widget itself) must land
            // on its bound monitor even on this fallback path; FollowPrimary
            // and missing/degenerate pins keep the historical primary work area.
            IReadOnlyList<WidgetScreenInfo> screens = WidgetScreenCatalog.Capture();
            Windows.Graphics.RectInt32 primaryWorkArea = DisplayArea.Primary.WorkArea;
            if (screens.Count == 0) return;
            foreach (WidgetConfig config in pending)
            {
                Windows.Graphics.RectInt32 workArea =
                    TryFindBoundWorkAreaForPendingPlacement(config, screens) ??
                    primaryWorkArea;
                var target = FindDisplayByMaxIntersection(screens, workArea);
                PlaceOnDisplay(config, target, screens, useSavedPositions: true);
                CommitInitialNewWidgetAuthority(config);
            }

            _settingsService.SaveDebounced();
            foreach (WidgetConfig config in pending)
            {
                if (_contentWidgets.TryGetValue(config.Id, out ContentWidgetWindow? window))
                {
                    _ = window.TryRestoreBoundsForDisplayTopology();
                }
            }

            App.Log(
                $"[WidgetManager] Placed {pending.Count} widget(s) that were " +
                "waiting for a usable display.");
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetManager] Failed to place pending initial widgets: {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves the work area a pending initial placement must target. The
    /// group surface owns placement for grouped widgets (the member binding is
    /// a projection), and only an explicit pin redirects the fallback: an
    /// absent or degenerate bound id resolves to null so the caller keeps the
    /// primary work area.
    /// </summary>
    private Windows.Graphics.RectInt32? TryFindBoundWorkAreaForPendingPlacement(
        WidgetConfig config,
        IReadOnlyList<WidgetScreenInfo> screens)
    {
        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(
            _settingsService.Settings,
            config.Id);
        bool pinned = group is not null
            ? group.ScreenBindingMode == WidgetScreenBindingMode.Pinned
            : config.ScreenBindingMode == WidgetScreenBindingMode.Pinned;
        string? boundScreenId = group is not null ? group.BoundScreenId : config.BoundScreenId;
        if (!pinned)
        {
            return null;
        }

        return WidgetScreenCatalog.TryFindScreen(screens, boundScreenId)?.WorkArea;
    }

    internal void CaptureCurrentTopologyLayout(WidgetConfig config)
    {
        bool captured = false;
        _settingsService.MutateGraphUnderLock(() =>
        {
            captured = _topologyLayoutService.CaptureCurrentSurface(_settingsService.Settings, config);
        });
        if (captured)
        {
            _settingsService.SaveDebounced(notifySubscribers: false);
        }
    }

    /// <summary>
    /// Remove a widget and close its window.
    /// </summary>
    public Task RemoveWidgetAsync(
        string widgetId,
        WidgetRemovalAction removalAction = WidgetRemovalAction.RemoveWidgetOnly,
        IntPtr ownerWindowHandle = default) =>
        RemoveWidgetCoreAsync(widgetId, removalAction, ownerWindowHandle, null);

    internal async Task RemoveWidgetCoreAsync(
        string widgetId,
        WidgetRemovalAction removalAction,
        IntPtr ownerWindowHandle,
        ManagedFolderCloseTarget? expectedFolder)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => RemoveWidgetCoreAsync(
                widgetId, removalAction, ownerWindowHandle, expectedFolder));
            return;
        }

        var config = FindConfig(widgetId);
        if (expectedFolder is not null && !MatchesCloseTarget(config, expectedFolder))
        {
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
        }
        if (config is not null)
        {
            if (_isStorageMigrationRunning && config.FollowsDefaultStoragePath)
            {
                throw new InvalidOperationException(LocalizeOrKey("Widget.Error.StorageMigrationInProgress"));
            }

            // Only an explicitly confirmed recycle may remove a non-empty folder.
            // The automatic close must be tied to the directory we inspected.
            if (removalAction == WidgetRemovalAction.DeleteEmptyManagedFolder &&
                expectedFolder is not { EntryCount: 0 })
            {
                throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
            }

            if (removalAction != WidgetRemovalAction.RemoveWidgetOnly &&
                config.FollowsDefaultStoragePath && IsDefaultManagedStorageFolder(config.MappedFolderPath))
            {
                await CleanupManagedFolderBeforeRemovalAsync(config, removalAction, ownerWindowHandle, expectedFolder);
            }

            await RemoveWidgetFromGroupAsync(widgetId, revealStandalone: false);
        }
        _deletedWidgetIds.Add(widgetId);

        if (_fileWidgets.TryGetValue(widgetId, out var fileSession))
        {
            App.Log($"[WidgetManager] Retiring widget window for delete: {widgetId}");
            _fileSessionRegistration.UnregisterIfMatch(widgetId, fileSession);
        }

        if (_contentWidgets.TryGetValue(widgetId, out var contentWindow))
        {
            App.Log($"[WidgetManager] Retiring content widget window for delete: {widgetId}");
            _contentWindowRegistration.UnregisterIfMatch(widgetId, contentWindow);
            InteractionBreadcrumbRecorder.Record("widget-remove", $"exit-animation hwnd=0x{contentWindow.WindowHandle.ToInt64():X}");
            try
            {
                await contentWindow.PlayDeleteExitAnimationAsync();
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Delete exit animation failed: {ex.Message}");
            }
            // Explicitly dispose content (e.g. MusicWidgetViewModel) BEFORE
            // closing the window.  The Closed event handler also calls
            // DisposeContent, but if the event is delayed or fails, the
            // MusicSessionService's event subscriptions on the WinRT
            // singleton would keep the old ViewModel alive indefinitely.
            InteractionBreadcrumbRecorder.Record("widget-remove", "dispose-content");
            try
            {
                contentWindow.DisposeHostedContentEarly();
            }
            catch (Exception ex) { App.Log($"[WidgetManager] Content dispose failed during delete: {ex.Message}"); }
            try { contentWindow.HideWindow(); } catch (Exception ex) { App.Log($"[WidgetManager] HideWindow failed during delete: {ex.Message}"); }
            EnsureXamlLoopLifelineAction?.Invoke();
            InteractionBreadcrumbRecorder.Record("widget-remove", $"close hwnd=0x{contentWindow.WindowHandle.ToInt64():X}");
            try { contentWindow.Close(); } catch (Exception ex) { App.Log($"[WidgetManager] Close failed during delete: {ex.Message}"); }
            InteractionBreadcrumbRecorder.Record("widget-remove", "closed");
        }

        if (config is not null)
        {
            await RemoveWidgetArtifactsAsync(widgetId);
        }

        InteractionBreadcrumbRecorder.Record("widget-remove", "commit");
        _settingsService.RemoveWidgetImmediate(widgetId);
        _topologyLayoutService.RemoveSurface(_settingsService.Settings, widgetId);
        ClearWidgetGroupTransientState(widgetId);
        if (config is not null && FeatureWidgetSettings.IsFeatureWidget(config.WidgetKind))
        {
            if (config.WidgetKind == WidgetKind.Glance)
            {
                await GlanceWidgetStore.DeleteForWidgetAsync(config.Id);
                bool hasRemainingGlanceWidget = _settingsService.Settings.Widgets.Any(widget =>
                    widget.WidgetKind == WidgetKind.Glance &&
                    !IsDeleted(widget.Id));
                if (!hasRemainingGlanceWidget)
                {
                    SetFeatureWidgetEnabledState(WidgetKind.Glance, false);
                }
            }
            else if (config.WidgetKind == WidgetKind.Custom)
            {
                DeleteCustomWidgetStorageSecretsAndStages(config.Id);
                bool hasRemainingCustomWidget = _settingsService.Settings.WidgetLayout.Widgets.Any(widget =>
                    widget.WidgetKind == WidgetKind.Custom &&
                    !IsDeleted(widget.Id));
                if (!hasRemainingCustomWidget)
                {
                    SetFeatureWidgetEnabledState(WidgetKind.Custom, false);
                }
            }
            else if (config.WidgetKind == WidgetKind.Todo)
            {
                // Todo widgets can coexist; deleting one removes its store and
                // attachments, and only disables the feature when the last
                // instance goes away (mirroring the Glance branch above).
                await TodoWidgetStore.DeleteForWidgetAsync(config.Id);
                bool hasRemainingTodoWidget = _settingsService.Settings.Widgets.Any(widget =>
                    widget.WidgetKind == WidgetKind.Todo &&
                    !IsDeleted(widget.Id));
                if (!hasRemainingTodoWidget)
                {
                    SetFeatureWidgetEnabledState(WidgetKind.Todo, false);
                }
            }
            else
            {
                await CommitFeatureWidgetStateAsync(config.WidgetKind, false);
            }
        }
        await _settingsService.SaveAsync();
        _deletedWidgetIds.Remove(widgetId);
        InteractionBreadcrumbRecorder.Record("widget-remove", "persisted");
        App.Log($"[WidgetManager] Widget delete persisted: {widgetId} kind={config?.WidgetKind} featureEnabled={GetFeatureWidgetEnabledState(config?.WidgetKind)}");
        WidgetRemoved?.Invoke(widgetId);
    }

    public async Task RenameWidgetAsync(string widgetId, string newName)
    {
        newName = newName.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new InvalidOperationException(_localizationService.T("Widget.Validation.NameRequired"));
        }

        await _widgetRenameGate.WaitAsync();
        try
        {
            await RenameWidgetCoreAsync(widgetId, newName);
        }
        finally
        {
            _widgetRenameGate.Release();
        }
    }

    private async Task RenameWidgetCoreAsync(string widgetId, string newName)
    {
        var config = FindConfig(widgetId);
        if (config is null || IsDeleted(widgetId))
        {
            return;
        }

        if (config.FollowsDefaultStoragePath)
        {
            if (_isStorageMigrationRunning)
            {
                throw new InvalidOperationException(LocalizeOrKey("Widget.Error.StorageMigrationInProgress"));
            }

            await RenameManagedWidgetFolderAsync(config, newName);
        }
        else
        {
            SyncMappedWidgetShortcut(config, newName);
        }

        config.Name = newName;
        config.IsDefaultTitle = false;
        _settingsService.UpdateWidget(config);
        // The managed folder rename already happened on disk. UpdateWidget
        // only schedules a debounce-delayed save, so a crash or a failed
        // save inside that window would restore a config that still points
        // at the old folder name: the widget comes up empty while all of
        // its files live in the renamed folder. Persist immediately, the
        // same transactional pattern the group flows use.
        bool persisted = await _settingsService.FlushPendingSaveAsync(
            notifySubscribers: false);
        if (!persisted)
        {
            App.Log(
                $"[WidgetManager] Widget folder renamed on disk but the " +
                $"settings save failed widget={config.Id} " +
                $"folder='{config.MappedFolderPath}'");
        }

        if (WidgetGroupSettings.FindByMember(_settingsService.Settings, widgetId) is not null)
        {
            RaiseWidgetGroupsChanged();
        }
    }

    private void SyncStorageFolderEntries(string oldRootPath)
    {
        if (!string.IsNullOrWhiteSpace(oldRootPath))
        {
            RemoveAllMappedWidgetShortcuts(oldRootPath);
        }

        SyncStorageFolderEntries();
    }

    public void RemoveWidget(string widgetId)
    {
        _ = RemoveWidgetAsync(widgetId);
    }

    public void ClearSelectionsExcept(string activeWidgetId)
    {
        foreach (var (widgetId, fileSession) in _fileWidgets.ToList())
        {
            if (string.Equals(widgetId, activeWidgetId, StringComparison.Ordinal))
            {
                continue;
            }

            fileSession.ClearItemSelection();
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (window.CurrentContent is not FileWidgetContentAdapter fileContent ||
                string.Equals(
                    fileContent.WidgetId,
                    activeWidgetId,
                    StringComparison.Ordinal))
            {
                continue;
            }

            fileContent.ClearItemSelection();
        }
    }

    private void RestoreLoadedWidgetBoundsAfterStartup()
    {
        IReadOnlyList<IDesktopWidgetWindow> windows =
            GetLoadedDesktopWindows();

        foreach (IDesktopWidgetWindow window in windows)
        {
            try
            {
                window.RestoreBoundsForCurrentTopology();
            }
            catch (Exception ex)
            {
                App.Log(
                    $"[WidgetManager] Startup bounds reconciliation failed " +
                    $"widget={window.Config.Id}: {ex}");
            }
        }
    }

    private async Task RestoreVisibleWidgetGroupsAsync()
    {
        // A hidden startup keeps every surface hidden until the first explicit
        // user reveal. group.IsVisible still carries the user's real state, so
        // this pass (initial restore, deferred startup reconciliation, later
        // topology restores routing through it) must consult the session flag
        // instead of the persisted flag.
        if (_startupHiddenSessionActive)
        {
            return;
        }

        foreach (WidgetGroupConfig group in _settingsService.Settings.WidgetGroups.ToList())
        {
            if (!group.IsVisible ||
                FindConfig(group.ActiveMemberId) is not { } config ||
                IsDeleted(config.Id) ||
                config.IsDisabled || ScreenPresence.Hidden(_settingsService.Settings, config) ||
                !_widgetRegistry.IsAvailableForSession(
                    config,
                    _settingsService.Settings))
            {
                continue;
            }

            // This runs both during initial restoration and during the deferred
            // bounds pass. Re-showing an already-visible group sends its surface
            // through the desktop-layer show path, which would undo the temporary
            // foreground raise applied after startup. Only re-show a group when
            // its native host has actually been hidden or lost.
            IDesktopWidgetWindow? existingWindow = GetLoadedWindow(group.ActiveMemberId);
            if (existingWindow is { Visible: true } &&
                existingWindow.WindowHandle != IntPtr.Zero &&
                Win32Helper.IsWindowVisible(existingWindow.WindowHandle))
            {
                try
                {
                    existingWindow.RestoreBoundsForCurrentTopology();
                }
                catch (Exception ex)
                {
                    // Bounds restoration is best-effort: a window that keeps its
                    // previous bounds is far better than a failed startup.
                    App.Log(
                        $"[WidgetGroup] Bounds restore failed group={group.Id} " +
                        $"active={group.ActiveMemberId}: {ex}");
                }

                App.Log(
                    $"[WidgetGroup] Kept visible group surface during restore: " +
                    $"group={group.Id}, active={group.ActiveMemberId}, " +
                    $"hwnd=0x{existingWindow.WindowHandle.ToInt64():X}");
                continue;
            }

            try
            {
                await ShowGroupActiveWindowAsync(group);
            }
            catch (Exception ex)
            {
                App.Log(
                    $"[WidgetGroup] Visible group restore failed " +
                    $"group={group.Id} active={group.ActiveMemberId}: {ex}");
            }
        }
    }

    /// <summary>
    /// Ends the hidden startup session on the first explicit user reveal
    /// (tray/hotkey toggle, external activation, layer-mode change away from
    /// quick reveal). After this, automatic re-show passes run normally again.
    /// </summary>
    private void ClearStartupHiddenSession(string reason)
    {
        if (!_startupHiddenSessionActive)
        {
            return;
        }

        _startupHiddenSessionActive = false;
        App.LogVerbose($"[WidgetManager] Startup hidden session ended reason={reason}");
    }

    private void QueueDeferredStartupWidgetBoundsReconciliation()
    {
        App.UiDispatcherQueue?.TryEnqueue(async () =>
        {
            try
            {
                // Let RootElement.Loaded and the first composition/layout pass
                // complete before the final native bounds reconciliation.
                await Task.Yield();
                await Task.Delay(120);
                await RestoreVisibleWidgetGroupsAsync();
                RestoreLoadedWidgetBoundsAfterStartup();
                // The last bounds-writing pass of startup re-resolves windows
                // independently and can re-scatter the capsule bar; heal it
                // once, debounced (feedback 327).
                ScheduleCapsuleArrangementConsistencyCheck("startup-bounds-reconciled");
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Deferred startup bounds reconciliation failed: {ex}");
            }
        });
    }

    private void QueueVisibleGroupedFileIconRecoveryAfterStartup()
    {
        App.UiDispatcherQueue?.TryEnqueue(async () =>
        {
            try
            {
                // A persistent group can be shown without activation during
                // startup handoff. Repair missing displayed icons once; reserve
                // the manual refresh for an entirely blank, idle surface.
                await Task.Delay(900);

                foreach (WidgetGroupConfig group in _settingsService.Settings.WidgetGroups.ToList())
                {
                    if (!group.IsVisible ||
                        FindConfig(group.ActiveMemberId) is not { WidgetKind: WidgetKind.File } config ||
                        IsDeleted(config.Id) ||
                        config.IsDisabled ||
                        !_widgetRegistry.IsAvailableForSession(
                            config,
                            _settingsService.Settings))
                    {
                        continue;
                    }

                    if (GetLoadedWindow(group.ActiveMemberId) is not ContentWidgetWindow window ||
                        !window.Visible ||
                        window.CurrentContent is not FileWidgetContentAdapter fileSurface ||
                        !string.Equals(
                            fileSurface.WidgetId,
                            group.ActiveMemberId,
                            StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var viewModel = fileSurface.ViewModel;
                    if (fileSurface.IsDisposed || !viewModel.HasMissingTargetIcons()) continue;
                    if (viewModel.IsItemHydrationActive)
                    {
                        await WaitForItemHydrationToSettleAsync(viewModel);
                        if (viewModel.IsItemHydrationActive || fileSurface.IsDisposed ||
                            !group.IsVisible || !window.Visible ||
                            !ReferenceEquals(window.CurrentContent, fileSurface) ||
                            !string.Equals(group.ActiveMemberId, fileSurface.WidgetId, StringComparison.Ordinal) ||
                            !viewModel.HasMissingTargetIcons()) continue;
                    }

                    // Do not invalidate good icons or a pending proxy cooldown
                    // just because another tile still shows a glyph.
                    if (viewModel.IsWaitingForIconCooldown || viewModel.Items.Any(item => item.Icon is not null))
                    {
                        viewModel.HealReleasedItemIconsIfIdle();
                        continue;
                    }

                    int itemCount = viewModel.Items.Count;
                    await fileSurface.RefreshAsync();
                    App.Log(
                        $"[StartupIconRecovery] Refreshed visible grouped file surface " +
                        $"group={group.Id} widget={fileSurface.WidgetId} items={itemCount}");
                }
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Startup grouped file icon recovery failed: {ex}");
            }
        });
    }

    private static async Task WaitForItemHydrationToSettleAsync(
        WidgetViewModel viewModel)
    {
        // Bounded grace window (15 × 200 ms) for a legitimately slow cold
        // pass; the caller re-evaluates once this returns either way.
        for (int attempt = 0; attempt < 15 && viewModel.IsItemHydrationActive; attempt++)
        {
            await Task.Delay(200);
        }
    }

    private bool IsSessionCandidate(WidgetConfig widget)
    {
        return !IsDeleted(widget.Id) &&
               LayoutParticipation.Available(_settingsService.Settings, widget, _widgetRegistry) &&
               WidgetGroupSettings.IsActiveMember(_settingsService.Settings, widget.Id);
    }

    private static bool CanCreateWidgetWindowOnCurrentThread()
    {
        return App.UiDispatcherQueue is not null;
    }

    private void RestoreRaisedWidgetsToDesktopLayer(bool force)
    {
        if (!force &&
            (_isTogglingWidgetsDesktopLayer ||
             DateTime.UtcNow < _suppressTrayLayerRestoreUntilUtc))
        {
            App.LogVerbose($"[TrayBatch] RestoreDesktopLayer skipped force={force} reason=busy-or-suppressed");
            return;
        }

        App.Log(
            $"[TrayBatch] RestoreDesktopLayer force={force} file={_fileWidgets.Count} content={_contentWidgets.Count}");
        ClearTemporaryRaiseLease("raised-session-restored");
        SetWidgetsRaisedFromTray(false);
        long endedRaiseGeneration = _trayRaiseBatchGeneration;
        _trayRaiseBatchGeneration++;
        _presentation.Begin([]);
        StopTrayLayerRestoreMonitor();
        IReadOnlyList<IDesktopWidgetWindow> windows =
            GetWindowsInIdleHighestFirstOrder(
                GetLoadedDesktopWindows().Where(window => window.Visible));
        foreach (IDesktopWidgetWindow window in windows)
        {
            try
            {
                window.PrepareForGroupDesktopRestoreFromManager();
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Failed to prepare widget desktop layer restore {FormatHostWindow(window)}: {ex}");
            }
        }

        // Establish one shared external boundary for the group in a single
        // DeferWindowPos transaction rather than N per-window restores.
        _idlePeerOrderGeneration++;
        bool applied = WidgetLayerService.RestoreGroupPreservingForeground(
            windows.Select(window => window.WindowHandle).ToList(),
            "raised-session-restored",
            out RelativeLayerRestoreDisposition disposition);
        bool placedAtDesktopLayer =
            disposition != RelativeLayerRestoreDisposition.PreservePeerOrder;
        foreach (IDesktopWidgetWindow window in windows)
        {
            try
            {
                window.CompleteGroupDesktopRestoreFromManager(placedAtDesktopLayer);
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetManager] Failed to finalize widget desktop layer restore {FormatHostWindow(window)}: {ex}");
            }
        }
        App.LogVerbose(
            $"[TrayBatch] RestoreDesktopLayer group-applied={applied} " +
            $"count={windows.Count} order={FormatIdlePeerOrder(windows)}");
        // Guests are normally swept by the quick-reveal hide path; this restore
        // (e.g. a layer-mode switch away from quick reveal) is the second
        // session-end exit and must not leave orphaned topmost guests.
        SweepRaisedBandGuests("raised-session-restored", endedRaiseGeneration);
    }

    /// <summary>
    /// Update the persisted position lock state for a widget.
    /// </summary>
    public bool SetWidgetPositionLocked(string widgetId, bool locked)
    {
        if (_fileWidgets.TryGetValue(widgetId, out var loadedEntry))
        {
            loadedEntry.ViewModel.SetPositionLocked(locked);
            SynchronizeGroupLayoutFromMember(loadedEntry.ViewModel.Config);
            return true;
        }

        var config = FindConfig(widgetId);
        if (config is null)
        {
            return false;
        }

        config.IsPositionLocked = locked;
        if (WidgetGroupSettings.FindByMember(_settingsService.Settings, widgetId) is { } group)
        {
            group.IsPositionLocked = locked;
            foreach (string memberId in group.MemberIds)
            {
                if (FindConfig(memberId) is { } member)
                {
                    member.IsPositionLocked = locked;
                }
            }
        }
        _settingsService.UpdateWidget(config);
        return true;
    }

    /// <summary>
    /// Update the persisted size lock state for a widget.
    /// </summary>
    public bool SetWidgetSizeLocked(string widgetId, bool locked)
    {
        if (_fileWidgets.TryGetValue(widgetId, out var loadedEntry))
        {
            loadedEntry.ViewModel.SetSizeLocked(locked);
            SynchronizeGroupLayoutFromMember(loadedEntry.ViewModel.Config);
            return true;
        }

        var config = FindConfig(widgetId);
        if (config is null)
        {
            return false;
        }

        config.IsSizeLocked = locked;
        if (WidgetGroupSettings.FindByMember(_settingsService.Settings, widgetId) is { } group)
        {
            group.IsSizeLocked = locked;
            foreach (string memberId in group.MemberIds)
            {
                if (FindConfig(memberId) is { } member)
                {
                    member.IsSizeLocked = locked;
                }
            }
        }
        _settingsService.UpdateWidget(config);
        return true;
    }

    /// <summary>
    /// Close all widget windows for shutdown.
    /// </summary>
    public void CloseAll()
    {
        CancelImeLayerObservation();
        CancelAllWidgetSurfaceSwitches();
        StopTrayLayerRestoreMonitor();
        StopDesktopPinnedBeddingWatchdog();
        StopInteractionLeakWatchdog();
        DisposeManagedStorageRootWatcher();
        _sessionManager.InteractionActiveChanged -= OnSessionInteractionActiveChanged;
        _sessionManager.InteractionCompleted -= OnWidgetInteractionCompleted;
        _fileService.BeginShellInteraction = null;
        DisposeWidgetDetachPlacementPreview();
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _settingsService.AppearancePreviewChanged -= ApplyAppearancePreview;
        _themeService.AppearanceChanged -= ApplyAppearancePreview;

        // CloseAll is process teardown, not a user visibility command. Suppress
        // every Closed handler so shutdown cannot turn visible widgets into a
        // persisted hidden state just before the final settings flush.
        foreach (WidgetConfig widget in _settingsService.Settings.Widgets)
        {
            _suppressClosedVisibilityPersistence.Add(widget.Id);
        }

        _fileSessionRegistration.Clear();

        foreach (ContentWidgetWindow window in _contentWidgets.Values
                     .DistinctBy(candidate => candidate.WindowHandle)
                     .ToList())
        {
            try
            {
                if (window.CurrentContent is IDisposable disposableContent)
                {
                    disposableContent.Dispose();
                }
            }
            catch
            {
            }
            try
            {
                window.Close();
            }
            catch
            {
            }
        }

        _contentWindowRegistration.Clear();
        _widgetSurfaces.Clear();
        _widgetSurfaceSwitchGates.Clear();
        _sessionManager.MarkHidden("close-all");
    }

    public int GetDefaultManagedStorageWidgetCount()
    {
        int count = 0;
        _settingsService.MutateGraphUnderLock(() =>
        {
            count = _settingsService.Settings.Widgets.Count(widget =>
                widget.WidgetKind == WidgetKind.File &&
                widget.FollowsDefaultStoragePath &&
                !IsDeleted(widget.Id));
        });
        return count;
    }

    private Controls.WidgetContents.FileWidgetContentAdapter? FindLoadedFileWidgetAdapter(string widgetId)
    {
        if (_fileWidgets.TryGetValue(widgetId, out FileWidgetSession? fileEntry) &&
            !fileEntry.Content.IsDisposed)
        {
            return fileEntry.Content;
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (window.CurrentContent is Controls.WidgetContents.FileWidgetContentAdapter currentAdapter &&
                !currentAdapter.IsDisposed &&
                string.Equals(currentAdapter.WidgetId, widgetId, StringComparison.Ordinal))
            {
                return currentAdapter;
            }

            foreach (Contracts.IWidgetContent cached in window.CachedGroupContents)
            {
                if (cached is Controls.WidgetContents.FileWidgetContentAdapter cachedAdapter &&
                    !cachedAdapter.IsDisposed &&
                    string.Equals(cachedAdapter.WidgetId, widgetId, StringComparison.Ordinal))
                {
                    return cachedAdapter;
                }
            }
        }

        return null;
    }

    public async Task RefreshFileWidgetAsync(
        string widgetId,
        IReadOnlyCollection<string>? restoredPaths = null,
        IReadOnlyDictionary<string, string>? sourceToRestoredPathMap = null)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => RefreshFileWidgetAsync(widgetId, restoredPaths, sourceToRestoredPathMap));
            return;
        }

        if (FindLoadedFileWidgetAdapter(widgetId) is { } fileSurface)
        {
            await fileSurface.ViewModel.RefreshFromConfigAsync(clearIconCacheBeforeHydration: false);
            if (restoredPaths is { Count: > 0 } || sourceToRestoredPathMap is { Count: > 0 })
            {
                _ = fileSurface.ViewModel.RestoreDepartedStackMemberships(
                    restoredPaths ?? Array.Empty<string>(),
                    sourceToRestoredPathMap);
            }
        }
    }

    public void SetDesktopOrganizationBusy(
        IEnumerable<string> widgetIds,
        bool isBusy)
    {
        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(() =>
                SetDesktopOrganizationBusy(widgetIds.ToArray(), isBusy));
            return;
        }

        foreach (string widgetId in widgetIds.Distinct(StringComparer.Ordinal))
        {
            FindLoadedFileWidgetAdapter(widgetId)?.SetDesktopOrganizationBusy(isBusy);
        }
    }

    private WidgetConfig? FindConfig(string widgetId)
    {
        return _settingsService.Settings.Widgets.FirstOrDefault(widget => widget.Id == widgetId);
    }

    private async Task SyncMappedWidgetShortcutAsync(WidgetConfig config)
    {
        StaOperationResult<bool> result = await s_mappedShortcutRunner.RunAsync(
            () =>
            {
                SyncMappedWidgetShortcut(config);
                return true;
            },
            CancellationToken.None).ConfigureAwait(false);
        if (!result.Started)
        {
            App.Log(
                $"[MappedShortcut] Skipped shortcut sync because STA worker queue was full for '{config.Id}'.");
        }
    }

    private void SyncMappedWidgetShortcut(WidgetConfig config, string? displayNameOverride = null)
    {
        if (!_settingsService.Settings.FileWidget.SyncMappedWidgetShortcuts ||
            config.FollowsDefaultStoragePath ||
            string.IsNullOrWhiteSpace(config.MappedFolderPath))
        {
            RemoveMappedWidgetShortcut(config);
            return;
        }

        try
        {
            string rootPath = GetManagedStorageRootPath();
            Directory.CreateDirectory(rootPath);

            string targetPath = Path.GetFullPath(config.MappedFolderPath);
            string shortcutPath = GetExistingMappedWidgetShortcutPath(config.Id, rootPath);
            string desiredShortcutPath = BuildAvailableMappedShortcutPath(
                displayNameOverride ?? config.Name,
                config.Id,
                rootPath,
                shortcutPath);

            if (!string.Equals(shortcutPath, desiredShortcutPath, StringComparison.OrdinalIgnoreCase))
            {
                DeleteMappedWidgetShortcut(shortcutPath, config.Id);
                shortcutPath = desiredShortcutPath;
            }

            ShortcutHelper.CreateOrUpdateFolderShortcut(
                shortcutPath,
                targetPath,
                BuildMappedWidgetShortcutDescription(config.Id));
        }
        catch (Exception ex)
        {
            App.Log($"[MappedShortcut] Failed to sync shortcut for widget '{config.Id}': {ex}");
        }
    }

    private bool IsDeleted(string widgetId)
    {
        return _deletedWidgetIds.Contains(widgetId) ||
               _settingsService.Settings.DeletedWidgetIds.Contains(widgetId);
    }

    private Task SetContentFeatureWidgetEnabledAsync(bool enabled, bool reveal)
    {
        return SetContentFeatureWidgetEnabledAsync(WidgetKind.Music, enabled, reveal);
    }

    private Task<IDesktopWidgetWindow> CreateWidgetFromConfigAsync(
        WidgetConfig config,
        bool keepPreparedForAnimation = false,
        bool revealAfterCreate = false,
        bool showRaisedWhileInitializing = false)
    {
        if (config.WidgetKind != WidgetKind.File)
        {
            return Task.FromException<IDesktopWidgetWindow>(
                new InvalidOperationException(
                    $"File widget window creation requires a File config. " +
                    $"Actual kind: {config.WidgetKind}."));
        }

        return CreateRegisteredWidgetFromConfigAsync(
            config,
            keepPreparedForAnimation,
            revealAfterCreate,
            showRaisedWhileInitializing,
            CancellationToken.None);
    }

    private async Task<IDesktopWidgetWindow> CreateRegisteredWidgetFromConfigAsync(
        WidgetConfig config,
        bool keepPreparedForAnimation = false,
        bool revealAfterCreate = false,
        bool showRaisedWhileInitializing = false,
        CancellationToken cancellationToken = default)
    {
        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(
            _settingsService.Settings,
            config.Id);
        if (group is not null &&
            config.WidgetKind is WidgetKind.File or
                WidgetKind.QuickCapture)
        {
            return await CreateContentWidgetFromConfigAsync(
                config, keepPreparedForAnimation, revealAfterCreate,
                showRaisedWhileInitializing, cancellationToken);
        }

        if (!_windowProviders.TryGetValue(config.WidgetKind, out var provider))
        {
            throw new NotSupportedException($"Widget kind '{config.WidgetKind}' is not registered as creatable.");
        }

        return await provider.CreateWindowAsync(new WidgetWindowCreationRequest(
            config,
            keepPreparedForAnimation,
            revealAfterCreate,
            showRaisedWhileInitializing,
            cancellationToken));
    }

    private async Task<ContentWidgetWindow> CreateContentWidgetFromConfigAsync(
        WidgetConfig config,
        bool keepPreparedForAnimation = false,
        bool revealAfterCreate = false,
        bool showRaisedWhileInitializing = false,
        CancellationToken cancellationToken = default,
        bool prepareSurfacePromotionCandidate = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => CreateContentWidgetFromConfigAsync(
                config,
                keepPreparedForAnimation,
                revealAfterCreate,
                showRaisedWhileInitializing,
                cancellationToken,
                prepareSurfacePromotionCandidate));
        }

        if (_contentWidgets.TryGetValue(config.Id, out var existing))
        {
            if (prepareSurfacePromotionCandidate)
            {
                throw new InvalidOperationException(
                    $"Promotion candidate for '{config.Id}' must be a newly created host.");
            }

            if (!showRaisedWhileInitializing)
            {
                await existing.ContentReadyTask.WaitAsync(cancellationToken);
                RestoreWidgetGroupTransientState(config.Id);
            }

            RegisterStandaloneUnifiedFileSessionIfNeeded(
                config,
                existing,
                existing.CurrentContent);

            return existing;
        }

        ContentWidgetWindowFactory factory = CreateSurfaceContentWindowFactory();
        if (!factory.CanCreateContentWindow(config.WidgetKind))
        {
            throw new NotSupportedException(
                $"Widget kind '{config.WidgetKind}' does not support content window creation.");
        }

        if (ScreenPresence.Hidden(_settingsService.Settings, config) || !_widgetRegistry.IsAvailableForSession(config, _settingsService.Settings))
        {
            throw new InvalidOperationException($"Widget kind '{config.WidgetKind}' is disabled for the current session.");
        }

        config.IsDisabled = false;
        NormalizeWidgetBounds(config);

        ContentWidgetWindowPlan plan = factory.CreateContentWindowPlan(config);
        var window = factory.CreateContentWindow(plan);
        try
        {
            _themeService.TrackWindow(window);
            _contentWindowRegistration.Register(config.Id, window);
            RegisterStandaloneUnifiedFileSessionIfNeeded(
                config,
                window,
                plan.Content);
            RegisterCreatedSurfaceHost(
                config,
                window,
                prepareSurfacePromotionCandidate);
            ApplyCapsuleArrangementIfChanged(force: true);

            App.SubscribeWindowClosedOnce(window, () =>
            {
                IReadOnlyList<string> registeredIds = _contentWindowRegistration.Unregister(window);

                RemoveFileWidgetSessionsForHost(window);

                UnregisterSurfaceHost(window);
                // A late Closed event from a retired/replaced HWND must not
                // persist hidden state onto the replacement's config.
                if (registeredIds.Count == 0) return;
                WidgetConfig closedConfig = window.Config;
                if (IsDeleted(closedConfig.Id) || FindConfig(closedConfig.Id) is null)
                {
                    return;
                }

                if (_suppressClosedVisibilityPersistence.Contains(closedConfig.Id) ||
                    registeredIds.Any(_suppressClosedVisibilityPersistence.Contains))
                {
                    return;
                }

                if (_contentWidgets.Values.Any(candidate => ReferenceEquals(candidate, window)))
                {
                    return;
                }

                closedConfig.IsVisible = false;
                SetWidgetGroupVisibility(closedConfig, isVisible: false);
                _settingsService.SaveDebounced();
            });

            if (keepPreparedForAnimation && showRaisedWhileInitializing)
            {
                window.PrepareTrayShowAnimationForCurrentTopology();
                QueueDeferredContentInitialization(config, window);
                return window;
            }

            bool presentedDuringLoad = !keepPreparedForAnimation && !revealAfterCreate &&
                !prepareSurfacePromotionCandidate && _pendingStartupShells.Contains(config) &&
                await window.TryPresentPendingStartupShellAsync(cancellationToken);
            if (!presentedDuringLoad)
                await window.ContentReadyTask.WaitAsync(cancellationToken);
            if (window.IsClosing || App.IsShuttingDown) return window;
            RestoreWidgetGroupTransientState(config.Id);
            if (presentedDuringLoad) return window;
            if (revealAfterCreate)
            {
                // A newly-created window has exactly one first-presentation
                // path. Showing it at the desktop layer first and immediately
                // raising it detached/re-attached the Explorer owner while the
                // HWND was already visible, which could flash the whole desktop.
                window.PrepareSingleWidgetShowAnimation();
                window.ShowPreparedRaisedFromTray(deferRevealUntilAnimationReady: true);
                window.PlayTrayShowAnimation();
            }
            else if (!keepPreparedForAnimation)
            {
                window.PrepareTrayShowAnimationForCurrentTopology();
                window.ShowPreparedAtDesktopLayer();
                window.CompleteTrayShowWithoutAnimation();
            }
            else
            {
                window.PrepareTrayShowAnimationForCurrentTopology();
            }
        }
        catch
        {
            _contentWindowRegistration.Unregister(window);
            RemoveFileWidgetSessionsForHost(window);
            try { UnregisterSurfaceHost(window); }
            catch (Exception cleanupError)
            {
                App.Log($"[WidgetManager] Failed to unregister content surface after creation error: {cleanupError}");
            }
            CloseFailedCreatedWindow(
                config.Id,
                window,
                preserveVisibility: cancellationToken.CanBeCanceled);
            throw;
        }

        return window;
    }

    private void RegisterStandaloneUnifiedFileSessionIfNeeded(
        WidgetConfig config,
        ContentWidgetWindow window,
        DeskBox.Contracts.IWidgetContent? content)
    {
        if (config.WidgetKind != WidgetKind.File ||
            WidgetGroupSettings.FindByMember(
                _settingsService.Settings,
                config.Id) is not null ||
            content is not FileWidgetContentAdapter fileAdapter)
        {
            return;
        }

        if (_contentWidgets.TryGetValue(config.Id, out var registeredWindow) &&
            !ReferenceEquals(registeredWindow, window))
            throw new InvalidOperationException(
                $"File session host does not match the active content window for '{config.Id}'.");

        bool newHost = !_fileWidgets.TryGetValue(config.Id, out var previous) ||
            !ReferenceEquals(previous.Host, window);
        var session = new FileWidgetSession(window, fileAdapter);
        if (!_fileSessionRegistration.RegisterOrReplace(config.Id, session)) return;
        if (newHost) _fileWidgetHostDiagnostics.RecordUnifiedCreation();
        App.LogVerbose(
            $"[WidgetManager] {(newHost ? "Registered" : "Rebound")} unified standalone file session " +
            $"widget={config.Id} hwnd=0x{window.WindowHandle.ToInt64():X}");
    }

    private List<string> RemoveFileWidgetSessionsForHost(
        IDesktopWidgetWindow window)
    {
        return window is ContentWidgetWindow host
            ? _fileSessionRegistration.UnregisterHost(host).ToList()
            : [];
    }

    private void CloseFailedCreatedWindow(
        string widgetId,
        IDesktopWidgetWindow window,
        bool preserveVisibility)
    {
        if (preserveVisibility)
        {
            _suppressClosedVisibilityPersistence.Add(widgetId);
        }

        try
        {
            window.CloseWindow();
        }
        catch
        {
        }
        finally
        {
            if (preserveVisibility)
            {
                _suppressClosedVisibilityPersistence.Remove(widgetId);
            }
        }
    }

    private void QueueDeferredContentInitialization(
        WidgetConfig config,
        ContentWidgetWindow window)
    {
        App.UiDispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Yield();
            try
            {
                await window.ContentReadyTask;
                RestoreWidgetGroupTransientState(config.Id);
            }
            catch (Exception ex)
            {
                App.Log(
                    $"[WidgetManager] Failed to initialize content widget " +
                    $"'{config.Name}' ({config.Id}) after show: {ex}");
                if (_contentWidgets.TryGetValue(config.Id, out var currentWindow) &&
                    ReferenceEquals(currentWindow, window))
                {
                    _contentWindowRegistration.UnregisterIfMatch(config.Id, window);
                    RemoveFileWidgetSessionsForHost(window);
                    EnsureXamlLoopLifelineAction?.Invoke();
                    try
                    {
                        window.Close();
                    }
                    catch
                    {
                    }
                }
            }
        });
    }


    private void NormalizeWidgetBounds(WidgetConfig config)
    {
        // Elastic projection may legitimately size a widget below the
        // preferred minimum under extreme shrink; re-clamping to it here
        // would push the widget over its neighbours on the work area.
        double width = double.IsFinite(config.Width)
            ? Math.Max(WidgetElasticLayout.AbsoluteMinWidgetSizeDips, config.Width)
            : SettingsService.DefaultWidgetWidth;
        double height = double.IsFinite(config.Height)
            ? Math.Max(WidgetElasticLayout.AbsoluteMinWidgetSizeDips, config.Height)
            : SettingsService.DefaultWidgetHeight;
        bool sizeChanged = config.Width != width || config.Height != height;
        config.Width = width;
        config.Height = height;
        if (!WidgetPositioningService.InitializeWindowPlacement(config) && !sizeChanged)
        {
            return;
        }

        _settingsService.UpdateWidget(config, notifySubscribers: false);
    }

}
