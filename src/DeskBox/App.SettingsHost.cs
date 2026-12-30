using System.Diagnostics;

namespace DeskBox;

using DeskBox.Contracts;
using DeskBox.Features.QuickCapture;
using DeskBox.Models;
using DeskBox.Services;

/// <summary>
/// The real settings host (batch 3c-3b): a second DeskBox.exe instance
/// launched as <c>DeskBox.exe --settings &lt;mainPid&gt;</c> shows the actual
/// settings window in its own process, so closing the window exits the
/// process and releases everything the old hide-and-reuse window kept
/// resident. Everything host-side runs over the settings IPC pipe: settings
/// commits travel through the remote persistence sink, host commands through
/// the remote facades, and the main process pushes reloads, hotkey
/// registration changes, and backup/update events back.
/// </summary>
public partial class App
{
    /// <summary>
    /// Command-line contract of the settings host. Exact token match only —
    /// a Contains check would also swallow the jump list's --open-settings.
    /// </summary>
    internal const string SettingsHostLaunchArgument = "--settings";

    internal sealed class SettingsHostLaunch
    {
        internal const string Argument = SettingsHostLaunchArgument;

        internal static bool IsSettingsHostLaunch(string[] arguments)
        {
            for (int i = 1; i < arguments.Length; i++)
            {
                if (string.Equals(arguments[i], Argument, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Parses "--settings &lt;pid&gt;"; returns 0 when the pid is missing or
        /// malformed (the host exits with a log line in that case).
        /// </summary>
        internal static int TryGetMainProcessId(string[] arguments)
        {
            for (int i = 1; i < arguments.Length - 1; i++)
            {
                if (string.Equals(arguments[i], Argument, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(arguments[i + 1], out int pid) &&
                    pid > 0)
                {
                    return pid;
                }
            }

            return 0;
        }

        internal static bool IsBareSettingsArgumentWithoutPid(string[] arguments) =>
            IsSettingsHostLaunch(arguments) && TryGetMainProcessId(arguments) == 0;

        /// <summary>The value after "--settings-section", or null (spawn deep link).</summary>
        internal static string? TryGetSectionArgument(string[] arguments) =>
            TryGetValueAfter(arguments, "--settings-section");

        /// <summary>The value after "--settings-glance", or null (spawn deep link).</summary>
        internal static string? TryGetGlanceArgument(string[] arguments) =>
            TryGetValueAfter(arguments, "--settings-glance");

        /// <summary>Whether the one-click-update flag rides the launch (spawn intent).</summary>
        internal static bool HasOneClickUpdateArgument(string[] arguments)
        {
            for (int i = 1; i < arguments.Length; i++)
            {
                if (string.Equals(arguments[i], OneClickUpdateArgument, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The value after the install-result argument, normalized like the
        /// main process's own --update-install-result parser (spawn intent).
        /// </summary>
        internal static string? TryGetInstallResultArgument(string[] arguments)
        {
            string? raw = TryGetValueAfter(arguments, InstallResultArgument);
            return string.IsNullOrWhiteSpace(raw) ? null : NormalizeUpdateInstallOutcome(raw);
        }

        internal const string SectionArgument = "--settings-section";
        internal const string GlanceArgument = "--settings-glance";
        internal const string OneClickUpdateArgument = "--settings-one-click-update";
        internal const string InstallResultArgument = "--settings-install-result";

        private static string? TryGetValueAfter(string[] arguments, string name)
        {
            for (int i = 1; i < arguments.Length - 1; i++)
            {
                if (string.Equals(arguments[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return arguments[i + 1];
                }
            }

            return null;
        }
    }

    private bool _isSettingsHost;

    // Spawn-to-shown trace for the measurement script and crash diagnosis,
    // in the temp directory so it never touches the data root.
    private static readonly long SettingsHostBaselineTimestamp = Stopwatch.GetTimestamp();

    internal static void SettingsHostTrace(string marker)
    {
        double elapsedMs =
            (Stopwatch.GetTimestamp() - SettingsHostBaselineTimestamp) * 1000.0 /
            Stopwatch.Frequency;
        string line = $"{DateTimeOffset.UtcNow:O} +{elapsedMs:F0}ms pid={Environment.ProcessId} {marker}{Environment.NewLine}";
        _ = Task.Run(() =>
        {
            try
            {
                string logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deskbox-settings-host.log");
                if (System.IO.File.Exists(logPath) && new System.IO.FileInfo(logPath).Length > 512 * 1024)
                {
                    System.IO.File.WriteAllText(logPath, line);
                }
                else
                {
                    System.IO.File.AppendAllText(logPath, line);
                }
            }
            catch (Exception)
            {
                // Trace logging must never take the host down.
            }
        });
    }

    internal bool IsSettingsHost => _isSettingsHost;
}

public partial class App
{
    private SettingsIpcClient? _settingsHostClient;
    private int _settingsHostMainProcessId;
    private string[] _settingsHostLaunchArguments = [];
    private bool _settingsHostExitStarted;
    private Views.SettingsWindow? _settingsHostWindow;
    private RemoteSearchConnectionClient? _settingsHostEverythingConnection;

    private SettingsService? SettingsHostSettingsService { get; set; }

    private LocalizationService? SettingsHostLocalizationService { get; set; }

    /// <summary>
    /// App-constructor branch for the settings host: initialize XAML only.
    /// The LogPath static initializer has already switched to the host log
    /// file, and every primary-instance responsibility below this branch
    /// (AUMID, activation event, single-instance mutex, watchdog, elevation
    /// gate, DI container) stays skipped.
    /// </summary>
    private void InitializeSettingsHost(string[]? launchArguments = null)
    {
        _isSettingsHost = true;
        _settingsHostLaunchArguments = launchArguments is { Length: > 0 }
            ? launchArguments
            : Environment.GetCommandLineArgs();
        UnhandledException += (_, eventArgs) =>
        {
            Log($"[SettingsHost] Unhandled exception: {eventArgs.Message}");
            if (eventArgs.Exception is { } unhandled)
            {
                Log($"[SettingsHost] Unhandled exception detail: {unhandled}");
            }

            eventArgs.Handled = true;
        };
        // Companion UI hosts must never be saved or relaunched across OS reboots/updates
        // by Windows Winlogon RestartApps or Restart Manager.
        OptOutCompanionProcessFromOsRestart();

        // Group the host window with the main app's taskbar button (without
        // touching the Start Menu shortcut — see RegisterProcessAppUserModelIdOnly).
        JumpListService.RegisterProcessAppUserModelIdOnly();
        SettingsHostTrace("branch-entered");
        Log("[SettingsHost] Constructor branch entered");
        try
        {
            InitializeComponent();
            Log("[SettingsHost] InitializeComponent completed");
        }
        catch (Exception ex)
        {
            Log(
                $"[SettingsHost] InitializeComponent failed: {ex.GetType().FullName} " +
                $"(0x{ex.HResult:X8}): {ex.Message}{Environment.NewLine}{ex}");
            DrainLogQueue();
            throw;
        }
    }

    /// <summary>
    /// OnLaunched branch of the settings host: connect to the main process,
    /// build the host-side service subset, show the real settings window,
    /// and arm the main-process watchdog. Runs on the UI thread.
    /// </summary>
    private async void LaunchSettingsHostAsync()
    {
        try
        {
            UiDispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (UiDispatcherQueue is not null)
            {
                DeskBox.Platform.UiDispatch.MarkReady(UiDispatcherQueue);
            }
            DeskBox.Helpers.ImeCompositionGuard.EnsureGlobalFocusTracking();
            string[] effectiveArgs = _settingsHostLaunchArguments is { Length: > 0 }
                ? _settingsHostLaunchArguments
                : Environment.GetCommandLineArgs();
            _settingsHostMainProcessId = SettingsHostLaunch.TryGetMainProcessId(effectiveArgs);
            if (_settingsHostMainProcessId == 0)
            {
                Log("[SettingsHost] Missing main process id argument; exiting");
                ExitSettingsHost();
                return;
            }

            if (!ValidateLiveCompanionMainProcess(_settingsHostMainProcessId, out string mainPidRejectionReason))
            {
                Log($"[SettingsHost] Rejecting stale or mismatched mainPid={_settingsHostMainProcessId} ({mainPidRejectionReason}); exiting without showing window");
                ExitSettingsHost(mainProcessExited: true);
                return;
            }

            string pipeName = DeskBoxDataPathService.Current.SettingsIpcPipeName;
            Log($"[SettingsHost] OnLaunched entered mainPid={_settingsHostMainProcessId} pipe={pipeName}");

            SettingsIpcClient client;
            try
            {
                client = await SettingsIpcClient.ConnectAsync(
                    pipeName,
                    TimeSpan.FromMilliseconds(500),
                    attempts: 20);
            }
            catch (Exception ex)
            {
                Log(
                    $"[SettingsHost] IPC connect failed: {ex.GetType().FullName} " +
                    $"(0x{ex.HResult:X8}): {ex.Message}");
                ExitSettingsHost();
                return;
            }

            _settingsHostClient = client;
            // Batch R12 (sequence audit, defect E): a broken pipe with the
            // main process still alive used to leave this window running with
            // every subsequent command failing into the silent-loss chain.
            // The host is useless without the pipe — say so and exit in order.
            client.Disconnected += () =>
            {
                Log("[SettingsHost] Pipe disconnected while the main process lives; exiting host");
                UiDispatcherQueue?.TryEnqueue(ExitSettingsHost);
            };
            try
            {
                await RunSettingsHostBootAsync(client);
            }
            catch (Exception ex)
            {
                // A busy main process can make any boot step (load, VM
                // construction) throw — without this the host stayed alive with
                // no window (zombie) until the main process died (batch R5).
                // Log full type + HRESULT + stack trace because Native AOT resource-key
                // stripping leaves COMException.Message empty on missing WinUI modules.
                Log(
                    $"[SettingsHost] Boot failed: {ex.GetType().FullName} " +
                    $"(0x{ex.HResult:X8}): {ex.Message}{Environment.NewLine}{ex}");
                ExitSettingsHost();
            }
        }
        catch (Exception ex)
        {
            Log(
                $"[SettingsHost] Unhandled launch failure: {ex.GetType().FullName} " +
                $"(0x{ex.HResult:X8}): {ex.Message}{Environment.NewLine}{ex}");
            ExitSettingsHost();
        }
    }

    private async Task RunSettingsHostBootAsync(SettingsIpcClient client)
    {
        Log("[SettingsHost] IPC connected");
        var settings = new SettingsService(new RemoteSettingsPersistenceSink(client));
        Log("[SettingsHost] SettingsService constructed");

        // Boot adoption (batch R8): the host mirrors the MAIN process's
        // in-memory graph — always at least as fresh as disk — instead of
        // disk-loading. A corrupt settings.json + .bak pair must not seed a
        // defaults graph that a later host commit would push back over the
        // main process's healthy state, and the load-time store writes
        // (layout seed adoption, .bak promotion, legacy migration) belong
        // to the single writer. The payload carries the live widget-layout
        // slice inside the AppSettings graph.
        (bool snapshotOk, string? snapshotJson, string? snapshotError) =
            await client.RequestAsync(SettingsIpcMethods.SettingsSnapshot, HostPreferenceCommit.Protocol);
        if (!snapshotOk || string.IsNullOrEmpty(snapshotJson))
        {
            throw new InvalidOperationException(
                $"Settings snapshot unavailable: {snapshotError ?? "empty response"}");
        }

        settings.AdoptExternalSnapshot(snapshotJson);
        // A previous writer can treat even a preview as a recording or
        // desktop permission change. Exit before registering the mirror
        // for flush or previews. The resident process handles a pre-boot
        // exit by opening its own matching in-process settings window.
        if (!settings.SupportsHostPreferenceCommits)
            throw new InvalidOperationException("Settings writer lacks protected preference commits.");
        Log("[SettingsHost] Settings adopted from main-process snapshot");

        try
        {
            (bool hkOk, string? hkPayload, _) = await client.RequestAsync(SettingsIpcMethods.HotkeyState);
            if (hkOk &&
                SettingsIpcPayload.Decode(hkPayload, SettingsIpcJsonContext.Default.GlobalHotkeyRuntimeState)
                    is { } bootHotkeyState)
            {
                InfoTip.SetElevatedHotkeyNoticeSuppressed(bootHotkeyState.IsUIAccessActive);
            }
        }
        catch
        {
        }

        // Commit failures must reach the user, not just the host log: the
        // sink's refusal now raises PersistenceFailed (deep review R13, R12
        // debt ①), and the window banner keeps the user from editing a
        // surface that silently would not persist. The banner closes again
        // on the next successful commit — the recovery signal.
        settings.PersistenceFailed += failure =>
        {
            Log($"[SettingsHost] Settings commit failed ({failure.Operation}): {failure.Message}");
            UiDispatcherQueue?.TryEnqueue(() => _settingsHostWindow?.ShowSaveFailedBanner());
        };
        settings.PersistenceSucceeded += () =>
        {
            UiDispatcherQueue?.TryEnqueue(() => _settingsHostWindow?.DismissSaveFailedBanner());
        };
        settings.LocalPersistCompleted += _ =>
        {
            UiDispatcherQueue?.TryEnqueue(() => _settingsHostWindow?.DismissSaveFailedBanner());
        };

        // Auto-start reads and writes are owned by the MAIN process over IPC
        // (ISettingsAppActions.GetAutoStartStatusAsync / SetAutoStartEnabledAsync),
        // so the settings host never mutates Task Scheduler, registry Run keys,
        // or Store StartupTask directly.

        // Per-widget Glance data edits from the settings section ride the
        // IPC relay: the desktop widgets' live Changed listeners and the
        // glance store file both belong to the MAIN process. Without the
        // relay the host's direct file writes were invisible to open
        // widgets and could be silently reverted by the main store's
        // cached write-back (batch R8).
        GlanceWidgetStore.SaveRelay = async (widgetId, dataJson) =>
        {
            (bool ok, _, string? glanceError) = await client.RequestAsync(
                SettingsIpcMethods.WidgetGlanceApplyData,
                widgetId + "\n" + dataJson);
            if (!ok)
            {
                UiDispatcherQueue?.TryEnqueue(() => _settingsHostWindow?.ShowSaveFailedBanner());
                throw new InvalidOperationException(
                    $"Glance apply rejected for {widgetId}: {glanceError ?? "unknown"}");
            }
        };

        CustomWidgetDataStore.SaveRelay = async (widgetId, storeJson, clearAttachments) =>
        {
            (bool ok, _, string? storeError) = await client.RequestAsync(
                SettingsIpcMethods.WidgetCustomApplyStoreData,
                CustomWidgetDataStore.ComposeRelayPayload(widgetId, storeJson, clearAttachments));
            if (!ok)
            {
                UiDispatcherQueue?.TryEnqueue(() => _settingsHostWindow?.ShowSaveFailedBanner());
                throw new InvalidOperationException(
                    $"Custom widget store apply rejected for {widgetId}: {storeError ?? "unknown"}");
            }
        };

        var localization = new LocalizationService(settings);
        var theme = new ThemeService(settings);

        // The settings tree reads these through App.Current; publish the
        // host instances for the lifetime of the process.
        SettingsService = settings;
        SettingsHostSettingsService = settings;
        SettingsHostLocalizationService = localization;
        LocalizationService = localization;
        WidgetPreviewRunner.ConfigureHost(localization, settings);
        ThemeService = theme;
        ProcessEnvironmentSyncService.WarmUp();

        client.EventReceived += OnSettingsHostCommandEvent;
        client.EventReceived += (method, payload) =>
        {
            if (method != SettingsIpcMethods.LayoutChanged)
            {
                return;
            }

            UiDispatcherQueue.TryEnqueue(() => settings.ApplyExternalLayout(payload ?? string.Empty));
        };

        // The reload/echo bridge: the main process pushes settings-reloaded
        // after every durable save; pushes carrying our own commit id are
        // the round-trip of our write and must not be reloaded.
        client.EventReceived += (method, payload) =>
        {
            if (method != SettingsIpcMethods.SettingsReloaded)
            {
                return;
            }

            if (!settings.IsHostReloadEcho(payload)) PostSettingsReload();
        };

        void PostSettingsReload()
        {
            UiDispatcherQueue.TryEnqueue(async () =>
            {
                if (_settingsHostExitStarted) return;
                try
                {
                    string beforeTheme = settings.Settings.Theme;
                    string beforeAccent = settings.Settings.AccentColorMode;
                    string beforeCustomAccent = settings.Settings.CustomAccentColor;
                    string beforeLanguage = settings.Settings.Language;
                    // A local appearance commit may preserve a resident
                    // pause/resume without carrying that choice in its reply.
                    if (await settings.TryReloadFromPushAsync(PostSettingsReload) && !_settingsHostExitStarted)
                    {
                        if (!string.Equals(beforeTheme, settings.Settings.Theme, StringComparison.Ordinal) ||
                            !string.Equals(beforeAccent, settings.Settings.AccentColorMode, StringComparison.Ordinal) ||
                            !string.Equals(beforeCustomAccent, settings.Settings.CustomAccentColor, StringComparison.Ordinal))
                        {
                            theme.RefreshAppearance();
                        }

                        if (!string.Equals(beforeLanguage, settings.Settings.Language, StringComparison.Ordinal))
                        {
                            localization.NotifyExternalLanguageChange();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"[SettingsHost] SettingsReloaded dispatch failed: {ex.Message}");
                }
            });
        }

        // Appearance sliders stream previews through the host-side preview
        // channel (66ms debounce): forward each preview tick over the pipe;
        // the main process applies it preview-only (no durable write). The
        // snapshot commit still happens on release, exactly like the
        // pre-split single-process flow.
        settings.AppearancePreviewChanged += () =>
        {
            // Batch R11: serialize under the settings lock — this handler
            // runs on the 66ms debounce pool thread, exactly when the UI
            // thread is still mutating the live graph. The persistence
            // sink got the same fix in R9; this forwarder kept the
            // lock-free Serialize call and could ship a torn preview (or
            // throw on a mutated collection, silently dropping the frame).
            string previewJson = settings.SerializeCurrentSettings();
            _ = client.RequestAsync(
                DeskBox.Services.SettingsIpcMethods.AppearancePreview,
                previewJson);
        };

        ArmSettingsHostWatchdog(_settingsHostMainProcessId);
        Log("[SettingsHost] Watchdog armed");

        var input = BuildSettingsHostFactoryInput(settings, localization, theme, client);
        Log("[SettingsHost] Factory input built");
        var window = input.CreateWindow();
        _settingsHostWindow = window;
        Log("[SettingsHost] Window constructed");
        window._isHostProcessWindow = true;
        bool activatedTraced = false;
        window.Activated += (_, _) =>
        {
            if (!activatedTraced)
            {
                activatedTraced = true;
                SettingsHostTrace("window-activated");
            }
        };
        window.Closed += (_, _) =>
        {
            SettingsHostTrace("window-closed");
            ExitSettingsHost();
        };
        window.ShowWindow();

        // Spawn-carried intent (batch R1): section/glance deep links, the
        // toast one-click-update flow, and the installer result dialog.
        // These ride the command line because the host cannot receive
        // pushed events before its pipe connects — pushing right after a
        // spawn is a silent drop.
        string[] launchArguments = _settingsHostLaunchArguments is { Length: > 0 }
            ? _settingsHostLaunchArguments
            : Environment.GetCommandLineArgs();
        if (SettingsHostLaunch.TryGetGlanceArgument(launchArguments) is { } launchGlance)
        {
            window.ShowGlanceSection(launchGlance);
        }
        else if (SettingsHostLaunch.TryGetSectionArgument(launchArguments) is { } launchSection)
        {
            window.ShowSection(launchSection);
            if (string.Equals(launchSection, "About", StringComparison.Ordinal))
            {
                window.BringUpdateStatusIntoView();
            }
        }

        if (SettingsHostLaunch.HasOneClickUpdateArgument(launchArguments))
        {
            _ = window.RunOneClickUpdateFlowAsync();
        }

        if (SettingsHostLaunch.TryGetInstallResultArgument(launchArguments) is { } launchInstallResult)
        {
            window.QueueUpdateInstallResultDialog(launchInstallResult);
        }

        // Warm the Everything connection cache off the startup path: a busy
        // main process must not add a synchronous round trip before the
        // first frame (batch R3).
        if (_settingsHostEverythingConnection is { } everythingWarmup)
        {
            _ = Task.Run(everythingWarmup.Prime);
        }

        // Deep review R13 (D5): a host from a PREVIOUS era that crashed
        // mid-hotkey-recording never sent the resume, and the coordinator's
        // exit guard now skips stale eras (generation check) — clear any
        // leftover suspension here. Resume is idempotent; the theoretical
        // overlap with a closing previous host's own recorder is narrower
        // than the stuck-suspension bug this closes.
        _ = client.RequestAsync(SettingsIpcMethods.HotkeyResume);

        // Boot-ready notice (deep review R13, D5): the coordinator queued
        // any intent pushes that arrived before the subscriptions above and
        // this window existed; tell it to flush them now, when the pipe,
        // the event handlers, and the window are all guaranteed live.
        _ = client.RequestAsync(SettingsIpcMethods.HostBootReady);

        SettingsHostTrace("onlaunched-done");
        Log("[SettingsHost] Window shown");
    }

    private SettingsWindowFactoryInput BuildSettingsHostFactoryInput(
        SettingsService settings,
        LocalizationService localization,
        ThemeService theme,
        SettingsIpcClient client)
    {
        var widgetActions = new RemoteSettingsWidgetActions(
            client,
            settings,
            // Deep review R13-2 (D15): layout write failures surface on the
            // save-failed banner instead of only the log.
            onWriteFailure: () => UiDispatcherQueue?.TryEnqueue(
                () => _settingsHostWindow?.ShowSaveFailedBanner()),
            mainProcessId: (uint)_settingsHostMainProcessId);
        var appActions = new RemoteSettingsAppActions(
            client,
            (uint)_settingsHostMainProcessId,
            // Batch R11: push events (topology/screen-home) must hop to the
            // UI thread — see the facade's RaiseOnUi.
            action => UiDispatcherQueue is { } queue && queue.TryEnqueue(() => action()));
        // Forward the display-topology push onto the App-level event: the
        // host's identify-display overlay self-closes on it, and nothing
        // raised it in the host process — the guard was dead code here
        // (batch R9).
        appActions.DisplayTopologyChanged += () => UiDispatcherQueue.TryEnqueue(
            RaiseDisplayTopologyChanged);

        // The Todo/QuickCapture enable switches are feature-widget state: the
        // enabled dictionary lives in the widget-layout domain, which the main
        // process strips from every snapshot commit (main-owned). A host-side
        // commit alone therefore never flips the widget — the switch MUST ride
        // the SetFeatureWidgetEnabled command so the MAIN process runs the
        // authoritative chain (dictionary write, widget apply, reminder
        // reconcile). The comment that used to sit here claimed SettingsChanged
        // re-application covers the side effects; that only holds for
        // settings.json slices (Search), never for the dictionary kinds
        // (Todo/QuickCapture) — batch R8, same family as the R7 Search fix.
        var todo = new TodoSettingsCoordinator(
            settings,
            setWidgetEnabled: async enabled =>
            {
                // Optimistic mirror so the switch survives the post-roundtrip
                // Refresh(); the command response and the layout-changed push
                // deliver the authoritative dictionary.
                FeatureWidgetSettings.SetEnabled(settings.Settings, WidgetKind.Todo, enabled);
                bool applied = await widgetActions.SetFeatureWidgetEnabled(WidgetKind.Todo, enabled);
                if (applied != enabled)
                {
                    FeatureWidgetSettings.SetEnabled(settings.Settings, WidgetKind.Todo, applied);
                }
            });
        var featureWidgets = new FeatureWidgetsSettingsCoordinator(settings);
        var everythingConnection = new RemoteSearchConnectionClient(client);
        _settingsHostEverythingConnection = everythingConnection;
        // The search section's hotkey card rides the search-hotkey IPC
        // commands (batch R9): the live registration state lives only in
        // the MAIN process, and a null getHotkey here used to render the
        // card permanently unavailable — toggle/capture/reset could never
        // reach the service. CurrentGesture reads the local settings
        // mirror exactly like the real service does.
        var hotkey = new RemoteSettingsHotkeyActions(
            client,
            mirrorGlobalActivationLocally: activation =>
            {
                settings.Settings.Core.GlobalHotkeyActivationKind = activation.Kind;
                settings.Settings.Core.GlobalHotkeyModifiers = (int)activation.Gesture.Modifiers;
                settings.Settings.Core.GlobalHotkeyKey = activation.Gesture.VirtualKey;
            },
            formatActivation: activation => GlobalHotkeyService.FormatActivation(activation, localization),
            mirrorDoubleClickEnabledLocally: enabled => settings.Settings.Core.DesktopDoubleClickEnabled = enabled);
        var searchHotkey = new RemoteSearchHotkeyController(
            hotkey,
            () => GlobalHotkeyService.NormalizeGesture(
                settings.Settings.Search.SearchHotkeyModifiers,
                settings.Settings.Search.SearchHotkeyKey),
            // Deep review R13-3: the "owned by main hotkey" predicate is
            // computed locally from the mirror, with the same normalization
            // GlobalHotkeyService.CurrentActivation applies — no round trip.
            () => GlobalHotkeyService.NormalizeActivation(
                settings.Settings.GlobalHotkeyActivationKind,
                settings.Settings.GlobalHotkeyModifiers,
                settings.Settings.GlobalHotkeyKey),
            mirrorEnabledLocally: enabled => settings.Settings.Search.SearchHotkeyEnabled = enabled,
            readPersistedActivation: () => GlobalHotkeyService.NormalizeActivation(
                settings.Settings.Search.SearchHotkeyActivationKind,
                settings.Settings.Search.SearchHotkeyModifiers,
                settings.Settings.Search.SearchHotkeyKey),
            readMainEnabled: () => settings.Settings.Core.GlobalHotkeyEnabled,
            mirrorActivationLocally: activation =>
            {
                settings.Settings.Search.SearchHotkeyActivationKind = activation.Kind;
                settings.Settings.Search.SearchHotkeyModifiers = (int)activation.Gesture.Modifiers;
                settings.Settings.Search.SearchHotkeyKey = activation.Gesture.VirtualKey;
            });
        var search = new SearchSettingsCoordinator(
            settings,
            localization,
            getConnection: () => everythingConnection,
            ensureConnection: () => everythingConnection,
            getHotkey: () => searchHotkey,
            setContentSearchEnabled: _ => { },
            tryEnqueue: action => UiDispatcherQueue.TryEnqueue(() => action()),
            reportError: ex => Log($"[SearchSettings] Operation failed: {ex}"));
        searchHotkey.StateChanged += () => search.OnRuntimeChanged();
        var quickCapture = new QuickCaptureSettingsCoordinator(
            settings,
            // The enable chain rides the feature-switch command (see the Todo
            // wiring above): the main process owns the dictionary and the
            // widget window, and decides reveal like every other
            // SetFeatureWidgetEnabled caller. Optimistic mirror + applied
            // rollback, exactly like the Todo wiring — the R8/R9 batch
            // comments claimed "the same treatment", but this lambda used
            // to discard the applied value, so a refused switch left the UI
            // on a fabricated success until the next layout push (deep
            // review R13-2, D13/D16 audit).
            applyWidget: async (enabled, _) =>
            {
                FeatureWidgetSettings.SetEnabled(settings.Settings, WidgetKind.QuickCapture, enabled);
                bool applied = await widgetActions.SetFeatureWidgetEnabled(WidgetKind.QuickCapture, enabled);
                if (applied != enabled)
                {
                    FeatureWidgetSettings.SetEnabled(settings.Settings, WidgetKind.QuickCapture, applied);
                }
            },
            tryEnqueue: action => UiDispatcherQueue.TryEnqueue(() => action()),
            reportError: ex => Log($"[QuickCapture] Settings operation failed: {ex}"));

        return new SettingsWindowFactoryInput(
            settings, theme, localization,
            todo,
            featureWidgets,
            search,
            new RemoteBackupSettings(client),
            new RemoteBackupRestoreActions(client),
            quickCapture,
            new RemoteBackupCommands(client),
            new AppearanceSettingsCoordinator(
                settings,
                clearPerWidgetBackgroundsExternal: () => widgetActions.ClearPerWidgetBackgrounds()),
            new CapsuleSettingsCoordinator(settings),
            new InteractionSettingsCoordinator(settings),
            new FileDisplaySettingsCoordinator(settings),
            new FileStackSettingsCoordinator(settings),
            new GroupNavigationSettingsCoordinator(
                settings,
                applyExternal: change => widgetActions.ApplyGroupNavigationDefaults(change)),
            new ManagedStorageSettingsCoordinator(settings),
            new MaintenanceSettingsCoordinator(settings),
            new PerformanceSettingsCoordinator(settings),
            hotkey,
            widgetActions,
            new RemoteSettingsRestoreActions(client),
            appActions,
            new RemoteSettingsDataActions(client),
            new RemoteAppUpdateService(client),
            action => UiDispatcherQueue.TryEnqueue(() => action()));
    }

    /// <summary>
    /// Main-process commands to the host (batch 3d): navigation wakes,
    /// update/desktop-organization refreshes, and the shutdown notice.
    /// </summary>
    private void OnSettingsHostCommandEvent(string method, string? payload)
    {
        void RunOnUi(Action action) => UiDispatcherQueue.TryEnqueue(() => action());

        switch (method)
        {
            case SettingsIpcMethods.HostShow:
                RunOnUi(() =>
                {
                    if (_settingsHostWindow is { } window)
                    {
                        window.ShowWindow();
                        if (!string.IsNullOrEmpty(payload))
                        {
                            window.ShowSection(payload);
                            if (string.Equals(payload, "About", StringComparison.Ordinal))
                            {
                                window.BringUpdateStatusIntoView();
                            }
                        }
                    }
                });
                break;
            case SettingsIpcMethods.HostShowGlance:
                if (!string.IsNullOrEmpty(payload))
                {
                    string widgetId = payload;
                    RunOnUi(() => _settingsHostWindow?.ShowWindow());
                    RunOnUi(() => _settingsHostWindow?.ShowGlanceSection(widgetId));
                }

                break;
            case SettingsIpcMethods.HostUpdateStateRefresh:
                RunOnUi(() =>
                {
                    _settingsHostWindow?.ViewModel.RefreshCachedUpdateState();
                });
                break;
            case SettingsIpcMethods.HostQueueUpdateResult:
                if (!string.IsNullOrEmpty(payload))
                {
                    string outcome = payload;
                    RunOnUi(() => _settingsHostWindow?.QueueUpdateInstallResultDialog(outcome));
                }

                break;
            case SettingsIpcMethods.HostDesktopOrgRefresh:
                RunOnUi(() => _settingsHostWindow?.RefreshDesktopOrganizationState());
                break;
            case SettingsIpcMethods.HostOneClickUpdate:
                RunOnUi(async () =>
                {
                    if (_settingsHostWindow is { } window)
                    {
                        await window.RunOneClickUpdateFlowAsync();
                    }
                });
                break;
            case SettingsIpcMethods.HostShutdown:
                RunOnUi(ExitSettingsHost);
                break;
        }
    }

    /// <summary>
    /// Exits the host when the main process dies (crash, shutdown, sign-out):
    /// a settings window whose every command faults is worse than none. The
    /// StartTime snapshot guards against pid reuse.
    /// </summary>
    private void ArmSettingsHostWatchdog(int mainProcessId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var main = Process.GetProcessById(mainProcessId);
                _ = main.StartTime;
                await main.WaitForExitAsync();
            }
            catch (Exception)
            {
                // Process already gone: fall through and exit.
            }

            Log($"[SettingsHost] Main process {mainProcessId} exited; shutting down host");
            UiDispatcherQueue?.TryEnqueue(() => ExitSettingsHost(mainProcessExited: true));
            if (UiDispatcherQueue is null)
            {
                ExitSettingsHost(mainProcessExited: true);
            }
        });
    }

    /// <summary>
    /// The single exit path of the host: flush the host log, drop the pipe,
    /// and terminate. Hard-exit on purpose — mirroring the PoC finding, a
    /// bare Application.Exit defers through the XAML message loop and a
    /// half-dead settings window must not linger.
    /// </summary>
    internal void ExitSettingsHost() => ExitSettingsHost(mainProcessExited: false);

    internal void ExitSettingsHost(bool mainProcessExited)
    {
        // Re-entrancy guard (batch R12): the pipe Disconnected subscription
        // fires from the reader task — including during this very method's
        // own client dispose — and would schedule a second exit pass.
        if (_settingsHostExitStarted)
        {
            return;
        }

        _settingsHostExitStarted = true;
        DeskBox.Platform.UiDispatch.MarkShutdown();

        // Backstop guarantees process termination even if a COM/WinRT finalizer blocks Environment.Exit.
        var hardKill = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromMilliseconds(2600));
            try
            {
                DrainLogQueue();
                Process.GetCurrentProcess().Kill();
            }
            catch
            {
            }
        })
        {
            IsBackground = true,
            Name = "DeskBox.SettingsHostExitBackstop",
        };
        hardKill.Start();

        bool canFlushToMain = !mainProcessExited && IsMainProcessStillAlive(_settingsHostMainProcessId);
        if (canFlushToMain)
        {
            try
            {
                _ = _settingsHostClient?.RequestAsync(
                    SettingsIpcMethods.HostFarewell,
                    Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                Log($"[SettingsHost] Farewell send failed: {ex.Message}");
            }

            try
            {
                if (SettingsHostSettingsService is { } pendingService)
                {
                    var flush = Task.Run(() => pendingService.FlushPendingSaveAsync());
                    if (!flush.Wait(TimeSpan.FromSeconds(2)))
                        Log("[SettingsHost] Pending save flush timed out after 2s; last edit may be lost");
                    else if (!flush.Result)
                        Log("[SettingsHost] Pending save flush was rejected by the main process");
                }
            }
            catch (Exception ex)
            {
                Log($"[SettingsHost] Pending save flush failed: {ex.Message}");
            }
        }

        try
        {
            _settingsHostClient?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log($"[SettingsHost] IPC dispose failed: {ex.Message}");
        }

        DrainLogQueue();

        // Unwind the active WinUI 3 Application.Start / OnLaunched message frame via
        // DispatcherQueue before exiting so DllMain teardown never races live XAML/CoreMessaging
        // handles on Win10 19044 (#1254). The background backstop thread above still enforces a
        // hard 2.6s upper bound if the XAML loop fails to pump.
        if (UiDispatcherQueue is { } dispatcher &&
            dispatcher.TryEnqueue(() =>
            {
                try
                {
                    Exit();
                    if (_settingsHostWindow is null)
                    {
                        Platform.Win32Helper.PostQuitMessage(0);
                    }
                }
                catch
                {
                    Environment.Exit(0);
                }
            }))
        {
            return;
        }

        Environment.Exit(0);
    }

    private static bool IsMainProcessStillAlive(int mainProcessId)
    {
        if (mainProcessId <= 0)
        {
            return false;
        }

        try
        {
            using var main = Process.GetProcessById(mainProcessId);
            return !main.HasExited;
        }
        catch
        {
            return false;
        }
    }

    internal static void OptOutCompanionProcessFromOsRestart()
    {
        try
        {
            _ = DeskBox.Platform.Kernel32NativeMethods.RegisterApplicationRestart(
                null,
                DeskBox.Platform.Kernel32NativeMethods.RestartNoCrash |
                DeskBox.Platform.Kernel32NativeMethods.RestartNoHang |
                DeskBox.Platform.Kernel32NativeMethods.RestartNoPatch |
                DeskBox.Platform.Kernel32NativeMethods.RestartNoReboot);
        }
        catch
        {
        }
    }

    internal static bool IsValidCompanionMainProcess(
        int mainProcessId,
        int currentProcessId,
        bool isMainProcessAlive,
        string? queriedMainExecutablePath,
        int? primaryOwnerProcessId,
        out string rejectionReason)
    {
        if (mainProcessId <= 0 || mainProcessId == currentProcessId)
        {
            rejectionReason = "invalid-pid";
            return false;
        }

        if (!isMainProcessAlive)
        {
            rejectionReason = "main-process-not-alive";
            return false;
        }

        if (primaryOwnerProcessId is > 0 && primaryOwnerProcessId.Value != mainProcessId)
        {
            rejectionReason = $"primary-owner-mismatch(owner={primaryOwnerProcessId.Value})";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(queriedMainExecutablePath))
        {
            string exeName = System.IO.Path.GetFileName(queriedMainExecutablePath.Trim());
            if (!exeName.StartsWith("DeskBox", StringComparison.OrdinalIgnoreCase) &&
                !exeName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                rejectionReason = $"recycled-pid-image({exeName})";
                return false;
            }
        }

        rejectionReason = string.Empty;
        return true;
    }

    internal static bool ValidateLiveCompanionMainProcess(int mainProcessId, out string rejectionReason)
    {
        bool alive = IsMainProcessStillAlive(mainProcessId);
        string? exePath = alive
            ? DeskBox.Platform.SingleInstanceAndActivationInterop.TryQueryProcessExecutablePath(mainProcessId)
            : null;
        int? ownerPid = null;
        if (!AppDistributionService.Current.IsStorePackageIdentity)
        {
            ownerPid = DeskBox.Services.Distribution.ChannelCoexistenceService
                .TryReadPrimaryInstanceOwner(DeskBoxDataPathService.Current, null)
                ?.ProcessId;
        }

        return IsValidCompanionMainProcess(
            mainProcessId,
            Environment.ProcessId,
            alive,
            exePath,
            ownerPid,
            out rejectionReason);
    }
}
