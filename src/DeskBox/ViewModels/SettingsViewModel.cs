using System.Globalization;
using System.Collections.ObjectModel;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace DeskBox.ViewModels;

/// <summary>
/// ViewModel for the settings window.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private const string ThemeSystem = "System";
    private const string ThemeLight = "Light";
    private const string ThemeDark = "Dark";
    private const string TrayIconStyleSystem = "System";
    private const string TrayIconStyleColorful = "Colorful";
    private const string TrayIconStyleBlack = "Black";
    private const string TrayIconStyleWhite = "White";
    private const string CornerSquare = SettingsService.WidgetCornerPreferenceSquare;
    private const string CornerSmall = SettingsService.WidgetCornerPreferenceSmall;
    private const string CornerRound = SettingsService.WidgetCornerPreferenceRound;
    private const string CornerLarge = SettingsService.WidgetCornerPreferenceLarge;
    private const string MaterialMica = SettingsService.WidgetMaterialTypeMica;
    private const string MaterialMicaAlt = SettingsService.WidgetMaterialTypeMicaAlt;
    private const string MaterialAcrylic = SettingsService.WidgetMaterialTypeAcrylic;
    private const string MaterialAcrylicBase = SettingsService.WidgetMaterialTypeAcrylicBase;
    private const string MaterialSolid = SettingsService.WidgetMaterialTypeSolid;
    private const string BorderColorNeutral = SettingsService.WidgetBorderColorModeNeutral;
    private const string BorderColorAccent = SettingsService.WidgetBorderColorModeAccent;
    private const string BorderColorNone = SettingsService.WidgetBorderColorModeNone;
    private const string BorderNone = SettingsService.WidgetBorderStyleNone;
    private const string BorderThin = SettingsService.WidgetBorderStyleThin;
    private const string BorderMedium = SettingsService.WidgetBorderStyleMedium;
    private const string BorderThick = SettingsService.WidgetBorderStyleThick;
    private const string RepositoryUrl = "https://github.com/Tianyu199509/DeskBox";
    private const string OfficialWebsiteUrl = "https://deskbox.fun";
    private const string MicrosoftStoreProductId = "9PBZSNB4D69H";
    internal static (string App, string Web) SupportBadgeStoreLinks { get; } = CreateStoreLinks("deskbox_support_badge");
    internal static (string App, string Web) UpdatePolicyStoreLinks { get; } = CreateStoreLinks("deskbox_update_policy");

    private static (string App, string Web) CreateStoreLinks(string campaignId) =>
        ($"ms-windows-store://pdp/?ProductId={MicrosoftStoreProductId}&cid={campaignId}",
         $"https://apps.microsoft.com/detail/{MicrosoftStoreProductId}?cid={campaignId}");

    private readonly SettingsService _settingsService;
    private readonly ThemeService _themeService;
    private readonly DeskBox.Contracts.IQuickCaptureSettings _quickCaptureSettings;
    private readonly DeskBox.Features.QuickCapture.QuickCaptureSettingsViewModel _quickCaptureSettingsEditor;
    private readonly DeskBox.Features.Weather.WeatherSettingsViewModel _weatherSettings;
    private readonly DeskBox.Features.Appearance.AppearanceSettingsViewModel _appearanceSettings;
    private readonly DeskBox.Features.Capsule.CapsuleSettingsViewModel _capsuleSettings;
    private readonly DeskBox.Features.Interaction.InteractionSettingsViewModel _interactionSettings;
    private readonly DeskBox.Features.FileDisplay.FileDisplaySettingsViewModel _fileDisplaySettings;
    private readonly DeskBox.Features.FileStack.FileStackSettingsViewModel _fileStackSettings;
    private readonly DeskBox.Features.GroupNavigation.GroupNavigationSettingsViewModel _groupNavigationSettings;
    private readonly DeskBox.Features.FeatureWidgets.FeatureWidgetsSettingsViewModel _featureWidgetsSettings;
    private readonly DeskBox.Features.Music.MusicSettingsViewModel _musicSettings;
    private readonly DeskBox.Features.ManagedStorage.ManagedStorageSettingsViewModel _managedStorageSettings;
    private readonly DeskBox.Features.Maintenance.MaintenanceSettingsViewModel _maintenanceSettings;
    // The performance section's binding surface (incl. the General
    // section's inline preset combo) lives on the performance editor
    // (batch 50); the shell keeps it for the settings-broadcast refresh
    // and the language-change relocalization below.
    private readonly DeskBox.Features.Performance.PerformanceSettingsViewModel _performanceSettings;
    private readonly ISettingsHotkeyActions _hotkeyActions;
    private readonly ISettingsWidgetActions _widgetActions;
    private readonly ISettingsAppActions _appActions;
    private readonly ISettingsDataActions _dataActions;
    // The backup family's binding surface and visit state machine live on
    // the backup editor (batch 49); the shell keeps it for the settings-
    // broadcast refresh and the diagnostics pushes below.
    private readonly DeskBox.Features.Backup.BackupSettingsViewModel _backupSettings;
    private readonly LocalizationService _localizationService;
    private readonly WidgetContentFactory _widgetContentFactory;
    private readonly IAppUpdateService _appUpdateService;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool _isDisposed;
    private CancellationTokenSource? _updateOperationCts;
    private AppUpdateManifest? _availableUpdateManifest;
    private AppUpdateManifest? _latestUpdateManifest;
    private bool _showManualUpdateFallback;
    private bool _lastUpdateDownloadFailed;
    // Guards the event mirror against double-applying a download this VM
    // started itself (its own await path already applies the result).
    private bool _isVmDownloadInFlight;
    private bool _updateActivityDismissed;
    // Captured at construction (UI thread); the service's download events
    // can arrive from background threads and must marshal back.
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcherQueue =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private long _updateBytesReceived;
    private long? _updateTotalBytes;
    private Color _currentAccentColor;
    private string _selectedLanguage = SettingsService.LanguageSystem;
    private bool _useSystemAccentColor;
    private string _managedStorageRootPath = SettingsService.GetDefaultManagedStorageRootPath();
    private QuickAccessPinState _quickAccessPinState = QuickAccessPinState.Unknown;
    private bool _isQuickAccessBusy;
    private StartupRegistrationState _autoStartState =
        StartupRegistrationState.NotRegistered;
    private DragDropPermissionDiagnostic? _dragDropPermissionDiagnostic;
    private bool _isRestoringDefaults;
    private bool _isApplyingSettingsSnapshot;
    private bool _isUpdatingHoverButtonActionSelection;

    private string[]? _cachedLanguageDisplayNames;

    [ObservableProperty] public partial bool AutoStart { get; set; }
    private bool _autoStartUsedFallback;
    private bool _autoStartOperationFailed;
    private long _autoStartOperationSequence;
    private int _autoStartMutationInFlight;
    // Captured from persisted settings BEFORE the first live OS status probe
    // arrives so "persisted preference was ON, but the OS registration is gone"
    // surfaces ExternallyRemoved without misfiring when the user turns it OFF.
    private bool? _autoStartPreferenceAtLoad;
    private StartupOperationResult? _startupDetails;
    internal string? StartupSwitchTarget => _startupDetails is { CanSwitchInstallation: true }
        ? _startupDetails.ConflictingExecutable : null;
    public Visibility AutoStartSwitchVisibility => StartupSwitchTarget is not null
        ? Visibility.Visible : Visibility.Collapsed;

    public string AutoStartStatusText
    {
        get
        {
            string? key = ResolveAutoStartStatusKey(_autoStartState, _autoStartUsedFallback,
                _autoStartOperationFailed, _autoStartPreferenceAtLoad);
            if (_startupDetails?.ConflictingExecutable is { Length: > 0 } target)
            {
                string failure = _autoStartOperationFailed
                    ? _localizationService.T("Settings.AutoStart.ChangeFailed") + "\n" : "";
                return failure + _localizationService.T("Settings.AutoStart.Conflict") + "\n" + target;
            }
            string status = key is null ? "" : _localizationService.T(key);
            if (_autoStartState != StartupRegistrationState.Enabled) return status;

            string? hidden = _interactionSettings.LayerMode == WidgetLayerModes.QuickReveal
                ? "Settings.WidgetLayerMode.QuickReveal" : SilentStartup ? "Settings.SilentStartup.Title" : null;
            if (hidden is null) return status;
            return (status.Length > 0 ? status + "\n" : "") + _localizationService.T(hidden) + " · " +
                _localizationService.T("Settings.SilentStartup.Description");
        }
    }

    internal static string? ResolveAutoStartStatusKey(
        StartupRegistrationState state,
        bool usedFallback,
        bool operationFailed,
        bool? preferenceAtLoad) =>
        state switch
        {
            StartupRegistrationState.DisabledByUser => "Settings.AutoStart.WindowsDisabled",
            StartupRegistrationState.DisabledByTaskScheduler => "Settings.AutoStart.TaskDisabled",
            StartupRegistrationState.Pending => "Settings.AutoStart.Pending",
            StartupRegistrationState.Enabled when usedFallback => "Settings.AutoStart.Fallback",
            _ when operationFailed => "Settings.AutoStart.ChangeFailed",
            StartupRegistrationState.PathMismatch => "Settings.AutoStart.Conflict",
            StartupRegistrationState.BlockedOrFailed => "Settings.AutoStart.Failed",
            StartupRegistrationState.NotRegistered when preferenceAtLoad == true =>
                "Settings.AutoStart.ExternallyRemoved",
            _ => null
        };
    public Visibility AutoStartStatusVisibility => string.IsNullOrEmpty(AutoStartStatusText)
        ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AutoStartSystemSettingsVisibility =>
        _autoStartState == StartupRegistrationState.DisabledByUser
            ? Visibility.Visible
            : Visibility.Collapsed;
    [ObservableProperty] public partial bool AutoCheckForUpdates { get; set; } = true;
    [ObservableProperty] public partial bool ShowReleaseNotesAfterUpdate { get; set; } = true;
    [ObservableProperty] public partial bool AutoDownloadUpdates { get; set; } = true;
    [ObservableProperty] public partial bool AutoSwitchUpdateRoute { get; set; } = true;
    [ObservableProperty] public partial bool ShowUpdateToastNotification { get; set; } = true;
    [ObservableProperty] public partial bool SilentStartup { get; set; }
    [ObservableProperty] public partial bool ShowHoverButtons { get; set; } = true;
    [ObservableProperty] public partial bool ShowHoverActionLockPosition { get; set; }
    [ObservableProperty] public partial bool ShowHoverActionLockSize { get; set; }
    [ObservableProperty] public partial bool ShowHoverActionAdd { get; set; } = true;
    [ObservableProperty] public partial bool ShowHoverActionMore { get; set; } = true;
    [ObservableProperty] public partial bool ShowHoverActionDelete { get; set; } = true;
    [ObservableProperty] public partial bool IsCheckingForUpdates { get; set; }
    [ObservableProperty] public partial bool IsDownloadingUpdate { get; set; }
    [ObservableProperty] public partial string UpdateStatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string UpdateDetailText { get; set; } = string.Empty;
    [ObservableProperty] public partial double UpdateProgressValue { get; set; }

    public SettingsViewModel(
        SettingsService settingsService,
        ThemeService themeService,
        DeskBox.Features.Todo.TodoSettingsViewModel todoSettings,
        DeskBox.Features.Weather.WeatherSettingsViewModel weatherSettings,
        DeskBox.Features.Backup.BackupSettingsViewModel backupSettings,
        DeskBox.Contracts.IQuickCaptureSettings quickCaptureSettings,
        DeskBox.Features.QuickCapture.QuickCaptureSettingsViewModel quickCaptureSettingsEditor,
        DeskBox.Features.Appearance.AppearanceSettingsViewModel appearanceSettings,
        DeskBox.Features.Capsule.CapsuleSettingsViewModel capsuleSettings,
        DeskBox.Features.Interaction.InteractionSettingsViewModel interactionSettings,
        DeskBox.Features.FileDisplay.FileDisplaySettingsViewModel fileDisplaySettings,
        DeskBox.Features.FileStack.FileStackSettingsViewModel fileStackSettings,
        DeskBox.Features.GroupNavigation.GroupNavigationSettingsViewModel groupNavigationSettings,
        DeskBox.Features.FeatureWidgets.FeatureWidgetsSettingsViewModel featureWidgetsSettings,
        DeskBox.Features.Music.MusicSettingsViewModel musicSettings,
        DeskBox.Features.ManagedStorage.ManagedStorageSettingsViewModel managedStorageSettings,
        DeskBox.Features.Maintenance.MaintenanceSettingsViewModel maintenanceSettings,
        DeskBox.Features.Performance.PerformanceSettingsViewModel performanceSettings,
        ISettingsHotkeyActions hotkeyActions,
        ISettingsWidgetActions widgetActions,
        ISettingsAppActions appActions,
        ISettingsDataActions dataActions,
        LocalizationService? localizationService = null,
        IAppUpdateService? appUpdateService = null)
    {
        _settingsService = settingsService;
        _todoSettings = todoSettings;
        _todoSettings.PropertyChanged += OnTodoSettingsPropertyChanged;
        _backupSettings = backupSettings;
        _quickCaptureSettings = quickCaptureSettings;
        _quickCaptureSettingsEditor = quickCaptureSettingsEditor;
        _weatherSettings = weatherSettings;
        _appearanceSettings = appearanceSettings;
        _capsuleSettings = capsuleSettings;
        _interactionSettings = interactionSettings;
        _fileDisplaySettings = fileDisplaySettings;
        _fileStackSettings = fileStackSettings;
        _groupNavigationSettings = groupNavigationSettings;
        _featureWidgetsSettings = featureWidgetsSettings;
        _musicSettings = musicSettings;
        _managedStorageSettings = managedStorageSettings;
        _maintenanceSettings = maintenanceSettings;
        _performanceSettings = performanceSettings;
        _hotkeyActions = hotkeyActions;
        _widgetActions = widgetActions;
        _appActions = appActions;
        _dataActions = dataActions;
        _themeService = themeService;
        _localizationService = localizationService ?? new LocalizationService(settingsService);
        _widgetContentFactory = new WidgetContentFactory(_localizationService);
        _appUpdateService = appUpdateService ?? AppUpdateServiceFactory.Create(AppDistributionService.Current, () => settingsService.Settings.Core.AutoSwitchUpdateRoute);
        // The service owns download state so a background auto-download is
        // visible here too; the mirror skips results this VM initiated.
        _appUpdateService.DownloadProgressChanged += OnServiceDownloadProgress;
        _appUpdateService.DownloadCompleted += OnServiceDownloadCompleted;
        if (_appUpdateService.IsDownloadInProgress)
        {
            IsDownloadingUpdate = true;
            UpdateStatusText = _localizationService.Format(
                "Settings.Update.Status.Downloading",
                _availableUpdateManifest?.Version ?? string.Empty);
            UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloading");
        }
        _isRestoringDefaults = true;
        UpdateStatusText = _localizationService.T("Settings.Update.Status.Ready");
        UpdateDetailText = GetReadyUpdateDetailText();

        var settings = settingsService.Settings;
        _selectedLanguage = LocalizationService.NormalizeLanguageSetting(settings.Language);

        _useSystemAccentColor = !string.Equals(settings.AccentColorMode, ThemeService.AccentModeCustom, StringComparison.OrdinalIgnoreCase);
        _autoStartPreferenceAtLoad = settings.Core.AutoStart;
        AutoStart = settings.Core.AutoStart;
        _autoStartState = settings.Core.AutoStart
            ? StartupRegistrationState.Enabled
            : StartupRegistrationState.NotRegistered;
        AutoCheckForUpdates = settings.AutoCheckForUpdates;
        ShowReleaseNotesAfterUpdate = settings.ShowReleaseNotesAfterUpdate;
        AutoDownloadUpdates = settings.AutoDownloadUpdates;
        AutoSwitchUpdateRoute = settings.Core.AutoSwitchUpdateRoute;
        ShowUpdateToastNotification = settings.ShowUpdateToastNotification;
        SilentStartup = settings.SilentStartup;
        ShowHoverButtons = settings.ShowHoverButtons;
        ApplyHoverButtonActionSelection(settings.WidgetHoverButtonActions);
        // The file-stack section's presentation (including the custom-rule
        // collection and its aggregation) lives on the file-stack editor now
        // (batch 45); its constructor syncs itself from the coordinator
        // snapshot. The rule-preview entries are widget items at first, and
        // the shell pushes the freshly scanned disk entries whenever the
        // section is entered.
        _fileStackPreviewEntries = BuildFileStackPreviewEntries(includeMappedFolders: false);
        _fileStackSettings.UpdatePreviewEntries(_fileStackPreviewEntries);
        // The capsule family's presentation lives on the capsule editor now
        // (batch 44); its constructor syncs itself from the coordinator
        // snapshots, and the widget/group override projection is pushed in
        // right after the editor fields are wired below.
        // The Todo section's presentation (layout, tabs, content editor,
        // reminders, footer display) and the Weather section's presentation
        // (location mode, city search, units, view, skin, data source,
        // refresh interval, display toggles) live on their section editors
        // now (batches 47/48); their constructors sync themselves from the
        // coordinator snapshots.
        _isRestoringDefaults = false;
        _managedStorageRootPath = settings.DefaultManagedStorageRootPath;

        ApplyCachedUpdateResult();
        RefreshAccentPreview();
        RefreshDragDropPermissionDiagnostic();
// The managed-storage editor shows the quick-access card; project the initial
// unknown state now and let the async refresh push the live pin state.
// Weather nearby-city / WindowsLocation lookup is deferred until the user
// actually opens WeatherSettings so SettingsHost startup never probes Geo-IP.
PushQuickAccessPresentation();
_ = RefreshQuickAccessStateAsync();
        _settingsService.SettingsChanged += OnSettingsChanged;
        _quickCaptureSettings.Changed += OnQuickCaptureSettingsChanged;
        _themeService.AppearanceChanged += OnAppearanceChanged;
        _localizationService.LanguageChanged += OnLanguageChanged;

        // Quick Capture-section host linkages: the editor owns the section's
        // binding surface (its constructor syncs itself from the coordinator
        // snapshots); the shell answers text-size commits with the shared
        // appearance save pass (preview + debounced persistence, incl. the
        // slider-drag suppression flags).
        _quickCaptureSettingsEditor.ListTextSizeCommitted += OnQuickCaptureListTextSizeCommitted;
        _quickCaptureSettingsEditor.ContentTextSizeCommitted += OnQuickCaptureContentTextSizeCommitted;

        // Todo-section text-size commits follow the same contract as Quick
        // Capture: the editor persists the raw override values and the shell
        // answers with the shared appearance save pass so slider-drag
        // suppression and per-widget previews keep their original timing.
        _todoSettings.ListTextSizeCommitted += OnTodoListTextSizeCommitted;
        _todoSettings.ContentTextSizeCommitted += OnTodoContentTextSizeCommitted;

        // Weather-section host linkage (batch 48): the editor owns the
        // section's binding surface and persisted writes; the shell answers
        // user location-mode edits by re-running the Windows location
        // lookup and pushing the status line back into the editor.
        _weatherSettings.AutoLocationUserChanged += OnWeatherAutoLocationUserChanged;

        // Interaction-section host linkages: the editor owns the section's
        // binding surface and persisted writes, the shell still owns the
        // host-side effects that ran around the legacy facade writes. The
        // handlers live in the partials that already carried them.
        _interactionSettings.LayerModeUserChanged += OnInteractionLayerModeUserChanged;
        _interactionSettings.ShowDesktopBehaviorUserChanged += OnInteractionShowDesktopBehaviorUserChanged;
        _interactionSettings.SnapEnabledUserChanged += OnInteractionSnapEnabledUserChanged;
        _interactionSettings.SnapSpacingUserChanged += OnInteractionSnapSpacingUserChanged;
        _interactionSettings.HotkeyEnabledUserChanged += OnInteractionHotkeyEnabledUserChanged;
        _interactionSettings.FileItemContextMenuEnabledUserChanged += OnInteractionFileItemContextMenuUserChanged;
        _interactionSettings.UpdateHoverButtonActionsSummary(BuildHoverButtonActionsSummary());

        // Appearance-section host linkages: the editor owns the section
        // family's binding surface and persisted writes, the shell still owns
        // the live-preview orchestration and the theme/accent/group-nav state
        // machines. The handlers live in the appearance-options partial.
        _appearanceSettings.AppearanceValueCommitted += OnAppearanceValueCommitted;
        _appearanceSettings.TextSizeCommitted += OnAppearanceTextSizeCommitted;
        _appearanceSettings.LayoutDensityMarkedCustom += OnAppearanceLayoutDensityMarkedCustom;
        _appearanceSettings.ThemeUserChanged += OnAppearanceThemeUserChanged;
        _appearanceSettings.TrayIconStyleUserChanged += OnAppearanceTrayIconStyleUserChanged;
        _appearanceSettings.AccentColorSourceUserChanged += OnAppearanceAccentColorSourceUserChanged;
        _appearanceSettings.AccentColorUserChanged += OnAppearanceAccentColorUserChanged;
        PushAppearanceHostEnvironment();
        PushAppearanceThemeSelection();

        // Group-navigation and capsule host linkages (batch 44): the editors
        // own the section binding surfaces; the shell answers user edits with
        // the explicit widget-group presentation notification and rebuilds
        // the pushed existing-groups / override projections.
        _groupNavigationSettings.PresentationUserChanged += OnGroupNavigationPresentationUserChanged;
        _appActions.AutoStartStateChanged += OnStartupServiceStateChanged;
        _ = RefreshAutoStartStateAsync();
        NotifyExistingWidgetGroupPropertiesChanged();
        NotifyCapsuleOverridePropertiesChanged();
    }

    private void OnStartupServiceStateChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        DeskBox.Platform.UiDispatch.RunOrDefer(() =>
        {
            if (!_isDisposed)
            {
                RefreshAutoStartState();
            }
        });
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        await _settingsService.SaveAsync();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _todoSettings.PropertyChanged -= OnTodoSettingsPropertyChanged;
        _todoSettings.Dispose();
        _backupSettings.Dispose();
        _lifetimeCts.Cancel();
        _updateOperationCts?.Cancel();
        _updateOperationCts?.Dispose();
        _quickCaptureSettings.Changed -= OnQuickCaptureSettingsChanged;

        _settingsService.SettingsChanged -= OnSettingsChanged;
        _themeService.AppearanceChanged -= OnAppearanceChanged;
        _localizationService.LanguageChanged -= OnLanguageChanged;
        _weatherSettings.AutoLocationUserChanged -= OnWeatherAutoLocationUserChanged;
        _appActions.AutoStartStateChanged -= OnStartupServiceStateChanged;
        // Cancel the live city search; its owning invocation disposes the
        // source in its own finally once it unwinds on the canceled token
        // (the field is only non-null while a search invocation runs).
        _citySearchCts?.Cancel();
        _citySearchService?.Dispose();
        _lifetimeCts.Dispose();
    }

    private void OnAppearanceChanged()
    {
        RefreshAccentPreview();
    }

    private void RefreshAccentPreview()
    {
        _currentAccentColor = _themeService.GetEffectiveAccentColor();
        // The accent card lives on the appearance editor; push the effective
        // color and mode projection instead of mirroring shell properties.
        PushAppearanceAccentPresentation();
    }

    private static string FormatNumber(double value, int decimals)
    {
        string format = decimals <= 0 ? "0" : $"0.{new string('#', decimals)}";
        return value.ToString(format, CultureInfo.CurrentCulture);
    }

    public string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Format(CultureInfo.CurrentCulture, 
                $"{Math.Max(0, bytes)} {_localizationService.T("Size.Unit.Bytes")}", 
                CultureInfo.CurrentCulture);
        }

        var units = new[] 
        {
            _localizationService.T("Size.Unit.KB"),
            _localizationService.T("Size.Unit.MB"),
            _localizationService.T("Size.Unit.GB")
        };
        double value = bytes;
        int unitIndex = -1;
        do
        {
            value /= 1024d;
            unitIndex++;
        }
        while (value >= 1024d && unitIndex < units.Length - 1);

        return string.Format(CultureInfo.CurrentCulture, 
            $"{value:0.#} {units[unitIndex]}", 
            CultureInfo.CurrentCulture);
    }

    private void SaveAppearanceChange()
    {
        if (DeferAppearancePersistence)
        {
            _settingsService.RequestAppearancePreview();
            return;
        }

        if (!SuppressAppearanceNotifications)
        {
            _settingsService.RequestAppearancePreview();
        }

        _settingsService.SaveDebounced(
            notifySubscribers: !SuppressAppearanceNotifications,
            changeKind: SettingsChangeKind.Appearance);
    }

}
