using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Batch 3c-1: the remote facade pattern end-to-end — the settings-host
/// proxies (RemoteSettingsHotkeyActions / RemoteSettingsDataActions) over the
/// pipe against the main-side router wired to fake in-process facades, plus
/// the reload-push payload format that carries the echo-suppression host
/// commit id.
/// </summary>
public sealed class SettingsIpcFacadeTests : IDisposable
{
    private readonly string _tempRoot;

    public SettingsIpcFacadeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    /// <summary>
    /// Batch R10: the void notifications on the remote facades became
    /// fire-and-forget (they used to block the host UI thread in the COM
    /// modal loop), so their loopback effects need a bounded poll instead
    /// of an immediate assert.
    /// </summary>
    private static async Task UntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private sealed class FakeHotkeyActions : ISettingsHotkeyActions
    {
        public GlobalHotkeyRuntimeState? StateToReturn;
        public GlobalHotkeyActivation? AppliedActivation;
        public bool ApplyResult = true;
        public bool ResetResult = true;
        public bool RefreshCalled;
        public bool? SetEnabledArg;
        public bool GestureOwnedResult = false;
        public bool DoubleClickArg;
        public bool SuspendCalled;
        public bool ResumeCalled;

        public event Action? RegistrationChanged;

        public void RaiseRegistrationChanged() => RegistrationChanged?.Invoke();

        public GlobalHotkeyRuntimeState? GetRuntimeState() => StateToReturn;

        public bool TryApplyActivation(GlobalHotkeyActivation activation, out string? applyError)
        {
            AppliedActivation = activation;
            applyError = ApplyResult ? null : "apply failed";
            return ApplyResult;
        }

        public bool ResetToDefault(out string? error)
        {
            error = ResetResult ? null : "reset failed";
            return ResetResult;
        }

        public void RefreshRegistration() => RefreshCalled = true;

        public void SetEnabled(bool enabled) => SetEnabledArg = enabled;

        public bool SearchHotkeyRegistered = true;
        public bool? SearchSetEnabledArg;
        public GlobalHotkeyGesture? SearchAppliedGesture;
        public bool SearchApplyResult = true;
        public bool SearchRefreshCalled;

        public Task<bool> IsSearchHotkeyRegisteredAsync() => Task.FromResult(SearchHotkeyRegistered);

        public void SetSearchHotkeyEnabled(bool enabled) => SearchSetEnabledArg = enabled;

        public GlobalHotkeyActivation? SearchAppliedActivation;

        public bool TryApplySearchHotkeyGesture(GlobalHotkeyGesture gesture, out string? error)
        {
            SearchAppliedGesture = gesture;
            error = SearchApplyResult ? null : "search apply failed";
            return SearchApplyResult;
        }

        public bool TryApplySearchHotkeyActivation(GlobalHotkeyActivation activation, out string? error)
        {
            SearchAppliedActivation = activation;
            error = SearchApplyResult ? null : "search apply failed";
            return SearchApplyResult;
        }

        public void RefreshSearchHotkeyRegistration() => SearchRefreshCalled = true;

        public DesktopDoubleClickToggleResult TrySetDesktopDoubleClickEnabled(bool enabled)
        {
            DoubleClickArg = enabled;
            return new DesktopDoubleClickToggleResult(!enabled, 42);
        }

        public void SuspendHotkeysForRecording() => SuspendCalled = true;

        public void ResumeHotkeysAfterRecording() => ResumeCalled = true;
    }

    private sealed class FakeDataActions : ISettingsDataActions
    {
        public (int Active, int Recent) Counts = (7, 3);
        public bool Cleared;
        public bool ClearedRecent;
        public bool CleanupCalled;
        public QuickCaptureImageCacheInfo? InfoToReturn = new(4, 1024, 1, 256);

        public Task<(int ActiveCount, int RecentCount)> GetQuickCaptureCountsAsync() =>
            Task.FromResult(Counts);

        public Task ClearQuickCaptureDataAsync()
        {
            Cleared = true;
            return Task.CompletedTask;
        }

        public Task ClearQuickCaptureRecentAsync()
        {
            ClearedRecent = true;
            return Task.CompletedTask;
        }

        public Task<QuickCaptureImageCacheCleanupResult> ClearUnusedQuickCaptureImageCacheAsync()
        {
            CleanupCalled = true;
            return Task.FromResult(new QuickCaptureImageCacheCleanupResult(1, 256));
        }

        public Task<QuickCaptureImageCacheInfo?> GetQuickCaptureImageCacheInfoAsync() =>
            Task.FromResult(InfoToReturn);

        public string? MirrorFolderPath;

        public Task<string?> GetQuickCaptureMirrorFolderAsync() =>
            Task.FromResult(MirrorFolderPath);

        public Task SetQuickCaptureMirrorFolderAsync(string? folderPath)
        {
            MirrorFolderPath = string.IsNullOrWhiteSpace(folderPath) ? null : folderPath;
            return Task.CompletedTask;
        }

        public Task<DeskBox.Models.ClipboardStorageStats?> GetClipboardStorageStatsAsync() =>
            Task.FromResult<DeskBox.Models.ClipboardStorageStats?>(new DeskBox.Models.ClipboardStorageStats(5, 2, 1, 2048, []));

        public Task<int> ClearClipboardUnpinnedAsync() => Task.FromResult(3);

        public Task<IReadOnlyList<DeskBox.Models.ClipboardObservedApp>> GetClipboardObservedAppsAsync() =>
            Task.FromResult<IReadOnlyList<DeskBox.Models.ClipboardObservedApp>>([]);
    }

    private sealed record Loopback(
        SettingsIpcServer Server,
        FakeHotkeyActions Hotkey,
        FakeDataActions Data,
        FakeRestoreActions Restore,
        FakeWidgetActions Widget,
        FakeAppActions AppActions,
        FakeBackupCommands BackupCommands,
        FakeBackupRestore BackupRestore,
        FakeBackupSettings BackupSettings,
        FakeUpdateService UpdateService,
        SettingsIpcClient Client);

    private static async Task<Loopback> StartLoopbackAsync(string pipeName, SettingsService settings)
    {
        var hotkey = new FakeHotkeyActions();
        var data = new FakeDataActions();
        var restore = new FakeRestoreActions();
        var widget = new FakeWidgetActions();
        var appActions = new FakeAppActions();
        var backupCommands = new FakeBackupCommands();
        var backupRestore = new FakeBackupRestore();
        var backupSettings = new FakeBackupSettings();
        var updateService = new FakeUpdateService();
        SettingsIpcServer? server = null;
        var router = new SettingsIpcMethodRouter(
            settings,
            hotkey,
            data,
            restore,
            widget,
            appActions,
            pushEvent: (method, payload) =>
                server?.SendEventAsync(method, payload) ?? Task.CompletedTask,
            backupCommands: backupCommands,
            backupRestore: backupRestore,
            backupSettings: backupSettings,
            appUpdate: updateService);
        server = SettingsIpcServer.Start(pipeName, router.DispatchAsync);
        var client = await SettingsIpcClient.ConnectAsync(pipeName, TimeSpan.FromMilliseconds(200), attempts: 25);
        (bool ok, string? payload, _) = await client.RequestAsync(SettingsIpcMethods.Ping);
        Assert.True(ok, "loopback ping failed: " + payload);
        return new Loopback(
            server, hotkey, data, restore, widget, appActions,
            backupCommands, backupRestore, backupSettings, updateService, client);
    }

    private static string PipeName() => "deskbox-tests-facade-ipc-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task HostFarewell_RoutesSenderPidToTheCoordinatorCallback()
    {
        // Batch R12 re-review: the farewell carries the sender's own pid so
        // a stale goodbye can never evict a freshly spawned replacement
        // host — this pins the payload's end-to-end delivery through the
        // router (the coordinator-side eviction logic is App-coupled and
        // lives behind the callback wired in production).
        var settings = new SettingsService(_tempRoot);
        string? seen = "unset";
        var router = new SettingsIpcMethodRouter(
            settings,
            new FakeHotkeyActions(),
            new FakeDataActions(),
            onHostFarewell: received => seen = received);
        (bool ok, string? payload, string? error) = await router.DispatchAsync(
            SettingsIpcMethods.HostFarewell,
            "12345",
            cancellationToken: default);
        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal("12345", seen);
    }

    [Fact]
    public async Task HostBootReady_RoutesToTheCoordinatorCallback()
    {
        // Deep review R13 (D5): the coordinator queues intent pushes until
        // this notice arrives — pin the routing so a protocol regression
        // cannot silently strand every queued intent.
        var settings = new SettingsService(_tempRoot);
        bool seen = false;
        var router = new SettingsIpcMethodRouter(
            settings,
            new FakeHotkeyActions(),
            new FakeDataActions(),
            onHostBootReady: () => seen = true);
        (bool ok, string? _, string? error) = await router.DispatchAsync(
            SettingsIpcMethods.HostBootReady,
            null,
            cancellationToken: default);
        Assert.True(ok);
        Assert.Null(error);
        Assert.True(seen);
    }

    [Fact]
    public async Task HotkeyFacade_RoundTripsEveryCommand()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        var server = loop.Server;
        var hotkey = loop.Hotkey;
        var client = loop.Client;
        var remote = new RemoteSettingsHotkeyActions(client);
        try
        {
            var expectedState = new GlobalHotkeyRuntimeState(
                true,
                null,
                "F7",
                // VK_F7 = 0x78
                GlobalHotkeyActivation.FromChord(new GlobalHotkeyGesture(HotkeyModifierKeys.None, 0x78)));
            hotkey.StateToReturn = expectedState;
            // Deep review R18 (A-#3): GetRuntimeState is a push-fed cache now —
            // the constructor primes it asynchronously, so bounded-poll for it.
            await UntilAsync(() => remote.GetRuntimeState() is not null);
            Assert.Equal(expectedState, remote.GetRuntimeState());

            var activation = GlobalHotkeyActivation.FromChord(
                new GlobalHotkeyGesture(HotkeyModifierKeys.Alt | HotkeyModifierKeys.Control, 0x20));
            Assert.True(remote.TryApplyActivation(activation, out string? applyError));
            Assert.Null(applyError);
            Assert.Equal(activation, hotkey.AppliedActivation);

            var searchDoubleShift = GlobalHotkeyActivation.FromDoubleTapModifier(HotkeyModifierKeys.Shift);
            Assert.True(remote.TryApplySearchHotkeyActivation(searchDoubleShift, out string? searchApplyErr));
            Assert.Null(searchApplyErr);
            Assert.Equal(searchDoubleShift, hotkey.SearchAppliedActivation);

            hotkey.ResetResult = false;
            Assert.False(remote.ResetToDefault(out string? resetError));
            Assert.Equal("reset failed", resetError);

            remote.RefreshRegistration();
            // Fire-and-forget since batch R10: the send rides the pipe
            // asynchronously, so the effect needs a bounded poll.
            await UntilAsync(() => hotkey.RefreshCalled);
            Assert.True(hotkey.RefreshCalled);

            remote.SetEnabled(false);
            await UntilAsync(() => hotkey.SetEnabledArg is false);
            Assert.False(hotkey.SetEnabledArg);

            // (gesture-owned round trips removed in deep review R13-3: the
            // predicates are settings-mirror computations the host performs
            // locally — no wire left to round-trip.)

            DesktopDoubleClickToggleResult toggle = remote.TrySetDesktopDoubleClickEnabled(true);
            Assert.True(hotkey.DoubleClickArg);
            Assert.False(toggle.Applied);
            Assert.Equal(42, toggle.ErrorCode);

            remote.SuspendHotkeysForRecording();
            remote.ResumeHotkeysAfterRecording();
            // Fire-and-forget since batch R11: bounded poll for the pair.
            await UntilAsync(() => hotkey.SuspendCalled && hotkey.ResumeCalled);
            Assert.True(hotkey.SuspendCalled);
            Assert.True(hotkey.ResumeCalled);
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task SearchHotkeyFacade_RoundTripsEveryCommandAndBridgesTheController()
    {
        // Batch R9: the search section's hotkey card was dead in the retail
        // settings host (getHotkey: () => null) — these commands are its
        // only path to the live service in the MAIN process.
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        var hotkey = loop.Hotkey;
        var client = loop.Client;
        try
        {
            var remote = new RemoteSettingsHotkeyActions(client);

            hotkey.SearchHotkeyRegistered = true;
            Assert.True(await remote.IsSearchHotkeyRegisteredAsync());

            remote.SetSearchHotkeyEnabled(false);
            await UntilAsync(() => hotkey.SearchSetEnabledArg is false);
            Assert.False(hotkey.SearchSetEnabledArg);

            var gesture = new GlobalHotkeyGesture(HotkeyModifierKeys.Alt, 0x44);
            Assert.True(remote.TryApplySearchHotkeyGesture(gesture, out string? applyError));
            Assert.Null(applyError);
            Assert.Equal(gesture, hotkey.SearchAppliedGesture);

            hotkey.SearchApplyResult = false;
            Assert.False(remote.TryApplySearchHotkeyGesture(gesture, out string? failedError));
            Assert.Equal("search apply failed", failedError);
            hotkey.SearchApplyResult = true;

            remote.RefreshSearchHotkeyRegistration();
            await UntilAsync(() => hotkey.SearchRefreshCalled);
            Assert.True(hotkey.SearchRefreshCalled);

            // The coordinator-facing adapter rides the same commands; the
            // registration cache converges off the async probe (deep review
            // R13-3), and the main-hotkey ownership predicate is a local
            // mirror computation.
            var controller = new RemoteSearchHotkeyController(
                remote,
                () => new GlobalHotkeyGesture(HotkeyModifierKeys.Alt, 0x44),
                () => DeskBox.Models.GlobalHotkeyActivation.FromChord(gesture));
            await UntilAsync(() => controller.IsRegistered);
            Assert.True(controller.IsRegistered);
            Assert.Equal(
                new GlobalHotkeyGesture(HotkeyModifierKeys.Alt, 0x44),
                controller.CurrentGesture);
            controller.SetEnabled(true);
            await UntilAsync(() => hotkey.SearchSetEnabledArg is true);
            Assert.True(hotkey.SearchSetEnabledArg);
            Assert.True(controller.IsGestureOwnedByMainHotkey(gesture));
            Assert.False(controller.IsGestureOwnedByMainHotkey(
                new GlobalHotkeyGesture(HotkeyModifierKeys.Control, 0x44)));
        }
        finally
        {
            await client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task DataFacade_RoundTripsEveryCommand()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        var server = loop.Server;
        var data = loop.Data;
        var client = loop.Client;
        var remote = new RemoteSettingsDataActions(client);
        try
        {
            (int active, int recent) = await remote.GetQuickCaptureCountsAsync();
            Assert.Equal((7, 3), (active, recent));

            await remote.ClearQuickCaptureDataAsync();
            Assert.True(data.Cleared);

            await remote.ClearQuickCaptureRecentAsync();
            Assert.True(data.ClearedRecent);

            QuickCaptureImageCacheCleanupResult cleanup = await remote.ClearUnusedQuickCaptureImageCacheAsync();
            Assert.True(data.CleanupCalled);
            Assert.Equal(1, cleanup.DeletedFileCount);
            Assert.Equal(256, cleanup.DeletedBytes);

            QuickCaptureImageCacheInfo? info = await remote.GetQuickCaptureImageCacheInfoAsync();
            Assert.NotNull(info);
            Assert.Equal(4, info!.TotalFileCount);

            Assert.Null(await remote.GetQuickCaptureMirrorFolderAsync());
            await remote.SetQuickCaptureMirrorFolderAsync(@"C:\Notes\QuickCapture");
            Assert.Equal(@"C:\Notes\QuickCapture", data.MirrorFolderPath);
            Assert.Equal(@"C:\Notes\QuickCapture", await remote.GetQuickCaptureMirrorFolderAsync());
            await remote.SetQuickCaptureMirrorFolderAsync(null);
            Assert.Null(await remote.GetQuickCaptureMirrorFolderAsync());
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task HotkeyRegistrationEvent_ReachesRemoteSubscribers()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        var server = loop.Server;
        var client = loop.Client;
        var remote = new RemoteSettingsHotkeyActions(client);
        int invocationCount = 0;
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.RegistrationChanged += () =>
        {
            Interlocked.Increment(ref invocationCount);
            raised.TrySetResult();
        };
        try
        {
            await server.SendEventAsync(SettingsIpcMethods.HotkeyRegistrationChanged, null);
            await raised.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref invocationCount));
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public void ReloadPayload_ComposesAndParsesWithEchoSuppression()
    {
        string withHost = SettingsIpcReloadPayload.Compose(11, 7);
        Assert.True(SettingsIpcReloadPayload.TryParse(withHost, out long mainId, out long? hostId));
        Assert.Equal(11, mainId);
        Assert.Equal(7, hostId);

        string withoutHost = SettingsIpcReloadPayload.Compose(12, null);
        Assert.True(SettingsIpcReloadPayload.TryParse(withoutHost, out long mainId2, out long? hostId2));
        Assert.Equal(12, mainId2);
        Assert.Null(hostId2);

        Assert.False(SettingsIpcReloadPayload.TryParse(null, out _, out _));
        Assert.False(SettingsIpcReloadPayload.TryParse("garbage", out _, out _));
    }

    private sealed class FakeRestoreActions : ISettingsRestoreActions
    {
        public DeskBoxRestorePreparation Preparation = new(
            DateTimeOffset.UtcNow,
            "1.6.0",
            3,
            1024,
            15,
            true);
        public bool ConfirmResult = true;
        public bool Cancelled;
        public string? DeletedSnapshot;
        public bool Scanned;

        public Task<DeskBoxRestorePreparation> PrepareRestoreAsync(string archivePath) =>
            Task.FromResult(Preparation);

        public Task<bool> ConfirmPendingFullRestoreAsync() => Task.FromResult(ConfirmResult);

        public Task CancelPendingRestoreAsync()
        {
            Cancelled = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DeskBoxBackupSnapshotInfo>> GetSnapshotInventoryAsync() => Task.FromResult<IReadOnlyList<DeskBoxBackupSnapshotInfo>>(
        [
            new("c:\\snap.zip", "pre-restore", DateTimeOffset.UtcNow, 2048, true, null, 15),
        ]);

        public Task DeleteSnapshotAsync(string snapshotPath)
        {
            DeletedSnapshot = snapshotPath;
            return Task.CompletedTask;
        }

        public Task<DeskBoxAttachmentHealthReport> ScanAttachmentHealthAsync()
        {
            Scanned = true;
            return Task.FromResult(new DeskBoxAttachmentHealthReport(
                5, [], [], [], 0));
        }
    }

    private sealed class FakeWidgetActions : ISettingsWidgetActions
    {
        public bool HostAvailable = true;
        public WidgetKind EnabledArg;
        public string? LayerReason;
        public bool NotifiedGroup;
        public IReadOnlyList<ManagedStorageFolderCleanupCandidate>? Orphans =
        [
            new("folder", "C:\\managed\\folder", 4),
        ];
        public string? MovedOrphan;
        public (string Path, nint Hwnd)? DeletedOrphan;
        public string? MigrationRoot;
        public ManagedStorageMigrationResult MigrationResult =
            new(2, "C:\\old", "C:\\new", 7, 4096, false);
        public List<GlanceWidgetInstanceInfo> Glance =
        [
            new("g1", "First", true),
            new("g2", "Second", false),
        ];
        public bool GlanceFeatureEnabled = true;
        public string? RenamedGlance;
        public (string WidgetId, WidgetScreenBindingMode Mode, string? ScreenId)? Binding;
        public OrganizationHistoryEntry? LatestEntry = new() { Id = "h1", CanUndo = true };
        public (string Id, nint Hwnd)? OrgUndo;
        private WidgetMoveAllUndoToken? _lastMoveAllToken;

        public bool IsHostAvailable => HostAvailable;

        public bool IsFeatureWidgetEnabled(WidgetKind kind)
        {
            EnabledArg = kind;
            return true;
        }

        public List<Contracts.GroupPresentationChange> GroupPresentations { get; } = [];
        public List<Contracts.GroupNavigationDefaultsChange> NavDefaults { get; } = [];
        public List<Contracts.LayoutPreferencesChange> LayoutPreferences { get; } = [];
        public List<Contracts.CapsuleOverrideReset> CapsuleResets { get; } = [];

        public Task ApplyGroupPresentation(Contracts.GroupPresentationChange change)
        {
            GroupPresentations.Add(change);
            return Task.CompletedTask;
        }

        public Task ApplyGroupNavigationDefaults(Contracts.GroupNavigationDefaultsChange change)
        {
            NavDefaults.Add(change);
            return Task.CompletedTask;
        }

        public Task ApplyLayoutPreferences(Contracts.LayoutPreferencesChange change)
        {
            LayoutPreferences.Add(change);
            return Task.CompletedTask;
        }

        public Task ResetCapsuleOverrides(Contracts.CapsuleOverrideReset reset)
        {
            CapsuleResets.Add(reset);
            return Task.CompletedTask;
        }

        public int ClearPerWidgetBackgroundsCalls { get; set; }
        public Task ClearPerWidgetBackgrounds()
        {
            ClearPerWidgetBackgroundsCalls++;
            return Task.CompletedTask;
        }

        public Func<WidgetKind, bool, bool>? SetFeatureWidgetEnabledOverride { get; set; }

        public Task<bool> SetFeatureWidgetEnabled(WidgetKind kind, bool enabled)
        {
            SyncToggles.Add((kind, enabled));
            return Task.FromResult(SetFeatureWidgetEnabledOverride?.Invoke(kind, enabled) ?? enabled);
        }

        public List<(WidgetKind Kind, bool Enabled)> SyncToggles { get; } = [];

        public Task ResetFeatureWidgetAsync(WidgetKind kind) => Task.CompletedTask;

        public void RefreshVisibleWidgetDesktopLayers(string reason) => LayerReason = reason;

        public void NotifyWidgetGroupPresentationSettingsChanged() => NotifiedGroup = true;


        public Task<bool> ReorderWidgetGroupMemberAsync(string sourceWidgetId, string targetWidgetId) =>
            Task.FromResult(true);

        public Task<bool> RemoveWidgetFromGroupAsync(string widgetId) => Task.FromResult(true);

        public Task<bool> DissolveWidgetGroupContainingAsync(string widgetId) => Task.FromResult(true);

        public IReadOnlyList<ManagedStorageFolderCleanupCandidate>? GetOrphanManagedStorageFolders() => Orphans;

        public Task<int> RestoreOrphanManagedStorageFoldersAsync(IReadOnlyList<string> folderPaths) =>
            Task.FromResult(folderPaths.Count);

        public Task MoveOrphanManagedStorageFolderContentsToDesktopAsync(string folderPath)
        {
            MovedOrphan = folderPath;
            return Task.CompletedTask;
        }

        public Task DeleteOrphanManagedStorageFolderAsync(string folderPath, nint ownerWindowHandle)
        {
            DeletedOrphan = (folderPath, ownerWindowHandle);
            return Task.CompletedTask;
        }

        public int GetDefaultManagedStorageWidgetCount() => 6;

        public Func<string, CancellationToken, Task<ManagedStorageMigrationPreview>>? PreviewHandler;
        public Func<string, ManagedStorageMigrationOptions?, Task<ManagedStorageMigrationResult>>? MigrateHandler;
        public Func<string, CancellationToken, Task<ManagedStorageMigrationResult?>>? EmptySwitchHandler;
        public Func<string, CancellationToken, Task<ManagedStorageMigrationCleanupResult>>? RetrySourceCleanupHandler = null;
        public Func<string, CancellationToken, Task<ManagedStorageMigrationCleanupResult>>? CleanupCopiesHandler = null;
        public ManagedStorageMigrationOptions? LastMigrationOptions;

        public Task<ManagedStorageMigrationPreview> PreviewManagedStorageMigrationAsync(
            string newRootPath,
            CancellationToken token) =>
            PreviewHandler is not null
                ? PreviewHandler(newRootPath, token)
                : Task.FromResult(new ManagedStorageMigrationPreview(3, 9, 2048, false, null));

        public async Task<ManagedStorageMigrationResult> UpdateDefaultManagedStorageRootAsync(
            string newRootPath,
            ManagedStorageMigrationOptions? options)
        {
            LastMigrationOptions = options;
            if (MigrateHandler is not null)
            {
                return await MigrateHandler(newRootPath, options);
            }

            MigrationRoot = newRootPath;
            options?.Progress?.Report(new ManagedStorageMigrationProgress(
                ManagedStorageMigrationPhase.Copying,
                1,
                2,
                0,
                0,
                null));
            await Task.Delay(10);
            return MigrationResult;
        }

        public Task<ManagedStorageMigrationResult?> TrySwitchEmptyManagedStorageRootAsync(
            string newRootPath,
            CancellationToken token) =>
            EmptySwitchHandler is not null
                ? EmptySwitchHandler(newRootPath, token)
                : Task.FromResult<ManagedStorageMigrationResult?>(null);

        public Task<ManagedStorageMigrationCleanupResult> RetryManagedStorageSourceCleanupAsync(
            string newRootPath,
            CancellationToken token) =>
            RetrySourceCleanupHandler is not null
                ? RetrySourceCleanupHandler(newRootPath, token)
                : Task.FromResult(new ManagedStorageMigrationCleanupResult(2, 0, 1024, false));

        public Task<ManagedStorageMigrationCleanupResult> CleanupInterruptedMigrationCopiesAsync(
            string newRootPath,
            CancellationToken token) =>
            CleanupCopiesHandler is not null
                ? CleanupCopiesHandler(newRootPath, token)
                : Task.FromResult(new ManagedStorageMigrationCleanupResult(3, 0, 4096, false));

        public IReadOnlyList<GlanceWidgetInstanceInfo> GetGlanceWidgetInstances() => Glance;

        public bool IsGlanceFeatureEnabled => GlanceFeatureEnabled;

        public Task<GlanceWidgetInstanceInfo> CreateGlanceWidgetAsync(string? sourceWidgetId) =>
            Task.FromResult(new GlanceWidgetInstanceInfo("g3", sourceWidgetId ?? "fresh", true));

        public Task SetGlanceWidgetInstanceEnabledAsync(string widgetId, bool enabled) => Task.CompletedTask;

        public Task<bool> LocateGlanceWidgetAsync(string widgetId) => Task.FromResult(true);

        public Task RemoveGlanceWidgetAsync(string widgetId) => Task.CompletedTask;

        public Task<IReadOnlyList<GlanceWidgetInstanceInfo>> GetCustomWidgetInstancesAsync() => Task.FromResult<IReadOnlyList<GlanceWidgetInstanceInfo>>(Glance);

        public Task<GlanceWidgetInstanceInfo> CreateCustomWidgetAsync(string? templateOrPackageSpec) =>
            Task.FromResult(new GlanceWidgetInstanceInfo("c1", templateOrPackageSpec ?? "work-logger", true));

        public Contracts.CustomWidgetCreateOptions? LastCustomCreateOptions { get; private set; }
        public List<Contracts.CustomWidgetSettingsMutation> CustomMutations { get; } = [];

        public Task<GlanceWidgetInstanceInfo> CreateCustomWidgetWithSetupAsync(Contracts.CustomWidgetCreateOptions options)
        {
            LastCustomCreateOptions = options;
            return Task.FromResult(new GlanceWidgetInstanceInfo("c2", options.Spec ?? "custom", true));
        }

        public Task ApplyCustomWidgetMutationAsync(Contracts.CustomWidgetSettingsMutation mutation)
        {
            CustomMutations.Add(mutation);
            return Task.CompletedTask;
        }

        public Task SetCustomWidgetInstanceEnabledAsync(string widgetId, bool enabled) => Task.CompletedTask;

        public Task<bool> LocateCustomWidgetAsync(string widgetId) => Task.FromResult(true);
        public Task OpenCustomWidgetStudioAsync(string? widgetId, string? initialIdea) => Task.CompletedTask;

        public Task RemoveCustomWidgetAsync(string widgetId) => Task.CompletedTask;

        public Task RenameWidgetAsync(string widgetId, string newName)
        {
            RenamedGlance = widgetId + ":" + newName;
            return Task.CompletedTask;
        }

        public DisplayRuleChange? LastDisplayRule { get; private set; }
        public Task<DisplayRuleState> DisplayRuleAsync(DisplayRuleChange change)
        {
            LastDisplayRule = change;
            return Task.FromResult(new DisplayRuleState(["a"],["b"],Undo:12));
        }

        public bool MoveAllPersisted { get; set; } = true;

        public async Task<(int MovedCount, WidgetMoveAllUndoToken Token)> MoveAllWidgetSurfacesToDisplayAsync(
            string displayStableId)
        {
            await Task.Yield();
            _lastMoveAllToken = new WidgetMoveAllUndoToken
            {
                Persisted = MoveAllPersisted
            };
            return (4, _lastMoveAllToken);
        }

        public Task<bool> UndoMoveAllWidgetSurfacesAsync(WidgetMoveAllUndoToken token) =>
            Task.FromResult(ReferenceEquals(token, _lastMoveAllToken));

        public int RecalibrateCalls { get; set; }
        public Task<int> RecalibrateDisplayLayoutAsync()
        {
            RecalibrateCalls++;
            return Task.FromResult(5);
        }

        public Task ApplyScreenBindingAsync(
            string widgetId,
            WidgetScreenBindingMode mode,
            string? boundScreenId,
            bool persistImmediately = true)
        {
            Binding = (widgetId, mode, boundScreenId);
            return Task.CompletedTask;
        }

        public OrganizationHistoryEntry? GetLatestUndoableDesktopOrganizationEntry() => LatestEntry;

        public OrganizationHistoryEntry? GetDesktopOrganizationHistoryEntry(string historyId) =>
            historyId == "h1" ? LatestEntry : null;

        public Task<DesktopOrganizationUndoResult> UndoDesktopOrganizationAsync(
            string historyId,
            nint ownerWindowHandle)
        {
            OrgUndo = (historyId, ownerWindowHandle);
            return Task.FromResult(new DesktopOrganizationUndoResult(
                DesktopOrganizationUndoOutcome.Incomplete,
                RestoredCount: 2,
                RemainingCount: 1));
        }

        public Task<DesktopOrganizationUndoResult> AbandonDesktopOrganizationUndoAsync(string historyId) =>
            Task.FromResult(new DesktopOrganizationUndoResult(DesktopOrganizationUndoOutcome.Completed));

        public Dictionary<string, string>? LastBorderReset { get; private set; }
        public Task ResetWidgetBorderOverrides(Dictionary<string, string> expectedModes)
        {
            LastBorderReset = expectedModes;
            return Task.CompletedTask;
        }

        public bool? LastResetChromeInteractiveArg { get; private set; }

        public Task ResetWidgetChromeOverrides(bool interactive)
        {
            LastResetChromeInteractiveArg = interactive;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAppActions : ISettingsAppActions
    {
        public bool ShutdownForRestartCalled;
        public bool ShutdownForUpdateCalled;
        public string? ExplorerRelaunchArgs;
        public bool OnboardingShown;
        public nint DesktopOrgOwnerHwnd;
        public bool TrayIconRefreshed;
        public bool? SnapEnabledArg;
        public double SnapSpacingArg;
        public (nint Hwnd, string Reason)? RaiseBand;
        public (nint Hwnd, string Reason)? ReleaseBand;
        public bool HasShortcut = true;
        public bool CreateShortcutResult = true;
        public string? SyncedShortcutRoot;
        public string ExportResult = "C:\\diag.zip";
        public bool UploadResult = true;
        public AppRuntimeHealthSnapshot? RuntimeHealth = null;
        public DragDropPermissionDiagnostic Diagnostic = new(
            DragDropDiagnosticSeverity.Warning,
            DragDropDiagnosticIssue.None,
            "summary",
            "detail",
            "Medium",
            "Medium",
            "On",
            "None",
            "On",
            "Ok",
            false,
            false,
            false,
            false,
            false,
            false,
            false);

        public event Action? DisplayTopologyChanged;

        public event Action? ScreenHomeChanged { add { } remove { } }

        public event Action? AutoStartStateChanged;

        public StartupOperationResult AutoStartStatus = new(
            StartupRegistrationState.Enabled,
            EffectiveMode: StartupMode.ScheduledTask);
        public bool? LastSetAutoStartEnabled;

        public void RaiseDisplayTopologyChanged() => DisplayTopologyChanged?.Invoke();

        public void RaiseAutoStartStateChanged() => AutoStartStateChanged?.Invoke();

        public Task ShutdownForRestartAsync()
        {
            ShutdownForRestartCalled = true;
            return Task.CompletedTask;
        }

        public Task ShutdownForUpdateAsync()
        {
            ShutdownForUpdateCalled = true;
            return Task.CompletedTask;
        }

        public AppRelaunchScheduleResult ScheduleRestartAfterCurrentProcessExit() =>
            new(true, null);

        public bool TryRelaunchAsExplorerUser(string arguments)
        {
            ExplorerRelaunchArgs = arguments;
            return true;
        }

        public void ShowOnboarding(bool resumeProgress = false) => OnboardingShown = true;

        public void ShowDesktopOrganizationWindow(nint ownerWindowHandle = 0) =>
            DesktopOrgOwnerHwnd = ownerWindowHandle;

        public List<bool> WidgetCreationRequests { get; } = [];
        public bool AllowWidgetCreation { get; set; } = true;
        public Task<bool> RequestWidgetCreationAsync(bool mapFolder)
        {
            WidgetCreationRequests.Add(mapFolder);
            return Task.FromResult(AllowWidgetCreation);
        }

        public void OpenReleaseNotesWindow(
            AppUpdateManifest? manifest,
            string version,
            Func<CancellationToken, Task<AppUpdateManifest?>>? manifestLoader,
            nint ownerWindowHandle = 0)
        {
        }

        public void UpdateTrayIcon() => TrayIconRefreshed = true;

        public void SetSnapEnabled(bool value) => SnapEnabledArg = value;

        public void SetSnapSpacingDips(double value) => SnapSpacingArg = value;

        public void ScheduleLightMemoryCleanup()
        {
        }

        public void ScheduleSettingsHiddenCleanup()
        {
        }

        public void BringSettingsWindowToRaisedBand(nint windowHandle, string reason) =>
            RaiseBand = (windowHandle, reason);

        public void ReleaseRaisedBandGuest(nint windowHandle, string reason) =>
            ReleaseBand = (windowHandle, reason);

        public bool HasManagedStorageDesktopShortcut() => HasShortcut;

        public Task<bool> CreateManagedStorageDesktopShortcutAsync() => Task.FromResult(CreateShortcutResult);

        public Task<bool> RemoveManagedStorageDesktopShortcutAsync() => Task.FromResult(true);

        public Task SyncManagedStorageDesktopShortcutAsync(string oldRootPath)
        {
            SyncedShortcutRoot = oldRootPath;
            return Task.CompletedTask;
        }

        public bool? LastExportIncludeStudioRecentContext { get; private set; }

        public Task<string> ExportDiagnosticBundleAsync(string destinationDirectory) =>
            ExportDiagnosticBundleAsync(destinationDirectory, includeStudioRecentContext: true);

        public Task<string> ExportDiagnosticBundleAsync(
            string destinationDirectory,
            bool includeStudioRecentContext)
        {
            LastExportIncludeStudioRecentContext = includeStudioRecentContext;
            return Task.FromResult(ExportResult);
        }

        public Task<bool> UploadDiagnosticsForFeedbackAsync(long feedbackId, string tempDirectory) =>
            Task.FromResult(UploadResult);

        public AppRuntimeHealthSnapshot? GetRuntimeHealthSnapshot() => RuntimeHealth;

        public Task ForceExternalStateRecoveryAsync() => Task.CompletedTask;

        public Task<StartupOperationResult> GetAutoStartStatusAsync() =>
            Task.FromResult(AutoStartStatus);

        public Task<StartupOperationResult> SetStartupPreferenceAsync(StartupPreference preference) =>
            Task.FromResult(AutoStartStatus = AutoStartStatus with { Preference = preference });

        public string? LastConfirmedStartupPath;
        public Task<StartupOperationResult> SwitchAutoStartInstallationAsync(string confirmedPath)
        {
            LastConfirmedStartupPath = confirmedPath;
            return SetAutoStartEnabledAsync(true);
        }

        public Task<StartupOperationResult> SetAutoStartEnabledAsync(bool enabled)
        {
            LastSetAutoStartEnabled = enabled;
            AutoStartStatus = enabled
                ? new StartupOperationResult(
                    StartupRegistrationState.Enabled,
                    EffectiveMode: StartupMode.ScheduledTask)
                : new StartupOperationResult(StartupRegistrationState.NotRegistered);
            return Task.FromResult(AutoStartStatus);
        }

        public DragDropPermissionDiagnostic DiagnoseDragDropPermissions() => Diagnostic;

        public DragDropPermissionRepairResult RepairDragDropPermissions() =>
            new(true, false, 2, string.Empty, false);
    }

    [Fact]
    public async Task RestoreFacade_RoundTripsInventoryAndPreparation()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var remote = new RemoteSettingsRestoreActions(loop.Client);

            DeskBoxRestorePreparation preparation = await remote.PrepareRestoreAsync("archive.zip");
            Assert.Equal("1.6.0", preparation.AppVersion);
            Assert.Equal(3, preparation.FileCount);

            Assert.True(await remote.ConfirmPendingFullRestoreAsync());
            await remote.CancelPendingRestoreAsync();
            Assert.True(loop.Restore.Cancelled);

            IReadOnlyList<DeskBoxBackupSnapshotInfo> inventory = await remote.GetSnapshotInventoryAsync();
            Assert.Single(inventory);
            Assert.True(inventory[0].IsReadable);

            await remote.DeleteSnapshotAsync("snap.zip");
            Assert.Equal("snap.zip", loop.Restore.DeletedSnapshot);

            DeskBoxAttachmentHealthReport report = await remote.ScanAttachmentHealthAsync();
            Assert.True(loop.Restore.Scanned);
            Assert.Equal(5, report.ReferencedFileCount);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task WidgetFacade_RoundTripsRecordsListsAndUndoHandle()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var hostMirror = new SettingsService(Path.Combine(_tempRoot, "widget-host"));
            await hostMirror.LoadAsync();
            var remote = new RemoteSettingsWidgetActions(loop.Client, hostMirror);

            Assert.True(remote.IsHostAvailable);
            // Batch R11: the getter reads the local layout mirror (layout
            // pushes + write responses keep it current) instead of costing
            // a synchronous roundtrip per feature entry per reload push.
            DeskBox.Services.FeatureWidgetSettings.SetEnabled(
                hostMirror.Settings, WidgetKind.Todo, true);
            Assert.True(remote.IsFeatureWidgetEnabled(WidgetKind.Todo));

            remote.RefreshVisibleWidgetDesktopLayers("test-layer");
            await UntilAsync(() => loop.Widget.LayerReason == "test-layer");
            Assert.Equal("test-layer", loop.Widget.LayerReason);
            remote.NotifyWidgetGroupPresentationSettingsChanged();
            await UntilAsync(() => loop.Widget.NotifiedGroup);
            Assert.True(loop.Widget.NotifiedGroup);

            Assert.NotNull(remote.GetOrphanManagedStorageFolders());
            Assert.Single(remote.GetOrphanManagedStorageFolders()!);

            Assert.Equal(2, await remote.RestoreOrphanManagedStorageFoldersAsync(["a", "b"]));

            await remote.MoveOrphanManagedStorageFolderContentsToDesktopAsync("C:\\orphan");
            Assert.Equal("C:\\orphan", loop.Widget.MovedOrphan);

            await remote.DeleteOrphanManagedStorageFolderAsync("C:\\orphan", 0x1234);
            Assert.Equal(("C:\\orphan", (nint)0x1234), loop.Widget.DeletedOrphan);

            Assert.Equal(6, remote.GetDefaultManagedStorageWidgetCount());

            // Migration with progress: the pushed event must land in the
            // caller's IProgress while the request is in flight.
            var progressReports = new List<ManagedStorageMigrationProgress>();
            ManagedStorageMigrationResult migration = await remote.UpdateDefaultManagedStorageRootAsync(
                "C:\\new-root",
                new ManagedStorageMigrationOptions(
                    Progress: new Progress<ManagedStorageMigrationProgress>(progressReports.Add),
                    RetainOriginals: true,
                    IncludeOrphanFolders: true));
            Assert.Equal("C:\\new-root", loop.Widget.MigrationRoot);
            Assert.True(loop.Widget.LastMigrationOptions?.RetainOriginals);
            Assert.True(loop.Widget.LastMigrationOptions?.IncludeOrphanFolders);
            Assert.Equal(2, migration.AffectedWidgetCount);
            await Task.Delay(300);
            Assert.Contains(progressReports, report => report.Phase == ManagedStorageMigrationPhase.Copying);

            // Empty switch, retry source cleanup, and interrupted copy cleanup over IPC:
            loop.Widget.EmptySwitchHandler = (path, _) => Task.FromResult<ManagedStorageMigrationResult?>(
                new ManagedStorageMigrationResult(1, "C:\\old", path, 0, 0, false, Mode: ManagedStorageMigrationMode.EmptySwitch));
            ManagedStorageMigrationResult? emptyResult =
                await remote.TrySwitchEmptyManagedStorageRootAsync("D:\\DeskBox", CancellationToken.None);
            Assert.NotNull(emptyResult);
            Assert.Equal(ManagedStorageMigrationMode.EmptySwitch, emptyResult!.Mode);
            loop.Widget.EmptySwitchHandler = null;

            ManagedStorageMigrationCleanupResult sourceCleanup =
                await remote.RetryManagedStorageSourceCleanupAsync("D:\\DeskBox", CancellationToken.None);
            Assert.Equal(2, sourceCleanup.CleanedFileCount);

            ManagedStorageMigrationCleanupResult copyCleanup =
                await remote.CleanupInterruptedMigrationCopiesAsync("D:\\DeskBox", CancellationToken.None);
            Assert.Equal(3, copyCleanup.CleanedFileCount);

            // Structured preview problem (including BlockingPath) & live Stop cancellation over WidgetMigrateCancel:
            loop.Widget.PreviewHandler = (_, _) => throw new StorageMigrationException(
                StorageMigrationProblem.RootsOverlap,
                "Roots overlap",
                blockingPath: "C:\\overlap\\Box1")
            {
                TemporaryBytes = 4096,
            };
            StorageMigrationException previewEx = await Assert.ThrowsAsync<StorageMigrationException>(
                () => remote.PreviewManagedStorageMigrationAsync("C:\\overlap", CancellationToken.None));
            Assert.Equal(StorageMigrationProblem.RootsOverlap, previewEx.Problem);
            Assert.Equal(4096, previewEx.TemporaryBytes);
            Assert.Equal("C:\\overlap\\Box1", previewEx.BlockingPath);
            loop.Widget.PreviewHandler = null;

            var migrationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.Widget.MigrateHandler = async (_, opts) =>
            {
                migrationStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), opts?.CancellationToken ?? default);
                    return loop.Widget.MigrationResult;
                }
                catch (OperationCanceledException oce)
                {
                    throw new StorageMigrationStoppedException(oce, temporaryBytes: 8192);
                }
            };
            using var stopCts = new CancellationTokenSource();
            Task<ManagedStorageMigrationResult> inFlight = remote.UpdateDefaultManagedStorageRootAsync(
                "C:\\cancel-root",
                new ManagedStorageMigrationOptions(CancellationToken: stopCts.Token));
            await migrationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stopCts.Cancel();
            StorageMigrationStoppedException stoppedEx = await Assert.ThrowsAsync<StorageMigrationStoppedException>(
                () => inFlight);
            Assert.Equal(8192, stoppedEx.TemporaryBytes);
            loop.Widget.MigrateHandler = null;

            // Concurrent preview OperationId isolation: canceling preview A must not cancel preview B.
            var previewAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var previewBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePreviewB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.Widget.PreviewHandler = async (path, tok) =>
            {
                if (path == "C:\\preview-a")
                {
                    previewAEntered.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), tok);
                    return new ManagedStorageMigrationPreview(1, 1, 1000, false, null);
                }

                previewBEntered.TrySetResult();
                await releasePreviewB.Task.WaitAsync(tok);
                return new ManagedStorageMigrationPreview(2, 3, 2048, false, null);
            };
            using var cancelPreviewA = new CancellationTokenSource();
            using var cancelPreviewB = new CancellationTokenSource();
            Task<ManagedStorageMigrationPreview> previewATask =
                remote.PreviewManagedStorageMigrationAsync("C:\\preview-a", cancelPreviewA.Token);
            Task<ManagedStorageMigrationPreview> previewBTask =
                remote.PreviewManagedStorageMigrationAsync("C:\\preview-b", cancelPreviewB.Token);
            await Task.WhenAll(previewAEntered.Task, previewBEntered.Task).WaitAsync(TimeSpan.FromSeconds(3));
            cancelPreviewA.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previewATask);
            releasePreviewB.TrySetResult();
            ManagedStorageMigrationPreview previewBResult = await previewBTask;
            Assert.Equal(2, previewBResult.WidgetCount);
            Assert.Equal(3, previewBResult.FileCount);
            loop.Widget.PreviewHandler = null;

            IReadOnlyList<GlanceWidgetInstanceInfo> glance = remote.GetGlanceWidgetInstances();
            Assert.Equal(2, glance.Count);
            hostMirror.Settings.WidgetLayout.FeatureWidgetEnabledStates.Remove(nameof(WidgetKind.Glance));
            Assert.True(remote.IsGlanceFeatureEnabled);
            DeskBox.Services.FeatureWidgetSettings.SetEnabled(hostMirror.Settings, WidgetKind.Glance, true);
            Assert.True(remote.IsGlanceFeatureEnabled);
            GlanceWidgetInstanceInfo created = await remote.CreateGlanceWidgetAsync("g1");
            Assert.Equal("g1", created.Name);
            await remote.SetGlanceWidgetInstanceEnabledAsync("g1", false);
            Assert.True(await remote.LocateGlanceWidgetAsync("g1"));
            await remote.RemoveGlanceWidgetAsync("g1");
            await remote.RenameWidgetAsync("g2", "Renamed");
            Assert.Equal("g2:Renamed", loop.Widget.RenamedGlance);

            GlanceWidgetInstanceInfo createdWithSetup = await remote.CreateCustomWidgetWithSetupAsync(
                new Contracts.CustomWidgetCreateOptions(
                    Spec: "C:\\pkg\\demo.deskbox-widget",
                    InitialSettings: new Dictionary<string, string>(StringComparer.Ordinal) { ["vaultPath"] = "D:\\Vault" },
                    InitialSecrets: new Dictionary<string, string>(StringComparer.Ordinal) { ["api-key"] = "sk-test-123" }));
            Assert.Equal("c2", createdWithSetup.Id);
            Assert.NotNull(loop.Widget.LastCustomCreateOptions);
            Assert.Equal("D:\\Vault", loop.Widget.LastCustomCreateOptions!.InitialSettings!["vaultPath"]);
            Assert.Equal("sk-test-123", loop.Widget.LastCustomCreateOptions.InitialSecrets!["api-key"]);

            await remote.ApplyCustomWidgetMutationAsync(
                new Contracts.CustomWidgetSettingsMutation(
                    WidgetId: "c2",
                    Settings: new Dictionary<string, string>(StringComparer.Ordinal) { ["city"] = "Tokyo" },
                    Secrets: new Dictionary<string, string>(StringComparer.Ordinal) { ["api-key"] = "sk-updated" },
                    ClearAllData: true));
            Assert.Single(loop.Widget.CustomMutations);
            Assert.Equal("Tokyo", loop.Widget.CustomMutations[0].Settings!["city"]);
            Assert.Equal("sk-updated", loop.Widget.CustomMutations[0].Secrets!["api-key"]);
            Assert.True(loop.Widget.CustomMutations[0].ClearAllData);

            // Move-all + undo across the handle registry (preserving Persisted flag).
            (int moved, WidgetMoveAllUndoToken token) = await remote.MoveAllWidgetSurfacesToDisplayAsync("screen-1");
            Assert.Equal(4, moved);
            Assert.NotNull(token.IpcHandleId);
            Assert.True(token.Persisted);
            Assert.True(await remote.UndoMoveAllWidgetSurfacesAsync(token));

            loop.Widget.MoveAllPersisted = false;
            (_, WidgetMoveAllUndoToken unpersistedToken) = await remote.MoveAllWidgetSurfacesToDisplayAsync("screen-1");
            Assert.False(unpersistedToken.Persisted);
            loop.Widget.MoveAllPersisted = true;

            int recalibrated = await remote.RecalibrateDisplayLayoutAsync();
            Assert.Equal(5, recalibrated);
            Assert.Equal(1, loop.Widget.RecalibrateCalls);

            var restriction = new DisplayRuleChange(DisplayRuleAction.Restrict, "w1", "screen-2");
            var status = await remote.DisplayRuleAsync(restriction);
            Assert.Equal(restriction,loop.Widget.LastDisplayRule);
            Assert.Equal("a", Assert.Single(status.Temporary));
            Assert.Equal("b", Assert.Single(status.Hidden));
            Assert.Equal(12,status.Undo);
            await remote.ApplyScreenBindingAsync("w1", WidgetScreenBindingMode.Pinned, "screen-2");
            Assert.Equal(("w1", WidgetScreenBindingMode.Pinned, "screen-2"), loop.Widget.Binding);


            OrganizationHistoryEntry? latest = remote.GetLatestUndoableDesktopOrganizationEntry();
            Assert.NotNull(latest);
            Assert.Equal("h1", latest!.Id);
            Assert.NotNull(remote.GetDesktopOrganizationHistoryEntry("h1"));
            Assert.Null(remote.GetDesktopOrganizationHistoryEntry("nope"));

            DesktopOrganizationUndoResult undo = await remote.UndoDesktopOrganizationAsync("h1", 0x77);
            Assert.Equal(("h1", (nint)0x77), loop.Widget.OrgUndo);
            Assert.Equal(DesktopOrganizationUndoOutcome.Incomplete, undo.Outcome);
            Assert.Equal(2, undo.RestoredCount);
            Assert.Equal(1, undo.RemainingCount);

            DesktopOrganizationUndoResult abandon = await remote.AbandonDesktopOrganizationUndoAsync("h1");
            Assert.Equal(DesktopOrganizationUndoOutcome.Completed, abandon.Outcome);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task WidgetCreation_RequestsOnlyKnownActionsAndDoesNotRetryARejection()
    {
        var loop = await StartLoopbackAsync(PipeName(), new SettingsService(_tempRoot));
        try
        {
            var remote = new RemoteSettingsAppActions(loop.Client);
            Assert.True(await remote.RequestWidgetCreationAsync(mapFolder: false));
            Assert.True(await remote.RequestWidgetCreationAsync(mapFolder: true));
            foreach (string? bad in new[] { null, "", "folder:untrusted", "feature", "1" })
            {
                var response = await loop.Client.RequestAsync(SettingsIpcMethods.AppRequestWidgetCreation, bad);
                Assert.False(response.Ok);
            }
            loop.AppActions.AllowWidgetCreation = false;
            Assert.False(await remote.RequestWidgetCreationAsync(mapFolder: false));
            Assert.Equal(new[] { false, true, false }, loop.AppActions.WidgetCreationRequests);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AppFacade_RoundTripsCommandsAndEvents()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var remote = new RemoteSettingsAppActions(loop.Client);

            var topologyChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            remote.DisplayTopologyChanged += () => topologyChanged.TrySetResult();
            var autoStartChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            remote.AutoStartStateChanged += () => autoStartChanged.TrySetResult();

            await remote.ShutdownForRestartAsync();
            Assert.True(loop.AppActions.ShutdownForRestartCalled);
            await remote.ShutdownForUpdateAsync();
            Assert.True(loop.AppActions.ShutdownForUpdateCalled);

            Assert.True(remote.TryRelaunchAsExplorerUser("--args"));
            Assert.Equal("--args", loop.AppActions.ExplorerRelaunchArgs);

            // Fire-and-forget: the flag lands after the UI-thread marshal.
            remote.ShowOnboarding();
            var onboardingDeadline = System.Diagnostics.Stopwatch.StartNew();
            while (!loop.AppActions.OnboardingShown &&
                   onboardingDeadline.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(50);
            }
            Assert.True(loop.AppActions.OnboardingShown);

            remote.ShowDesktopOrganizationWindow(0x42);
            // Fire-and-forget since the window build must not block the host
            // UI thread; the owner lands after the UI-thread marshal.
            var ownerDeadline = System.Diagnostics.Stopwatch.StartNew();
            while (loop.AppActions.DesktopOrgOwnerHwnd != (nint)0x42 &&
                   ownerDeadline.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(50);
            }
            Assert.Equal((nint)0x42, loop.AppActions.DesktopOrgOwnerHwnd);

            remote.UpdateTrayIcon();
            await UntilAsync(() => loop.AppActions.TrayIconRefreshed);
            Assert.True(loop.AppActions.TrayIconRefreshed);

            remote.SetSnapEnabled(false);
            await UntilAsync(() => loop.AppActions.SnapEnabledArg is false);
            Assert.False(loop.AppActions.SnapEnabledArg);
            remote.SetSnapSpacingDips(12.5);
            await UntilAsync(() => loop.AppActions.SnapSpacingArg == 12.5);
            Assert.Equal(12.5, loop.AppActions.SnapSpacingArg);

            var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
                var directRouter = new SettingsIpcMethodRouter(null, null, null, appActions: loop.AppActions);
                (bool snapOk, _, _) = await directRouter.DispatchAsync(
                    SettingsIpcMethods.AppSetSnapSpacing,
                    "8.5",
                    CancellationToken.None);
                Assert.True(snapOk);
                Assert.Equal(8.5, loop.AppActions.SnapSpacingArg);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = prevCulture;
            }

            remote.BringSettingsWindowToRaisedBand(0x99, "shown");
            await UntilAsync(() => loop.AppActions.RaiseBand == ((nint)0x99, "shown"));
            Assert.Equal(((nint)0x99, "shown"), loop.AppActions.RaiseBand);
            remote.ReleaseRaisedBandGuest(0x99, "hidden");
            await UntilAsync(() => loop.AppActions.ReleaseBand == ((nint)0x99, "hidden"));
            Assert.Equal(((nint)0x99, "hidden"), loop.AppActions.ReleaseBand);

            Assert.True(remote.HasManagedStorageDesktopShortcut());
            Assert.True(await remote.CreateManagedStorageDesktopShortcutAsync());
            await remote.SyncManagedStorageDesktopShortcutAsync("C:\\old");
            Assert.Equal("C:\\old", loop.AppActions.SyncedShortcutRoot);

            Assert.Equal("C:\\diag.zip", await remote.ExportDiagnosticBundleAsync("C:\\out"));
            Assert.True(loop.AppActions.LastExportIncludeStudioRecentContext);
            Assert.Equal("C:\\diag.zip", await remote.ExportDiagnosticBundleAsync("C:\\out", includeStudioRecentContext: false));
            Assert.False(loop.AppActions.LastExportIncludeStudioRecentContext);
            Assert.True(await remote.UploadDiagnosticsForFeedbackAsync(55, "ignored"));

            Assert.Null(remote.GetRuntimeHealthSnapshot());

            DragDropPermissionDiagnostic diagnostic = remote.DiagnoseDragDropPermissions();
            Assert.Equal("summary", diagnostic.Summary);
            Assert.Equal("Medium", diagnostic.CurrentProcessIntegrity);

            DragDropPermissionRepairResult repair = remote.RepairDragDropPermissions();
            Assert.True(repair.Success);
            Assert.Equal(2, repair.RepairedCount);

            StartupOperationResult initialAutoStart = await remote.GetAutoStartStatusAsync();
            Assert.Equal(StartupRegistrationState.Enabled, initialAutoStart.State);
            Assert.Equal(StartupMode.ScheduledTask, initialAutoStart.EffectiveMode);

            StartupOperationResult disabledAutoStart = await remote.SetAutoStartEnabledAsync(false);
            Assert.Equal(StartupRegistrationState.NotRegistered, disabledAutoStart.State);
            Assert.False(loop.AppActions.LastSetAutoStartEnabled);
            var choice = await remote.SetStartupPreferenceAsync(StartupPreference.Compatible);
            Assert.Equal(StartupPreference.Compatible, choice.Preference);
            Assert.False(choice.IsEnabled);

            StartupOperationResult reenabledAutoStart = await remote.SetAutoStartEnabledAsync(true);
            Assert.Equal(StartupRegistrationState.Enabled, reenabledAutoStart.State);
            Assert.True(loop.AppActions.LastSetAutoStartEnabled);
            const string oldPath = @"C:\旧版本\DeskBox.exe";
            loop.AppActions.AutoStartStatus = new(StartupRegistrationState.PathMismatch)
                { ConflictingExecutable = oldPath, CanSwitchInstallation = true };
            var conflict = await remote.GetAutoStartStatusAsync();
            Assert.True(conflict.CanSwitchInstallation);
            Assert.Equal(oldPath, conflict.ConflictingExecutable);
            Assert.True((await remote.SwitchAutoStartInstallationAsync(oldPath)).IsEnabled);
            Assert.Equal(oldPath, loop.AppActions.LastConfirmedStartupPath);

            await loop.Server.SendEventAsync(SettingsIpcMethods.AppDisplayTopologyChanged, null);
            await topologyChanged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await loop.Server.SendEventAsync(SettingsIpcMethods.AppAutoStartStateChanged, null);
            await autoStartChanged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }


    private sealed class FakeBackupCommands : IBackupCommands
    {
        public bool Stopping = false;
        public string? ExportDir;
        public bool ExportIncludeClipboard;

        public LocalBackupResult SnapshotResult = new(BackupOutcome.Succeeded);

        public CloudBackupRunResult UploadResult = new(true, "remote.zip", 1);

        public bool IsStopping => Stopping;

        public Task<LocalBackupResult> CreateSnapshotNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SnapshotResult);

        public Task<string> ExportAsync(string destinationDirectory, CancellationToken cancellationToken = default, bool includeClipboard = false)
        {
            ExportDir = destinationDirectory;
            ExportIncludeClipboard = includeClipboard;
            return Task.FromResult("C:\\backup.zip");
        }

        public Task<CloudBackupRunResult> UploadNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(UploadResult);
    }

    private sealed class FakeBackupRestore : IBackupRestoreActions
    {
        public bool Stopped;
        public BackupEndpoint? EndpointArg;
        public string? DeletedSnapshotName;
        public (string Endpoint, string Name, string Directory)? DownloadTarget;
        public (string Archive, CloudBackupDomain Scope)? ScopedRestore;
        public bool Cancelled;
        public bool? ReplaceMode;
        public string? DeletedTempDownload;

        public Task StopAsync()
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public bool IsCurrentEndpoint(BackupEndpoint endpoint)
        {
            EndpointArg = endpoint;
            return true;
        }

        public Task DeleteSnapshotAsync(BackupEndpoint endpoint, string name, CancellationToken cancellationToken = default)
        {
            DeletedSnapshotName = name;
            return Task.CompletedTask;
        }

        public Task<string> DownloadSnapshotAsync(BackupEndpoint endpoint, string name, string directory, CancellationToken cancellationToken = default)
        {
            DownloadTarget = (endpoint.Provider, name, directory);
            return Task.FromResult("C:\\dl\\snap.zip");
        }

        public Task<DeskBoxRestorePreparation> PrepareScopedRestoreAsync(string archivePath, CloudBackupDomain scope, CancellationToken cancellationToken = default)
        {
            ScopedRestore = (archivePath, scope);
            return Task.FromResult(new DeskBoxRestorePreparation(
                DateTimeOffset.UtcNow, "1.6.0", 1, 10, 15, true));
        }

        public Task CancelPendingRestoreAsync(CancellationToken cancellationToken = default)
        {
            Cancelled = true;
            return Task.CompletedTask;
        }

        public Task<bool> SetPendingRestoreItemReplaceModeAsync(bool replace, CancellationToken cancellationToken = default)
        {
            ReplaceMode = replace;
            return Task.FromResult(true);
        }

        public AppRelaunchScheduleResult ScheduleRelaunch() => new(true, null);

        public Task ShutdownForRestartAsync() => Task.CompletedTask;

        public void DeleteTemporaryDownload(string? directory) => DeletedTempDownload = directory;
    }

    private sealed class FakeBackupSettings : IBackupSettings
    {
        public BackupSettingsSnapshot Snapshot = new(
            true, 30, 3, "C:\\backups", "C:\\backups", "C:\\backups", false,
            "webdav", "https://cloud", "/deskbox", "user",
            true, false, true, 60, 5, 100, 0, 0,
            new BackupEndpoint("webdav", "https://cloud", "/deskbox", "user"),
            true);
        public BackupSettingsChange? LastChange;
        public string? LastValidDir;
        public BackupEndpoint? CredentialEndpoint;
        public BackupEndpoint? ProbedEndpoint;
        public BackupEndpoint? ListedEndpoint;

        public event Action<BackupUploadNotification>? UploadCompleted { add { } remove { } }

        public BackupSettingsSnapshot Read() => Snapshot;

        public void Update(BackupSettingsChange change) => LastChange = change;

        public bool IsValidLocalDirectory(string path, out string? rejectionReasonKey)
        {
            LastValidDir = path;
            rejectionReasonKey = path == "C:\\bad" ? "Settings.Backup.DirectoryInvalid" : null;
            return path != "C:\\bad";
        }

        public Task SaveAsync() => Task.CompletedTask;

        public Task<bool> HasCredentialAsync(BackupEndpoint endpoint, CancellationToken cancellationToken)
        {
            CredentialEndpoint = endpoint;
            return Task.FromResult(true);
        }

        public Task SaveCredentialAsync(BackupEndpoint endpoint, string secret, CancellationToken cancellationToken)
        {
            CredentialEndpoint = endpoint;
            return Task.CompletedTask;
        }

        public Task ProbeAsync(BackupEndpoint endpoint, string? secretOverride, CancellationToken cancellationToken)
        {
            ProbedEndpoint = endpoint;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<BackupRemoteSnapshot>> ListAsync(BackupEndpoint endpoint, CancellationToken cancellationToken)
        {
            ListedEndpoint = endpoint;
            return Task.FromResult<IReadOnlyList<BackupRemoteSnapshot>>(
            [
                new("snap-1.zip", 2048, DateTimeOffset.UtcNow),
            ]);
        }
    }

    private sealed class FakeUpdateService : IAppUpdateService
    {
        public AppUpdateCheckResult CheckResult = new(
            DeskBox.Models.AppUpdateCheckStatus.UpdateAvailable,
            "1.5.9",
            new DeskBox.Models.AppUpdateManifest());
        public string? CheckVersionArg;
        public DeskBox.Models.AppUpdateManifest? DownloadManifestArg;
        public string? InstallerPathArg;
        public string? RouteHostArg;
        public Task<bool> SwitchDownloadRouteAsync(string host)
        {
            RouteHostArg = host;
            return Task.FromResult(host == "ghfast.top");
        }

        public string InstallerUrlResult = "https://update/next";

        public event Action<DeskBox.Models.AppUpdateCheckResult>? CheckCompleted { add { } remove { } }

        public event Action<DeskBox.Models.AppUpdateDownloadProgress>? DownloadProgressChanged { add { } remove { } }

        public event Action<DeskBox.Models.AppUpdateDownloadResult>? DownloadCompleted { add { } remove { } }

        public AppUpdateCheckResult? LastCheckResult => CheckResult;

        public DateTime? LastCheckTimeUtc => new(2026, 10, 23, 12, 0, 0, DateTimeKind.Utc);

        public string ManifestUrl => InstallerUrlResult;

        public AppUpdateDeliveryKind DeliveryKind { get; set; } = AppUpdateDeliveryKind.DirectInstaller;

        public string? LastDownloadedInstallerPath { get; set; } = "C:\\downloads\\setup.exe";

        public bool IsDownloadInProgress => false;

        public Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CheckResult);

        public Task<AppUpdateCheckResult> CheckForUpdatesAsync(string currentVersion, CancellationToken cancellationToken = default)
        {
            CheckVersionArg = currentVersion;
            return Task.FromResult(CheckResult);
        }

        public Task<DeskBox.Models.AppUpdateDownloadResult> DownloadUpdateAsync(
            DeskBox.Models.AppUpdateManifest manifest,
            IProgress<DeskBox.Models.AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            DownloadManifestArg = manifest;
            return Task.FromResult(DeskBox.Models.AppUpdateDownloadResult.Completed("C:/downloads/setup.exe"));
        }

        // ClearLastDownloadedInstaller / PruneStaleInstallerDirectories
        // left the interface with their dead IPC wires (deep review R13-2).

        public AppUpdateInstallResult StartInstallerHelper(string installerPath, bool silent = true, string? appCultureName = null)
        {
            InstallerPathArg = installerPath;
            return AppUpdateInstallResult.Started();
        }
    }

    [Fact]
    public async Task BackupSurfaces_RoundTripCommandsSettingsAndCloudActions()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var commands = new RemoteBackupCommands(loop.Client);
            var backupSettings = new RemoteBackupSettings(loop.Client);
            var cloud = new RemoteBackupRestoreActions(loop.Client);

            // IBackupCommands
            Assert.False(commands.IsStopping);
            LocalBackupResult snapshot = await commands.CreateSnapshotNowAsync();
            Assert.Equal(BackupOutcome.Succeeded, snapshot.Outcome);
            Assert.Equal("C:\\backup.zip", await commands.ExportAsync("C:\\out"));
            Assert.Equal("C:\\out", loop.BackupCommands.ExportDir);
            Assert.False(loop.BackupCommands.ExportIncludeClipboard);
            Assert.Equal("C:\\backup.zip", await commands.ExportAsync("C:\\out2", includeClipboard: true));
            Assert.Equal("C:\\out2", loop.BackupCommands.ExportDir);
            Assert.True(loop.BackupCommands.ExportIncludeClipboard);
            CloudBackupRunResult upload = await commands.UploadNowAsync();
            Assert.True(upload.Uploaded);

            // IBackupSettings
            BackupSettingsSnapshot read = backupSettings.Read();
            Assert.True(read.LocalEnabled);
            Assert.Equal("webdav", read.CloudProvider);
            Assert.True(read.HasEndpoint);

            backupSettings.Update(new BackupSettingsChange(LocalEnabled: false));
            Assert.False(loop.BackupSettings.LastChange!.LocalEnabled);

            Assert.True(backupSettings.IsValidLocalDirectory("C:\\good", out string? goodReason));
            Assert.Null(goodReason);
            Assert.False(backupSettings.IsValidLocalDirectory("C:\\bad", out string? badReason));
            Assert.NotNull(badReason);
            Assert.Equal("C:\\bad", loop.BackupSettings.LastValidDir);

            var endpoint = new BackupEndpoint("webdav", "https://cloud", "/deskbox", "user");
            Assert.True(await backupSettings.HasCredentialAsync(endpoint, CancellationToken.None));
            await backupSettings.SaveCredentialAsync(endpoint, "secret", CancellationToken.None);
            Assert.Equal(endpoint, loop.BackupSettings.CredentialEndpoint);
            await backupSettings.ProbeAsync(endpoint, "override", CancellationToken.None);
            Assert.Equal(endpoint, loop.BackupSettings.ProbedEndpoint);
            IReadOnlyList<BackupRemoteSnapshot> snapshots = await backupSettings.ListAsync(endpoint, CancellationToken.None);
            var remoteSnapshot = Assert.Single(snapshots);
            Assert.Equal("snap-1.zip", remoteSnapshot.Name);

            // IBackupRestoreActions
            await cloud.StopAsync();
            Assert.True(loop.BackupRestore.Stopped);
            Assert.True(cloud.IsCurrentEndpoint(endpoint));
            await cloud.DeleteSnapshotAsync(endpoint, "snap-1.zip");
            Assert.Equal("snap-1.zip", loop.BackupRestore.DeletedSnapshotName);
            Assert.Equal("C:\\dl\\snap.zip", await cloud.DownloadSnapshotAsync(endpoint, "snap-1.zip", "C:\\dl"));
            Assert.Equal(("webdav", "snap-1.zip", "C:\\dl"), loop.BackupRestore.DownloadTarget);
            DeskBoxRestorePreparation preparation = await cloud.PrepareScopedRestoreAsync("C:\\dl\\snap.zip", CloudBackupDomain.TodoData);
            Assert.Equal("1.6.0", preparation.AppVersion);
            Assert.Equal(("C:\\dl\\snap.zip", CloudBackupDomain.TodoData), loop.BackupRestore.ScopedRestore);
            await cloud.CancelPendingRestoreAsync();
            Assert.True(loop.BackupRestore.Cancelled);
            Assert.True(await cloud.SetPendingRestoreItemReplaceModeAsync(true));
            Assert.True(loop.BackupRestore.ReplaceMode);
            Assert.True(cloud.ScheduleRelaunch().Started);
            await cloud.ShutdownForRestartAsync();
            cloud.DeleteTemporaryDownload("C:\\dl");
            await UntilAsync(() => loop.BackupRestore.DeletedTempDownload == "C:\\dl");
            Assert.Equal("C:\\dl", loop.BackupRestore.DeletedTempDownload);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task UpdateService_RoundTripsStateCheckDownloadAndEvents()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var remote = new RemoteAppUpdateService(loop.Client);

            var checkCompleted = new TaskCompletionSource<DeskBox.Models.AppUpdateCheckResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.CheckCompleted += result => checkCompleted.TrySetResult(result);

            Assert.NotNull(remote.LastCheckResult);
            Assert.Equal(new DateTime(2026, 10, 23, 12, 0, 0, DateTimeKind.Utc), remote.LastCheckTimeUtc);
            Assert.Equal("https://update/next", remote.ManifestUrl);
            Assert.Equal(AppUpdateDeliveryKind.DirectInstaller, remote.DeliveryKind);
            Assert.Equal("C:\\downloads\\setup.exe", remote.LastDownloadedInstallerPath);
            Assert.False(remote.IsDownloadInProgress);

            DeskBox.Models.AppUpdateCheckResult check = await remote.CheckForUpdatesAsync("1.5.9");
            Assert.Equal("1.5.9", check.CurrentVersion);
            Assert.Equal("1.5.9", loop.UpdateService.CheckVersionArg);

            DeskBox.Models.AppUpdateDownloadResult download =
                await remote.DownloadUpdateAsync(new DeskBox.Models.AppUpdateManifest());
            Assert.NotNull(download);
            Assert.NotNull(loop.UpdateService.DownloadManifestArg);
            Assert.True(await remote.SwitchDownloadRouteAsync("ghfast.top"));
            Assert.Equal("ghfast.top", loop.UpdateService.RouteHostArg);
            Assert.False(await remote.SwitchDownloadRouteAsync("unlisted.example"));

            var received = new TaskCompletionSource<AppUpdateDownloadProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            remote.DownloadProgressChanged += p => received.TrySetResult(p);
            await loop.Server.SendEventAsync(SettingsIpcMethods.UpdateDownloadProgress,
                SettingsIpcPayload.Encode(new AppUpdateDownloadProgress(2, 5, "ghfast.top", true),
                    SettingsIpcJsonContext.Default.AppUpdateDownloadProgress));
            var progress = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("ghfast.top", progress.RouteHost);
            Assert.True(progress.Restarted);
            Assert.Equal(2, progress.BytesReceived);

            AppUpdateInstallResult install = remote.StartInstallerHelper("C:\\downloads\\setup.exe");
            Assert.Equal("C:\\downloads\\setup.exe", loop.UpdateService.InstallerPathArg);

            // Event push reaches the remote subscriber.
            await loop.Server.SendEventAsync(
                SettingsIpcMethods.UpdateCheckCompleted,
                SettingsIpcPayload.Encode(
                    loop.UpdateService.CheckResult,
                    SettingsIpcJsonContext.Default.AppUpdateCheckResult));
            DeskBox.Models.AppUpdateCheckResult pushed = await checkCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("1.5.9", pushed.CurrentVersion);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task UpdateService_InStoreMode_RoutesCheckDownloadAndStateToInProcessStoreServiceWithoutIpc()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var inProcessStore = new FakeUpdateService
            {
                DeliveryKind = AppUpdateDeliveryKind.MicrosoftStore,
                InstallerUrlResult = string.Empty,
                LastDownloadedInstallerPath = null,
                CheckResult = new DeskBox.Models.AppUpdateCheckResult(
                    DeskBox.Models.AppUpdateCheckStatus.UpdateAvailable,
                    "1.6.0",
                    new DeskBox.Models.AppUpdateManifest
                    {
                        Version = "1.6.1",
                        DownloadUrl = StoreAppUpdateService.StoreUpdateUri
                    })
            };
            var remote = new RemoteAppUpdateService(loop.Client, inProcessStore);

            Assert.Equal(AppUpdateDeliveryKind.MicrosoftStore, remote.DeliveryKind);
            Assert.Equal("1.6.1", remote.LastCheckResult?.Manifest?.Version);

            DeskBox.Models.AppUpdateCheckResult check = await remote.CheckForUpdatesAsync("1.6.0");
            Assert.Equal("1.6.0", inProcessStore.CheckVersionArg);
            Assert.Null(loop.UpdateService.CheckVersionArg);
            Assert.True(check.IsUpdateAvailable);

            var manifest = check.Manifest!;
            DeskBox.Models.AppUpdateDownloadResult download = await remote.DownloadUpdateAsync(manifest);
            Assert.True(download.Success);
            Assert.Same(manifest, inProcessStore.DownloadManifestArg);
            Assert.Null(loop.UpdateService.DownloadManifestArg);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task WidgetFacade_RoundTripsGroupRenameAndResetWidgetChromeOverrides()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var remote = new RemoteSettingsWidgetActions(loop.Client, settings);
            var renameChange = new Contracts.GroupPresentationChange(
                "grp-1",
                NavigationStyle: "Top",
                TitleDisplayMode: "IconOnly",
                Name: "Workstation");
            await remote.ApplyGroupPresentation(renameChange);
            Assert.Single(loop.Widget.GroupPresentations);
            Assert.Equal("Workstation", loop.Widget.GroupPresentations[0].Name);

            await remote.ResetWidgetBorderOverrides(new() { ["widget-1"] = "None" });
            Assert.Equal("None", loop.Widget.LastBorderReset!["widget-1"]);

            await remote.ResetWidgetChromeOverrides(interactive: true);
            Assert.True(loop.Widget.LastResetChromeInteractiveArg);

            await remote.ResetWidgetChromeOverrides(interactive: false);
            Assert.False(loop.Widget.LastResetChromeInteractiveArg);
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task RemoteSettingsWidgetActions_OptimisticallySyncsAndRollsBackDesktopSearchFeatureToggle()
    {
        var settings = new SettingsService(_tempRoot);
        var loop = await StartLoopbackAsync(PipeName(), settings);
        try
        {
            var hostMirror = new SettingsService(Path.Combine(_tempRoot, "search-mirror"));
            await hostMirror.LoadAsync();
            var remote = new RemoteSettingsWidgetActions(loop.Client, hostMirror);

            Assert.False(remote.IsFeatureWidgetEnabled(WidgetKind.Search));

            bool applied = await remote.SetFeatureWidgetEnabled(WidgetKind.Search, true);
            Assert.True(applied);
            Assert.True(remote.IsFeatureWidgetEnabled(WidgetKind.Search));

            // Divergent host response rolls the optimistic mirror back to false.
            loop.Widget.SetFeatureWidgetEnabledOverride = (_, _) => false;
            bool refusedApplied = await remote.SetFeatureWidgetEnabled(WidgetKind.Search, true);
            Assert.False(refusedApplied);
            Assert.False(remote.IsFeatureWidgetEnabled(WidgetKind.Search));

            // Transport failure when flipping back on also rolls the mirror back cleanly.
            await loop.Server.DisposeAsync();
            bool disconnectedApplied = await remote.SetFeatureWidgetEnabled(WidgetKind.Search, true);
            Assert.False(disconnectedApplied);
            Assert.False(remote.IsFeatureWidgetEnabled(WidgetKind.Search));
        }
        finally
        {
            await loop.Client.DisposeAsync();
            await loop.Server.DisposeAsync();
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
