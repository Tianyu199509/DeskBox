using System.Text;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Dispatching;

namespace DeskBox.Helpers;

internal readonly record struct LegacyDropFilesPayload(
    IReadOnlyList<string> StagedPaths,
    IReadOnlyList<DroppedItemOriginKind> ItemOrigins,
    bool ContainsTemporaryFiles,
    int? ScreenX,
    int? ScreenY,
    FileDropIntent? ForcedIntent = null,
    int MaterializationSkippedCount = 0);

internal interface INativeDropHostBridge : IDisposable
{
    IntPtr HostWindowHandle { get; }

    IReadOnlyCollection<NativeDropTarget> Targets { get; }

    bool HasActiveShellDragWindow { get; }

    long MaxActiveGestureId { get; }

    void EnsureRegistered();
}

/// <summary>
/// Reusable native inbound drop bridge for top-level DeskBox host windows (such
/// as <see cref="DeskBox.Views.StackPopoverHostWindow"/>). Subclasses the host
/// HWND for UIPI <c>WM_DROPFILES</c> (preserving <c>DragQueryPoint</c> screen
/// coordinates and staging transient paths before <c>DragFinish</c>) and
/// registers <see cref="NativeDropTarget"/> on both the outer HWND and its
/// inner <c>Microsoft.UI.Content.DesktopChildSiteBridge</c> child islands.
/// </summary>
internal sealed class NativeDropHostBridge : INativeDropHostBridge
{
    private const string ContentBridgeWindowClass =
        "Microsoft.UI.Content.DesktopChildSiteBridge";
    private const uint WmParentNotify = 0x0210;
    private const uint WmCreateChildEvent = 0x0001;
    private const int MaxRegistrationAttempts = 40;

    private readonly IntPtr _hostWindowHandle;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly UIntPtr _subclassId;
    private readonly Func<IntPtr, NativeDropTarget> _targetFactory;
    private readonly Action<NativeDropTarget>? _targetDetacher;
    private readonly Func<IReadOnlyList<string>, bool>? _shouldSkipLegacyDropFiles;
    private readonly Action<LegacyDropFilesPayload>? _legacyDropFilesHandler;
    private readonly Dictionary<IntPtr, NativeDropTarget> _targets = [];
    private readonly Win32Helper.SubclassProc _subclassProc;
    private DispatcherQueueTimer? _registrationTimer;
    private int _registrationAttempts;
    private IntPtr _lastFilteredChildBridgeHwnd;
    private bool _subclassInstalled;
    private bool _disposed;

    public NativeDropHostBridge(
        IntPtr hostWindowHandle,
        DispatcherQueue dispatcherQueue,
        UIntPtr subclassId,
        Func<IntPtr, NativeDropTarget> targetFactory,
        Action<NativeDropTarget>? targetDetacher = null,
        Func<IReadOnlyList<string>, bool>? shouldSkipLegacyDropFiles = null,
        Action<LegacyDropFilesPayload>? legacyDropFilesHandler = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        ArgumentNullException.ThrowIfNull(targetFactory);

        _hostWindowHandle = hostWindowHandle;
        _dispatcherQueue = dispatcherQueue;
        _subclassId = subclassId;
        _targetFactory = targetFactory;
        _targetDetacher = targetDetacher;
        _shouldSkipLegacyDropFiles = shouldSkipLegacyDropFiles;
        _legacyDropFilesHandler = legacyDropFilesHandler;
        _subclassProc = CallbackDepth.WrapSubclassProc(SubclassProc);

        if (_hostWindowHandle != IntPtr.Zero)
        {
            Win32Helper.AllowShellDragDropMessages(_hostWindowHandle);
            _subclassInstalled = Win32Helper.SetWindowSubclass(
                _hostWindowHandle,
                _subclassProc,
                _subclassId,
                UIntPtr.Zero);
        }
    }

    public IntPtr HostWindowHandle => _hostWindowHandle;

    public IReadOnlyCollection<NativeDropTarget> Targets => _targets.Values;

    public bool HasActiveShellDragWindow
    {
        get
        {
            foreach (NativeDropTarget target in _targets.Values)
            {
                if (target.HasActiveShellDragWindow)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public long MaxActiveGestureId
    {
        get
        {
            long max = 0;
            foreach (NativeDropTarget target in _targets.Values)
            {
                if (target.ActiveGestureId > max)
                {
                    max = target.ActiveGestureId;
                }
            }

            return max;
        }
    }

    public void EnsureRegistered()
    {
        if (_disposed || _hostWindowHandle == IntPtr.Zero)
        {
            return;
        }

        InstallTargets();
        if (HasRegisteredContentBridgeTarget() || _registrationTimer is not null)
        {
            return;
        }

        _registrationAttempts = 0;
        _registrationTimer = _dispatcherQueue.CreateTimer();
        _registrationTimer.Interval = TimeSpan.FromMilliseconds(75);
        _registrationTimer.IsRepeating = true;
        _registrationTimer.Tick += RegistrationTimer_Tick;
        _registrationTimer.Start();
    }

    private void RegistrationTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || !Win32Helper.IsWindow(_hostWindowHandle))
        {
            ReleaseRegistrationTimer();
            return;
        }

        _registrationAttempts++;
        InstallTargets();
        if (HasRegisteredContentBridgeTarget() ||
            _registrationAttempts >= MaxRegistrationAttempts)
        {
            ReleaseRegistrationTimer();
        }
    }

    internal static FileDropIntent? CaptureLegacyDropFilesForcedIntent()
    {
        bool ctrl = Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Control);
        bool shift = Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Shift);
        bool alt = Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Menu);
        return LegacyIntent(ctrl, shift, alt);
    }

    // WM_DROPFILES supplies paths but no negotiated source grant. Only
    // nondestructive actions may be inferred from this compatibility channel.
    internal static FileDropIntent LegacyIntent(bool ctrl, bool shift, bool alt) =>
        alt || (ctrl && shift) ? FileDropIntent.Shortcut :
        shift ? FileDropIntent.None : FileDropIntent.Copy;

    internal static uint LegacyEffects(bool temporary) =>
        temporary ? NativeDropEffectPolicy.Copy : NativeDropEffectPolicy.Copy | NativeDropEffectPolicy.Link;

    internal static bool IsDuplicateOfRecentNativeDrop(
        IReadOnlyList<string> legacyPaths,
        IReadOnlyList<string>? previousPaths,
        long lastNativeDropTick64,
        long nowTick64,
        long windowMs = 250)
    {
        long elapsed = nowTick64 - lastNativeDropTick64;
        if (legacyPaths.Count == 0 || previousPaths?.Count != legacyPaths.Count ||
            elapsed < 0 || elapsed >= windowMs) return false;

        // Explorer can reorder entries between OLE and WM_DROPFILES. Match
        // the whole multiset. Only a staged item can match by its file name.
        if (legacyPaths.SequenceEqual(previousPaths, StringComparer.OrdinalIgnoreCase)) return true;
        var paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var staged = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string previous in previousPaths)
        {
            if (string.IsNullOrWhiteSpace(previous)) return false;
            bool isStaged = DropStagingFileOps.IsAnyDeskBoxStagingPath(previous);
            var counts = isStaged ? staged : paths;
            string key = isStaged ? Path.GetFileName(previous) : previous;
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        foreach (string path in legacyPaths)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (paths.TryGetValue(path, out int count) && count > 0)
                paths[path] = count - 1;
            else
            {
                string name = Path.GetFileName(path);
                if (!staged.TryGetValue(name, out count) || count == 0) return false;
                staged[name] = count - 1;
            }
        }
        return true;
    }

    internal static bool ShouldSkipOleDropTargetForUipiFallback() =>
        ShellUnelevatedLaunch.ShouldRestartAtShellIntegrity();

    /// <summary>
    /// On Windows 11+, WinUI 3's XAML <c>CoreDragDropManager</c> routes through DWM
    /// visual drop targets (<c>IDragDropManagerInterop</c>), so registering
    /// <see cref="NativeDropTarget"/> on <c>DesktopChildSiteBridge</c> coexists cleanly
    /// with XAML <c>AllowDrop</c>. On Windows 10, WinUI's <c>DataExchange!CDropTargetAdapter</c>
    /// relies on the single per-HWND <c>ole32!RegisterDragDrop</c> slot on
    /// <c>DesktopChildSiteBridge</c>; claiming that child HWND first starves every
    /// in-window XAML <c>AllowDrop</c> handler (Todo/QuickCapture reorder, tab drops,
    /// cross-widget item drags). Keep <c>DesktopChildSiteBridge</c> reserved for WinUI on
    /// Windows 10 unless registration is explicitly forced for diagnostics.
    /// </summary>
    internal static bool ShouldRegisterChildBridgeDropTarget(
        bool? isWindows11OrLaterOverride = null,
        bool? useWin10NativeShellOverride = null)
    {
        bool isWin11 = isWindows11OrLaterOverride ??
            WindowsCompatibilityService.IsWindows11OrLater;
        if (isWin11)
        {
            return true;
        }

        return useWin10NativeShellOverride ??
            ForceChildBridgeRegistration;
    }

    // Legacy diagnostics can override registration of the child drop target.
    // They do not change the source of an outbound drag.
    internal static bool ForceChildBridgeRegistration =>
        Environment.GetEnvironmentVariable("DESKBOX_FORCE_WIN10_SHELL_DRAG") == "1" &&
        Environment.GetEnvironmentVariable("DESKBOX_DISABLE_WIN10_SHELL_DRAG") != "1" &&
        !DragDropPermissionService.IsCurrentProcessElevatedCached();

    private void InstallTargets()
    {
        if (_disposed || !Win32Helper.IsWindow(_hostWindowHandle))
        {
            return;
        }

        PruneDestroyedTargets();
        IReadOnlyList<IntPtr> windows = EnumerateDropWindowHandles();
        IntPtr liveChildBridge = IntPtr.Zero;
        foreach (IntPtr childWindow in windows)
        {
            if (childWindow != _hostWindowHandle)
            {
                liveChildBridge = childWindow;
                Win32Helper.AllowShellDragDropMessageFilterOnly(childWindow);
            }
        }

        _lastFilteredChildBridgeHwnd = liveChildBridge;

        if (ShouldSkipOleDropTargetForUipiFallback())
        {
            // DeskBox is elevated while Explorer is Medium-IL: registering
            // OleDropTargetInterface blocks Explorer from falling back to
            // WM_DROPFILES across UIPI. Rely on WM_DROPFILES until relaunched.
            return;
        }

        bool registerChildBridge = ShouldRegisterChildBridgeDropTarget();
        bool replaceExistingChildBridge = ForceChildBridgeRegistration;
        foreach (IntPtr targetWindow in windows)
        {
            if (targetWindow != _hostWindowHandle && !registerChildBridge)
            {
                continue;
            }

            bool replaceExisting = replaceExistingChildBridge && targetWindow != _hostWindowHandle;
            if (_targets.TryGetValue(targetWindow, out NativeDropTarget? existing))
            {
                existing.ReplaceExistingRegistration = replaceExisting;
                existing.Register();
                continue;
            }

            try
            {
                NativeDropTarget created = _targetFactory(targetWindow);
                created.ReplaceExistingRegistration = replaceExisting;
                created.Register();
                _targets[targetWindow] = created;
            }
            catch (Exception ex)
            {
                App.Log(
                    $"[DropTarget] NativeDropHostBridge failed to register " +
                    $"hwnd=0x{targetWindow.ToInt64():X}: {ex.Message}");
            }
        }
    }

    private IReadOnlyList<IntPtr> EnumerateDropWindowHandles()
    {
        var handles = new List<IntPtr> { _hostWindowHandle };
        _ = Win32Helper.EnumChildWindows(
            _hostWindowHandle,
            (childWindow, _) =>
            {
                Span<char> className = stackalloc char[128];
                int length = Win32Helper.GetClassName(childWindow, className);
                if (length > 0 &&
                    className[..length].SequenceEqual(ContentBridgeWindowClass))
                {
                    handles.Add(childWindow);
                }

                return true;
            },
            IntPtr.Zero);
        return handles;
    }

    private bool HasRegisteredContentBridgeTarget()
    {
        if (ShouldSkipOleDropTargetForUipiFallback() ||
            !ShouldRegisterChildBridgeDropTarget())
        {
            return _lastFilteredChildBridgeHwnd != IntPtr.Zero &&
                   Win32Helper.IsWindow(_lastFilteredChildBridgeHwnd);
        }

        foreach ((IntPtr window, NativeDropTarget target) in _targets)
        {
            if (window != _hostWindowHandle &&
                Win32Helper.IsWindow(window) &&
                target.IsRegistrationResolved)
            {
                return true;
            }
        }

        return false;
    }

    private void PruneDestroyedTargets()
    {
        if (_targets.Count == 0)
        {
            return;
        }

        List<IntPtr>? stale = null;
        foreach ((IntPtr window, NativeDropTarget target) in _targets)
        {
            if (window != _hostWindowHandle && !Win32Helper.IsWindow(window))
            {
                stale ??= [];
                stale.Add(window);
                _targetDetacher?.Invoke(target);
                target.Dispose();
            }
        }

        if (stale is not null)
        {
            foreach (IntPtr window in stale)
            {
                _targets.Remove(window);
            }
        }
    }

    private IntPtr SubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr uIdSubclass,
        UIntPtr dwRefData)
    {
        if (message == Win32Helper.WM_DROPFILES && !_disposed)
        {
            var releaseIntent = CaptureLegacyDropFilesForcedIntent();
            IReadOnlyList<string> paths =
                Win32Helper.GetDroppedFilePathsAndScreenPoint(
                    (IntPtr)wParam,
                    hWnd,
                    out int? screenX,
                    out int? screenY);
            if (paths.Count > 0 &&
                _legacyDropFilesHandler is not null &&
                (_shouldSkipLegacyDropFiles?.Invoke(paths) != true))
            {
                IReadOnlyList<string> stagedPaths =
                    DropStagingFileOps.StageExternalTempDropPathsWithOrigins(
                        paths,
                        hasShellIdList: false,
                        out IReadOnlyList<DroppedItemOriginKind> itemOrigins,
                        out bool stagedAny,
                        out int skippedCount);
                FileDropIntent? forcedIntent = stagedAny && releaseIntent != FileDropIntent.Copy
                    ? FileDropIntent.None : releaseIntent;
                var payload = new LegacyDropFilesPayload(
                    stagedPaths,
                    itemOrigins,
                    stagedAny,
                    screenX,
                    screenY,
                    forcedIntent,
                    skippedCount);
                UiDispatch.PostAfterCallback(() =>
                {
                    if (_disposed)
                    {
                        if (payload.ContainsTemporaryFiles)
                        {
                            NativeDropMaterializationWorker.CleanupVirtualDropDirectories(payload.StagedPaths);
                        }

                        return;
                    }

                    _legacyDropFilesHandler(payload);
                });
            }

            return IntPtr.Zero;
        }

        if (message == WmParentNotify &&
            ((uint)wParam & 0xFFFFu) == WmCreateChildEvent &&
            !_disposed &&
            !HasRegisteredContentBridgeTarget())
        {
            _ = _dispatcherQueue.TryEnqueue(() =>
            {
                if (!_disposed)
                {
                    InstallTargets();
                    if (HasRegisteredContentBridgeTarget())
                    {
                        ReleaseRegistrationTimer();
                    }
                }
            });
        }

        return Win32Helper.DefSubclassProc(
            hWnd,
            message,
            wParam,
            lParam);
    }

    private void ReleaseRegistrationTimer()
    {
        if (_registrationTimer is null)
        {
            return;
        }

        _registrationTimer.Stop();
        _registrationTimer.Tick -= RegistrationTimer_Tick;
        _registrationTimer = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseRegistrationTimer();

        if (_subclassInstalled && _hostWindowHandle != IntPtr.Zero)
        {
            _ = Win32Helper.RemoveWindowSubclass(
                _hostWindowHandle,
                _subclassProc,
                _subclassId);
            _subclassInstalled = false;
        }

        foreach (NativeDropTarget target in _targets.Values)
        {
            _targetDetacher?.Invoke(target);
            target.Dispose();
        }

        _targets.Clear();
    }
}
