using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Services;

public sealed class DesktopAutoOrganizationWatcher : IDisposable
{
    private static readonly TimeSpan StabilityProbeDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan ActivityBurstWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ActivityQuietDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan WatcherRecoveryDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan DeferredRetryDelay = TimeSpan.FromMinutes(2);
    private const int WatcherBufferSizeBytes = 64 * 1024;
    private const int StableProbeCount = 4;
    private const int RequiredStableMatches = 3;
    private const int FastRetryAttemptLimit = 8;

    private readonly SettingsService _settingsService;
    private readonly OrganizerService _organizerService;
    private readonly WidgetManager _widgetManager;
    private readonly DesktopOrganizationRuleResolver _ruleResolver = new();
    private readonly DesktopOrganizationScanner _scanner;
    private readonly DesktopAutoOrganizationStateMachine _states = new();
    private readonly DesktopAutoOrganizationBaseline _baseline = new();
    private readonly object _baselineReconcileGate = new();
    private readonly object _watcherSync = new();
    private readonly DesktopAutoOrganizationBaselineEventBuffer _baselineEvents = new();
    private readonly DesktopAutoOrganizationActivityTracker _activityTracker;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _retrySignal = new(0, int.MaxValue);
    private readonly string _desktopPath;
    private readonly string _publicDesktopPath;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<bool> _isDesktopRenameActive;
    private readonly ConcurrentDictionary<string, byte> _targetUnavailableNotifiedWidgetIds =
        new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private FileSystemWatcher? _publicWatcher;
    private CancellationTokenSource _featureCts = new();
    private CancellationTokenSource? _pumpCts;
    private Task? _retryPump;
    private DateTimeOffset? _shortcutSessionBaselineUtc;
    private bool _lastEnabled;
    private bool _lastGeneralEnabled;
    private bool _lastShortcutEnabled;
    private bool _started;
    private bool _disposed;
    private int _watcherRecoveryScheduled;
    private int _watcherRecoveryAttempts;

    public event Action<DesktopAutoOrganizationCompleted>? ItemOrganized;
    public event Action<DesktopShortcutAutoUpdateCompleted>? ShortcutAutoUpdated;
    public event Action<DesktopOrganizationTargetUnavailableSummary>? AutoOrganizationTargetUnavailable;

    internal bool IsWatcherAllocatedForTesting =>
        Volatile.Read(ref _watcher) is not null || Volatile.Read(ref _publicWatcher) is not null;

    internal bool IsPublicWatcherAllocatedForTesting =>
        Volatile.Read(ref _publicWatcher) is not null;

    internal bool IsRetryPumpActiveForTesting => _retryPump is { IsCompleted: false };

    public DesktopAutoOrganizationWatcher(
        SettingsService settingsService,
        OrganizerService organizerService,
        WidgetManager widgetManager,
        Func<string>? desktopPathProvider = null,
        Func<string?>? publicDesktopPathProvider = null)
        : this(
            settingsService,
            organizerService,
            widgetManager,
            desktopPathProvider,
            () => DateTimeOffset.UtcNow,
            static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
            isDesktopRenameActive: null,
            publicDesktopPathProvider: publicDesktopPathProvider)
    {
    }

    internal DesktopAutoOrganizationWatcher(
        SettingsService settingsService,
        OrganizerService organizerService,
        WidgetManager widgetManager,
        Func<string>? desktopPathProvider,
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<bool>? isDesktopRenameActive = null,
        Func<string?>? publicDesktopPathProvider = null)
    {
        _settingsService = settingsService;
        _organizerService = organizerService;
        _widgetManager = widgetManager;
        _utcNow = utcNow;
        _delayAsync = delayAsync;
        _activityTracker = new DesktopAutoOrganizationActivityTracker(ActivityBurstWindow);

        _desktopPath = desktopPathProvider?.Invoke() ??
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string? rawPublicPath = publicDesktopPathProvider is not null
            ? publicDesktopPathProvider()
            : desktopPathProvider is null
                ? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                : string.Empty;
        _publicDesktopPath = NormalizeDistinctPublicDesktopPath(_desktopPath, rawPublicPath);
        _isDesktopRenameActive = isDesktopRenameActive ??
            (() => DesktopIconPositionInterop.IsRealDesktopInlineRenameActive(_desktopPath));
        _scanner = new DesktopOrganizationScanner(
            new DesktopOrganizationClassifier(),
            () => _desktopPath,
            () => _publicDesktopPath);
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    private bool IsGeneralAutoOrganizationActive =>
        _settingsService.Settings.DesktopOrganization.DesktopAutoOrganizationEnabled;

    private bool IsShortcutAutoUpdateActive =>
        _settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateEnabled &&
        HasActiveFileWidgets(_settingsService.Settings);

    private bool IsAnyMonitoringWanted =>
        IsGeneralAutoOrganizationActive || IsShortcutAutoUpdateActive;

    private bool IsPublicDesktopMonitoringWanted =>
        IsShortcutAutoUpdateActive && !string.IsNullOrWhiteSpace(_publicDesktopPath);

    private static bool HasActiveFileWidgets(AppSettings settings)
    {
        List<WidgetConfig> widgets = settings.WidgetLayout.Widgets;
        if (widgets.Count == 0)
        {
            return false;
        }

        List<string> deletedIds = settings.WidgetLayout.DeletedWidgetIds;
        for (int i = 0; i < widgets.Count; i++)
        {
            WidgetConfig widget = widgets[i];
            if (widget.WidgetKind == WidgetKind.File &&
                !widget.IsDisabled &&
                !string.IsNullOrWhiteSpace(widget.MappedFolderPath) &&
                !deletedIds.Contains(widget.Id))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeDistinctPublicDesktopPath(string personalDesktopPath, string? rawPublicPath)
    {
        if (string.IsNullOrWhiteSpace(rawPublicPath))
        {
            return string.Empty;
        }

        try
        {
            string normalizedPublic = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPublicPath));
            string normalizedPersonal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(personalDesktopPath));
            return string.Equals(normalizedPublic, normalizedPersonal, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : normalizedPublic;
        }
        catch
        {
            return string.Empty;
        }
    }

    private bool IsUnderPublicDesktop(string path)
    {
        if (string.IsNullOrWhiteSpace(_publicDesktopPath) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string normalized = Path.GetFullPath(path);
            string prefix = _publicDesktopPath + Path.DirectorySeparatorChar;
            return normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void Start()
    {
        ThrowIfDisposed();
        if (_settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateEnabled)
        {
            _shortcutSessionBaselineUtc ??=
                _settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc ?? _utcNow();
        }

        _lastGeneralEnabled = IsGeneralAutoOrganizationActive;
        _lastShortcutEnabled = IsShortcutAutoUpdateActive;
        _lastEnabled = _lastGeneralEnabled || _lastShortcutEnabled;
        // Both exits below are "started": the disabled branch must also adopt
        // later settings toggles, so the flag is set before either return.
        _started = true;
        if (!_lastEnabled)
        {
            _featureCts.Cancel();
            DisposeWatcher();
            CancelRetryPump();
            return;
        }

        ActivateEnabledCycle();
    }

    private void OnSettingsChanged()
    {
        // Settings toggles must not bypass the deferred start: before Start()
        // has run the watcher is deliberately idle (startup storm guard), and
        // _lastEnabled still holds its pre-start default. Start() adopts the
        // current setting when it runs.
        if (!_started || _disposed)
        {
            return;
        }

        bool generalEnabled = IsGeneralAutoOrganizationActive;
        bool shortcutEnabled = IsShortcutAutoUpdateActive;
        bool enabled = generalEnabled || shortcutEnabled;

        if (!_settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateEnabled)
        {
            _shortcutSessionBaselineUtc = null;
        }
        else
        {
            _shortcutSessionBaselineUtc ??=
                _settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc ?? _utcNow();
        }

        if (!enabled && _lastEnabled)
        {
            DisableFeature();
            _lastEnabled = false;
            _lastGeneralEnabled = false;
            _lastShortcutEnabled = false;
            return;
        }

        if (enabled && !_lastEnabled)
        {
            _lastEnabled = true;
            _lastGeneralEnabled = generalEnabled;
            _lastShortcutEnabled = shortcutEnabled;
            ActivateEnabledCycle();
            return;
        }

        if (enabled && (generalEnabled != _lastGeneralEnabled || shortcutEnabled != _lastShortcutEnabled))
        {
            bool generalTurnedOn = generalEnabled && !_lastGeneralEnabled;
            bool shortcutTurnedOn = shortcutEnabled && !_lastShortcutEnabled;
            _lastGeneralEnabled = generalEnabled;
            _lastShortcutEnabled = shortcutEnabled;
            SyncPublicWatcherState();

            if (generalTurnedOn || shortcutTurnedOn)
            {
                DateTimeOffset subCutoff = ResolveActivationCutoff(generalTurnedOn, shortcutTurnedOn);
                if (!ReconcileBaselinePair(BaselineReconciliationMode.SinceCutoff, subCutoff))
                {
                    ScheduleWatcherRecovery();
                }

                _states.ResumeDeferred(_utcNow());
                SignalRetryPump();
            }
        }
    }

    private DateTimeOffset ResolveActivationCutoff(bool includeGeneral, bool includeShortcut)
    {
        DateTimeOffset now = _utcNow();
        DateTimeOffset? generalCutoff = includeGeneral
            ? (_settingsService.Settings.DesktopOrganization.DesktopAutoOrganizationBaselineUtc ?? now)
            : null;
        DateTimeOffset? shortcutCutoff = includeShortcut
            ? (_settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc ??
               _shortcutSessionBaselineUtc ??
               now)
            : null;

        return (generalCutoff, shortcutCutoff) switch
        {
            ({ } g, { } s) => g < s ? g : s,
            ({ } g, null) => g,
            (null, { } s) => s,
            _ => now
        };
    }

    private void ActivateEnabledCycle()
    {
        BeginEnabledCycle();
        EnsureRetryPumpStarted();
        DateTimeOffset cutoff = ResolveActivationCutoff(_lastGeneralEnabled, _lastShortcutEnabled);
        // Notifications are live before the first enumeration. The second
        // complete capture closes the remaining enumerate/commit race.
        EnableWatcherOrScheduleRecovery();
        bool baselineReady = ReconcileBaselinePair(
            BaselineReconciliationMode.SinceCutoff,
            cutoff);
        if (!baselineReady)
        {
            ScheduleWatcherRecovery();
        }
        _states.ResumeDeferred(_utcNow());
        SignalRetryPump();
    }

    private void BeginEnabledCycle()
    {
        _featureCts.Dispose();
        _featureCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        Interlocked.Exchange(ref _watcherRecoveryAttempts, 0);
        // A fresh enable cycle gets a fresh unavailability episode: a target
        // that is still unreachable after a toggle round-trip must warn
        // again instead of staying muted by the previous cycle's notice.
        _targetUnavailableNotifiedWidgetIds.Clear();
    }

    private void DisableFeature()
    {
        DisposeWatcher();
        _featureCts.Cancel();
        CancelRetryPump();
        _states.SuspendRecoverableItems();
        Interlocked.Exchange(ref _watcherRecoveryAttempts, 0);
    }

    private FileSystemWatcher EnsureWatcherCreated()
    {
        lock (_watcherSync)
        {
            ThrowIfDisposed();
            if (_watcher is not null)
            {
                return _watcher;
            }

            Directory.CreateDirectory(_desktopPath);
            var watcher = new FileSystemWatcher(_desktopPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName |
                               NotifyFilters.DirectoryName |
                               NotifyFilters.Size |
                               NotifyFilters.LastWrite,
                InternalBufferSize = WatcherBufferSizeBytes,
                EnableRaisingEvents = false
            };
            watcher.Created += OnCreatedOrChanged;
            watcher.Changed += OnCreatedOrChanged;
            watcher.Deleted += OnDeleted;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnWatcherError;
            Volatile.Write(ref _watcher, watcher);
            return watcher;
        }
    }

    private void DisposeWatcher()
    {
        FileSystemWatcher? watcher;
        FileSystemWatcher? publicWatcher;
        lock (_watcherSync)
        {
            watcher = Interlocked.Exchange(ref _watcher, null);
            publicWatcher = Interlocked.Exchange(ref _publicWatcher, null);
        }

        DetachAndDisposeWatcher(watcher);
        DetachAndDisposeWatcher(publicWatcher);
    }

    private void DetachAndDisposeWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch
        {
        }

        watcher.Created -= OnCreatedOrChanged;
        watcher.Changed -= OnCreatedOrChanged;
        watcher.Deleted -= OnDeleted;
        watcher.Renamed -= OnRenamed;
        watcher.Error -= OnWatcherError;
        watcher.Dispose();
    }

    private void SyncPublicWatcherState()
    {
        if (!IsPublicDesktopMonitoringWanted || !Directory.Exists(_publicDesktopPath))
        {
            FileSystemWatcher? stalePublic;
            lock (_watcherSync)
            {
                stalePublic = Interlocked.Exchange(ref _publicWatcher, null);
            }

            DetachAndDisposeWatcher(stalePublic);
            return;
        }

        try
        {
            lock (_watcherSync)
            {
                ThrowIfDisposed();
                if (_publicWatcher is null)
                {
                    var watcher = new FileSystemWatcher(_publicDesktopPath)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName |
                                       NotifyFilters.Size |
                                       NotifyFilters.LastWrite,
                        InternalBufferSize = WatcherBufferSizeBytes,
                        EnableRaisingEvents = false
                    };
                    watcher.Created += OnCreatedOrChanged;
                    watcher.Changed += OnCreatedOrChanged;
                    watcher.Deleted += OnDeleted;
                    watcher.Renamed += OnRenamed;
                    watcher.Error += OnPublicWatcherError;
                    Volatile.Write(ref _publicWatcher, watcher);
                }

                _publicWatcher!.EnableRaisingEvents = true;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopAutoOrganization] Public desktop watcher unavailable: {ex.Message}");
        }
    }

    private void OnPublicWatcherError(object sender, ErrorEventArgs e)
    {
        App.Log($"[DesktopAutoOrganization] Public desktop watcher fault: {e.GetException().Message}");
        SyncPublicWatcherState();
    }

    private void EnsureRetryPumpStarted()
    {
        lock (_watcherSync)
        {
            if (_disposed)
            {
                return;
            }

            if (_retryPump is { IsCompleted: false } &&
                _pumpCts is { IsCancellationRequested: false })
            {
                return;
            }

            CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _pumpCts = linkedCts;
            _retryPump = RunAndDisposeRetryPumpAsync(linkedCts);
        }
    }

    private async Task RunAndDisposeRetryPumpAsync(CancellationTokenSource linkedCts)
    {
        try
        {
            await RetryPumpAsync(linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_watcherSync)
            {
                if (ReferenceEquals(_pumpCts, linkedCts))
                {
                    _pumpCts = null;
                    _retryPump = null;
                }
            }

            try
            {
                linkedCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void CancelRetryPump()
    {
        CancellationTokenSource? pumpCts;
        lock (_watcherSync)
        {
            pumpCts = Interlocked.Exchange(ref _pumpCts, null);
            _retryPump = null;
        }

        if (pumpCts is not null)
        {
            try
            {
                pumpCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void EnableWatcherOrScheduleRecovery()
    {
        try
        {
            FileSystemWatcher watcher = EnsureWatcherCreated();
            watcher.EnableRaisingEvents = true;
            SyncPublicWatcherState();
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopAutoOrganization] Watcher start failed: {ex}");
            ScheduleWatcherRecovery();
        }
    }

    private bool ReconcileBaseline(
        BaselineReconciliationMode mode,
        DateTimeOffset? cutoff = null)
    {
        if (!TryCaptureCompleteDirectory(out HashSet<string>? current, out Exception? error))
        {
            // Never replace a known-good baseline with a partial enumeration.
            App.Log($"[DesktopAutoOrganization] Baseline retained after incomplete enumeration: {error}");
            return false;
        }

        HashSet<string> previous = _baseline.Snapshot();

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (mode == BaselineReconciliationMode.SincePreviousBaseline)
        {
            candidates.UnionWith(current.Where(path => !previous.Contains(path)));
        }
        else if (cutoff is not null)
        {
            foreach (string path in current)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    DateTime creationUtc = File.GetCreationTimeUtc(path);
                    bool createdAfterCutoff = creationUtc > cutoff.Value.UtcDateTime;
                    bool shortcutUpdatedAfterCutoff =
                        IsShortcutAutoUpdateActive &&
                        DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(path) &&
                        File.GetLastWriteTimeUtc(path) > cutoff.Value.UtcDateTime;
                    if (createdAfterCutoff || shortcutUpdatedAfterCutoff)
                    {
                        candidates.Add(path);
                    }
                }
                catch (Exception ex)
                {
                    if (IsUnderPublicDesktop(path))
                    {
                        continue;
                    }

                    App.Log($"[DesktopAutoOrganization] Baseline metadata failed for '{path}': {ex}");
                    // Metadata failure means this capture is not complete.
                    return false;
                }
            }
        }

        // A rapid disable/enable can leave an old Processing task unwinding
        // cancellation or safely completing an already-started move. Exclude
        // every non-terminal identity, not only Deferred, so the new baseline
        // cannot permanently suppress its recovery.
        HashSet<string> nonTerminal = new(
            _states.GetNonTerminalPaths(),
            StringComparer.OrdinalIgnoreCase);
        _baseline.TryReplace(
            captureIsComplete: true,
            current,
            pendingPaths: candidates,
            excludedPaths: nonTerminal);

        foreach (string path in candidates)
        {
            Queue(path, bypassBaseline: true);
        }

        return true;
    }

    private bool ReconcileBaselinePair(
        BaselineReconciliationMode mode,
        DateTimeOffset? cutoff = null)
    {
        lock (_baselineReconcileGate)
        {
            BeginBaselineBuild();
            bool firstComplete = false;
            bool secondComplete = false;
            try
            {
                firstComplete = ReconcileBaseline(mode, cutoff);
                secondComplete = ReconcileBaseline(mode, cutoff);
            }
            finally
            {
                FlushBaselineEventBuffer();
            }

            return firstComplete && secondComplete;
        }
    }

    private void BeginBaselineBuild()
    {
        _baselineEvents.Begin();
    }

    private bool TryBufferBaselineDeletion(string path)
    {
        string? fullPath = NormalizePath(path);
        if (fullPath is null)
        {
            return true;
        }

        return _baselineEvents.TryBufferDeletion(fullPath);
    }

    private bool TryBufferBaselineEvent(string path, bool bypassBaseline)
    {
        string? fullPath = NormalizePath(path);
        if (fullPath is null)
        {
            return true;
        }

        return _baselineEvents.TryBufferChange(fullPath, bypassBaseline);
    }

    private void FlushBaselineEventBuffer()
    {
        while (_baselineEvents.TryDrain(out DesktopAutoOrganizationBaselineEventBatch batch))
        {
            foreach (string path in batch.Deleted)
            {
                _states.MarkRenamedOrMissing(path);
                RemoveFromBaseline(path);
            }

            foreach (string path in batch.Forced)
            {
                Queue(path, bypassBaseline: true);
            }

            foreach (string path in batch.Changed.Except(
                         batch.Forced,
                         StringComparer.OrdinalIgnoreCase))
            {
                Queue(path, preserveRetryAttempts: true);
            }
        }
    }

    private bool TryCaptureCompleteDirectory(
        out HashSet<string> paths,
        out Exception? error)
    {
        paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        try
        {
            // GetFileSystemEntries materializes the full enumeration. If any
            // part fails, no partial result is committed.
            foreach (string path in Directory.GetFileSystemEntries(
                         _desktopPath,
                         "*",
                         SearchOption.TopDirectoryOnly))
            {
                paths.Add(Path.GetFullPath(path));
            }

            if (IsPublicDesktopMonitoringWanted && Directory.Exists(_publicDesktopPath))
            {
                try
                {
                    foreach (string publicPath in Directory.GetFileSystemEntries(
                                 _publicDesktopPath,
                                 "*",
                                 SearchOption.TopDirectoryOnly))
                    {
                        if (DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(publicPath))
                        {
                            paths.Add(Path.GetFullPath(publicPath));
                        }
                    }
                }
                catch (Exception publicEx)
                {
                    App.Log($"[DesktopAutoOrganization] Public desktop baseline skipped: {publicEx.Message}");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            paths.Clear();
            error = ex;
            return false;
        }
    }

    private void OnCreatedOrChanged(object sender, FileSystemEventArgs e)
    {
        ObserveActivity(e.FullPath);
        bool bypassBaseline = e.ChangeType == WatcherChangeTypes.Created ||
            (IsShortcutAutoUpdateActive &&
             DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(e.FullPath));
        if (!TryBufferBaselineEvent(e.FullPath, bypassBaseline))
        {
            Queue(
                e.FullPath,
                bypassBaseline,
                preserveRetryAttempts: e.ChangeType != WatcherChangeTypes.Created);
        }
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        ObserveActivity(e.FullPath);
        if (TryBufferBaselineDeletion(e.FullPath))
        {
            return;
        }

        string? path = NormalizePath(e.FullPath);
        if (path is null)
        {
            return;
        }

        _states.MarkRenamedOrMissing(path);
        RemoveFromBaseline(path);
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        ObserveActivity(e.OldFullPath);
        ObserveActivity(e.FullPath);
        string? oldPath = NormalizePath(e.OldFullPath);
        if (oldPath is not null && !TryBufferBaselineDeletion(oldPath))
        {
            _states.MarkRenamedOrMissing(oldPath);
            RemoveFromBaseline(oldPath);
        }

        if (!TryBufferBaselineEvent(e.FullPath, bypassBaseline: true))
        {
            Queue(e.FullPath, bypassBaseline: true);
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        App.Log($"[DesktopAutoOrganization] File-system watcher fault: {e.GetException().Message}");
        ScheduleWatcherRecovery();
    }

    private void ScheduleWatcherRecovery()
    {
        if (_disposed ||
            !IsAnyMonitoringWanted ||
            Interlocked.Exchange(ref _watcherRecoveryScheduled, 1) != 0)
        {
            return;
        }

        _ = RecoverWatcherContinuouslyAsync(_featureCts.Token);
    }

    private async Task RecoverWatcherContinuouslyAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!_disposed &&
                   !cancellationToken.IsCancellationRequested &&
                   IsAnyMonitoringWanted)
            {
                int attempt = Interlocked.Increment(ref _watcherRecoveryAttempts);
                TimeSpan delay = TimeSpan.FromMilliseconds(
                    Math.Min(
                        30_000,
                        WatcherRecoveryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1)));
                await _delayAsync(delay, cancellationToken);

                try
                {
                    FileSystemWatcher watcher = EnsureWatcherCreated();
                    watcher.EnableRaisingEvents = false;
                    watcher.EnableRaisingEvents = true;
                    SyncPublicWatcherState();
                    // Compare against the last complete baseline so only files
                    // from the unhealthy window are queued.
                    if (!ReconcileBaselinePair(BaselineReconciliationMode.SincePreviousBaseline))
                    {
                        throw new IOException("Desktop baseline reconciliation remained incomplete.");
                    }
                    Interlocked.Exchange(ref _watcherRecoveryAttempts, 0);
                    App.Log("[DesktopAutoOrganization] Watcher recovered and baseline reconciled.");
                    return;
                }
                catch (Exception ex)
                {
                    App.Log(
                        $"[DesktopAutoOrganization] Watcher recovery attempt {attempt} failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _watcherRecoveryScheduled, 0);
            if (!_disposed &&
                IsAnyMonitoringWanted &&
                Volatile.Read(ref _watcher)?.EnableRaisingEvents != true)
            {
                ScheduleWatcherRecovery();
            }
        }
    }

    private void Queue(
        string path,
        bool bypassBaseline = false,
        bool preserveRetryAttempts = false)
    {
        bool generalEnabled = IsGeneralAutoOrganizationActive;
        bool shortcutEnabled = IsShortcutAutoUpdateActive;
        if (_disposed || (!generalEnabled && !shortcutEnabled))
        {
            return;
        }

        string? fullPath = NormalizePath(path);
        if (fullPath is null)
        {
            return;
        }

        bool isPublicItem = IsUnderPublicDesktop(fullPath);
        bool isShortcutCandidate = DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(fullPath);
        if (isPublicItem && (!shortcutEnabled || !isShortcutCandidate))
        {
            return;
        }

        if (!generalEnabled && !isShortcutCandidate)
        {
            return;
        }

        if (!bypassBaseline && _baseline.Contains(fullPath))
        {
            return;
        }

        DesktopAutoOrganizationWorkItem workItem =
            _states.BeginPending(fullPath, preserveRetryAttempts);
        TimeSpan settleDelay = !generalEnabled || isPublicItem
            ? TimeSpan.FromSeconds(DesktopAutoOrganizationPolicy.DefaultDelaySeconds)
            : DesktopAutoOrganizationPolicy.GetDelay(_settingsService.Settings);
        // The configured wait replaces the old settle grace, so it must not
        // consume the transient-failure retry budget.
        if (_states.MarkDeferred(
                workItem,
                _utcNow().Add(settleDelay),
                countAttempt: false))
        {
            SignalRetryPump();
        }
    }

    private void StartProcessing(DesktopAutoOrganizationWorkItem workItem)
    {
        if (!_states.TryTransition(
                workItem,
                DesktopAutoOrganizationItemState.Pending,
                DesktopAutoOrganizationItemState.Settling))
        {
            return;
        }

        CancellationToken featureToken = _featureCts.Token;
        _ = ProcessAfterSettleAsync(workItem, featureToken);
    }

    private async Task ProcessAfterSettleAsync(
        DesktopAutoOrganizationWorkItem workItem,
        CancellationToken cancellationToken)
    {
        bool moveSucceeded = false;
        // Declared outside the try so the recoverable-unavailability catch
        // can report which target the item was being organized into.
        WidgetConfig? target = null;
        try
        {
            await WaitForDirectoryQuietAsync(workItem.Path, cancellationToken);
            bool generalEnabled = IsGeneralAutoOrganizationActive;
            bool shortcutEnabled = IsShortcutAutoUpdateActive;
            bool isPublicDesktopItem = IsUnderPublicDesktop(workItem.Path);
            bool isShortcutCandidate = DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(workItem.Path);

            if (_disposed ||
                (!generalEnabled && !shortcutEnabled) ||
                !_states.TryTransition(
                    workItem,
                    DesktopAutoOrganizationItemState.Settling,
                    DesktopAutoOrganizationItemState.Processing))
            {
                return;
            }

            if ((isPublicDesktopItem && (!shortcutEnabled || !isShortcutCandidate)) ||
                (!generalEnabled && !isShortcutCandidate))
            {
                MarkIgnored(workItem);
                return;
            }

            DesktopOrganizationFileSnapshot item = isPublicDesktopItem
                ? _scanner.CreatePublicShortcutOrganizationSnapshot(workItem.Path)
                : _scanner.CreateAutoOrganizationSnapshot(workItem.Path);
            if (!item.IsEligible)
            {
                DesktopAutoOrganizationItemState excludedState =
                    DesktopAutoOrganizationStatePolicy.ForSnapshotExclusion(
                        item.ExclusionReason,
                        File.Exists(workItem.Path));
                if (excludedState == DesktopAutoOrganizationItemState.Deferred)
                {
                    Defer(workItem, DesktopAutoOrganizationRetryKind.Finite);
                }
                else if (excludedState == DesktopAutoOrganizationItemState.Missing)
                {
                    MarkMissing(workItem);
                }
                else
                {
                    MarkIgnored(workItem);
                }

                return;
            }

            StableFileProbeResult stable = await WaitForStableFileAsync(
                workItem.Path,
                cancellationToken);
            if (stable.Status == StableFileStatus.Missing)
            {
                MarkMissing(workItem);
                return;
            }

            if (stable.Status == StableFileStatus.Deferred)
            {
                Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                return;
            }

            // The first snapshot may have been captured while a file was
            // still growing. Re-check the per-file safety limit after the
            // stability probe so a file that crossed 100 MB during settling
            // cannot slip through the quick-organization path.
            if (stable.Size > DesktopOrganizationScanner.SlowItemThresholdBytes)
            {
                MarkIgnored(workItem);
                return;
            }

            item = item with
            {
                Size = stable.Size,
                LastWriteTimeUtc = stable.LastWriteTimeUtc
            };
            if (_organizerService.AutoOrganizationSuppressions.TryConsume(
                    workItem.Path))
            {
                App.Log(
                    $"[DesktopAutoOrganization] Explicit restore retained on desktop: " +
                    $"'{workItem.Path}'.");
                MarkIgnored(workItem);
                return;
            }

            if (shortcutEnabled && isShortcutCandidate)
            {
                if (!isPublicDesktopItem && _isDesktopRenameActive())
                {
                    App.Log(
                        $"[DesktopAutoOrganization] Deferred shortcut '{workItem.Path}' while desktop inline rename is active.");
                    Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                    return;
                }

                DesktopShortcutAutoUpdateResult? shortcutUpdateResult = null;
                await DesktopOrganizationTransaction.OperationGate.WaitAsync(cancellationToken);
                try
                {
                    if (!_states.IsCurrent(workItem, DesktopAutoOrganizationItemState.Processing))
                    {
                        return;
                    }

                    if (!File.Exists(workItem.Path))
                    {
                        MarkMissing(workItem);
                        return;
                    }

                    if (!TryCaptureFileFingerprint(workItem.Path, out StableFileFingerprint shortcutFingerprint))
                    {
                        if (File.Exists(workItem.Path))
                        {
                            Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                        }
                        else
                        {
                            MarkMissing(workItem);
                        }

                        return;
                    }

                    if (stable.Fingerprint != shortcutFingerprint)
                    {
                        Queue(workItem.Path, bypassBaseline: true);
                        return;
                    }

                    if (!isPublicDesktopItem && _isDesktopRenameActive())
                    {
                        Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                        return;
                    }

                    shortcutUpdateResult = await _organizerService.ShortcutAutoUpdate.TryUpdateMatchingShortcutsAsync(
                        workItem.Path,
                        isPublicDesktopItem
                            ? DesktopOrganizationSourceScope.Public
                            : DesktopOrganizationSourceScope.Personal,
                        _organizerService.RecordShortcutAutoUpdateHistoryAsync,
                        cancellationToken);
                    if (shortcutUpdateResult is not null)
                    {
                        moveSucceeded = true;
                        _states.MarkTerminal(workItem, DesktopAutoOrganizationItemState.Completed);
                        if (shortcutUpdateResult.DesktopSourceRemoved)
                        {
                            RemoveFromBaseline(workItem.Path);
                        }
                        else
                        {
                            _baseline.Add(workItem.Path);
                        }
                    }
                }
                finally
                {
                    DesktopOrganizationTransaction.OperationGate.Release();
                }

                if (shortcutUpdateResult is not null)
                {
                    foreach (string widgetId in shortcutUpdateResult.UpdatedShortcuts
                                 .Select(u => u.Widget.Id)
                                 .Distinct(StringComparer.Ordinal))
                    {
                        try
                        {
                            await _widgetManager.RefreshFileWidgetAsync(widgetId);
                        }
                        catch (Exception ex)
                        {
                            App.Log($"[DesktopAutoOrganization] Refresh failed after shortcut update '{workItem.Path}': {ex}");
                        }
                    }

                    try
                    {
                        MatchedWidgetShortcut primary = shortcutUpdateResult.UpdatedShortcuts[0];
                        int distinctWidgetCount = shortcutUpdateResult.UpdatedShortcuts
                            .Select(u => u.Widget.Id)
                            .Distinct(StringComparer.Ordinal)
                            .Count();
                        ShortcutAutoUpdated?.Invoke(new DesktopShortcutAutoUpdateCompleted(
                            shortcutUpdateResult.History.Id,
                            shortcutUpdateResult.ShortcutDisplayName,
                            shortcutUpdateResult.DesktopShortcutPath,
                            shortcutUpdateResult.SourceScope,
                            primary.Widget.Id,
                            primary.Widget.Name,
                            distinctWidgetCount,
                            shortcutUpdateResult.DesktopSourceRemoved,
                            shortcutUpdateResult.RequiresPublicDesktopCleanup));
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[DesktopAutoOrganization] Shortcut update notification failed for '{workItem.Path}': {ex}");
                    }

                    return;
                }
            }

            if (!IsGeneralAutoOrganizationActive || isPublicDesktopItem)
            {
                MarkIgnored(workItem);
                return;
            }

            DesktopOrganizationRule? rule = _ruleResolver.Resolve(
                item,
                _settingsService.Settings.DesktopOrganization.DesktopOrganizationRules,
                _settingsService.Settings.WidgetLayout.Widgets);
            if (rule is null)
            {
                MarkIgnored(workItem);
                return;
            }

            target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(widget =>
                string.Equals(widget.Id, rule.TargetWidgetId, StringComparison.Ordinal));
            if (target is null)
            {
                MarkIgnored(workItem);
                return;
            }

            if (_isDesktopRenameActive())
            {
                App.Log(
                    $"[DesktopAutoOrganization] Deferred '{workItem.Path}' while desktop inline rename is active.");
                Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                return;
            }

            await DesktopOrganizationTransaction.OperationGate.WaitAsync(cancellationToken);
            try
            {
                if (!_states.IsCurrent(
                        workItem,
                        DesktopAutoOrganizationItemState.Processing))
                {
                    return;
                }

                if (!File.Exists(workItem.Path))
                {
                    MarkMissing(workItem);
                    return;
                }

                if (!TryCaptureFileFingerprint(
                        workItem.Path,
                        out StableFileFingerprint currentFingerprint))
                {
                    if (File.Exists(workItem.Path))
                    {
                        Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                    }
                    else
                    {
                        MarkMissing(workItem);
                    }

                    return;
                }

                if (stable.Fingerprint != currentFingerprint)
                {
                    Queue(workItem.Path, bypassBaseline: true);
                    return;
                }

                // Recheck after filesystem IO and immediately before starting
                // the path-based move. A same-path replacement has a new generation.
                if (!_states.IsCurrent(
                        workItem,
                        DesktopAutoOrganizationItemState.Processing))
                {
                    return;
                }

                if (_isDesktopRenameActive())
                {
                    App.Log(
                        $"[DesktopAutoOrganization] Deferred '{workItem.Path}' before move while desktop inline rename is active.");
                    Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
                    return;
                }

                OrganizerOperationResult operation = await _organizerService.OrganizeDropAsync(
                    target,
                    target.Name,
                    [workItem.Path],
                    move: true,
                    useShellProgress: false);
                moveSucceeded = true;
                _targetUnavailableNotifiedWidgetIds.TryRemove(target.Id, out _);

                // Moving the source is the transaction boundary. Mark it before
                // best-effort UI work so refresh/notification failures never retry it.
                _states.MarkTerminal(
                    workItem,
                    DesktopAutoOrganizationItemState.Completed);
                RemoveFromBaseline(workItem.Path);

                try
                {
                    await _widgetManager.RefreshFileWidgetAsync(target.Id);
                }
                catch (Exception ex)
                {
                    App.Log($"[DesktopAutoOrganization] Refresh failed after moving '{workItem.Path}': {ex}");
                }

                try
                {
                    ItemOrganized?.Invoke(new DesktopAutoOrganizationCompleted(
                        operation.History.Id,
                        Path.GetFileName(workItem.Path),
                        target.Id,
                        target.Name));
                }
                catch (Exception ex)
                {
                    App.Log($"[DesktopAutoOrganization] Notification failed after moving '{workItem.Path}': {ex}");
                }
            }
            finally
            {
                DesktopOrganizationTransaction.OperationGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Settle-phase work was already preserved by DisableFeature. A
            // cancellation after entering Processing but before the actual move
            // must also become recoverable instead of sticking in Processing.
            if (!moveSucceeded && File.Exists(workItem.Path))
            {
                Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
            }
            else if (!moveSucceeded)
            {
                MarkMissing(workItem);
            }
        }
        catch (IOException ex) when (!moveSucceeded)
        {
            // A mapped target can temporarily disappear (network drive,
            // removable disk, or a transient provider error). Keep the new
            // desktop item recoverable instead of consuming the finite
            // metadata retry budget and silently turning it into Ignored.
            App.Log($"[DesktopAutoOrganization] Storage unavailable for '{workItem.Path}': {ex}");
            if (File.Exists(workItem.Path))
            {
                Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
            }
            else
            {
                MarkMissing(workItem);
            }

            // The recoverable skip must stay visible: warn once per target
            // per unavailability episode (re-armed by a later successful
            // move or a fresh enable cycle) instead of once per deferred
            // item, so a dead drive with steady traffic does not spam.
            if (ex is OrganizerService.MappedFolderUnavailableException mapped &&
                target is not null &&
                _targetUnavailableNotifiedWidgetIds.TryAdd(target.Id, 0))
            {
                RaiseTargetUnavailable(target.Name, mapped.Path);
            }
        }
        catch (UnauthorizedAccessException ex) when (!moveSucceeded)
        {
            // Permission changes on the source or mapped target are also
            // recoverable and should be retried after access is restored.
            App.Log($"[DesktopAutoOrganization] Access unavailable for '{workItem.Path}': {ex}");
            if (File.Exists(workItem.Path))
            {
                Defer(workItem, DesktopAutoOrganizationRetryKind.Persistent);
            }
            else
            {
                MarkMissing(workItem);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopAutoOrganization] Failed path='{workItem.Path}': {ex}");
            if (moveSucceeded)
            {
                _states.MarkTerminal(
                    workItem,
                    DesktopAutoOrganizationItemState.Completed);
                RemoveFromBaseline(workItem.Path);
            }
            else if (!File.Exists(workItem.Path))
            {
                MarkMissing(workItem);
            }
            else
            {
                Defer(workItem, DesktopAutoOrganizationRetryKind.Finite);
            }
        }
    }

    private void RaiseTargetUnavailable(string widgetName, string targetPath)
    {
        try
        {
            AutoOrganizationTargetUnavailable?.Invoke(
                new DesktopOrganizationTargetUnavailableSummary(
                    new[] { widgetName },
                    new[] { targetPath }));
        }
        catch (Exception ex)
        {
            App.Log(
                $"[DesktopAutoOrganization] Target-unavailable notification failed: {ex}");
        }
    }

    private async Task<StableFileProbeResult> WaitForStableFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        StableFileProbeResult? previous = null;
        int stableMatches = 0;
        for (int probe = 0; probe < StableProbeCount; probe++)
        {
            if (!File.Exists(path) || Directory.Exists(path))
            {
                return StableFileProbeResult.Missing;
            }

            try
            {
                if (!TryCaptureFileFingerprint(path, out StableFileFingerprint fingerprint))
                {
                    previous = null;
                    await _delayAsync(StabilityProbeDelay, cancellationToken);
                    continue;
                }

                var current = new StableFileProbeResult(
                    StableFileStatus.Stable,
                    fingerprint);
                if (previous == current)
                {
                    stableMatches++;
                    if (stableMatches >= RequiredStableMatches)
                    {
                        return current;
                    }
                }
                else
                {
                    stableMatches = 0;
                }

                previous = current;
            }
            catch (IOException)
            {
                previous = null;
            }
            catch (UnauthorizedAccessException)
            {
                previous = null;
            }

            await _delayAsync(StabilityProbeDelay, cancellationToken);
        }

        return File.Exists(path)
            ? StableFileProbeResult.Deferred
            : StableFileProbeResult.Missing;
    }

    private async Task WaitForDirectoryQuietAsync(
        string path,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            DateTimeOffset now = _utcNow();
            DesktopDirectoryActivitySnapshot activity =
                _activityTracker.GetSnapshot(path, now);
            if (activity.EventCount < 2)
            {
                return;
            }

            TimeSpan quietFor = now - activity.LastEventAt;
            if (quietFor >= ActivityQuietDelay)
            {
                return;
            }

            TimeSpan remaining = ActivityQuietDelay - quietFor;
            await _delayAsync(
                remaining > TimeSpan.FromMilliseconds(250)
                    ? TimeSpan.FromMilliseconds(250)
                    : remaining,
                cancellationToken);
        }
    }

    private void ObserveActivity(string path)
    {
        _activityTracker.Observe(path, _utcNow());
    }

    private static bool TryCaptureFileFingerprint(
        string path,
        out StableFileFingerprint fingerprint)
    {
        fingerprint = default;
        try
        {
            // FileShare.Read rejects any open writer or deleter with IOException
            // without taking an exclusive lock that would block external writers
            // or fail when Explorer / Search / AV holds a benign read handle.
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.SequentialScan);
            if (Kernel32NativeMethods.GetFileInformationByHandle(
                    stream.SafeFileHandle,
                    out Kernel32NativeMethods.ByHandleFileInformation info))
            {
                long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
                long lastWriteFileTime = ((long)(uint)info.LastWriteTime.dwHighDateTime << 32) |
                    (uint)info.LastWriteTime.dwLowDateTime;
                long creationFileTime = ((long)(uint)info.CreationTime.dwHighDateTime << 32) |
                    (uint)info.CreationTime.dwLowDateTime;
                fingerprint = new StableFileFingerprint(
                    length,
                    DateTime.FromFileTimeUtc(lastWriteFileTime),
                    DateTime.FromFileTimeUtc(creationFileTime),
                    new FileIdentity(
                        info.VolumeSerialNumber,
                        ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow));
                return true;
            }

            var file = new FileInfo(path);
            fingerprint = new StableFileFingerprint(
                file.Length,
                file.LastWriteTimeUtc,
                file.CreationTimeUtc,
                null);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static FileIdentity? TryGetFileIdentity(SafeFileHandle handle)
    {
        return Kernel32NativeMethods.GetFileInformationByHandle(
            handle,
            out Kernel32NativeMethods.ByHandleFileInformation information)
            ? new FileIdentity(
                information.VolumeSerialNumber,
                ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow)
            : null;
    }

    private void MarkIgnored(DesktopAutoOrganizationWorkItem workItem)
    {
        if (_states.MarkTerminal(workItem, DesktopAutoOrganizationItemState.Ignored))
        {
            _baseline.Add(workItem.Path);
        }
    }

    private void MarkMissing(DesktopAutoOrganizationWorkItem workItem)
    {
        if (_states.MarkTerminal(workItem, DesktopAutoOrganizationItemState.Missing))
        {
            RemoveFromBaseline(workItem.Path);
        }
    }

    private void Defer(
        DesktopAutoOrganizationWorkItem workItem,
        DesktopAutoOrganizationRetryKind retryKind)
    {
        DesktopAutoOrganizationStateSnapshot? snapshot = _states.GetSnapshot(workItem.Path);
        int nextAttempt = (snapshot?.RetryAttempts ?? 0) + 1;
        DesktopAutoOrganizationRetryDecision decision =
            DesktopAutoOrganizationRetrySchedule.Evaluate(
                retryKind,
                nextAttempt,
                FastRetryAttemptLimit,
                DeferredRetryDelay);
        if (!decision.ShouldRetry)
        {
            App.Log(
                $"[DesktopAutoOrganization] Ignoring '{workItem.Path}' after " +
                $"{FastRetryAttemptLimit} transient metadata/operation retries.");
            MarkIgnored(workItem);
            return;
        }

        if (_states.MarkDeferred(workItem, _utcNow().Add(decision.Delay)))
        {
            SignalRetryPump();
        }
    }

    private async Task RetryPumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!IsAnyMonitoringWanted)
                {
                    await _retrySignal.WaitAsync(cancellationToken);
                    continue;
                }

                DateTimeOffset now = _utcNow();
                IReadOnlyList<DesktopAutoOrganizationWorkItem> due =
                    _states.TakeDueDeferred(now);
                foreach (DesktopAutoOrganizationWorkItem workItem in due)
                {
                    StartProcessing(workItem);
                }

                DateTimeOffset? nextRetryAt = _states.GetNextRetryAt();
                if (nextRetryAt is null)
                {
                    await _retrySignal.WaitAsync(cancellationToken);
                    continue;
                }

                TimeSpan delay = nextRetryAt.Value - _utcNow();
                if (delay <= TimeSpan.Zero)
                {
                    continue;
                }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task delayTask = _delayAsync(delay, waitCts.Token);
                Task signalTask = _retrySignal.WaitAsync(waitCts.Token);
                Task completed = await Task.WhenAny(delayTask, signalTask);
                await completed;
                waitCts.Cancel();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void SignalRetryPump()
    {
        try
        {
            _retrySignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void RemoveFromBaseline(string path)
    {
        _baseline.Remove(path);
    }

    private static string? NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _featureCts.Cancel();
        CancelRetryPump();
        _lifetimeCts.Cancel();
        _settingsService.SettingsChanged -= OnSettingsChanged;
        DisposeWatcher();
        // RetryPump may still be unwinding its canceled semaphore wait. The
        // managed semaphore is intentionally left for GC to avoid dispose races.
        _featureCts.Dispose();
        _lifetimeCts.Dispose();
    }

    private enum BaselineReconciliationMode
    {
        SinceCutoff,
        SincePreviousBaseline
    }

    private enum StableFileStatus
    {
        Stable,
        Deferred,
        Missing
    }

    private readonly record struct StableFileProbeResult(
        StableFileStatus Status,
        StableFileFingerprint Fingerprint)
    {
        public long Size => Fingerprint.Size;

        public DateTime LastWriteTimeUtc => Fingerprint.LastWriteTimeUtc;

        public static StableFileProbeResult Deferred =>
            new(StableFileStatus.Deferred, default);

        public static StableFileProbeResult Missing =>
            new(StableFileStatus.Missing, default);
    }

    private readonly record struct StableFileFingerprint(
        long Size,
        DateTime LastWriteTimeUtc,
        DateTime CreationTimeUtc,
        FileIdentity? Identity);

    private readonly record struct FileIdentity(
        uint VolumeSerialNumber,
        ulong FileIndex);

}

public sealed record DesktopAutoOrganizationCompleted(
    string HistoryId,
    string FileName,
    string TargetWidgetId,
    string TargetWidgetName);

public sealed record DesktopShortcutAutoUpdateCompleted(
    string HistoryId,
    string ShortcutDisplayName,
    string DesktopShortcutPath,
    DesktopOrganizationSourceScope SourceScope,
    string PrimaryWidgetId,
    string PrimaryWidgetName,
    int UpdatedWidgetCount,
    bool DesktopSourceRemoved,
    bool RequiresPublicDesktopCleanup);
